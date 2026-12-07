using System;
using com.fourth.pipeline.pos.Enum;
using com.fourth.pipeline.pos.Model;
using data.pipeline.fourth.com.Models.Configs.Store;

namespace domain.pipeline.fourth.com.Services.Square
{
    /// <summary>A validated, immutable destination for one Square location's export.</summary>
    public sealed class FourthSalesExportContext
    {
        public string SquareLocationId { get; }
        public string UnitId { get; }
        public string SiteLocationCode { get; }
        public string RevenueCentreCode { get; }
        public string RevenueCentreDescription { get; }

        public FourthSalesExportContext(string squareLocationId, FourthSalesApiStoreConfig config)
        {
            SquareLocationId = RequiredCode(squareLocationId, "Square location ID");
            if (config == null || !config.Active)
                throw new InvalidOperationException("An active Fourth sales mapping is required.");
            if (!config.MappingsConfirmed)
                throw new InvalidOperationException("Confirm the Fourth sales destination codes before generating or uploading sales.");
            if (config.RevenueCenterMappingType != FourthSalesRevenueCenterMappingType.ByStore &&
                config.RevenueCenterMappingType != FourthSalesRevenueCenterMappingType.SingleRevenueCenter)
                throw new InvalidOperationException("Select a per-store or single revenue centre mapping. Category-based and unspecified mappings are not supported yet.");

            UnitId = OptionalCode(config.UnitId, "Fourth UnitId");
            SiteLocationCode = RequiredCode(config.SiteLocationCode, "Fourth sales site location code");
            RevenueCentreCode = RequiredCode(config.RevenueCenter, "Fourth revenue centre code");
            RevenueCentreDescription = RequiredCode(config.RevenueCenterDescription, "Fourth revenue centre description");
        }

        public void ApplyDestination(TransactionDatasetRow row)
        {
            if (row == null) throw new ArgumentNullException(nameof(row));
            row.UnitId = UnitId;
            row.SiteLocationCode = SiteLocationCode;
            row.RevenueCentreCode = RevenueCentreCode;
            row.RevenueCentreDesc = RevenueCentreDescription;
        }

        private static string RequiredCode(string value, string name)
        {
            var result = OptionalCode(value, name);
            if (result.Length == 0) throw new InvalidOperationException($"{name} is required.");
            return result;
        }

        private static string OptionalCode(string value, string name)
        {
            var result = value?.Trim() ?? "";
            if (result.Length > 255) throw new InvalidOperationException($"{name} must be at most 255 characters.");
            return result;
        }
    }
}
