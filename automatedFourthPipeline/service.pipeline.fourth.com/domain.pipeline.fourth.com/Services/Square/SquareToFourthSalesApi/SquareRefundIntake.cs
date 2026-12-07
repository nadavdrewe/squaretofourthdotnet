using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Models;
using Microsoft.EntityFrameworkCore;
using square.pipeline.fourth.com.Services;
using Square;

namespace domain.pipeline.fourth.com.Services.Square
{
    public sealed record SquareRefundIntakeResult(DateTime StartUtc, DateTime EndUtc, int Listed, int Rechecked,
        int Deferred, int NewCompletions, int Conflicts);

    public sealed class SquareRefundIntake(FourthPipelineContext db, ISquareRefundSource source, TimeProvider time = null)
    {
        public async Task<SquareRefundIntakeResult> ScanAsync(int brandId, int storeIntegrationId, string merchantId,
            string locationId, DateTime initialStartUtc, DateTime targetEndUtc, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(merchantId) || string.IsNullOrWhiteSpace(locationId) ||
                initialStartUtc.Kind != DateTimeKind.Utc || targetEndUtc.Kind != DateTimeKind.Utc || initialStartUtc >= targetEndUtc)
                throw new ArgumentException("Refund intake requires a bound seller/location and a valid UTC window.");
            var stores = await db.StoreIntegrations.AsNoTracking().Where(s => s.Active && s.Store.BrandId == brandId &&
                    s.SquareStoreConfigs.Any(c => c.Active && c.LocationId == locationId))
                .Select(s => s.Id).Take(2).ToArrayAsync(ct);
            if (stores.Length != 1 || stores[0] != storeIntegrationId)
                throw new InvalidOperationException("Refund intake is not scoped to one mapped store.");

            var checkpoint = await db.SquareRefundCheckpoints.SingleOrDefaultAsync(x => x.StoreIntegrationId == storeIntegrationId, ct);
            if (checkpoint != null && (checkpoint.BrandId != brandId || checkpoint.SquareLocationId != locationId ||
                checkpoint.SquareMerchantId != merchantId))
                throw new InvalidOperationException("Refund intake scope changed; reconcile the existing checkpoint before continuing.");
            var start = checkpoint == null ? initialStartUtc : DateTime.SpecifyKind(checkpoint.CompletedThroughUtc, DateTimeKind.Utc);
            var end = targetEndUtc <= start ? start : targetEndUtc > start.AddDays(7) ? start.AddDays(7) : targetEndUtc;
            var listed = end > start ? await source.ListUpdatedAsync(locationId, start, end, ct) : Array.Empty<PaymentRefund>();
            var now = (time ?? TimeProvider.System).GetUtcNow().UtcDateTime;
            var observations = new List<Observation>();
            foreach (var refund in listed)
            {
                var value = Normalize(refund, locationId);
                if (value.Updated >= start && value.Updated < end) observations.Add(value);
            }

            var existing = db.SquareRefundObservations.Where(x => x.StoreIntegrationId == storeIntegrationId);
            var listedIds = observations.Select(x => x.Id).Distinct().ToArray();
            // One busy or unavailable old refund must not starve other pending IDs.
            var pending = await existing.Where(x => x.Status == "PENDING" && !x.Conflict)
                .Where(x => !listedIds.Contains(x.RefundId)).OrderBy(x => x.LastCheckedAtUtc).ThenBy(x => x.Id)
                .Take(50).ToListAsync(ct);
            var deferred = 0;
            foreach (var record in pending)
            {
                PaymentRefund current;
                try { current = await source.RetrieveAsync(record.RefundId, ct); }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    record.LastCheckedAtUtc = now;
                    deferred++;
                    continue;
                }
                if (current == null)
                {
                    record.LastCheckedAtUtc = now;
                    deferred++;
                    continue;
                }
                var value = Normalize(current, locationId);
                if (value.Id != record.RefundId)
                    throw new InvalidOperationException("Square returned a different refund for a stored ID.");
                observations.Add(value);
            }

