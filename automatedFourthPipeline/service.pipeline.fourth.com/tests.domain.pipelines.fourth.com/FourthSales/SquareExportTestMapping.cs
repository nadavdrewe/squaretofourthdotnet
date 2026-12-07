using System.Linq;
using com.fourth.pipeline.pos.Enum;
using data.pipeline.fourth.com.Models.Configs.Store;
using domain.pipeline.fourth.com.Services.Square;

namespace tests.domain.pipelines.fourth.com.FourthSales
{
    internal static class SquareExportTestMapping
    {
        // Explicit fictional destination for fixture/replay generation, never used by production.
        public static FourthSalesExportContext For(SquareToFourthCSVGenerator generator, string unitId) =>
            new FourthSalesExportContext(generator._squareLocationDatasets.Select(x => x.Location.Id).Distinct().Single(),
                new FourthSalesApiStoreConfig
                {
                    Active = true, MappingsConfirmed = true, UnitId = unitId,
                    SiteLocationCode = "FOURTH-FIXTURE-SITE", RevenueCenter = "004",
                    RevenueCenterDescription = "Fixture revenue centre",
                    RevenueCenterMappingType = FourthSalesRevenueCenterMappingType.ByStore
                });
    }
}
