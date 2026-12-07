using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using com.fourth.pipeline.pos;
using domain.pipeline.fourth.com.Enums;
using domain.pipeline.fourth.com.Services.Square;
using NUnit.Framework;
using Shouldly;
using Square;
using Square.Payments;

namespace tests.domain.pipelines.fourth.com.FourthSales
{
    public sealed class SquareSandboxSalesSmokeTests
    {
        [Test]
        [Explicit("Creates or replays two orders/payments in the Square sandbox. Never contacts Fourth.")]
        public async Task CreateTwoSandboxSalesAndGenerateFourthCsv()
        {
            var config = SquareSandboxTestConfig.Load();
            // Refuse an override away from the vendor sandbox, even for a configured token.
            if (!string.Equals(config.BaseUrl.TrimEnd('/'), SquareEnvironment.Sandbox.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
                Assert.Fail("This test only accepts the official Square sandbox origin.");
            await VerifyCsvAsync(config.AccessToken, Environment.GetEnvironmentVariable("FOURTH_PIPELINE_SANDBOX_SALES_REPLAY_RECENT") == "1");
        }

        internal static async Task VerifyCsvAsync(string accessToken, bool replay)
        {
            var client = new SquareClient(accessToken, new ClientOptions { BaseUrl = SquareEnvironment.Sandbox });
            var locations = await client.Locations.ListAsync();
            var candidates = (locations.Locations ?? Array.Empty<Location>()).Where(l => l.Status == LocationStatus.Active).ToArray();
            var locationId = Environment.GetEnvironmentVariable("FOURTH_PIPELINE_SANDBOX_SQUARE_LOCATION_ID");
            if (string.IsNullOrWhiteSpace(locationId) && candidates.Length > 1)
                Assert.Fail("Set FOURTH_PIPELINE_SANDBOX_SQUARE_LOCATION_ID to select the intended test location.");
            var location = string.IsNullOrWhiteSpace(locationId) ? candidates.SingleOrDefault() :
                candidates.SingleOrDefault(x => x.Id == locationId);
            location.ShouldNotBeNull("Select one active sandbox location before creating test data.");
            var clock = SquareSalesTradingClock.ForSales(location.Timezone, null, null);
            var moneyCurrency = location.Currency ?? throw new InvalidOperationException("Sandbox location has no currency.");
            var run = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
            var start = DateTime.UtcNow.AddMinutes(replay ? -30 : -2);
            var seeded = new HashSet<string>(StringComparer.Ordinal);
            foreach (var amount in replay ? Array.Empty<long>() : new long[] { 475, 825 })
            {
                var order = (await client.Orders.CreateAsync(new CreateOrderRequest
                {
                    IdempotencyKey = Guid.NewGuid().ToString("N"),
                    Order = new Order
                    {
                        LocationId = location.Id, ReferenceId = "fourth-smoke-" + run,
                        LineItems = new[] { new OrderLineItem { Name = "OAuth smoke test " + amount, Quantity = "1",
                            BasePriceMoney = new Money { Amount = amount, Currency = moneyCurrency } } }
                    }
                })).Order;
                order.ShouldNotBeNull("Square did not create the sandbox order.");
                var payment = (await client.Payments.CreateAsync(new CreatePaymentRequest
                {
                    IdempotencyKey = Guid.NewGuid().ToString("N"), SourceId = "cnon:card-nonce-ok",
                    LocationId = location.Id, OrderId = order.Id, AmountMoney = order.TotalMoney, Autocomplete = true
                })).Payment;
                payment?.Status.ShouldBe("COMPLETED", "Square did not complete the sandbox payment.");
                seeded.Add(order.Id);
            }

            var generator = new SquareToFourthCSVGenerator(accessToken, SquareEnvironment.Sandbox);
            await generator.GatherDataForBrand();
            SquareLocationSalesDataset selected = null;
            for (var attempt = 0; attempt < 5; attempt++)
            {
                generator._squareLocationDatasets.Clear();
                // Sandbox timestamps can be ahead of this machine's clock. This is a
                // manual, preview-only query, not eligibility for a closed trading day.
                var result = await generator.GatherDataForLocation(start, DateTime.UtcNow.AddMinutes(15), location, clock);
                if (result.DataGatherResult == DataGatherResult.Error)
                    Assert.Fail("Sandbox sales acquisition failed (" + result.Exception.GetBaseException().GetType().Name + ").");
                var dataset = generator._squareLocationDatasets.SingleOrDefault();
                if (replay && dataset != null)
                {
                    var testPair = dataset.orders
                        .Where(x => x.ReferenceId?.StartsWith("fourth-smoke-", StringComparison.Ordinal) == true)
                        .GroupBy(x => x.ReferenceId, StringComparer.Ordinal)
                        .Where(x => x.Count() == 2)
                        .OrderByDescending(x => x.Key, StringComparer.Ordinal).FirstOrDefault();
                    if (testPair != null)
                        seeded.UnionWith(testPair.Select(x => x.Id));
                }
                if (dataset != null && seeded.Count == 2 && seeded.IsSubsetOf(dataset.orders.Select(x => x.Id)))
                {
                    dataset.orders = dataset.orders.Where(x => seeded.Contains(x.Id)).ToArray();
                    dataset.refundsForOrders = Array.Empty<PaymentRefund>();
                    selected = dataset;
                    break;
                }
                if (attempt < 4) await Task.Delay(TimeSpan.FromSeconds(2));
            }
            selected.ShouldNotBeNull("Neither production nor Fourth was contacted, but Square search did not return both new paid test orders.");
            var rows = generator.CreateSalesRows(SquareExportTestMapping.For(generator, "SANDBOX-TEST")).ToArray();
            using var payload = new MemoryStream();
            SquarePosSalesPreview.WriteCsv(payload, rows);
            var bytes = payload.ToArray();
            SquareSalesTenderReconciliation.CheckCsv(new[] { selected }, bytes).Passed.ShouldBeTrue();
            rows.Where(x => x.TransactionTypeCode == TransactionTypeCodes.TENDER).Sum(x => x.TenderAmount).ShouldBe(13M);
            var path = Path.Combine(Path.GetTempPath(), $"square-to-fourth-sandbox-sales-{run}.csv");
            await File.WriteAllBytesAsync(path, bytes);
            TestContext.WriteLine($"Sandbox-only: {seeded.Count} completed sales; {rows.Length} CSV rows; 13.00 {moneyCurrency} in tenders.");
            TestContext.WriteLine($"CSV: {path}");
        }
    }
}