            var keys = observations.Select(x => x.Id).Distinct().ToArray();
            var prior = await existing.Where(x => keys.Contains(x.RefundId)).ToDictionaryAsync(x => x.RefundId, StringComparer.Ordinal, ct);
            var completions = 0;
            var conflicts = 0;
            foreach (var group in observations.GroupBy(x => x.Id, StringComparer.Ordinal))
            {
                var candidate = group.MaxBy(x => x.Updated);
                var conflicting = group.Any(x => x.Updated == candidate.Updated && x != candidate);
                prior.TryGetValue(candidate.Id, out var row);
                if (row != null)
                {
                    row.LastCheckedAtUtc = now;
                    if (row.Conflict || row.SquareUpdatedAtUtc > candidate.Updated) continue;
                    conflicting |= (row.SquareUpdatedAtUtc == candidate.Updated && !Same(row, candidate)) ||
                        (row.Status != "PENDING" && row.Status != candidate.Status) ||
                        row.SquareCreatedAtUtc != candidate.Created || row.MinorUnits != candidate.Amount || row.Currency != candidate.Currency ||
                        (row.PaymentId != null && candidate.Payment != row.PaymentId) ||
                        (row.OrderId != null && candidate.Order != row.OrderId);
                }
                else
                {
                    row = new SquareRefundObservation { StoreIntegrationId = storeIntegrationId, RefundId = candidate.Id };
                    db.SquareRefundObservations.Add(row);
                    Apply(row, candidate, now);
                }
                if (conflicting)
                {
                    row.Conflict = true;
                    conflicts++;
                    continue;
                }
                Apply(row, candidate, now);
                if (row.Status == "COMPLETED" && row.FirstCompletionObservedAtUtc == null)
                {
                    row.FirstCompletionObservedAtUtc = now;
                    completions++;
                }
            }
            if (checkpoint == null)
            {
                checkpoint = new SquareRefundCheckpoint
                    { StoreIntegrationId = storeIntegrationId, BrandId = brandId, SquareMerchantId = merchantId, SquareLocationId = locationId };
                db.SquareRefundCheckpoints.Add(checkpoint);
            }
            if (end > start || pending.Count > 0 || observations.Count > 0)
            {
                checkpoint.CompletedThroughUtc = end;
                checkpoint.RevisionToken = Guid.NewGuid();
                await db.SaveChangesAsync(ct);
            }
            return new(start, end, listed.Count, pending.Count, deferred, completions, conflicts);
        }

        private sealed record Observation(string Id, string Status, string Currency, long Amount, string Payment,
            string Order, DateTime Created, DateTime Updated);

        private static Observation Normalize(PaymentRefund refund, string locationId)
        {
            if (refund?.Id is not { Length: > 0 and <= 192 } || refund.LocationId != locationId ||
                refund.Status is not ("PENDING" or "COMPLETED" or "FAILED" or "REJECTED") ||
                refund.AmountMoney?.Amount is not > 0 || refund.AmountMoney.Currency == null)
                throw new InvalidOperationException("Square returned an invalid or out-of-scope refund.");
            var created = SquareSalesTradingClock.ParseInstant(refund.CreatedAt).UtcDateTime;
            var updated = SquareSalesTradingClock.ParseInstant(refund.UpdatedAt).UtcDateTime;
            if (updated < created) throw new InvalidOperationException("Square refund updates cannot predate creation.");
            return new(refund.Id, refund.Status, refund.AmountMoney.Currency.ToString(), refund.AmountMoney.Amount.Value,
                string.IsNullOrWhiteSpace(refund.PaymentId) ? null : refund.PaymentId,
                string.IsNullOrWhiteSpace(refund.OrderId) ? null : refund.OrderId, created, updated);
        }

        private static bool Same(SquareRefundObservation row, Observation value) =>
            row.Status == value.Status && row.Currency == value.Currency && row.MinorUnits == value.Amount &&
            row.PaymentId == value.Payment && row.OrderId == value.Order && row.SquareCreatedAtUtc == value.Created;

        private static void Apply(SquareRefundObservation row, Observation value, DateTime now)
        {
            row.Status = value.Status;
            row.Currency = value.Currency;
            row.MinorUnits = value.Amount;
            row.PaymentId = value.Payment;
            row.OrderId = value.Order;
            row.SquareCreatedAtUtc = value.Created;
            row.SquareUpdatedAtUtc = value.Updated;
            row.LastCheckedAtUtc = now;
        }
    }
}
