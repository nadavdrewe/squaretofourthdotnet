using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models.Configs.Store;
using com.fourth.pipeline.pos.Enum;
using domain.pipeline.fourth.com.Enums;
using domain.pipeline.fourth.com.Services.Square;
using NUnit.Framework;
using Shouldly;
using Square;

namespace tests.domain.pipelines.fourth.com.FourthSales;

public sealed class PipelineLondonFullDayReplayTests
{
    [Test, Explicit("Requires complete private Square response captures. Never contacts Square or Fourth.")]
    public async Task ReplayClosedDayAgainstDashboardAndWriteReviewedCsv()
    {
        var folder = Environment.GetEnvironmentVariable("FOURTH_QA_FULL_DAY_CAPTURE");
        var dashboardPath = Environment.GetEnvironmentVariable("FOURTH_QA_DASHBOARD_EXPORT");
        var baselinePath = Environment.GetEnvironmentVariable("FOURTH_QA_SALES_EVIDENCE");
        if (new[] { folder, dashboardPath, baselinePath }.Any(string.IsNullOrWhiteSpace))
            Assert.Ignore("Set FOURTH_QA_FULL_DAY_CAPTURE, FOURTH_QA_DASHBOARD_EXPORT and FOURTH_QA_SALES_EVIDENCE.");

        using var baseline = JsonDocument.Parse(File.ReadAllText(baselinePath));
        var qa = baseline.RootElement;
        qa.GetProperty("BrandId").GetInt32().ShouldBe(6);
        qa.GetProperty("CredentialId").GetInt32().ShouldBe(10);
        qa.GetProperty("MerchantId").GetString().ShouldBe("MLQEAGBFY878C");
        qa.GetProperty("Provisional").GetBoolean().ShouldBeFalse();
        const string location = "LCHAV2HR43WPG";
        qa.GetProperty("Sites")[0].GetProperty("LocationId").GetString().ShouldBe(location);
        var saved = qa.GetProperty("Sites")[1];
        var clock = new SquareSalesTradingClock("Europe/London");
        var day = new DateOnly(2026, 11, 18);
        var (start, end) = clock.Window(day);
        qa.GetProperty("StartUtc").GetDateTimeOffset().UtcDateTime.ShouldBe(start);
        qa.GetProperty("ObservedEndUtc").GetDateTimeOffset().UtcDateTime.ShouldBe(end);

        using var transport = new CapturedSquare(folder);
        using var http = new HttpClient(transport, disposeHandler: false);
        var generator = new SquareToFourthCSVGenerator("fixture-token", "https://offline-square.invalid", http);
        await generator.GatherDataForBrand();
        var gathered = await generator.GatherDataForLocation(start, end, new Location
        {
            Id = location, Name = "Pipeline.London", Timezone = "Europe/London"
        }, clock);
        gathered.DataGatherResult.ShouldBe(DataGatherResult.Complete, gathered.Exception?.ToString());
        var data = generator._squareLocationDatasets.Single();
        static string[] Ids(JsonElement sample, string key) => sample.GetProperty(key).EnumerateArray()
            .Select(x => x.GetProperty("Id").GetString()).Order(StringComparer.Ordinal).ToArray();
        data.orders.Select(x => x.Id).Order(StringComparer.Ordinal).ToArray().ShouldBe(Ids(saved, "Checks"));
        data.refundsForOrders.Select(x => x.Id).Order(StringComparer.Ordinal).ToArray().ShouldBe(Ids(saved, "Refunds"));
        data.paymentsForOrders.Select(x => x.Id).Order(StringComparer.Ordinal).ToArray().ShouldBe(Ids(saved, "LinkedPayments"));

        var basis = SquareDashboardTransactions.Capture([data], "Pipeline.London", start, end);
        basis.ShouldNotBeNull();
        var dashboard = SquareDashboardTransactions.Compare(File.ReadAllText(dashboardPath), basis, clock.Zone.Id, start, end);
        dashboard.Matched.ShouldBeTrue(string.Join(", ", dashboard.Issues));
        var net = dashboard.CollectedBeforeRefunds - dashboard.Refunded;
        net.ShouldBe(8437.94m);

        var destination = new FourthSalesExportContext(location, new FourthSalesApiStoreConfig
        {
            Active = true, MappingsConfirmed = true, SiteLocationCode = "PREVIEW-ONLY", RevenueCenter = "QA",
            RevenueCenterDescription = "Unsent QA", RevenueCenterMappingType = FourthSalesRevenueCenterMappingType.ByStore
        });
        var rows = generator.CreateSalesRows(destination).ToArray();
        using var output = new MemoryStream();
        SquarePosSalesPreview.WriteCsv(output, rows);
        var payload = output.ToArray();
        var tender = SquareSalesTenderReconciliation.CheckCsv([data], payload);
        var details = SquareSalesDetailReconciliation.CheckCsv([data], payload);
        var audit = SquareDailySalesAudit.Compare([data], payload, start, end, tender, details);
        SquarePosCsvStructure.Check(payload).ShouldBeEmpty();
        tender.Passed.ShouldBeTrue();
        audit.CsvRefundIssueCount.ShouldBe(0);
        audit.Measures.Where(x => x.Difference.HasValue).ShouldAllBe(x => x.Difference == 0);
        audit.Measures.Single(x => x.Key == "net-tenders").Fourth.ShouldBe(8396.59m);
        audit.UnexplainedNet(net).ShouldBe(0m);

        // A balanced preview can remain held. The runner cannot approve, claim or upload anything.
        var stamp = Guid.NewGuid().ToString("N");
        var outputPath = Path.Combine(Path.GetFullPath(folder), $"held-fourth-2026-11-18-{stamp}.csv");
        await using (var exactOutput = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await exactOutput.WriteAsync(payload);
        TestContext.Progress.WriteLine(JsonSerializer.Serialize(new
        {
            Status = "UnsentPreview", Output = outputPath, Rows = rows.Length, Sha256 = Convert.ToHexString(SHA256.HashData(payload)),
            DashboardNet = net, CsvNet = 8396.59m, Unexplained = audit.UnexplainedNet(net), SourceIssues = audit.RawIssueCount,
            DetailIssues = details.IssueCount, DetailExamples = details.Sample, CaptureHashes = transport.CaptureHashes
        }));
    }

    [TestCase("{\"orders\":[],\"cursor\":\"another-page\"}")]
    [TestCase("{\"orders\":[{\"id\":\"same\"},{\"id\":\"same\"}]}")]
    [TestCase("{\"errors\":[{\"code\":\"FORBIDDEN\"}],\"orders\":[]}")]
    public void RejectsIncompleteOrAmbiguousCaptures(string json) =>
        Should.Throw<InvalidDataException>(() => CapturedSquare.ValidatePage(json, "orders"));

    private sealed class CapturedSquare(string folder) : HttpMessageHandler
    {
        private readonly Dictionary<string, string> _cached = new(StringComparer.Ordinal);
        public Dictionary<string, string> CaptureHashes { get; } = new(StringComparer.Ordinal);

        internal static void ValidatePage(string json, string field)
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if ((root.TryGetProperty("cursor", out var cursor) && cursor.ValueKind != JsonValueKind.Null &&
                 (cursor.ValueKind != JsonValueKind.String || !string.IsNullOrEmpty(cursor.GetString()))) ||
                (root.TryGetProperty("errors", out var errors) && (errors.ValueKind != JsonValueKind.Array || errors.GetArrayLength() != 0)) ||
                !root.TryGetProperty(field, out var rows) || rows.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException($"Capture is incomplete or invalid for {field}.");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in rows.EnumerateArray())
                if (!row.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(id.GetString()) || !seen.Add(id.GetString()))
                    throw new InvalidDataException($"Capture has a missing or duplicate {field} ID.");
        }

        private string Read(string file, string field)
        {
            if (_cached.TryGetValue(file, out var value)) return value;
            var bytes = File.ReadAllBytes(Path.Combine(folder, file));
            value = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
            ValidatePage(value, field);
            CaptureHashes.Add(file, Convert.ToHexString(SHA256.HashData(bytes)));
            _cached.Add(file, value);
            return value;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri.Host != "offline-square.invalid") throw new InvalidOperationException("Unexpected replay host.");
            var path = request.RequestUri.AbsolutePath;
            var body = path switch
            {
                "/v2/orders/search" => Read("orders.json", "orders"),
                "/v2/payments" => Read("payments.json", "payments"),
                "/v2/refunds" => Read("refunds.json", "refunds"),
                "/v2/catalog/list" => Read("catalog.json", "objects"),
                "/v2/team-members/search" => Read("team.json", "team_members"),
                _ when path.StartsWith("/v2/payments/", StringComparison.Ordinal) => LinkedPayment(Uri.UnescapeDataString(path[13..])),
                _ => throw new InvalidOperationException("Unexpected request in offline QA replay.")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }

        private string LinkedPayment(string id)
        {
            using var capture = JsonDocument.Parse(Read("linked-payments.json", "payments"));
            var payment = capture.RootElement.GetProperty("payments").EnumerateArray().Single(x => x.GetProperty("id").GetString() == id);
            return JsonSerializer.Serialize(new { payment });
        }
    }
}
