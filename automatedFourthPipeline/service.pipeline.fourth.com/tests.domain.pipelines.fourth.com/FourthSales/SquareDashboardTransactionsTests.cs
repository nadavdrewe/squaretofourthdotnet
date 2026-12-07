using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using domain.pipeline.fourth.com.Services.Square;
using NUnit.Framework;
using Shouldly;
using Square;

namespace tests.domain.pipelines.fourth.com.FourthSales;

public sealed class SquareDashboardTransactionsTests
{
    private static readonly DateTime Start = new(2026, 11, 18, 4, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime End = Start.AddDays(1);

    [TestCase("\t")]
    [TestCase(",")]
    public void MatchesSplitPaymentAndRefundWithPennyPrecisionAndExclusiveEnd(string delimiter)
    {
        var result = Compare(delimiter,
            Row("04:00:00", "£1,005.25", "order", "", "Payment"),
            Row("05:00:00", "-£2.00", "refund-order", "leg-2", "Refund"),
            Row("04:00:00", "£0.01", "next-day", "next", "Payment", "2026-11-19"));

        result.Matched.ShouldBeTrue();
        result.PaymentEvents.ShouldBe(1);
        result.ApiPaymentLegs.ShouldBe(2);
        result.RefundEvents.ShouldBe(1);
        result.OutsideWindow.ShouldBe(1);
        result.CollectedBeforeRefunds.ShouldBe(1005.25m);
        result.Refunded.ShouldBe(2m);
    }

    [Test]
    public void IdentifiesAmountsOriginalPaymentAndMissingOrExtraRowsEvenWhenTotalsAgree()
    {
        var result = Compare("\t",
            Row("04:00:00", "£1,005.24", "order", "", "Payment"),
            Row("05:00:00", "-£2.00", "refund-order", "wrong-leg", "Refund"),
            Row("06:00:00", "£0.01", "surplus", "extra-leg", "Payment"));

        result.Matched.ShouldBeFalse();
        result.CollectedBeforeRefunds.ShouldBe(1005.25m);
        result.MismatchCount.ShouldBe(3);
        var order = result.Mismatches.Single(x => x.TransactionId == "order");
        order.ApiAmount.ShouldBe(1005.25m);
        order.ReportAmount.ShouldBe(1005.24m);
        order.ApiPaymentLegIds.ShouldBe(new[] { "leg-1", "leg-2" });
        var refund = result.Mismatches.Single(x => x.TransactionId == "refund-order");
        refund.ApiPaymentId.ShouldBe("leg-2");
        refund.ReportPaymentId.ShouldBe("wrong-leg");
        result.Mismatches.Single(x => x.TransactionId == "surplus").Reason.ShouldBe("Only in dashboard export");
    }

    [Test]
    public void IdentifiesDuplicateAndMissingTransactions()
    {
        var row = Row("05:00:00", "-£2.00", "refund-order", "leg-2", "Refund");
        var result = Compare("\t", row, row);
        result.Matched.ShouldBeFalse();
        result.Mismatches.Single(x => x.TransactionId == "refund-order").Reason.ShouldStartWith("Duplicate");
        result.Mismatches.Single(x => x.TransactionId == "order").Reason.ShouldBe("Only in Square API");
    }

    [Test]
    public void UnsupportedEventIsIsolatedWithoutDroppingOtherDiscrepancies()
    {
        var result = Compare("\t",
            Row("04:00:00", "£1,005.25", "order", "", "Payment"),
            Row("05:00:00", "-£2.00", "unrecognised", "leg-2", "NewEvent"));
        result.Matched.ShouldBeFalse();
        result.Mismatches.Single(x => x.TransactionId == "unrecognised").Reason.ShouldStartWith("Unsupported transaction type");
        result.Mismatches.Single(x => x.TransactionId == "refund-order").Reason.ShouldBe("Only in Square API");
    }

    [Test]
    public void RejectsAnotherLocationAndDoesNotCaptureCrossStorePayment()
    {
        var wrongStore = Row("05:00:00", "-£2.00", "refund-order", "leg-2", "Refund");
        wrongStore[^2] = "Different location";
        Should.Throw<System.IO.InvalidDataException>(() => Compare("\t", wrongStore));
        var source = Dataset();
        source.Location = source.Location with { Id = "other-location" };
        SquareDashboardTransactions.Capture([source], "Test store", Start, End).ShouldBeNull();
    }

    [Test, Explicit("Requires the local Pipeline.London dashboard export and saved read-only Square probe evidence.")]
    public void ReplaysSavedPipelineLondonDashboardExport()
    {
        var export = Environment.GetEnvironmentVariable("FOURTH_QA_DASHBOARD_EXPORT");
        var evidence = Environment.GetEnvironmentVariable("FOURTH_QA_SALES_EVIDENCE");
        if (string.IsNullOrWhiteSpace(export) || string.IsNullOrWhiteSpace(evidence))
            Assert.Ignore("Set FOURTH_QA_DASHBOARD_EXPORT and FOURTH_QA_SALES_EVIDENCE to the local QA artifact paths.");
        using var saved = JsonDocument.Parse(File.ReadAllText(evidence));
        var probe = saved.RootElement.GetProperty("Sites")[1];
        string Value(JsonElement p, string key) => p.GetProperty(key).GetString();
        long Pence(JsonElement p) => p.GetProperty("Pence").GetInt64();
        var legs = probe.GetProperty("Payments").EnumerateArray().ToArray();
        var basis = new SquareDashboardBasis("Pipeline.London", legs.GroupBy(p => Value(p, "OrderId"))
            .Select(g => new SquareDashboardPayment(g.Key, g.Sum(Pence), g.Select(p => Value(p, "Id")).ToArray())).ToArray(),
            probe.GetProperty("Refunds").EnumerateArray().Select(r => new SquareDashboardRefund(Value(r, "OrderId"), Value(r, "PaymentId"), Pence(r))).ToArray(),
            legs.Length);
        var result = SquareDashboardTransactions.Compare(File.ReadAllText(export), basis, "Europe/London", Start, End);
        result.Issues.ShouldBeEmpty();
        result.MismatchCount.ShouldBe(0);
        result.PaymentEvents.ShouldBe(189);
        result.ApiPaymentLegs.ShouldBe(238);
        result.RefundEvents.ShouldBe(108);
        (result.CollectedBeforeRefunds - result.Refunded).ShouldBe(8437.94m);
    }

    private static SquareDashboardComparison Compare(string delimiter, params string[][] rows)
    {
        var header = new[] { "Date", "Time", "Time Zone", "Total Collected", "Transaction ID", "Payment ID",
            "Event Type", "Location", "Transaction Status" };
        var body = string.Join("\r\n", rows.Prepend(header).Select(row => string.Join(delimiter,
            row.Select(value => value.Contains(delimiter) ? $"\"{value}\"" : value))));
        return SquareDashboardTransactions.Compare(body, SquareDashboardTransactions.Capture([Dataset()], "Test store", Start, End),
            "Europe/London", Start, End);
    }

    private static string[] Row(string time, string amount, string transaction, string payment, string kind, string date = "2026-11-18") =>
        [date, time, "London", amount, transaction, payment, kind, "Test store", "Complete"];

    private static SquareLocationSalesDataset Dataset()
    {
        Money Gbp(long pence) => new() { Currency = Currency.Gbp, Amount = pence };
        var payment = new Payment { Id = "leg-1", OrderId = "order", LocationId = "location", Status = "COMPLETED",
            CreatedAt = Start.ToString("O"), TotalMoney = Gbp(100000) };
        return new() { Location = new Location { Id = "location" },
            paymentsForOrders = [payment, payment with { Id = "leg-2", TotalMoney = Gbp(525) },
                payment with { Id = "next", OrderId = "next-day", CreatedAt = End.ToString("O") }],
            refundsForOrders = [new PaymentRefund { Id = "refund", OrderId = "refund-order", PaymentId = "leg-2",
                LocationId = "location", UpdatedAt = Start.AddHours(1).ToString("O"), Status = "COMPLETED", AmountMoney = Gbp(200) }] };
    }
}
