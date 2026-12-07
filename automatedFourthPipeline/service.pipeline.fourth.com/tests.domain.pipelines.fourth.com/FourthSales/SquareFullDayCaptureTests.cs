using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using domain.pipeline.fourth.com.Enums;
using domain.pipeline.fourth.com.Services.Square;
using NUnit.Framework;
using Shouldly;
using Square;

namespace tests.domain.pipelines.fourth.com.FourthSales;

public sealed class SquareFullDayCaptureTests
{
    [Test]
    public async Task CapturesAllGeneratorSourcesIncludingSecondOrderPageAndOldPayment()
    {
        var clock = new SquareSalesTradingClock("Europe/London");
        var (start, end) = clock.Window(new DateOnly(2026, 11, 18));
        var fixture = new ResponseFixture();
        using var capture = new SalesReadCapture(fixture);
        using var http = new HttpClient(capture, disposeHandler: false);
        var generator = new SquareToFourthCSVGenerator("fixture-only", "https://connect.squareup.com", http);
        await generator.GatherDataForBrand();
        var result = await generator.GatherDataForLocation(start, end, new Location { Id = "store", Timezone = "Europe/London" }, clock);
        result.DataGatherResult.ShouldBe(DataGatherResult.Complete, result.Exception?.GetBaseException().Message);
        generator._squareLocationDatasets.Single().orders.Select(o => o.Id).ShouldBe(new[] { "one", "two" });
        fixture.Requests.ShouldContain("GET /v2/payments/earlier");
        fixture.Requests.Count(x => x == "POST /v2/orders/search").ShouldBe(2);

        var dir = Directory.CreateTempSubdirectory("square-sales-capture-fixture-");
        try
        {
            var saved = await capture.SaveAsync(dir.FullName, CancellationToken.None);
            saved.Count.ShouldBe(6);
            foreach (var (file, hash) in saved)
            {
                var path = Path.Combine(dir.FullName, file);
                Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path))).ShouldBe(hash);
                (await File.ReadAllTextAsync(path)).ShouldNotContain("do-not-export-header");
            }
            using var orders = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(dir.FullName, "orders.json")));
            orders.RootElement.TryGetProperty("cursor", out _).ShouldBeFalse();
            orders.RootElement.GetProperty("orders").GetArrayLength().ShouldBe(2);
            using var linked = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(dir.FullName, "linked-payments.json")));
            linked.RootElement.GetProperty("payments")[0].GetProperty("id").GetString().ShouldBe("earlier");
            await Should.ThrowAsync<InvalidDataException>(() => capture.SaveAsync(dir.FullName, CancellationToken.None));
        }
        finally
        {
            foreach (var file in dir.EnumerateFiles()) file.Delete();
            dir.Delete();
        }
    }

    [TestCase("POST", "https://connect.squareup.com/v2/payments")]
    [TestCase("POST", "https://connect.squareup.com/oauth2/token")]
    [TestCase("GET", "https://connect.squareupsandbox.com/v2/payments")]
    public async Task RefusesUnapprovedRequestsBeforeTheTransportRuns(string method, string uri)
    {
        var fixture = new ResponseFixture();
        using var capture = new SalesReadCapture(fixture);
        using var http = new HttpClient(capture, disposeHandler: false);
        using var request = new HttpRequestMessage(new HttpMethod(method), uri);
        await Should.ThrowAsync<InvalidOperationException>(() => http.SendAsync(request));
        fixture.Requests.ShouldBeEmpty();
    }

    [Test]
    public void CaptureRejectsAnUnconsumedCursor()
    {
        using var page = JsonDocument.Parse("""{"orders":[{"id":"one"}],"cursor":"second-page"}""");
        Should.Throw<InvalidDataException>(() => SalesReadCapture.CompletePages([page.RootElement], "orders"));
    }

    private sealed class ResponseFixture : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri.AbsolutePath;
            Requests.Add($"{request.Method} {path}");
            var input = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
            var json = path switch
            {
                "/v2/orders/search" when input.Contains("second-page", StringComparison.Ordinal) =>
                    """{"orders":[{"id":"two","state":"COMPLETED","location_id":"store","closed_at":"2026-11-18T11:00:00Z","tenders":[{"payment_id":"earlier","type":"CASH"}]}]}""",
                "/v2/orders/search" => """{"orders":[{"id":"one","state":"COMPLETED","location_id":"store","closed_at":"2026-11-18T10:00:00Z"}],"cursor":"second-page"}""",
                "/v2/payments" => """{"payments":[]}""",
                "/v2/refunds" => """{"refunds":[]}""",
                "/v2/payments/earlier" => """{"payment":{"id":"earlier","created_at":"2026-11-18T03:55:00Z"}}""",
                "/v2/catalog/list" => """{"objects":[]}""",
                "/v2/team-members/search" => """{"team_members":[]}""",
                _ => throw new InvalidOperationException("Unexpected fixture request.")
            };
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            response.Headers.Add("X-Fixture-Secret", "do-not-export-header");
            return response;
        }
    }
}
