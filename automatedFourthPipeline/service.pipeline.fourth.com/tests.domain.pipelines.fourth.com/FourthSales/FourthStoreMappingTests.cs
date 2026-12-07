using System;
using System.Linq;
using com.fourth.pipeline.pos.Enum;
using com.fourth.pipeline.pos.Model;
using data.pipeline.fourth.com.Models;
using data.pipeline.fourth.com.Models.Configs.Store;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Fourth;
using domain.pipeline.fourth.com.Services.Square;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
using Shouldly;
using Square;

namespace tests.domain.pipelines.fourth.com.FourthSales
{
    [TestFixture]
    public class FourthStoreMappingTests
    {
        internal static FourthSalesApiStoreConfig ValidSalesConfig() => new FourthSalesApiStoreConfig
        {
            Active = true, MappingsConfirmed = true, UnitId = null,
            SiteLocationCode = "00012", RevenueCenter = "003",
            RevenueCenterDescription = "Shop counter",
            RevenueCenterMappingType = FourthSalesRevenueCenterMappingType.ByStore
        };

        [Test]
        public void DestinationPreservesLeadingZeroesAndPermitsBlankUnitId()
        {
            var config = ValidSalesConfig();
            var destination = new FourthSalesExportContext("SQUARE-LOCATION", config);
            destination.SiteLocationCode.ShouldBe("00012");
            destination.RevenueCentreCode.ShouldBe("003");
            destination.UnitId.ShouldBe("");
            config.SiteLocationCode = "changed-after-resolution";
            destination.SiteLocationCode.ShouldBe("00012");
        }

        [TestCase("inactive")]
        [TestCase("unconfirmed")]
        [TestCase("no-site")]
        [TestCase("no-centre")]
        [TestCase("no-description")]
        [TestCase("category")]
        [TestCase("unspecified")]
        [TestCase("unknown-type")]
        [TestCase("overlong-code")]
        public void InvalidMappingsFailBeforeGeneratingRows(string invalidCase)
        {
            var config = ValidSalesConfig();
            switch (invalidCase)
            {
                case "inactive": config.Active = false; break;
                case "unconfirmed": config.MappingsConfirmed = false; break;
                case "no-site": config.SiteLocationCode = " "; break;
                case "no-centre": config.RevenueCenter = null; break;
                case "no-description": config.RevenueCenterDescription = null; break;
                case "category": config.RevenueCenterMappingType = FourthSalesRevenueCenterMappingType.ByCategory; break;
                case "unspecified": config.RevenueCenterMappingType = FourthSalesRevenueCenterMappingType.None; break;
                case "unknown-type": config.RevenueCenterMappingType = (FourthSalesRevenueCenterMappingType)100; break;
                case "overlong-code": config.SiteLocationCode = new string('0', 256); break;
            }
            Should.Throw<InvalidOperationException>(() => new FourthSalesExportContext("SQUARE", config));
        }

        [Test]
        public void TwoStoresUseSeparateMappingsAndRejectCrossStoreDatasets()
        {
            var first = Generator("square-a");
            var second = Generator("square-b");
            var configA = ValidSalesConfig();
            var configB = ValidSalesConfig();
            configB.SiteLocationCode = "00099";
            configB.RevenueCenter = "007";
            configB.RevenueCenterDescription = "Delivery counter";
            var contextA = new FourthSalesExportContext("square-a", configA);
            var contextB = new FourthSalesExportContext("square-b", configB);
            first.CreateSalesRows(contextA).All(x => x.SiteLocationCode == "00012" && x.RevenueCentreCode == "003").ShouldBeTrue();
            second.CreateSalesRows(contextB).All(x => x.SiteLocationCode == "00099" && x.RevenueCentreCode == "007").ShouldBeTrue();
            first.CreateSalesRows(contextA).Count().ShouldBe(2);
            Should.Throw<InvalidOperationException>(() => first.CreateSalesRows(contextB));
        }

