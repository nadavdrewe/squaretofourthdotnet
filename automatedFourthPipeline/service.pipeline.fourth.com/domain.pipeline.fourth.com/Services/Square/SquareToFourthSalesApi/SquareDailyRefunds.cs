using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using com.fourth.pipeline.pos.Model;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using Microsoft.EntityFrameworkCore;
using Square;

namespace domain.pipeline.fourth.com.Services.Square;

// No upload route of its own. Both nightly reads must build the same complete daily CSV.
public sealed class SquareDailyRefunds
{
    private readonly SquareRefundDayPreview _day;
    private SquareDailyRefunds(SquareRefundDayPreview day) => _day = day;
    public IReadOnlyList<TransactionDatasetRow> Rows => _day?.VerifiedRows ?? [];
    public int Count => _day?.Plans.Count ?? 0;
    public IReadOnlyList<SquareInferredSkip> InferredSkips => _day?.InferredSkips ?? [];
    public IReadOnlyList<SquareRefundStockProof> StockProof => _day?.StockProof ?? [];

    public static async Task<SquareDailyRefunds> PrepareAsync(FourthPipelineContext db, int brandId, int storeId,
        string token, string origin, FourthSalesExportContext destination, SquareSalesTradingClock clock,
        DateOnly day, SquareToFourthCSVGenerator generator, CancellationToken ct, Action<DateOnly> historical = null,
        Action<string> missingProduct = null)
    {
        var dataset = generator._squareLocationDatasets.Single();
        var grant = await SquareWorkerOAuthProbe.BrandCredentials(db, brandId).AsNoTracking().FirstAsync(ct);
        var binding = SquareOAuthTokenMetadata.FromStoredValue(grant.SupplimentalData2);
        if (origin != SquareOAuthEnvironment.ProductionBaseUrl || binding?.SquareEnvironment != SquareOAuthEnvironment.Production ||
            string.IsNullOrWhiteSpace(binding.SquareMerchantId) || binding.SquareMerchantId != dataset.Location.MerchantId ||
            destination.SquareLocationId != dataset.Location.Id)
            throw new InvalidOperationException("Unverified refund scope.");
        var inventory = binding.SquareScopes?.Contains(SquareOAuthReadScopes.Inventory, StringComparer.Ordinal) == true;
        using var source = new SquareNightlyRefundReadSource(token, destination.SquareLocationId, inventory);
        var (start, end) = clock.Window(day);
        var issued = await source.IssuedAsync(start, end, ct);
        var catalogue = generator._squareBrandSalesDataset;
        var history = new SquareHistoricalSalesCatalog(token, origin);
        var items = new SquareLocationSalesDataset { Location = dataset.Location };
        var review = await SquareNightlyRefundPreview.BuildAsync(db, brandId, storeId, binding.SquareMerchantId,
            destination, clock, day, DateTimeOffset.UtcNow, source, inventory, line =>
            {
                if (line.BasePriceMoney?.Currency != Currency.Gbp || line.BasePriceMoney.Amount is null or < 0) return null;
                var product = SquareHistoricalSalesCatalog.FromPrepared(line, items, catalogue);
                return new(product.Variation?.ItemVariationData?.Sku, (line.Name + " - " + line.VariationName).Trim(' ', '-'),
                    product.Group, product.Group, line.BasePriceMoney.Amount.Value / 100m);
            }, ct, async (order, cancellation) =>
            {
                items.orders = [order];
                await history.PrepareAsync(items, catalogue, cancellation);
            });
        foreach (var prior in review.Days.Where(x => x.TradingDate < day)) historical?.Invoke(prior.TradingDate);
        if (missingProduct != null)
            foreach (var issue in review.Days.Where(x => x.TradingDate == day).SelectMany(x => x.Issues)
                         .Where(x => x.Code == SquarePosCsvStructure.MissingProductCode))
                missingProduct(issue.MissingProduct);
        return Match(dataset, review, issued, clock, day);
    }

