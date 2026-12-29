using com.fourth.pipeline.pos.Model;
using com.fourth.pipeline.pos.Services.SalesApi;
using data.pipeline.fourth.com.Models;
using data.pipeline.fourth.com.Models.Configs.Store;
using data.pipeline.fourth.com.Models.Credentials;
using domain.pipeline.fourth.com.Enums;
using domain.pipeline.fourth.com.Exceptions;
using domain.pipeline.fourth.com.Services.Fourth;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using domain.pipeline.fourth.com.Services.Square.SquareToFourthTimesheetsApi;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Quartz;
using Serilog;
using shared.pipeline.fourth.com;
using squareservice.pipeline.fourth.com.Services;
using Square;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace squareservice.pipeline.fourth.com.Job
{
    [DisallowConcurrentExecution]
    public class PushNightlyDataToSquareUSTimeZoneJob : IJob
    {
        private readonly ILogger<PushNightlyDataToSquareUSTimeZoneJob> _logger;
        private readonly FourthPipelineContext _fourthPipelineContext;
        private readonly IConfiguration _configuration;
        private readonly IPipelineAlertService _alertService;
        private readonly string _configuredSquareBaseUrl;
        private readonly string _csvOutputDirectory;
        private readonly bool _uploadSalesCsv;
        private readonly string _timesheetXmlOutputDirectory;
        private readonly bool _legacyTimesheetUploadRequested;

        public PushNightlyDataToSquareUSTimeZoneJob(
            ILogger<PushNightlyDataToSquareUSTimeZoneJob> logger,
            FourthPipelineContext fourthPipelineContext,
            IConfiguration configuration,
            IPipelineAlertService alertService)
        {
            _logger = logger;
            _fourthPipelineContext = fourthPipelineContext;
            _configuration = configuration;
            _alertService = alertService;
            _configuredSquareBaseUrl = configuration.GetValue<string>("SquareApi:BaseUrl")
                ?? configuration.GetValue<string>("SquareSandbox:BaseUrl");
            _csvOutputDirectory = configuration.GetValue<string>(
                "SquareToFourthSales:CsvOutputDirectory",
                Path.Combine(AppContext.BaseDirectory, "SquareToFourthSales"));
            _uploadSalesCsv = configuration.GetValue<bool>("SquareToFourthSales:UploadToFourth", false);
            _timesheetXmlOutputDirectory = configuration.GetValue<string>(
                "SquareToFourthTimesheets:XmlOutputDirectory",
                Path.Combine(AppContext.BaseDirectory, "SquareToFourthTimesheets"));
            _legacyTimesheetUploadRequested = string.Equals(
                configuration["SquareToFourthTimesheets:UploadToFourth"], "true", StringComparison.OrdinalIgnoreCase);
        }

        public async Task Execute(IJobExecutionContext context)
        {
            var asOfUtc = DateTimeOffset.UtcNow;
            var jobCorrelationId = Guid.NewGuid().ToString("N");
            Log.Information("Task fired: Square to Fourth hospitality sales");
            if (_legacyTimesheetUploadRequested)
                _logger.LogWarning("Ignoring retired SquareToFourthTimesheets:UploadToFourth setting. No Square attendance is sent to Fourth.");
            await SavePipelineEventAsync(
                correlationId: jobCorrelationId,
                dataType: "SquareToFourth",
                stage: "Job",
                eventType: "Started",
                status: "Started",
                message: "Square to Fourth hospitality sales job started.");

            try
            {
                var pilot = SquareSalesNightlyPilot.FromConfiguration(_configuration);
                Directory.CreateDirectory(_csvOutputDirectory);

                var brandsQuery = _fourthPipelineContext.Brands
                    .Where(x => x.Active)
                    .Include(x => x.BrandIntegrations)
                    .Include(x => x.Stores)
                    .Where(x => x.BrandIntegrations.Any(y =>
                        y.Active && y.IntegrationType == IntegrationTypes.SquareToFourthPosSales));
                if (pilot != null) brandsQuery = pilot.ScopeBrands(brandsQuery);
                var brands = await brandsQuery.ToListAsync(context.CancellationToken);
                if (pilot != null && brands.Count != 1)
                    throw new InvalidOperationException("The nightly pilot does not match an active Square sales brand.");

                await SavePipelineEventAsync(
                    correlationId: jobCorrelationId,
                    dataType: "SquareToFourth",
                    stage: "Job",
                    eventType: "BrandsLoaded",
                    status: "Succeeded",
                    itemCount: brands.Count,
                    message: "Loaded active brands with Square-to-Fourth integrations.");

                foreach (var brand in brands)
                {
                    await ProcessBrandAsync(brand, jobCorrelationId, asOfUtc, pilot);
                }

                await SavePipelineEventAsync(
                    correlationId: jobCorrelationId,
                    dataType: "SquareToFourth",
                    stage: "Job",
                    eventType: "Completed",
                    status: "Succeeded",
                    message: "Square to Fourth hospitality sales job completed.");
            }
            catch (Exception ex)
            {
                await SavePipelineEventAsync(
                    correlationId: jobCorrelationId,
                    dataType: "SquareToFourth",
                    stage: "Job",
                    eventType: "Failed",
                    status: "Failed",
                    message: "Square to Fourth hospitality sales job failed.",
                    exception: ex);
                _logger.LogError(ex, "Square to Fourth hospitality sales job failed.");
                Log.Error(ex, "Square to Fourth hospitality sales job failed.");
                await _alertService.NotifySafelyAsync(new PipelineFailureAlert
                {
                    Scope = "Job",
                    DataType = "SquareToFourth",
                    Status = "Failed",
                    CorrelationId = jobCorrelationId,
                    FailureType = ex.GetType().Name
                }, _logger);
                throw;
            }
        }

        private async Task ProcessBrandAsync(Brand brand, string jobCorrelationId, DateTimeOffset asOfUtc, SquareSalesNightlyPilot pilot)
        {
            try
            {
                await SavePipelineEventAsync(
                    brand: brand,
                    correlationId: jobCorrelationId,
                    dataType: "SquareToFourth",
                    stage: "Brand",
                    eventType: "Started",
                    status: "Started",
                    message: "Started processing brand.");

                var storeIntegrations = await GetActiveStoreIntegrationsAsync(brand, pilot);
                if (pilot != null && storeIntegrations.Count != 1)
                    throw new InvalidOperationException("The nightly pilot does not match its active Square store and location mapping.");

                var squareCredential = await GetSquareCredentialAsync(brand);
                var squareCredentialMode = string.IsNullOrWhiteSpace(squareCredential.RefreshToken)
                    ? "StoredAccessToken"
                    : "OAuthRefreshToken";
                var squareBaseUrl = GetSquareBaseUrl(squareCredential);
                var accessToken = await SquareOAuthCredentialRefresh.GetAccessTokenAsync(
                    _fourthPipelineContext, squareCredential, GetSquareBaseUrl,
                    (credential, origin, due) => SquareStoredOAuthApplication.ValidateAndRefreshAsync(
                        _fourthPipelineContext, credential, origin, due));
                await SavePipelineEventAsync(
                    brand: brand,
                    correlationId: jobCorrelationId,
                    dataType: "SquareToFourth",
                    stage: "SquareAuth",
                    eventType: "CredentialResolved",
                    status: "Succeeded",
                    sourceSystem: "Square",
                    message: "Square credential resolved.",
                    detailsJson: ToJson(new
                    {
                        credentialId = squareCredential.Id,
                        mode = squareCredentialMode,
                        baseUrlConfigured = !string.IsNullOrWhiteSpace(squareBaseUrl)
                    }));

                await SavePipelineEventAsync(
                    brand: brand,
                    correlationId: jobCorrelationId,
                    dataType: "SquareToFourth",
                    stage: "Brand",
                    eventType: "StoreIntegrationsLoaded",
                    status: "Succeeded",
                    itemCount: storeIntegrations.Count,
                    message: "Loaded active store integrations.");

                if (storeIntegrations.Count == 0)
                {
                    await SavePipelineEventAsync(
                        brand: brand,
                        correlationId: jobCorrelationId,
                        dataType: "SquareToFourth",
                        stage: "Brand",
                        eventType: "Skipped",
                        status: "SkippedNoStores",
                        message: "Brand has no active Square-to-Fourth store integrations.");
                    Log.Information("Brand {BrandName} has no active Square-to-Fourth store integrations.", brand.Name);
                    return;
                }

                var squareClient = string.IsNullOrWhiteSpace(squareBaseUrl)
                    ? new SquareClient(accessToken)
                    : new SquareClient(accessToken, new ClientOptions { BaseUrl = squareBaseUrl });
                var locationsResponse = await squareClient.Locations.ListAsync();
                var squareLocations = locationsResponse.Locations?.ToList() ?? new List<Location>();
                await SavePipelineEventAsync(
                    brand: brand,
                    correlationId: jobCorrelationId,
                    dataType: "SquareToFourth",
                    stage: "SquareRead",
                    eventType: "LocationsRead",
                    status: "Succeeded",
                    sourceSystem: "Square",
                    itemCount: squareLocations.Count,
                    message: "Read Square locations.");

                var brandDataGenerator = new SquareToFourthCSVGenerator(accessToken, squareBaseUrl);
                await brandDataGenerator.GatherDataForBrand(allowHistoricalFallback: true);
                var brandDataset = brandDataGenerator._squareBrandSalesDataset;
                await SavePipelineEventAsync(
                    brand: brand,
                    correlationId: jobCorrelationId,
                    dataType: "SquareToFourth",
                    stage: "SquareRead",
                    eventType: "CatalogAndTeamRead",
                    status: brandDataset.HistoricalLookupOnly ? "HistoricalLookupOnly" : "Succeeded",
                    sourceSystem: "Square",
                    itemCount: brandDataset?.entireCatalog?.Count(),
                    message: brandDataset.HistoricalLookupOnly
                        ? "Square catalogue list unavailable. Require verified sale-version product reads for this run."
                        : "Read Square catalog and team data.",
                    detailsJson: ToJson(new
                    {
                        catalogObjects = brandDataset?.entireCatalog?.Count() ?? 0,
                        items = brandDataset?.allItems?.Count() ?? 0,
                        variations = brandDataset?.allProductVariations?.Count() ?? 0,
                        categories = brandDataset?.allCategories?.Count() ?? 0,
                        modifierLists = brandDataset?.allModifiers?.Count() ?? 0,
                        teamMembers = brandDataset?.allEmployees?.Count() ?? 0
                    }));

                foreach (var storeIntegration in storeIntegrations)
                {
                    await ProcessStoreIntegrationAsync(
                        brand,
                        storeIntegration,
                        squareLocations,
                        accessToken,
                        squareBaseUrl,
                        brandDataGenerator,
                        SquareOAuthTokenMetadata.FromStoredValue(squareCredential.SupplimentalData2),
                        jobCorrelationId,
                        asOfUtc, pilot);
                }

                await SavePipelineEventAsync(
                    brand: brand,
                    correlationId: jobCorrelationId,
                    dataType: "SquareToFourth",
                    stage: "Brand",
                    eventType: "Completed",
                    status: "Succeeded",
                    message: "Completed processing brand.");
            }
            catch (Exception ex)
            {
                await SavePipelineEventAsync(
                    brand: brand,
                    correlationId: jobCorrelationId,
                    dataType: "SquareToFourth",
                    stage: "Brand",
                    eventType: "Failed",
                    status: "Failed",
                    message: "Brand failed during Square-to-Fourth processing.",
                    exception: ex);
                _logger.LogError(ex, "Brand {BrandName} failed in Square to Fourth hospitality sales.", brand.Name);
                Log.Error(ex, "Brand {BrandName} failed in Square to Fourth hospitality sales.", brand.Name);
                await _alertService.NotifySafelyAsync(new PipelineFailureAlert
                {
                    Scope = "Brand",
                    BrandName = brand?.Name,
                    DataType = "SquareToFourth",
                    Status = "Failed",
                    CorrelationId = jobCorrelationId,
                    FailureType = ex.GetType().Name
                }, _logger);
            }
        }

        private async Task ProcessStoreIntegrationAsync(
            Brand brand,
            StoreIntegration storeIntegration,
            IList<Location> squareLocations,
            string accessToken,
            string squareBaseUrl,
            SquareToFourthCSVGenerator brandDataGenerator,
            SquareOAuthTokenMetadata squareAuthorization,
            string jobCorrelationId,
            DateTimeOffset asOfUtc,
            SquareSalesNightlyPilot pilot)
        {
            var storeName = storeIntegration.Store?.Name ?? $"StoreIntegration-{storeIntegration.Id}";
            data.pipeline.fourth.com.Models.Configs.Store.FourthSalesApiStoreConfig fourthConfig = null;
            string squareLocationId = null;
            DateTime startDateUtc = default;
            DateTime endDateUtc = default;
            DateTime transactionDate = default;
            var salesRunRecordAlreadySaved = false;
            var salesAlertAlreadySent = false;

            try
            {
                await SavePipelineEventAsync(
                    brand: brand,
                    storeIntegration: storeIntegration,
                    correlationId: jobCorrelationId,
                    dataType: "SquareToFourth",
                    stage: "Store",
                    eventType: "Started",
                    status: "Started",
                    message: "Started processing store integration.");

                var squareConfigs = storeIntegration.SquareStoreConfigs.Where(x => x.Active).Take(2).ToArray();
                if (squareConfigs.Length != 1 || string.IsNullOrWhiteSpace(squareConfigs[0].LocationId))
                {
                    throw new NoCreditsException($"Store '{storeName}' needs exactly one active Square location mapping.");
                }
                var squareConfig = squareConfigs[0];
                if (pilot != null && !string.Equals(squareConfig.LocationId, pilot.SquareLocationId, StringComparison.Ordinal))
                    throw new InvalidOperationException("The nightly pilot no longer matches its configured Square location.");

                fourthConfig = storeIntegration.FourthSalesApiStoreConfigs.FirstOrDefault(x => x.Active);

                squareLocationId = squareConfig.LocationId;
                var squareLocation = squareLocations.FirstOrDefault(x => x.Id == squareConfig.LocationId);
                if (squareLocation == null)
                {
                    throw new InvalidOperationException(
                        $"Square location '{squareConfig.LocationId}' was not found for store '{storeName}'.");
                }

                var intakeConfig = _configuration.GetSection($"SquareToFourthTimesheets:NormalizedIntake:{storeIntegration.Id}");
                try
                {
                    var mode = pilot != null ? SquareAttendanceReadMode.Disabled : SquareOAuthReadScopes.AttendanceMode(intakeConfig.GetValue<bool>("Enabled"),
                        _configuration.GetValue<bool>($"SquareToFourthTimesheets:LegacyPreview:{storeIntegration.Id}:Enabled"),
                        squareAuthorization);
                    if (mode == SquareAttendanceReadMode.MissingTimecardConsent)
                    {
                        await SavePipelineEventAsync(brand: brand, storeIntegration: storeIntegration,
                            squareLocationId: squareLocationId, correlationId: jobCorrelationId, dataType: "Attendance",
                            stage: "SquareRead", eventType: "AttendanceConsentRequired", status: "Held",
                            message: "The selected Square authorization did not request timecards. No attendance read was made.");
                    }
                    else if (mode != SquareAttendanceReadMode.Disabled)
                    {
                        // Source partition only; no assumption about the payroll work date.
                        var attendanceClock = SquareSalesTradingClock.ForAttendanceSource(squareLocation.Timezone);
                        var attendanceWindow = attendanceClock.LastClosedWindow(asOfUtc);
                        if (mode == SquareAttendanceReadMode.Normalized)
                            await ProcessNormalizedAttendanceAsync(brand, storeIntegration, squareLocation, accessToken,
                                squareBaseUrl, jobCorrelationId, intakeConfig, squareAuthorization, attendanceWindow);
                        else
                        {
                            var previewStart = GetConfiguredUtcDateTime("SquareToFourthTimesheets:OverrideStartUtc", attendanceWindow.StartUtc);
                            var previewEnd = GetConfiguredUtcDateTime("SquareToFourthTimesheets:OverrideEndUtc", attendanceWindow.EndUtc);
                            var sourceDate = attendanceClock.TradingDate(previewStart).ToDateTime(TimeOnly.MinValue);
                            await ProcessTimesheetsAsync(brand, storeIntegration, storeName, squareLocation, accessToken,
                                squareBaseUrl, fourthConfig, previewStart, previewEnd, sourceDate, jobCorrelationId);
                        }
                    }
                }
                catch (Exception ex)
                {
                    await SavePipelineEventAsync(brand: brand, storeIntegration: storeIntegration, squareLocationId: squareLocationId,
                        correlationId: jobCorrelationId, dataType: "Attendance", stage: "Window", eventType: "AttendanceFailed",
                        status: "Failed", message: "Attendance processing did not complete; sales will be evaluated independently.", exception: ex);
                }

                var salesClock = SquareSalesTradingClock.ForSales(squareLocation.Timezone,
                    _configuration[$"SquareToFourthSales:StoreTradingDayCutovers:{storeIntegration.Id}"],
                    _configuration["SquareToFourthSales:TradingDayCutover"]);
                var salesWindow = salesClock.LastClosedWindow(asOfUtc);
                var startOverride = _configuration["SquareToFourthSales:OverrideStartUtc"];
                var endOverride = _configuration["SquareToFourthSales:OverrideEndUtc"];
                var hasSalesOverride = !string.IsNullOrWhiteSpace(startOverride) || !string.IsNullOrWhiteSpace(endOverride);
                if (_uploadSalesCsv && !hasSalesOverride &&
                    SquareWorkerSchedules.UnclosedPreviousDay(salesClock, asOfUtc) is DateOnly unclosed &&
                    (pilot == null || pilot.Includes(unclosed)))
                {
                    (startDateUtc, endDateUtc) = salesClock.Window(unclosed);
                    transactionDate = unclosed.ToDateTime(TimeOnly.MinValue);
                    const string reason = "The sales job ran before the store's trading-day cutoff. No file was sent. Check the worker schedule.";
                    await SavePipelineRunRecordAsync(brand, storeIntegration, squareLocationId, fourthConfig, "SalesCsv", "Held",
                        startDateUtc, endDateUtc, transactionDate, 0, errorMessage: reason);
                    await SavePipelineEventAsync(brand: brand, storeIntegration: storeIntegration, squareLocationId: squareLocationId,
                        correlationId: jobCorrelationId, dataType: "SalesCsv", stage: "Window", eventType: "RunBeforeCutover", status: "Held",
                        periodStartUtc: startDateUtc, periodEndUtc: endDateUtc, transactionDate: transactionDate, message: reason);
                    await _alertService.NotifySafelyAsync(new PipelineFailureAlert
                    {
                        Scope = "Store", BrandName = brand.Name, StoreName = storeName, DataType = "SalesCsv",
                        Status = "RunBeforeCutover", Summary = reason, CorrelationId = jobCorrelationId,
                        PeriodStartUtc = startDateUtc, PeriodEndUtc = endDateUtc, TransactionDate = transactionDate
                    }, _logger);
                    return;
                }
                var normalSalesStart = GetConfiguredUtcDateTime("SquareToFourthSales:OverrideStartUtc", salesWindow.StartUtc);
                var normalSalesEnd = GetConfiguredUtcDateTime("SquareToFourthSales:OverrideEndUtc", salesWindow.EndUtc);
                startDateUtc = normalSalesStart;
                endDateUtc = normalSalesEnd;
                transactionDate = salesClock.TradingDate(normalSalesStart).ToDateTime(TimeOnly.MinValue);
                if (pilot != null && !pilot.Includes(DateOnly.FromDateTime(transactionDate)))
                {
                    await SavePipelineEventAsync(brand: brand, storeIntegration: storeIntegration, squareLocationId: squareLocationId,
                        correlationId: jobCorrelationId, dataType: "SalesCsv", stage: "Window", eventType: "BeforePilotStart", status: "Skipped",
                        periodStartUtc: startDateUtc, periodEndUtc: endDateUtc, transactionDate: transactionDate,
                        message: "Trading day is before the nightly pilot start. No sales file was generated or sent.");
                    return;
                }
                var refundSettings = _configuration.GetSection($"SquareToFourthSales:RefundTracking:{storeIntegration.Id}");
                var combineRefunds = pilot != null && !hasSalesOverride && refundSettings.GetValue<bool>("IncludeConfirmedInDailyFile");
                var buildRefundPreview = !hasSalesOverride && refundSettings.GetValue<bool>("FourthPreviewEnabled");
                var verifiedProductionLocation = squareAuthorization?.SquareOAuthApplicationId is > 0 &&
                    squareAuthorization.SquareEnvironment == SquareOAuthEnvironment.Production &&
                    SquareStoreLocationVerifier.IsActiveSellerLocation(squareLocation, squareLocationId, squareAuthorization.SquareMerchantId);
                var verifiedUkRefundScope = verifiedProductionLocation && squareBaseUrl == SquareOAuthEnvironment.ProductionBaseUrl &&
                    squareLocation.Country?.ToString() == "GB" && squareLocation.Currency == Currency.Gbp;
                var refundIntakeSucceeded = false;
                if (!hasSalesOverride &&
                    (refundSettings.GetValue<bool>("Enabled") || ((combineRefunds || buildRefundPreview) && verifiedUkRefundScope)))
                {
                    try
                    {
                        // Use a separate context so optional source tracking cannot leave failed changes on the sales context.
                        var options = new DbContextOptionsBuilder<FourthPipelineContext>()
                            .UseSqlServer(_configuration.GetConnectionString("FourthSalesPipelineContext")).Options;
                        await using var refundDb = new FourthPipelineContext(options);
                        var source = new square.pipeline.fourth.com.Services.RefundsService(accessToken, squareBaseUrl);
                        var intake = await new SquareRefundIntake(refundDb, source).ScanAsync(brand.Id, storeIntegration.Id,
                            squareAuthorization?.SquareMerchantId, squareLocation.Id, salesWindow.StartUtc, salesWindow.EndUtc);
                        refundIntakeSucceeded = intake.Deferred == 0;
                        await SavePipelineEventAsync(brand: brand, storeIntegration: storeIntegration, squareLocationId: squareLocationId,
                            correlationId: jobCorrelationId, dataType: "SquareRefundIntake", stage: "SquareRead",
                            eventType: "RefundCheckpoint", status: intake.Conflicts > 0 ? "Conflict" : intake.Deferred > 0 ? "Deferred" : "Observed",
                            periodStartUtc: intake.StartUtc, periodEndUtc: intake.EndUtc,
                            message: "Recorded Square refund status observations; no Fourth refund delivery.", detailsJson: ToJson(intake));
                    }
                    catch (Exception ex)
                    {
                        await SavePipelineEventAsync(brand: brand, storeIntegration: storeIntegration, squareLocationId: squareLocationId,
                            correlationId: jobCorrelationId, dataType: "SquareRefundIntake", stage: "SquareRead",
                            eventType: "RefundCheckpoint", status: "Failed", message: "Refund intake did not checkpoint.", exception: ex);
                    }
                }
                await SavePipelineEventAsync(
                    brand: brand,
                    storeIntegration: storeIntegration,
                    squareLocationId: squareLocationId,
                    fourthConfig: fourthConfig,
                    correlationId: jobCorrelationId,
                    dataType: "SquareToFourth",
                    stage: "Store",
                    eventType: "WindowResolved",
                    status: "Succeeded",
                    periodStartUtc: normalSalesStart,
                    periodEndUtc: normalSalesEnd,
                    transactionDate: transactionDate,
                    message: "Resolved the store-local sales window.",
                    detailsJson: ToJson(new
                    {
                        salesStartUtc = normalSalesStart,
                        salesEndUtc = normalSalesEnd,
                        salesSiteLocationCode = fourthConfig?.SiteLocationCode,
                        workforceLocationCode = storeIntegration.FourthWorkforceStoreConfig?.LocationCode
                    }));

                // Sales validation is independent of workforce configuration and permits a blank UnitId.
                if (storeIntegration.FourthSalesApiStoreConfigs.Count(x => x.Active) > 1)
                    throw new InvalidOperationException("Multiple active Fourth sales mappings exist for this store integration. Keep exactly one active mapping.");
                var salesDestination = new FourthSalesExportContext(squareLocation.Id, fourthConfig);
                // Report list changes even before the first sale. This is not the sold-version
                // lookup, a mapping approval, or a dependency of the dispatch gate.
                if (!hasSalesOverride && _uploadSalesCsv && verifiedUkRefundScope &&
                    bool.TryParse(_configuration["PipelineAlerts:Enabled"], out var watchGroups) && watchGroups)
                {
                    try
                    {
                        var snapshot = SquareGroupSnapshot.Capture(brand.Id, storeIntegration.Id, squareLocation.MerchantId,
                            squareLocation.Id, brandDataGenerator._squareBrandSalesDataset);
                        if (snapshot != null)
                            await _alertService.NotifySafelyAsync(new PipelineFailureAlert
                            {
                                Scope = "Store", BrandName = brand.Name, StoreName = storeName,
                                BrandId = brand.Id, Status = snapshot.AlertTitle, DataType = "Catalogue", Catalogue = snapshot,
                                CorrelationId = jobCorrelationId
                            }, _logger);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning("Catalogue notification unavailable for run {CorrelationId} ({FailureType}); sales checks unchanged.",
                            jobCorrelationId, ex.GetType().Name);
                    }
                }
                var refundHoldsSales = false;
                if (buildRefundPreview && !combineRefunds)
                {
                    refundHoldsSales = true;
                    var refundGateReason = !verifiedUkRefundScope ? "VerifiedUkSellerScopeRequired" : "RefundCheckpointIncomplete";
                    var day = DateOnly.FromDateTime(transactionDate);
                    if (verifiedUkRefundScope && refundIntakeSucceeded)
                    {
                        try
                        {
                            refundGateReason = "RefundReviewFailed";
                            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                            var inventory = squareAuthorization.SquareScopes?.Contains(SquareOAuthReadScopes.Inventory, StringComparer.Ordinal) == true;
                            using var refundReads = new SquareNightlyRefundReadSource(accessToken, squareLocation.Id, inventory);
                            var review = await SquareNightlyRefundPreview.BuildAsync(_fourthPipelineContext, brand.Id,
                                storeIntegration.Id, squareAuthorization.SquareMerchantId, salesDestination, salesClock, day,
                                DateTimeOffset.UtcNow, refundReads, inventory,
                                line => RefundPreviewItem(line, brandDataGenerator._squareBrandSalesDataset), deadline.Token);
                            foreach (var group in review.Days)
                            {
                                var (refundStart, refundEnd) = salesClock.Window(group.TradingDate);
                                var refundDate = group.TradingDate.ToDateTime(TimeOnly.MinValue);
                                var holdReasons = group.Issues.Select(x => x.Code).Append("FourthRefundFormatNotApproved").Distinct();
                                var file = group.Csv == null ? null : BuildSafeFileName(
                                    $"{refundDate:yyyy_MM_dd}_{brand.Id}_{storeIntegration.Id}_RefundPreview_HOLD_{jobCorrelationId}.csv");
                                await SavePipelineRunRecordAsync(brand, storeIntegration, squareLocationId, fourthConfig,
                                    SquareNightlyRefundPreview.RunType, "Held", refundStart, refundEnd, refundDate, group.Rows,
                                    outputFileName: file, payloadFormat: file == null ? null : "csv",
                                    payload: file == null ? null : Encoding.UTF8.GetString(group.Csv),
                                    errorMessage: string.Join(", ", holdReasons));
                                await SavePipelineEventAsync(brand: brand, storeIntegration: storeIntegration,
                                    squareLocationId: squareLocationId, fourthConfig: fourthConfig, correlationId: jobCorrelationId,
                                    dataType: SquareNightlyRefundPreview.RunType, stage: "Transform", eventType: "RefundPreviewHeld",
                                    status: "Held", periodStartUtc: refundStart, periodEndUtc: refundEnd, transactionDate: refundDate,
                                    rowCount: group.Rows, outputFileName: file,
                                    message: "Prepared refund review on the refund's own trading day. No Fourth request was sent.",
                                    detailsJson: ToJson(new { group.Plans, group.Issues, HistoricalCorrection = group.TradingDate != day,
                                        Sha256 = group.Csv == null ? null : Convert.ToHexString(SHA256.HashData(group.Csv)) }));
                            }
                            refundHoldsSales = review.HoldSalesDispatch;
                            refundGateReason = review.SourceComplete ? "TradingDayHasUnapprovedRefunds" : "RefundCheckpointOrBatchIncomplete";
                            if (review.SourceComplete)
                                await SavePipelineEventAsync(brand: brand, storeIntegration: storeIntegration,
                                    squareLocationId: squareLocationId, correlationId: jobCorrelationId,
                                    dataType: SquareNightlyRefundPreview.RunType, stage: "Reconciliation", eventType: "RefundCheckpointReviewed",
                                    status: refundHoldsSales ? "Held" : "Checked", transactionDate: transactionDate,
                                    message: "Checked completed and pending Square refund evidence for the nightly sales window.");
                        }
                        catch (Exception)
                        {
                            // Provider failures can include response bodies; keep those out of the event log.
                            refundHoldsSales = true;
                        }
                    }
                    if (refundHoldsSales)
                        await SavePipelineEventAsync(brand: brand, storeIntegration: storeIntegration, squareLocationId: squareLocationId,
                            fourthConfig: fourthConfig, correlationId: jobCorrelationId, dataType: SquareNightlyRefundPreview.RunType,
                            stage: "FourthUpload", eventType: "RefundSalesDispatchHeld", status: "Held", transactionDate: transactionDate,
                            message: "Refund evidence is present or not fully verified for this trading day. Sales remain preview only.",
                            detailsJson: ToJson(new { reason = refundGateReason }));
                }
                async Task ProcessSalesWindowAsync(DateTime salesStartDateUtc, DateTime salesEndDateUtc, bool recoveryPreview)
                {
                    startDateUtc = salesStartDateUtc;
                    endDateUtc = salesEndDateUtc;
                    transactionDate = salesClock.TradingDate(salesStartDateUtc).ToDateTime(TimeOnly.MinValue);
                    var alertOnZero = SalesAlertPolicy.AlertOnZero(
                        _configuration[$"PipelineAlerts:ZeroSalesByStore:{storeIntegration.Id}"],
                        _configuration["PipelineAlerts:AlertOnZeroSales"]);
                    var alertOnWindow = SalesAlertPolicy.AlertOnWindow(recoveryPreview, hasSalesOverride,
                        squareBaseUrl == SquareOAuthEnvironment.ProductionBaseUrl, verifiedProductionLocation, _uploadSalesCsv);
                    Task AlertWindowAsync(SalesAlertNotice notice, string file = null)
                    {
                        if (notice == null || !alertOnWindow) return Task.CompletedTask;
                        return _alertService.NotifySafelyAsync(new PipelineFailureAlert
                        {
                            Scope = "Store", BrandName = brand.Name, StoreName = storeName, DataType = "SalesCsv",
                            Status = notice.Status, Summary = notice.Summary, CorrelationId = jobCorrelationId,
                            PeriodStartUtc = salesStartDateUtc, PeriodEndUtc = salesEndDateUtc, TransactionDate = transactionDate,
                            OutputFullPath = file
                        }, _logger);
                    }
                    var storeDataGenerator = new SquareToFourthCSVGenerator(accessToken, squareBaseUrl)
                    {
                        _squareBrandSalesDataset = brandDataGenerator._squareBrandSalesDataset
                    };

                    var dataGatherResult = await storeDataGenerator.GatherDataForLocation(
                        salesStartDateUtc,
                        salesEndDateUtc,
                        squareLocation,
                        salesClock, keepEmptyForAudit: combineRefunds);
                    var locationDataset = storeDataGenerator._squareLocationDatasets
                        .LastOrDefault(x => x.Location?.Id == squareLocation.Id);
                    var orderCount = locationDataset?.orders?.Count() ?? 0;
                    var completedOrderCount = locationDataset?.orders?.Count(x => x.State == OrderState.Completed) ?? 0;
                    var paymentCount = locationDataset?.paymentsForOrders?.Count() ?? 0;
                    var refundCount = locationDataset?.refundsForOrders?.Count() ?? 0;
                    await SavePipelineEventAsync(
                        brand: brand,
                        storeIntegration: storeIntegration,
                        squareLocationId: squareLocationId,
                        fourthConfig: fourthConfig,
                        correlationId: jobCorrelationId,
                        dataType: "SalesCsv",
                        stage: "SquareRead",
                        eventType: "OrdersPaymentsRefundsRead",
                        status: dataGatherResult.DataGatherResult.ToString(),
                        sourceSystem: "Square",
                        periodStartUtc: salesStartDateUtc,
                        periodEndUtc: salesEndDateUtc,
                        transactionDate: transactionDate,
                        itemCount: orderCount,
                        message: "Read Square orders, payments, and refunds for sales.",
                        detailsJson: ToJson(new
                        {
                            orders = orderCount,
                            completedOrders = completedOrderCount,
                            payments = paymentCount,
                            refunds = refundCount
                        }),
                        exception: dataGatherResult.Exception);

                    SquareDailyRefunds dailyRefunds = null;
                    if (combineRefunds && !recoveryPreview && dataGatherResult.DataGatherResult != DataGatherResult.Error)
                    {
                        var missingRefundProducts = new List<string>();
                        try
                        {
                            if (!verifiedUkRefundScope || !refundIntakeSucceeded)
                                throw new InvalidDataException("RefundScopeOrCheckpointIncomplete");
                            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                            var earlier = new List<DateOnly>();
                            dailyRefunds = await SquareDailyRefunds.PrepareAsync(_fourthPipelineContext, brand.Id,
                                storeIntegration.Id, accessToken, squareBaseUrl, salesDestination, salesClock,
                                DateOnly.FromDateTime(transactionDate), storeDataGenerator, deadline.Token, earlier.Add,
                                missingRefundProducts.Add);
                            foreach (var prior in earlier)
                                await AlertWindowAsync(new("HistoricalRefundReview",
                                    $"Check changed refund evidence for {prior:yyyy-MM-dd}. No previous file was resent."));
                        }
                        catch (Exception ex)
                        {
                            var reason = ex is InvalidDataException && ex.Message.All(char.IsAsciiLetterOrDigit) && ex.Message.Length <= 70
                                ? ex.Message : "RefundVerificationUnavailable";
                            var message = $"Entire store/day held including sales: {reason}. Review Square refund evidence before retrying."
                                + SalesAlertPolicy.MissingProducts(missingRefundProducts);
                            await AlertWindowAsync(new("RefundEvidenceHeld", message));
                            await SavePipelineRunRecordAsync(brand, storeIntegration, squareLocationId, fourthConfig,
                                "SalesCsv", "Held", salesStartDateUtc, salesEndDateUtc, transactionDate, 0, errorMessage: message);
                            return;
                        }
                    }
                    if (dataGatherResult.DataGatherResult == DataGatherResult.OrderEmpty && dailyRefunds?.Count is not > 0)
                    {
                        var captures = dataGatherResult.CompletedPaymentsWithoutSalesRows;
                        var status = captures > 0 ? "Held" : "SkippedNoData";
                        var message = captures > 0
                            ? "Completed Square payments exist without any eligible closed checks or refunds. Review the payment and check scope; no file was sent."
                            : "No Square orders, refunds or completed payments returned for sales window.";
                        await SavePipelineRunRecordAsync(
                            brand,
                            storeIntegration,
                            squareLocationId,
                            fourthConfig,
                            "SalesCsv",
                            status,
                            salesStartDateUtc,
                            salesEndDateUtc,
                            transactionDate,
                            0,
                            payloadFormat: "csv");

                        await SavePipelineEventAsync(
                            brand: brand,
                            storeIntegration: storeIntegration,
                            squareLocationId: squareLocationId,
                            fourthConfig: fourthConfig,
                            correlationId: jobCorrelationId,
                            dataType: "SalesCsv",
                            stage: "Sales",
                            eventType: captures > 0 ? "CompletedPaymentsWithoutSalesRows" : "Skipped",
                            status: status,
                            periodStartUtc: salesStartDateUtc,
                            periodEndUtc: salesEndDateUtc,
                            transactionDate: transactionDate,
                            itemCount: captures,
                            message: message);
                        var emptyAlert = captures == 0 && refundHoldsSales
                            ? new SalesAlertNotice("RefundEvidenceHeld", "Refund evidence needs review even though there are no sales rows. No file was sent.")
                            : SalesAlertPolicy.EmptySource(captures, alertOnZero);
                        await AlertWindowAsync(emptyAlert);
                        return;
                    }

                    if (dataGatherResult.DataGatherResult == DataGatherResult.Error)
                    {
                        throw new InvalidOperationException(
                            $"Square data gather failed for store '{storeName}'.",
                            dataGatherResult.Exception);
                    }

                    var dataToSend = storeDataGenerator.CreateSalesRows(salesDestination).ToList();
                    if (dailyRefunds != null) dataToSend.AddRange(dailyRefunds.Rows);
                    await SavePipelineEventAsync(
                        brand: brand,
                        storeIntegration: storeIntegration,
                        squareLocationId: squareLocationId,
                        fourthConfig: fourthConfig,
                        correlationId: jobCorrelationId,
                        dataType: "SalesCsv",
                        stage: "Transform",
                        eventType: "SalesRowsCreated",
                        status: "Succeeded",
                        periodStartUtc: salesStartDateUtc,
                        periodEndUtc: salesEndDateUtc,
                        transactionDate: transactionDate,
                        itemCount: completedOrderCount,
                        rowCount: dataToSend.Count,
                        message: "Created Fourth sales CSV rows from Square data.",
                        detailsJson: ToJson(new
                        {
                            rowTypes = dataToSend
                                .GroupBy(x => x.TransactionTypeCode ?? "")
                                .OrderBy(x => x.Key)
                                .ToDictionary(x => string.IsNullOrWhiteSpace(x.Key) ? "UNKNOWN" : x.Key, x => x.Count()),
                            positiveTenderRows = dataToSend.Count(x => x.TransactionTypeCode == "TENDER" && x.TenderAmount > 0),
                            negativeTenderRows = dataToSend.Count(x => x.TransactionTypeCode == "TENDER" && x.TenderAmount < 0),
                            uniqueProductPlus = dataToSend
                                .Where(x => !string.IsNullOrWhiteSpace(x.SalesItemPLU))
                                .Select(x => x.SalesItemPLU)
                                .Distinct()
                                .Count()
                        }));
                    if (dataToSend.Count == 0)
                    {
                        await SavePipelineRunRecordAsync(
                            brand,
                            storeIntegration,
                            squareLocationId,
                            fourthConfig,
                            "SalesCsv",
                            "SkippedNoRows",
                            salesStartDateUtc,
                            salesEndDateUtc,
                            transactionDate,
                            0,
                            payloadFormat: "csv");

                        Log.Information(
                            "Store {StoreName} for brand {BrandName} produced no Fourth rows for {TransactionDate:yyyy-MM-dd}.",
                            storeName,
                            brand.Name,
                            transactionDate);
                        await SavePipelineEventAsync(
                            brand: brand,
                            storeIntegration: storeIntegration,
                            squareLocationId: squareLocationId,
                            fourthConfig: fourthConfig,
                            correlationId: jobCorrelationId,
                            dataType: "SalesCsv",
                            stage: "Sales",
                            eventType: "Skipped",
                            status: "SkippedNoRows",
                            periodStartUtc: salesStartDateUtc,
                            periodEndUtc: salesEndDateUtc,
                            transactionDate: transactionDate,
                            message: "Square data produced no Fourth sales rows.");
                        await AlertWindowAsync(new("NoCsvRows", "Square returned source activity, but it produced no Fourth sales rows. No file was sent."));
                        return;
                    }

                    var previewComponent = recoveryPreview ? "_RecoveryPreview" : "";
                    var csvName = BuildSafeFileName(
                        $"{transactionDate:yyyy_MM_dd}_{brand.Name}_{storeName}_SquareFourthHospitalitySales{previewComponent}_{DateTime.UtcNow:yyyy_MM_dd_HHmmss}.csv");
                    var csvFullPath = Path.Combine(_csvOutputDirectory, csvName);
                    WriteCsv(dataToSend, csvFullPath);
                    var csvBytes = await File.ReadAllBytesAsync(csvFullPath);
                    var csvPayload = Encoding.UTF8.GetString(csvBytes);
                    var salesBytes = dailyRefunds?.SalesPrefix(csvBytes) ?? csvBytes;
                    var tenderReport = SquareSalesTenderReconciliation.CheckCsv(storeDataGenerator._squareLocationDatasets, salesBytes);
                    var detailReport = SquareSalesDetailReconciliation.CheckCsv(storeDataGenerator._squareLocationDatasets, salesBytes);
                    var csvNetTenders = dataToSend.Where(x => x.TransactionTypeCode == "TENDER").Sum(x => x.TenderAmount);
                    await SavePipelineEventAsync(brand: brand, storeIntegration: storeIntegration,
                        squareLocationId: squareLocationId, fourthConfig: fourthConfig, correlationId: jobCorrelationId,
                        dataType: "SalesCsv", stage: "Reconciliation", eventType: "TenderReconciled",
                        status: tenderReport.Passed ? "Passed" : "Held", periodStartUtc: salesStartDateUtc,
                        periodEndUtc: salesEndDateUtc, transactionDate: transactionDate, rowCount: dataToSend.Count,
                        outputFileName: csvName, message: "Compared Square tenders, linked payments and exported tender rows.",
                        detailsJson: ToJson(tenderReport));
                    await SavePipelineEventAsync(brand: brand, storeIntegration: storeIntegration,
                        squareLocationId: squareLocationId, fourthConfig: fourthConfig, correlationId: jobCorrelationId,
                        dataType: "SalesCsv", stage: "Reconciliation", eventType: "SalesDetailsReconciled",
                        status: detailReport.Passed ? "Passed" : "Held", periodStartUtc: salesStartDateUtc,
                        periodEndUtc: salesEndDateUtc, transactionDate: transactionDate, rowCount: dataToSend.Count,
                        outputFileName: csvName, message: "Compared item, service charge, tax and tab totals against Square.",
                        detailsJson: ToJson(detailReport));
                    await SavePipelineEventAsync(
                        brand: brand,
                        storeIntegration: storeIntegration,
                        squareLocationId: squareLocationId,
                        fourthConfig: fourthConfig,
                        correlationId: jobCorrelationId,
                        dataType: "SalesCsv",
                        stage: "File",
                        eventType: "CsvWritten",
                        status: "Succeeded",
                        periodStartUtc: salesStartDateUtc,
                        periodEndUtc: salesEndDateUtc,
                        transactionDate: transactionDate,
                        rowCount: dataToSend.Count,
                        outputFileName: csvName,
                        outputFullPath: csvFullPath,
                        message: "Wrote Fourth sales CSV file.",
                        detailsJson: ToJson(new { payloadLength = csvPayload.Length }));

                    var refundDispatchHeld = !recoveryPreview && !hasSalesOverride && refundHoldsSales;
                    var posConnection = !refundDispatchHeld && !recoveryPreview && !hasSalesOverride && _uploadSalesCsv && verifiedProductionLocation
                        ? await PosGatewayConnections.FindScheduledAsync(_fourthPipelineContext, brand.Id, storeIntegration.Id,
                            squareAuthorization?.SquareEnvironment, salesDestination)
                        : null;
                    var tradingDay = DateOnly.FromDateTime(transactionDate);
                    var ledger = new PosSalesSubmissionLedger(_fourthPipelineContext);
                    var submission = new PosSalesSubmission
                    {
                        BrandId = brand.Id,
                        StoreIntegrationId = storeIntegration.Id,
                        SquareLocationId = squareLocationId,
                        FourthSiteCode = salesDestination.SiteLocationCode,
                        TradingDate = tradingDay,
                        PeriodStartUtc = salesStartDateUtc,
                        PeriodEndUtc = salesEndDateUtc,
                        FileName = csvName,
                        RowCount = dataToSend.Count,
                        PayloadBytes = csvBytes.LongLength,
                        PayloadSha256 = Convert.ToHexString(SHA256.HashData(csvBytes))
                    };
                    var generatedStatus = PosSalesDispatchPolicy.PreviewStatus(recoveryPreview, startOverride, endOverride,
                        _uploadSalesCsv, posConnection != null, refundDispatchHeld);
                    if (generatedStatus != null)
                    {
                        if (!refundDispatchHeld && _uploadSalesCsv && !recoveryPreview && !hasSalesOverride && posConnection == null)
                            await SavePipelineEventAsync(brand: brand, storeIntegration: storeIntegration,
                                squareLocationId: squareLocationId, fourthConfig: fourthConfig, correlationId: jobCorrelationId,
                                dataType: "SalesCsv", stage: "FourthUpload", eventType: "DeliveryNotApproved", status: "Held",
                                periodStartUtc: salesStartDateUtc, periodEndUtc: salesEndDateUtc, transactionDate: transactionDate,
                                message: "No approved production POS connection or verified active Square seller location matches the current scope. Preview only.");

                        await SavePipelineRunRecordAsync(
                            brand,
                            storeIntegration,
                            squareLocationId,
                            fourthConfig,
                            "SalesCsv",
                            generatedStatus,
                            salesStartDateUtc,
                            salesEndDateUtc,
                            transactionDate,
                            dataToSend.Count,
                            csvName,
                            csvFullPath,
                            "csv",
                            csvPayload, errorMessage: refundDispatchHeld ? SquareNightlyRefundPreview.DispatchHold : null);

                        var comparison = await ledger.InspectPriorDispatchAsync(submission);
                        if (comparison != null)
                            await SavePipelineEventAsync(brand: brand, storeIntegration: storeIntegration, squareLocationId: squareLocationId,
                                fourthConfig: fourthConfig, correlationId: jobCorrelationId, dataType: "SalesCsv",
                                stage: "Sales", eventType: "PriorDispatchCompared", status: comparison.Comparison,
                                periodStartUtc: salesStartDateUtc, periodEndUtc: salesEndDateUtc, transactionDate: transactionDate,
                                outputFileName: csvName, outputFullPath: csvFullPath, rowCount: dataToSend.Count,
                                message: "Compared the generated file with the prior POS dispatch without uploading.", detailsJson: ToJson(comparison));

                        Log.Information(
                            "Store {StoreName} in brand {BrandName} generated {RowCount} Fourth hospitality sales rows for {TransactionDate:yyyy-MM-dd}. CSV: {CsvFullPath}",
                            storeName,
                            brand.Name,
                            dataToSend.Count,
                            transactionDate,
                            csvFullPath);
                        await SavePipelineEventAsync(
                            brand: brand,
                            storeIntegration: storeIntegration,
                            squareLocationId: squareLocationId,
                            fourthConfig: fourthConfig,
                            correlationId: jobCorrelationId,
                            dataType: "SalesCsv",
                            stage: "Sales",
                            eventType: "Completed",
                            status: generatedStatus,
                            periodStartUtc: salesStartDateUtc,
                            periodEndUtc: salesEndDateUtc,
                            transactionDate: transactionDate,
                            rowCount: dataToSend.Count,
                            outputFileName: csvName,
                            outputFullPath: csvFullPath,
                            message: "Generated Fourth sales CSV without upload.");
                        if (alertOnWindow && bool.TryParse(_configuration["PipelineAlerts:Enabled"], out var enabled) && enabled)
                        {
                            SalesAlertNotice notice;
                            try
                            {
                                var previewHolds = ReviewCsv();
                                notice = previewHolds.Count == 0
                                    ? SalesAlertPolicy.Preview(true, refundDispatchHeld, _uploadSalesCsv && posConnection == null,
                                        csvNetTenders, alertOnZero)
                                    : new("PreviewPayloadHeld", HoldMessage(previewHolds));
                            }
                            catch (Exception ex)
                            {
                                _logger.LogWarning("Could not run preview alert checks for run {CorrelationId} ({FailureType}); the saved preview is unchanged.",
                                    jobCorrelationId, ex.GetType().Name);
                                notice = new("PreviewChecksFailed", "The worker saved a preview, but could not complete the alert-only checks. No file was sent.");
                            }
                            await AlertWindowAsync(notice, csvName);
                        }
                        return;
                    }

                    string HoldMessage(List<string> holds) =>
                        "No file was sent. Checks: " + string.Join(", ", holds) + "." +
                        SalesAlertPolicy.MissingProducts(dataToSend
                            .Where(r => SquarePosCsvStructure.NeedsCode(r.TransactionTypeCode) && string.IsNullOrWhiteSpace(r.SalesItemPLU))
                            .Select(r => r.SalesItemDesc));

                    List<string> ReviewCsv()
                    {
                        PosGatewayGroupManifest groups = null;
                        try
                        {
                            using var payloadReader = new StringReader(csvPayload);
                            groups = PosGatewayGroupManifest.Read(payloadReader);
                        }
                        catch (InvalidDataException) { /* Not a valid single store/day payload. */ }
                        catch (CsvHelper.CsvHelperException) { /* Malformed CSV; never dispatch. */ }
                        var holds = SquarePosPayloadPolicy.Review(tenderReport, detailReport, groups, csvBytes.LongLength,
                            salesDestination, tradingDay, SquarePosCsvStructure.Check(csvBytes),
                            SquareUkSalesCurrency.IsUkPoundPayload(storeDataGenerator._squareLocationDatasets)).ToList();
                        var evidence = SquareDailySalesAudit.Compare(storeDataGenerator._squareLocationDatasets, salesBytes,
                            salesStartDateUtc, salesEndDateUtc, tenderReport, detailReport);
                        if (dailyRefunds != null) evidence = dailyRefunds.Include(evidence);
                        if (evidence.RawIssueCount > 0) holds.Add("SquareSourceAnomalies");
                        if (evidence.CsvRefundIssueCount > 0) holds.Add("RefundIdentityOrTenderMismatch");
                        if (evidence.Measures.Any(x => x.Difference is decimal delta && delta != 0))
                            holds.Add("DailyTotalsMismatch");
                        return holds;
                    }
                    var payloadHolds = ReviewCsv();
                    if (pilot != null && payloadHolds.Count == 0)
                    {
                        try
                        {
                            using var reviewDeadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                            var reviewOptions = new DbContextOptionsBuilder<FourthPipelineContext>()
                                .UseSqlServer(_configuration.GetConnectionString("FourthSalesPipelineContext")).Options;
                            await using var reviewDb = new FourthPipelineContext(reviewOptions);
                            var refreshed = await SquarePosSalesPreview.BuildAsync(reviewDb, brand.Id, storeIntegration.Id,
                                PosGatewayConnections.Production, tradingDay, salesClock.Cutover, asOfUtc, reviewDeadline.Token,
                                includeDailyRefunds: combineRefunds);
                            if (!await NightlySalesReconciliation.SaveMatchAsync(reviewDb, pilot, submission,
                                posConnection.ApprovedMappingSha256, salesClock.Cutover, asOfUtc,
                                brand.Name, storeIntegration.StoreId, storeName, refreshed, reviewDeadline.Token, dailyRefunds?.StockProof))
                                payloadHolds.Add("NightlySquareApiReconciliationMismatch");
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning("Nightly Square API reconciliation failed for run {CorrelationId} ({FailureType}); delivery is held.",
                                jobCorrelationId, ex.GetType().Name);
                            payloadHolds.Add("NightlySquareApiReconciliationFailed");
                        }
                    }
                    if (!await SquareDailySalesDispatchReview.HasMatchingReviewAsync(_fourthPipelineContext, brand.Id,
                        storeIntegration.Id, squareLocationId, salesDestination.SiteLocationCode, salesStartDateUtc, salesEndDateUtc,
                        posConnection.ApprovedMappingSha256, submission.PayloadSha256))
                        payloadHolds.Add("SquareApiReconciliationMissingOrChanged");
                    if (payloadHolds.Count != 0)
                    {
                        await SavePipelineRunRecordAsync(brand, storeIntegration, squareLocationId, fourthConfig, "SalesCsv", "Held",
                            salesStartDateUtc, salesEndDateUtc, transactionDate, dataToSend.Count, csvName, csvFullPath, "csv", csvPayload,
                            errorMessage: "POS payload held: " + string.Join(", ", payloadHolds));
                        await SavePipelineEventAsync(brand: brand, storeIntegration: storeIntegration, squareLocationId: squareLocationId,
                            fourthConfig: fourthConfig, correlationId: jobCorrelationId, dataType: "SalesCsv",
                            stage: "FourthUpload", eventType: "PayloadHeld", status: "Held", transactionDate: transactionDate,
                            message: "POS payload checks did not pass; no Fourth request was sent.", detailsJson: ToJson(payloadHolds));
                        await AlertWindowAsync(new("PayloadHeld", HoldMessage(payloadHolds)), csvName);
                        return;
                    }

                    if (!string.Equals(posConnection.SiteLocationCode, salesDestination.SiteLocationCode, StringComparison.Ordinal))
                        throw new InvalidOperationException("Enabled POS Gateway connection is not bound to the confirmed Fourth site code.");

                    var gateway = PosGatewayConnections.CreateClient(posConnection);
                    var username = posConnection.Username;
                    var password = SquareOAuthSecretStorage.FromEnvironment().OpenPosGatewayPassword(brand.Id, posConnection);
                    if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
                        throw new InvalidOperationException("POS Gateway dispatch requires provisioned credentials.");

                    var exactWindow = salesClock.Window(tradingDay);
                    if (exactWindow.StartUtc != salesStartDateUtc || exactWindow.EndUtc != salesEndDateUtc ||
                        dataToSend.Any(row => row.TradingDate != tradingDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)))
                        throw new InvalidOperationException("POS Gateway dispatch requires exactly one full store-local trading day. Preview or backfill fragments may only generate CSV.");

                    submission.GatewayOrigin = gateway.Origin;
                    var claim = await ledger.TryClaimWithPayloadAsync(submission, salesClock, csvBytes);
                    if (!claim.Acquired)
                    {
                        await SavePipelineRunRecordAsync(brand, storeIntegration, squareLocationId, fourthConfig, "SalesCsv", "Held",
                            salesStartDateUtc, salesEndDateUtc, transactionDate, dataToSend.Count, csvName, csvFullPath, "csv", csvPayload);
                        await SavePipelineEventAsync(brand: brand, storeIntegration: storeIntegration,
                            squareLocationId: squareLocationId, fourthConfig: fourthConfig, correlationId: jobCorrelationId,
                            dataType: "SalesCsv", stage: "FourthUpload", eventType: "DispatchHeld", status: "Held",
                            periodStartUtc: salesStartDateUtc, periodEndUtc: salesEndDateUtc, transactionDate: transactionDate,
                            outputFileName: csvName, outputFullPath: csvFullPath, rowCount: dataToSend.Count,
                            message: $"POS Gateway dispatch held ({claim.ExistingStatus}); no upload. Reconcile the prior dispatch evidence before any correction.",
                            detailsJson: ToJson(claim.Evidence));
                        await AlertWindowAsync(SalesAlertPolicy.DispatchHold(claim), csvName);
                        return;
                    }

                    // An operator may have paused, remapped, or restaged the connection
                    // while this run generated the file or waited for its durable claim.
                    if (!await PosGatewayConnections.IsSameScheduledConnectionAsync(_fourthPipelineContext, brand.Id,
                            storeIntegration.Id, salesDestination, posConnection) ||
                        !await SquareDailySalesDispatchReview.HasMatchingReviewAsync(_fourthPipelineContext, brand.Id,
                            storeIntegration.Id, squareLocationId, salesDestination.SiteLocationCode, salesStartDateUtc, salesEndDateUtc,
                            posConnection.ApprovedMappingSha256, submission.PayloadSha256))
                    {
                        await ledger.RecordHoldBeforeSendAsync(submission);
                        await SavePipelineEventAsync(brand: brand, storeIntegration: storeIntegration, squareLocationId: squareLocationId,
                            fourthConfig: fourthConfig, correlationId: jobCorrelationId, dataType: "SalesCsv",
                            stage: "FourthUpload", eventType: "ApprovalChanged", status: PosSalesSubmissionLedger.HeldBeforeSend,
                            transactionDate: transactionDate, outputFileName: csvName, rowCount: dataToSend.Count,
                            message: "POS approval, credentials, mapping or reconciliation changed before upload. No Fourth request was sent.");
                        await AlertWindowAsync(new("ApprovalChanged", "The route or reconciliation changed before upload. No file was sent."), csvName);
                        return;
                    }
                    using var uploadDeadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
                    var salesResult = await gateway.UploadAsync(username, password, csvName, csvBytes, uploadDeadline.Token);
                    // Record the outcome even when a vendor timeout canceled its request.
                    await ledger.RecordOutcomeAsync(submission, salesResult);
                    var deliveryStatus = PosSalesSubmissionLedger.OutcomeStatus(salesResult.Outcome);
                    var responseBody = ToJson(new { status = deliveryStatus, receiptSize = salesResult.ReceiptSize });
                    await SavePipelineEventAsync(
                        brand: brand,
                        storeIntegration: storeIntegration,
                        squareLocationId: squareLocationId,
                        fourthConfig: fourthConfig,
                        correlationId: jobCorrelationId,
                        dataType: "SalesCsv",
                        stage: "FourthUpload",
                        eventType: "SalesCsvUploadResponse",
                        status: deliveryStatus,
                        targetSystem: "Fourth",
                        periodStartUtc: salesStartDateUtc,
                        periodEndUtc: salesEndDateUtc,
                        transactionDate: transactionDate,
                        rowCount: dataToSend.Count,
                        httpStatusCode: salesResult.StatusCode,
                        outputFileName: csvName,
                        outputFullPath: csvFullPath,
                        message: "POS Gateway delivery outcome. File receipt does not verify import.",
                        detailsJson: responseBody);
                    if (salesResult.Outcome == PosUploadOutcome.FileReceived)
                    {
                        await SavePipelineRunRecordAsync(
                            brand,
                            storeIntegration,
                            squareLocationId,
                            fourthConfig,
                            "SalesCsv",
                            deliveryStatus,
                            salesStartDateUtc,
                            salesEndDateUtc,
                            transactionDate,
                            dataToSend.Count,
                            csvName,
                            csvFullPath,
                            "csv",
                            csvPayload,
                            salesResult.StatusCode,
                            responseBody);

                        Log.Information(
                            "Store {StoreName} in brand {BrandName} pushed {RowCount} Fourth hospitality sales rows for {TransactionDate:yyyy-MM-dd}. CSV: {CsvFullPath}",
                            storeName,
                            brand.Name,
                            dataToSend.Count,
                            transactionDate,
                            csvFullPath);
                        await AlertWindowAsync(SalesAlertPolicy.ZeroNet(csvNetTenders, alertOnZero), csvName);
                        return;
                    }

                    await SavePipelineRunRecordAsync(
                        brand,
                        storeIntegration,
                        squareLocationId,
                        fourthConfig,
                        "SalesCsv",
                        deliveryStatus,
                        salesStartDateUtc,
                        salesEndDateUtc,
                        transactionDate,
                        dataToSend.Count,
                        csvName,
                        csvFullPath,
                        "csv",
                        csvPayload,
                        salesResult.StatusCode,
                        responseBody,
                        $"POS Gateway delivery: {deliveryStatus}. Reconcile before retrying.");
                    salesRunRecordAlreadySaved = true;
                    salesAlertAlreadySent = true;
                    await _alertService.NotifySafelyAsync(new PipelineFailureAlert
                    {
                        Scope = "Store",
                        BrandName = brand?.Name,
                        StoreName = storeName,
                        DataType = "SalesCsv",
                        Status = deliveryStatus,
                        PeriodStartUtc = startDateUtc,
                        PeriodEndUtc = endDateUtc,
                        TransactionDate = transactionDate,
                        OutputFullPath = csvFullPath,
                        FourthStatusCode = salesResult.StatusCode,
                        CorrelationId = jobCorrelationId,
                        Summary = $"Fourth gateway outcome: {deliveryStatus}. Check the logged outcome before considering a resend."
                    }, _logger);

                    throw new InvalidOperationException(
                        $"POS Gateway delivery for store '{storeName}': {deliveryStatus}. Reconcile before retrying.");
                }

                var recovery = _configuration.GetSection($"SquareToFourthSales:Recovery:{storeIntegration.Id}");
                if (pilot == null && recovery.GetValue<bool>("Enabled") && !hasSalesOverride)
                {
                    try
                    {
                        var candidates = await SquareSalesRecoveryPlan.FindPreviewWindowsAsync(_fourthPipelineContext, brand.Id,
                            storeIntegration.Id, squareLocationId, salesClock, salesClock.TradingDate(salesWindow.StartUtc),
                            recovery.GetValue<int>("LookbackDays", 7), recovery.GetValue<int>("PreviewLimit", 2));
                        foreach (var candidate in candidates)
                        {
                            try { await ProcessSalesWindowAsync(candidate.StartUtc, candidate.EndUtc, recoveryPreview: true); }
                            catch (Exception ex)
                            {
                                await SavePipelineRunRecordAsync(brand, storeIntegration, squareLocationId, fourthConfig,
                                    "SalesCsv", "RecoveryPreviewFailed", candidate.StartUtc, candidate.EndUtc,
                                    candidate.TradingDate.ToDateTime(TimeOnly.MinValue), 0, errorMessage: "See the recovery event.");
                                await SavePipelineEventAsync(brand: brand, storeIntegration: storeIntegration,
                                    squareLocationId: squareLocationId, fourthConfig: fourthConfig, correlationId: jobCorrelationId,
                                    dataType: "SalesCsv", stage: "Recovery", eventType: "RecoveryPreviewFailed", status: "Failed",
                                    periodStartUtc: candidate.StartUtc, periodEndUtc: candidate.EndUtc,
                                    message: "Sales recovery preview was not generated. No Fourth request was sent.", exception: ex);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        await SavePipelineEventAsync(brand: brand, storeIntegration: storeIntegration,
                            squareLocationId: squareLocationId, fourthConfig: fourthConfig, correlationId: jobCorrelationId,
                            dataType: "SalesCsv", stage: "Recovery", eventType: "RecoveryPlanFailed", status: "Failed",
                            message: "Could not plan missed sales windows. No recovery dispatch attempted.", exception: ex);
                    }
                }
                await ProcessSalesWindowAsync(normalSalesStart, normalSalesEnd, recoveryPreview: false);
                // Historical follow-up is independent of today's file and never enters a dispatch path.
                if (combineRefunds && verifiedUkRefundScope && _uploadSalesCsv &&
                    squareAuthorization.SquareScopes?.Contains(SquareOAuthReadScopes.Inventory, StringComparer.Ordinal) == true)
                {
                    string summary = null;
                    try
                    {
                        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                        using var reads = new SquareNightlyRefundReadSource(accessToken, squareLocationId, true);
                        var changes = await SquareLateRestockReview.CheckAsync(_fourthPipelineContext, brand.Id,
                            storeIntegration.Id, squareLocationId, salesClock.TradingDate(normalSalesStart), reads, deadline.Token);
                        if (changes.Count > 0)
                            summary = "Square changed previously inferred Skip Restock evidence for " +
                                string.Join(", ", changes.Select(d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))) +
                                ". Review the original combined file; no historical file was resent.";
                    }
                    catch (Exception)
                    {
                        summary = "The seven-day Skip Restock follow-up could not complete. Check prior refund evidence. No resend attempted.";
                    }
                    if (summary != null)
                        await _alertService.NotifySafelyAsync(new PipelineFailureAlert
                        {
                            Scope = "Store", BrandName = brand.Name, StoreName = storeName, DataType = "SalesCsv",
                            Status = "LateRestockReview", Summary = summary, CorrelationId = jobCorrelationId,
                            PeriodStartUtc = normalSalesStart, PeriodEndUtc = normalSalesEnd, TransactionDate = transactionDate
                        }, _logger);
                }
            }
            catch (Exception ex)
            {
                await SavePipelineEventAsync(
                    brand: brand,
                    storeIntegration: storeIntegration,
                    squareLocationId: squareLocationId,
                    fourthConfig: fourthConfig,
                    correlationId: jobCorrelationId,
                    dataType: "SalesCsv",
                    stage: "Sales",
                    eventType: "Failed",
                    status: "Failed",
                    periodStartUtc: startDateUtc == default ? null : startDateUtc,
                    periodEndUtc: endDateUtc == default ? null : endDateUtc,
                    transactionDate: transactionDate == default ? null : transactionDate,
                    message: "Store sales CSV processing failed.",
                    exception: ex);
                if (!salesRunRecordAlreadySaved)
                {
                    await SavePipelineRunRecordAsync(
                        brand,
                        storeIntegration,
                        squareLocationId,
                        fourthConfig,
                        "SalesCsv",
                        "Failed",
                        startDateUtc,
                        endDateUtc,
                        transactionDate == default ? DateTime.UtcNow.Date : transactionDate,
                        0,
                        payloadFormat: "csv",
                        errorMessage: ex.ToString());
                }

                _logger.LogError(ex, "Store {StoreName} failed in Square to Fourth hospitality sales.", storeName);
                Log.Error(ex, "Store {StoreName} failed in Square to Fourth hospitality sales.", storeName);
                if (!salesAlertAlreadySent)
                {
                    await _alertService.NotifySafelyAsync(new PipelineFailureAlert
                    {
                        Scope = "Store",
                        BrandName = brand?.Name,
                        StoreName = storeName,
                        DataType = "SalesCsv",
                        Status = "Failed",
                        PeriodStartUtc = startDateUtc == default ? null : startDateUtc,
                        PeriodEndUtc = endDateUtc == default ? null : endDateUtc,
                        TransactionDate = transactionDate == default ? DateTime.UtcNow.Date : transactionDate,
                        CorrelationId = jobCorrelationId,
                        FailureType = ex.GetType().Name
                    }, _logger);
                }
            }
        }

        private async Task ProcessNormalizedAttendanceAsync(Brand brand, StoreIntegration store, Location location,
            string accessToken, string squareBaseUrl, string correlationId, IConfigurationSection configuration,
            SquareOAuthTokenMetadata squareAuthorization, (DateTime StartUtc, DateTime EndUtc) window)
        {
            try
            {
                if (squareAuthorization?.SquareOAuthApplicationId is not > 0 ||
                    string.IsNullOrWhiteSpace(squareAuthorization.SquareMerchantId) ||
                    squareAuthorization.SquareEnvironment != SquareOAuthEnvironment.GetEnvironmentFromBaseUrl(squareBaseUrl))
                    throw new InvalidOperationException("Attendance intake requires a Square grant bound to this seller, application and environment.");
                var initial = GetConfiguredUtcDateTime($"{configuration.Path}:InitialStartUtc", window.StartUtc);
                // Isolated context: a rolled-back intake must not get persisted by sales logging.
                var options = new DbContextOptionsBuilder<FourthPipelineContext>()
                    .UseSqlServer(_configuration.GetConnectionString("FourthSalesPipelineContext")).Options;
                await using var db = new FourthPipelineContext(options);
                var intake = new SquareAttendanceIntake(new square.pipeline.fourth.com.Services.LaborService(accessToken, squareBaseUrl));
                var result = await new SquareAttendancePoller(db, intake).PollAsync(brand.Id, store.Id,
                    location.Id, location.Timezone, initial, window.EndUtc,
                    TimeSpan.FromDays(configuration.GetValue<int>("LookbackDays", 7)),
                    merchantId: squareAuthorization?.SquareMerchantId,
                    oauthApplicationId: squareAuthorization.SquareOAuthApplicationId,
                    squareEnvironment: squareAuthorization.SquareEnvironment);
                await SavePipelineEventAsync(brand: brand, storeIntegration: store, squareLocationId: location.Id,
                    correlationId: correlationId, dataType: "TimecardIntake", stage: "SquareRead",
                    eventType: "AttendanceCheckpoint", status: result.OtherStoreHolds > 0 ? "CrossStoreHold" :
                        result.PendingLocationHolds > 0 ? "PendingSquareLocationChange" :
                        result.RefreshesDeferred > 0 ? "RefreshDeferred" :
                        result.RereadsNotFound > 0 ? "RereadNotFound" :
                        result.Advanced || result.NewRevisions > 0 || result.RefreshesProcessed > 0 ? "Observed" : "NoNewWindow",
                    periodStartUtc: result.StartUtc, periodEndUtc: result.EndUtc,
                    itemCount: result.Observed, rowCount: result.NewRevisions,
                    message: "Normalized Square attendance only. No Fourth delivery.", detailsJson: ToJson(result));
            }
            catch (Exception ex)
            {
                await SavePipelineEventAsync(brand: brand, storeIntegration: store, squareLocationId: location.Id,
                    correlationId: correlationId, dataType: "TimecardIntake", stage: "SquareRead",
                    eventType: "AttendanceCheckpoint", status: "Failed",
                    message: "Normalized Square attendance was not checkpointed.", exception: ex);
            }
        }

        private async Task ProcessTimesheetsAsync(
            Brand brand,
            StoreIntegration storeIntegration,
            string storeName,
            Location squareLocation,
            string accessToken,
            string squareBaseUrl,
            data.pipeline.fourth.com.Models.Configs.Store.FourthSalesApiStoreConfig fourthConfig,
            DateTime startDateUtc,
            DateTime endDateUtc,
            DateTime transactionDate,
            string jobCorrelationId)
        {
            try
            {
                await SavePipelineEventAsync(
                    brand: brand,
                    storeIntegration: storeIntegration,
                    squareLocationId: squareLocation?.Id,
                    fourthConfig: fourthConfig,
                    correlationId: jobCorrelationId,
                    dataType: "TimesheetXml",
                    stage: "Timesheets",
                    eventType: "Started",
                    status: "Started",
                    periodStartUtc: startDateUtc,
                    periodEndUtc: endDateUtc,
                    transactionDate: transactionDate,
                    message: "Started timesheet XML processing.");

                var workforceConfig = storeIntegration.FourthWorkforceStoreConfig;
                if (workforceConfig == null || !workforceConfig.Active)
                {
                    const string reason = "Configure and confirm a separate Fourth workforce / T&A location mapping. No sales location fallback is used.";
                    await SavePipelineRunRecordAsync(brand, storeIntegration, squareLocation?.Id, fourthConfig,
                        "TimesheetXml", "SkippedNotConfigured", startDateUtc, endDateUtc, transactionDate, 0,
                        payloadFormat: "xml", errorMessage: reason);
                    await SavePipelineEventAsync(brand: brand, storeIntegration: storeIntegration,
                        squareLocationId: squareLocation?.Id, fourthConfig: fourthConfig, correlationId: jobCorrelationId,
                        dataType: "TimesheetXml", stage: "Configuration", eventType: "Skipped", status: "SkippedNotConfigured", message: reason);
                    return;
                }
                var locationCode = domain.pipeline.fourth.com.Services.Fourth.FourthExportLocationResolver.WorkforceLocation(workforceConfig, storeIntegration.Id);
                var timesheetGenerator = new SquareToFourthTimesheetXmlGenerator(accessToken, squareBaseUrl);
                await timesheetGenerator.GatherDataForLocation(startDateUtc, endDateUtc, squareLocation);
                await SavePipelineEventAsync(
                    brand: brand,
                    storeIntegration: storeIntegration,
                    squareLocationId: squareLocation?.Id,
                    fourthConfig: fourthConfig,
                    correlationId: jobCorrelationId,
                    dataType: "TimesheetXml",
                    stage: "SquareRead",
                    eventType: "TimecardsRead",
                    status: "Succeeded",
                    sourceSystem: "Square",
                    periodStartUtc: startDateUtc,
                    periodEndUtc: endDateUtc,
                    transactionDate: transactionDate,
                    itemCount: timesheetGenerator.Timecards.Count,
                    message: "Read Square labor timecards.",
                    detailsJson: ToJson(new
                    {
                        timecards = timesheetGenerator.Timecards.Count,
                        closed = timesheetGenerator.Timecards.Count(x => !string.IsNullOrWhiteSpace(x.EndAt)),
                        open = timesheetGenerator.Timecards.Count(x => string.IsNullOrWhiteSpace(x.EndAt)),
                        teamMembers = timesheetGenerator.Timecards
                            .Where(x => !string.IsNullOrWhiteSpace(x.TeamMemberId))
                            .Select(x => x.TeamMemberId)
                            .Distinct()
                            .Count()
                    }));

                if (timesheetGenerator.Timecards.Count == 0)
                {
                    await SavePipelineRunRecordAsync(
                        brand,
                        storeIntegration,
                        squareLocation.Id,
                        fourthConfig,
                        "TimesheetXml",
                        "SkippedNoData",
                        startDateUtc,
                        endDateUtc,
                        transactionDate,
                        0,
                        payloadFormat: "xml");

                    Log.Information(
                        "Store {StoreName} for brand {BrandName} returned no Square timecards for {TransactionDate:yyyy-MM-dd}.",
                        storeName,
                        brand.Name,
                        transactionDate);
                    await SavePipelineEventAsync(
                        brand: brand,
                        storeIntegration: storeIntegration,
                        squareLocationId: squareLocation?.Id,
                        fourthConfig: fourthConfig,
                        correlationId: jobCorrelationId,
                        dataType: "TimesheetXml",
                        stage: "Timesheets",
                        eventType: "Skipped",
                        status: "SkippedNoData",
                        periodStartUtc: startDateUtc,
                        periodEndUtc: endDateUtc,
                        transactionDate: transactionDate,
                        message: "No Square timecards returned for timesheet window.");
                    return;
                }

                var employeeNumberMap = BuildEmployeeNumberMap(storeIntegration, squareLocation.Id);
                var timesheetEntries = timesheetGenerator.CreateTimesheetEntries(locationCode, employeeNumberMap).ToList();
                await SavePipelineEventAsync(
                    brand: brand,
                    storeIntegration: storeIntegration,
                    squareLocationId: squareLocation?.Id,
                    fourthConfig: fourthConfig,
                    correlationId: jobCorrelationId,
                    dataType: "TimesheetXml",
                    stage: "Transform",
                    eventType: "TimesheetRowsCreated",
                    status: "Succeeded",
                    periodStartUtc: startDateUtc,
                    periodEndUtc: endDateUtc,
                    transactionDate: transactionDate,
                    itemCount: timesheetGenerator.Timecards.Count,
                    rowCount: timesheetEntries.Count,
                    message: "Created Fourth timesheet XML rows from Square timecards.",
                    detailsJson: ToJson(new
                    {
                        mappedEmployees = timesheetEntries
                            .Where(x => !string.IsNullOrWhiteSpace(x.EmpNo))
                            .Select(x => x.EmpNo)
                            .Distinct()
                            .Count(),
                        configuredEmployeeMappings = employeeNumberMap.Count,
                        closedRows = timesheetEntries.Count(x => x.CheckOut.HasValue),
                        openRows = timesheetEntries.Count(x => !x.CheckOut.HasValue)
                    }));
                if (timesheetEntries.Count == 0)
                {
                    await SavePipelineRunRecordAsync(
                        brand,
                        storeIntegration,
                        squareLocation.Id,
                        fourthConfig,
                        "TimesheetXml",
                        "SkippedNoRows",
                        startDateUtc,
                        endDateUtc,
                        transactionDate,
                        0,
                        payloadFormat: "xml");

                    Log.Information(
                        "Store {StoreName} for brand {BrandName} produced no Fourth timesheet rows for {TransactionDate:yyyy-MM-dd}.",
                        storeName,
                        brand.Name,
                        transactionDate);
                    await SavePipelineEventAsync(
                        brand: brand,
                        storeIntegration: storeIntegration,
                        squareLocationId: squareLocation?.Id,
                        fourthConfig: fourthConfig,
                        correlationId: jobCorrelationId,
                        dataType: "TimesheetXml",
                        stage: "Timesheets",
                        eventType: "Skipped",
                        status: "SkippedNoRows",
                        periodStartUtc: startDateUtc,
                        periodEndUtc: endDateUtc,
                        transactionDate: transactionDate,
                        message: "Square timecards produced no Fourth timesheet XML rows.");
                    return;
                }

                var xmlName = BuildSafeFileName(
                    $"{transactionDate:yyyy_MM_dd}_{brand.Name}_{storeName}_SquareFourthTimesheets_{DateTime.UtcNow:yyyy_MM_dd_HHmmss}.xml");
                Directory.CreateDirectory(_timesheetXmlOutputDirectory);
                var xmlFullPath = Path.Combine(_timesheetXmlOutputDirectory, xmlName);
                var timesheetXml = timesheetGenerator.CreateTimesheetXml(
                    locationCode,
                    DateTime.UtcNow,
                    $"square-timesheets-{brand.Id}-{squareLocation.Id}-{transactionDate:yyyyMMdd}",
                    employeeNumberMap);
                timesheetXml.Save(xmlFullPath);
                await SavePipelineEventAsync(
                    brand: brand,
                    storeIntegration: storeIntegration,
                    squareLocationId: squareLocation?.Id,
                    fourthConfig: fourthConfig,
                    correlationId: jobCorrelationId,
                    dataType: "TimesheetXml",
                    stage: "File",
                    eventType: "XmlWritten",
                    status: "Succeeded",
                    periodStartUtc: startDateUtc,
                    periodEndUtc: endDateUtc,
                    transactionDate: transactionDate,
                    rowCount: timesheetEntries.Count,
                    outputFileName: xmlName,
                    outputFullPath: xmlFullPath,
                    message: "Wrote Fourth timesheet XML file.",
                    detailsJson: ToJson(new { payloadLength = timesheetXml.OuterXml.Length }));

                Log.Information(
                    "Store {StoreName} in brand {BrandName} generated {RowCount} Fourth timesheet rows for {TransactionDate:yyyy-MM-dd}. XML: {XmlFullPath}",
                    storeName,
                    brand.Name,
                    timesheetEntries.Count,
                    transactionDate,
                    xmlFullPath);

                await SavePipelineRunRecordAsync(
                    brand,
                    storeIntegration,
                    squareLocation.Id,
                    fourthConfig,
                    "TimesheetXml",
                    "Generated",
                    startDateUtc,
                    endDateUtc,
                    transactionDate,
                    timesheetEntries.Count,
                    xmlName,
                    xmlFullPath,
                    "xml",
                    timesheetXml.OuterXml);

                await SavePipelineEventAsync(
                    brand: brand,
                    storeIntegration: storeIntegration,
                    squareLocationId: squareLocation?.Id,
                    fourthConfig: fourthConfig,
                    correlationId: jobCorrelationId,
                    dataType: "TimesheetXml",
                    stage: "Timesheets",
                    eventType: "Completed",
                    status: "Generated",
                    periodStartUtc: startDateUtc,
                    periodEndUtc: endDateUtc,
                    transactionDate: transactionDate,
                    rowCount: timesheetEntries.Count,
                    outputFileName: xmlName,
                    outputFullPath: xmlFullPath,
                    message: "Generated legacy timesheet XML for preview only; no Fourth delivery.");
            }
            catch (Exception ex)
            {
                await SavePipelineEventAsync(
                    brand: brand,
                    storeIntegration: storeIntegration,
                    squareLocationId: squareLocation?.Id,
                    fourthConfig: fourthConfig,
                    correlationId: jobCorrelationId,
                    dataType: "TimesheetXml",
                    stage: "Timesheets",
                    eventType: "Failed",
                    status: "Failed",
                    periodStartUtc: startDateUtc,
                    periodEndUtc: endDateUtc,
                    transactionDate: transactionDate,
                    message: "Store timesheet XML processing failed.",
                    exception: ex);
                await SavePipelineRunRecordAsync(
                    brand,
                    storeIntegration,
                    squareLocation?.Id,
                    fourthConfig,
                    "TimesheetXml",
                    "Failed",
                    startDateUtc,
                    endDateUtc,
                    transactionDate,
                    0,
                    payloadFormat: "xml",
                    errorMessage: ex.ToString());

                _logger.LogError(ex, "Store {StoreName} failed in Square to Fourth timesheet XML generation.", storeName);
                Log.Error(ex, "Store {StoreName} failed in Square to Fourth timesheet XML generation.", storeName);
                await _alertService.NotifySafelyAsync(new PipelineFailureAlert
                {
                    Scope = "Store",
                    BrandName = brand?.Name,
                    StoreName = storeName,
                    DataType = "TimesheetXml",
                    Status = "Failed",
                    PeriodStartUtc = startDateUtc,
                    PeriodEndUtc = endDateUtc,
                    TransactionDate = transactionDate,
                    CorrelationId = jobCorrelationId,
                    FailureType = ex.GetType().Name
                }, _logger);
            }
        }

        private async Task<BaseCredential> GetSquareCredentialAsync(Brand brand)
        {
            var squareCredential = await SquareWorkerOAuthProbe.BrandCredentials(_fourthPipelineContext, brand.Id)
                .FirstOrDefaultAsync();

            if (squareCredential == null ||
                (string.IsNullOrWhiteSpace(squareCredential.RefreshToken) &&
                 string.IsNullOrWhiteSpace(squareCredential.LatestAccessToken)))
            {
                throw new NoCreditsException(
                    $"No active Square credential exists for brand '{brand.Name}', or both the refresh token and access token are empty.");
            }

            return squareCredential;
        }

        private string GetSquareBaseUrl(BaseCredential squareCredential)
        {
            return !string.IsNullOrWhiteSpace(squareCredential?.BaseEndpoint) ||
                SquareOAuthTokenMetadata.FromStoredValue(squareCredential?.SupplimentalData2)?.SquareEnvironment != null
                ? SquareOAuthTokenService.GetCredentialBaseUrl(squareCredential)
                : SquareOAuthTokenService.ValidateSquareOrigin(_configuredSquareBaseUrl);
        }

        private async Task<List<StoreIntegration>> GetActiveStoreIntegrationsAsync(Brand brand, SquareSalesNightlyPilot pilot)
        {
            var storeIdsForBrand = brand.Stores
                .Where(x => x.Active)
                .Select(x => x.Id)
                .ToList();

            var storesQuery = _fourthPipelineContext.StoreIntegrations
                .Include(x => x.FourthSalesApiStoreConfigs)
                .Include(x => x.FourthWorkforceStoreConfig)
                .Include(x => x.SquareEmployeeMappings)
                .Include(x => x.Store)
                .Include(x => x.SquareStoreConfigs)
                .Where(x => x.IntegrationType == IntegrationTypes.SquareToFourthPosSales)
                .Where(x => x.Active)
                .Where(x => storeIdsForBrand.Contains(x.StoreId));
            return await (pilot == null ? storesQuery : pilot.ScopeStores(storesQuery)).ToListAsync();
        }

        private async Task SavePipelineRunRecordAsync(
            Brand brand,
            StoreIntegration storeIntegration,
            string squareLocationId,
            data.pipeline.fourth.com.Models.Configs.Store.FourthSalesApiStoreConfig fourthConfig,
            string dataType,
            string status,
            DateTime periodStartUtc,
            DateTime periodEndUtc,
            DateTime transactionDate,
            int rowCount,
            string outputFileName = null,
            string outputFullPath = null,
            string payloadFormat = null,
            string payload = null,
            int? fourthStatusCode = null,
            string fourthResponseBody = null,
            string errorMessage = null)
        {
            try
            {
                var now = DateTime.UtcNow;
                var record = new PipelineRunRecord
                {
                    BrandId = brand?.Id,
                    BrandName = Truncate(brand?.Name, 256),
                    StoreId = storeIntegration?.StoreId,
                    StoreName = Truncate(storeIntegration?.Store?.Name, 256),
                    StoreIntegrationId = storeIntegration?.Id,
                    SquareLocationId = Truncate(squareLocationId, 128),
                    FourthUnitId = dataType == "TimesheetXml" ? null : Truncate(fourthConfig?.UnitId, 128),
                    FourthLocationCode = Truncate(domain.pipeline.fourth.com.Services.Fourth.FourthExportLocationResolver.AuditLocation(storeIntegration, fourthConfig, dataType), 128),
                    SourceSystem = "Square",
                    TargetSystem = "Fourth",
                    DataType = Truncate(dataType, 64),
                    Status = Truncate(status, 64),
                    PeriodStartUtc = periodStartUtc,
                    PeriodEndUtc = periodEndUtc,
                    TransactionDate = transactionDate,
                    OutputFileName = Truncate(outputFileName, 512),
                    OutputFullPath = Truncate(outputFullPath, 1024),
                    RowCount = rowCount,
                    PayloadFormat = Truncate(payloadFormat, 32),
                    Payload = payload,
                    FourthStatusCode = fourthStatusCode,
                    FourthResponseBody = fourthResponseBody,
                    ErrorMessage = errorMessage,
                    WhenCreatedUTC = now,
                    WhenUpdatedUTC = now
                };

                _fourthPipelineContext.PipelineRunRecords.Add(record);
                await _fourthPipelineContext.SaveChangesAsync();

                await SavePipelineEventAsync(
                    brand: brand,
                    storeIntegration: storeIntegration,
                    squareLocationId: squareLocationId,
                    fourthConfig: fourthConfig,
                    pipelineRunRecordId: record.Id,
                    dataType: dataType,
                    stage: "RunRecord",
                    eventType: "Persisted",
                    status: status,
                    periodStartUtc: periodStartUtc,
                    periodEndUtc: periodEndUtc,
                    transactionDate: transactionDate,
                    rowCount: rowCount,
                    httpStatusCode: fourthStatusCode,
                    outputFileName: outputFileName,
                    outputFullPath: outputFullPath,
                    message: "Persisted pipeline run record.",
                    detailsJson: ToJson(new
                    {
                        payloadFormat,
                        payloadLength = payload?.Length ?? 0,
                        fourthResponseLength = fourthResponseBody?.Length ?? 0,
                        hasError = !string.IsNullOrWhiteSpace(errorMessage)
                    }));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to write Square to Fourth pipeline run record.");
                Log.Error(ex, "Failed to write Square to Fourth pipeline run record.");
            }
        }

        private async Task SavePipelineEventAsync(
            Brand brand = null,
            StoreIntegration storeIntegration = null,
            string squareLocationId = null,
            FourthSalesApiStoreConfig fourthConfig = null,
            string correlationId = null,
            int? pipelineRunRecordId = null,
            string dataType = null,
            string stage = null,
            string eventType = null,
            string status = null,
            string sourceSystem = "Square",
            string targetSystem = "Fourth",
            DateTime? periodStartUtc = null,
            DateTime? periodEndUtc = null,
            DateTime? transactionDate = null,
            int? itemCount = null,
            int? rowCount = null,
            long? durationMs = null,
            int? httpStatusCode = null,
            string outputFileName = null,
            string outputFullPath = null,
            string externalReference = null,
            string message = null,
            string detailsJson = null,
            Exception exception = null)
        {
            try
            {
                var now = DateTime.UtcNow;
                var record = new PipelineEventLog
                {
                    PipelineRunRecordId = pipelineRunRecordId,
                    CorrelationId = Truncate(correlationId, 64),
                    BrandId = brand?.Id,
                    BrandName = Truncate(brand?.Name, 256),
                    StoreId = storeIntegration?.StoreId,
                    StoreName = Truncate(storeIntegration?.Store?.Name, 256),
                    StoreIntegrationId = storeIntegration?.Id,
                    SquareLocationId = Truncate(squareLocationId, 128),
                    FourthUnitId = dataType == "TimesheetXml" ? null : Truncate(fourthConfig?.UnitId, 128),
                    FourthLocationCode = Truncate(domain.pipeline.fourth.com.Services.Fourth.FourthExportLocationResolver.AuditLocation(storeIntegration, fourthConfig, dataType), 128),
                    SourceSystem = Truncate(sourceSystem, 64),
                    TargetSystem = Truncate(targetSystem, 64),
                    DataType = Truncate(dataType, 64),
                    Stage = Truncate(stage, 128),
                    EventType = Truncate(eventType, 128),
                    Status = Truncate(status, 64),
                    PeriodStartUtc = periodStartUtc,
                    PeriodEndUtc = periodEndUtc,
                    TransactionDate = transactionDate,
                    ItemCount = itemCount,
                    RowCount = rowCount,
                    DurationMs = durationMs,
                    HttpStatusCode = httpStatusCode,
                    OutputFileName = Truncate(outputFileName, 512),
                    OutputFullPath = Truncate(outputFullPath, 1024),
                    ExternalReference = Truncate(externalReference, 256),
                    Message = Truncate(message, 1024),
                    DetailsJson = detailsJson,
                    ErrorMessage = exception?.ToString(),
                    WhenCreatedUTC = now,
                    WhenUpdatedUTC = now
                };

                _fourthPipelineContext.PipelineEventLogs.Add(record);
                await _fourthPipelineContext.SaveChangesAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to write Square to Fourth pipeline event log.");
                Log.Error(ex, "Failed to write Square to Fourth pipeline event log.");
            }
        }

        private static SquareRefundPreviewItem RefundPreviewItem(OrderLineItem line, SquareBrandSalesDataset catalogue)
        {
            if (string.IsNullOrWhiteSpace(line.CatalogObjectId) || catalogue == null ||
                line.BasePriceMoney?.Currency != Currency.Gbp || line.BasePriceMoney.Amount is null or < 0)
                return null;
            var variation = (catalogue.allProductVariations ?? []).SingleOrDefault(x => x.Id == line.CatalogObjectId);
            var sku = variation?.ItemVariationData?.Sku;
            if (string.IsNullOrWhiteSpace(sku) || (line.CatalogVersion is long soldVersion && variation.Version != soldVersion))
                return null;
            var product = (catalogue.allItems ?? []).SingleOrDefault(x => x.Id == variation.ItemVariationData.ItemId);
            var category = SquareSalesCategory.Resolve(product?.ItemData, catalogue.allCategories ?? []);
            return new(sku, (line.Name + " - " + line.VariationName).Trim(' ', '-'), category, category,
                line.BasePriceMoney.Amount.Value / 100m);
        }

        private static void WriteCsv(IEnumerable<TransactionDatasetRow> rows, string fullPath)
        {
            using var file = File.Create(fullPath);
            SquarePosSalesPreview.WriteCsv(file, rows);
        }

        private static string ToJson(object value)
        {
            return value == null
                ? null
                : JsonSerializer.Serialize(value);
        }

        private static string BuildSafeFileName(string fileName)
        {
            var invalidCharacters = new string(Path.GetInvalidFileNameChars());
            var pattern = $"[{Regex.Escape(invalidCharacters)}]+";
            return Regex.Replace(fileName, pattern, "_");
        }

        private static string Truncate(string value, int maxLength)
        {
            if (string.IsNullOrEmpty(value) || value.Length <= maxLength)
            {
                return value;
            }

            return value.Substring(0, maxLength);
        }

        private DateTime GetConfiguredUtcDateTime(string key, DateTime fallback)
        {
            var value = _configuration.GetValue<string>(key);
            if (string.IsNullOrWhiteSpace(value))
            {
                return fallback;
            }

            if (DateTimeOffset.TryParse(
                value,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsed))
            {
                return parsed.UtcDateTime;
            }

            throw new InvalidOperationException($"Configuration value '{key}' must be a valid UTC date/time. Current value: '{value}'.");
        }

        private IReadOnlyDictionary<string, string> BuildEmployeeNumberMap(StoreIntegration storeIntegration, string squareLocationId)
        {
            var employeeNumberMap = ReadEmployeeNumberMap(
                _configuration.GetSection("SquareToFourthTimesheets:EmployeeNumberMappings"));
            var locationEmployeeNumberMap = ReadEmployeeNumberMap(
                _configuration.GetSection($"SquareToFourthTimesheets:LocationEmployeeNumberMappings:{squareLocationId}"));

            foreach (var mapping in locationEmployeeNumberMap)
            {
                employeeNumberMap[mapping.Key] = mapping.Value;
            }

            var databaseEmployeeNumberMap = storeIntegration.SquareEmployeeMappings?
                .Where(x => x.Active
                    && !string.IsNullOrWhiteSpace(x.SquareTeamMemberId)
                    && !string.IsNullOrWhiteSpace(x.FourthEmployeeNumber))
                .ToList() ?? new List<data.pipeline.fourth.com.Models.Mappings.SquareEmployeeMapping>();

            foreach (var mapping in databaseEmployeeNumberMap)
            {
                employeeNumberMap[mapping.SquareTeamMemberId] = mapping.FourthEmployeeNumber;
            }

            return employeeNumberMap;
        }

        private static Dictionary<string, string> ReadEmployeeNumberMap(IConfigurationSection section)
        {
            var mappings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (section == null || !section.Exists())
            {
                return mappings;
            }

            foreach (var child in section.GetChildren())
            {
                if (!string.IsNullOrWhiteSpace(child.Key) && !string.IsNullOrWhiteSpace(child.Value))
                {
                    mappings[child.Key] = child.Value;
                }
            }

            return mappings;
        }
    }
}
