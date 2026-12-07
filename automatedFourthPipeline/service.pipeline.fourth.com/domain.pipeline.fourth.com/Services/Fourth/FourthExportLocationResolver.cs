using System;
using data.pipeline.fourth.com.Models;
using data.pipeline.fourth.com.Models.Configs.Store;

namespace domain.pipeline.fourth.com.Services.Fourth
{
    public static class FourthExportLocationResolver
    {
        public static string WorkforceLocation(FourthWorkforceStoreConfig config, int storeIntegrationId)
        {
            if (config == null || !config.Active || config.StoreIntegrationId != storeIntegrationId)
                throw new InvalidOperationException("An active workforce location mapping for this store integration is required.");
            var code = config.LocationCode?.Trim();
            if (string.IsNullOrWhiteSpace(code) || code.Length > 255)
                throw new InvalidOperationException("Set a valid Fourth workforce / T&A location code (1-255 characters). Sales codes are not used as a fallback.");
            return code;
        }

        // Audit the actual destination for this data type, never a sales-code fallback for labor.
        public static string AuditLocation(StoreIntegration integration, FourthSalesApiStoreConfig sales, string dataType)
        {
            if (dataType == "TimesheetXml")
                return integration?.FourthWorkforceStoreConfig?.LocationCode?.Trim();
            return sales?.SiteLocationCode?.Trim();
        }
    }
}