        [Test]
        public void SerializedCsvPreservesResolvedDestinationCodes()
        {
            var generator = Generator("square-a");
            var rows = generator.CreateSalesRows(new FourthSalesExportContext("square-a", ValidSalesConfig()));
            using var writer = new System.IO.StringWriter(System.Globalization.CultureInfo.InvariantCulture);
            using (var csv = new CsvHelper.CsvWriter(writer, System.Globalization.CultureInfo.InvariantCulture))
                csv.WriteRecords(rows);
            using var reader = new System.IO.StringReader(writer.ToString());
            using var parser = new CsvHelper.CsvReader(reader, System.Globalization.CultureInfo.InvariantCulture);
            var decoded = parser.GetRecords<TransactionDatasetRow>().ToList();
            decoded.Count.ShouldBe(2);
            decoded.All(x => x.UnitId == "" && x.SiteLocationCode == "00012" && x.RevenueCentreCode == "003" && x.RevenueCentreDesc == "Shop counter").ShouldBeTrue();
        }

        [Test]
        public void WorkforceHasItsOwnLocationAndNeverFallsBackToSales()
        {
            var integration = new StoreIntegration
            {
                Id = 4,
                FourthWorkforceStoreConfig = new FourthWorkforceStoreConfig
                { StoreIntegrationId = 4, Active = true, LocationCode = "000WF" }
            };
            FourthExportLocationResolver.WorkforceLocation(integration.FourthWorkforceStoreConfig, 4).ShouldBe("000WF");
            FourthExportLocationResolver.AuditLocation(integration, ValidSalesConfig(), "TimesheetXml").ShouldBe("000WF");
            FourthExportLocationResolver.AuditLocation(integration, ValidSalesConfig(), "SalesCsv").ShouldBe("00012");
            Should.Throw<InvalidOperationException>(() => FourthExportLocationResolver.WorkforceLocation(integration.FourthWorkforceStoreConfig, 99));
            integration.FourthWorkforceStoreConfig.LocationCode = " ";
            Should.Throw<InvalidOperationException>(() => FourthExportLocationResolver.WorkforceLocation(integration.FourthWorkforceStoreConfig, 4));
            integration.FourthWorkforceStoreConfig = null;
            FourthExportLocationResolver.AuditLocation(integration, ValidSalesConfig(), "TimesheetXml").ShouldBeNull();
            Should.Throw<InvalidOperationException>(() => FourthExportLocationResolver.WorkforceLocation(null, 4));
        }

        [Test]
        public void DefaultsRequireExplicitConfirmationAndWorkforceOptIn()
        {
            new FourthSalesApiStoreConfig().MappingsConfirmed.ShouldBeFalse();
            new FourthWorkforceStoreConfig().Active.ShouldBeFalse();
        }

        [Test]
        public void SqlServerModelMatchesMigrationSnapshot()
        {
            using var context = new FourthPipelineContext(new DbContextOptionsBuilder<FourthPipelineContext>()
                .UseSqlServer("Server=localhost;Database=MappingModelOnly;Integrated Security=True;Encrypt=False").Options);
            // Model comparison only: does not open a database connection.
            context.Database.HasPendingModelChanges().ShouldBeFalse();
            context.Model.FindEntityType(typeof(FourthWorkforceStoreConfig)).GetIndexes()
                .Single(x => x.Properties.Single().Name == "StoreIntegrationId").IsUnique.ShouldBeTrue();
        }

        private static SquareToFourthCSVGenerator Generator(string locationId)
        {
            var generator = new SquareToFourthCSVGenerator("unused-fixture-token");
            generator._squareLocationDatasets.Add(new SquareLocationSalesDataset
            {
                Location = new Location { Id = locationId },
                orders = new[] { new Order { Id = "order-" + locationId, LocationId = locationId, State = OrderState.Completed, CreatedAt = "2026-11-01T10:00:00Z" } }
            });
            return generator;
        }
    }
}