    public static SquareDailyRefunds Match(SquareLocationSalesDataset dataset, SquareNightlyRefundResult review,
        IReadOnlyList<PaymentRefund> issued, SquareSalesTradingClock clock, DateOnly day)
    {
        var group = review.Days.SingleOrDefault(x => x.TradingDate == day);
        if (!review.SourceComplete || group != null && (group.Issues.Count != 0 || group.Csv == null ||
            group.VerifiedRows.Count == 0 || group.VerifiedRefunds.Count != group.Plans.Count))
            throw new InvalidDataException(group?.Issues.FirstOrDefault()?.Code ?? "IncompleteRefundEvidence");

        var verified = (group?.VerifiedRefunds ?? []).ToDictionary(x => x.Id, StringComparer.Ordinal);
        bool Matches(PaymentRefund r) => r.Status == "COMPLETED" && r.Unlinked != true &&
            verified.TryGetValue(r.Id, out var v) && v.LocationId == r.LocationId && v.PaymentId == r.PaymentId &&
            v.OrderId == r.OrderId && r.AmountMoney?.Currency == Currency.Gbp && r.AmountMoney.Amount == v.AmountMoney.Amount &&
            r.CreatedAt == v.CreatedAt && r.UpdatedAt == v.UpdatedAt;
        if (issued.Count != verified.Count || issued.Select(r => r.Id).Distinct().Count() != issued.Count ||
            !issued.All(Matches) || issued.Select(r => r.OrderId).Distinct().Count() != issued.Count)
            throw new InvalidDataException("IssuedRefundMismatch");

        var updated = (dataset.refundsForOrders ?? []).ToArray();
        if (updated.Select(r => r.Id).Distinct().Count() != updated.Length || updated.Any(r =>
            !SquareDailySalesAudit.TrySquareInstant(r.CreatedAt, out var at) ||
            clock.TradingDate(at) > day || (clock.TradingDate(at) == day && !Matches(r)) ||
            (clock.TradingDate(at) < day && !review.Days.Any(g => g.TradingDate == clock.TradingDate(at) &&
                (g.Plans.Any(p => p.RefundId == r.Id) || g.Issues.Any(i => i.RefundId == r.Id))))))
            throw new InvalidDataException("UpdatedRefundMismatch");

        var orders = dataset.orders.ToArray();
        var returns = orders.Where(o => o.Returns?.Any() == true).ToArray();
        if (returns.Any(o => o.LineItems?.Any() == true || o.Tenders?.Any() == true ||
                o.State != OrderState.Completed || !issued.Any(r => r.OrderId == o.Id)) ||
            dataset.AmountRefundOrderIds.Count != dataset.SeparateAmountRefundOrders ||
            !returns.Select(o => o.Id).Concat(dataset.AmountRefundOrderIds).Order(StringComparer.Ordinal)
                .SequenceEqual(issued.Select(r => r.OrderId).Order(StringComparer.Ordinal), StringComparer.Ordinal))
            throw new InvalidDataException("UnmatchedReturnOrExchange");
        foreach (var plan in group?.Plans ?? [])
            if (orders.Count(o => o.Id == plan.OriginalOrderId && o.State == OrderState.Completed) !=
                (plan.OriginalTradingDate == day ? 1 : 0))
                throw new InvalidDataException("OriginalSaleWindowMismatch");
        foreach (var payment in issued.GroupBy(r => r.PaymentId))
        {
            var paid = dataset.paymentsForOrders.Single(p => p.Id == payment.Key);
            if (paid.Status != "COMPLETED" || paid.TotalMoney?.Currency != Currency.Gbp ||
                paid.TotalMoney.Amount is null || payment.Sum(x => x.AmountMoney.Amount) > paid.TotalMoney.Amount)
                throw new InvalidDataException("RefundPaymentMismatch");
        }
        // Only after matching the entire set remove return records from the legacy sale/tender mapper.
        dataset.orders = orders.Where(o => o.Returns?.Any() != true).ToArray();
        dataset.refundsForOrders = [];
        return new(group);
    }

    // Verify the exact appended bytes before applying the existing sales-only reconciler
    // to its prefix. Whole-file structure, mapping, digest and independent reread still apply.
    public byte[] SalesPrefix(byte[] payload)
    {
        if (_day == null) return payload;
        var header = Array.IndexOf(_day.Csv, (byte)'\n') + 1;
        var suffix = _day.Csv.AsSpan(header);
        var offset = payload.Length - suffix.Length;
        if (header == 0 || offset < header || payload[offset - 1] != '\n' ||
            !payload.AsSpan(0, header).SequenceEqual(_day.Csv.AsSpan(0, header)) ||
            !payload.AsSpan(offset).SequenceEqual(suffix))
            throw new InvalidDataException("DailyRefundBytesChanged");
        return payload[..offset];
    }

    public SquareDailySalesEvidence Include(SquareDailySalesEvidence evidence)
    {
        if (_day == null) return evidence;
        var total = _day.VerifiedRefunds.Sum(r => r.AmountMoney.Amount.Value) / 100m;
        var tenders = Rows.Where(r => r.TransactionTypeCode == "TENDER").ToArray();
        var deduction = -tenders.Sum(r => r.TenderAmount);
        var checks = Rows.Count(r => r.TransactionTypeCode == "TAB_CLOSE");
        var measures = evidence.Measures.Select(m =>
        {
            (decimal source, decimal csv) = m.Key switch
            {
                "checks" => (Count, checks),
                "refund-count" => (Count, tenders.Length),
                "refunds" => (total, deduction),
                "net-tenders" => (-total, -deduction),
                _ => (0m, 0m)
            };
            return m with { Square = m.Square + source, Fourth = m.Fourth + csv };
        }).ToList();
        measures.Add(new("refund-vat", "VAT reversed", _day.Plans.Sum(p => p.Lines.Sum(l => l.TaxPence.Value)) / 100m,
            Rows.Where(r => r.TransactionTypeCode is "VOID_ITEM" or "VOID_ERROR").Sum(r => r.Tax)));
        return evidence with { Measures = measures };
    }
}
