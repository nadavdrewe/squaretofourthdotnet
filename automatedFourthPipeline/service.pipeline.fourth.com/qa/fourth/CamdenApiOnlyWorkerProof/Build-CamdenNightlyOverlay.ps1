param([Parameter(Mandatory)][string]$BaselineSource,
      [Parameter(Mandatory)][string]$ReferenceDirectory,
      [Parameter(Mandatory)][string]$Output)
$ErrorActionPreference='Stop'
$exact='F3C424C017D9F5C33BF7C44CBFDF61BC61165F3BA268D0BC4274FAF970E24402'
$domain='762D35923E9F2F137DA4E80F06B34BBE3437C336E665AB5BC886D77065EAB974'
if ((Get-FileHash -LiteralPath (Join-Path $ReferenceDirectory 'squareservice.pipeline.fourth.com.dll')).Hash -ne $exact -or
    (Get-FileHash -LiteralPath (Join-Path $ReferenceDirectory 'domain.pipeline.fourth.com.dll')).Hash -ne $domain) {
    throw 'Reference release differs from the installed 10 December alerts release.'
}
if(Test-Path -LiteralPath $Output){throw 'Use a new temporary output directory.'}
New-Item -ItemType Directory -Path $Output | Out-Null
$src=Join-Path $Output 'src'
Copy-Item -LiteralPath $BaselineSource -Destination $src -Recurse
$src=(Resolve-Path -LiteralPath $src).Path
$job=Join-Path $src 'squareservice.pipeline.fourth.com.Job/PushNightlyDataToSquareUSTimeZoneJob.cs'
$script:code=(Get-Content -LiteralPath $job -Raw).Replace("`r`n","`n")

function Replace-Once([string]$from,[string]$to){
    if([regex]::Matches($script:code,[regex]::Escape($from)).Count -ne 1){throw "Unexpected anchor: $from"}
    $script:code=$script:code.Replace($from,$to)
}
Replace-Once 'Directory.CreateDirectory(_csvOutputDirectory);' @'
var pilot = SquareSalesNightlyPilot.FromConfiguration(_configuration);
            Directory.CreateDirectory(_csvOutputDirectory);
'@
Replace-Once 'List<Brand> brands = await (from x' 'var brandsQuery = (from x'
Replace-Once 'select x).ToListAsync(context.CancellationToken);' @'
select x);
            if (pilot != null) brandsQuery = pilot.ScopeBrands(brandsQuery);
            var brands = await brandsQuery.ToListAsync(context.CancellationToken);
            if (pilot != null && brands.Count != 1)
                throw new InvalidOperationException("The nightly pilot does not match an active Square sales brand.");
'@
Replace-Once 'ProcessBrandAsync(item, jobCorrelationId, asOfUtc);' 'ProcessBrandAsync(item, jobCorrelationId, asOfUtc, pilot);'
Replace-Once 'ProcessBrandAsync(Brand brand, string jobCorrelationId, DateTimeOffset asOfUtc)' 'ProcessBrandAsync(Brand brand, string jobCorrelationId, DateTimeOffset asOfUtc, SquareSalesNightlyPilot pilot)'
Replace-Once 'List<StoreIntegration> storeIntegrations = await GetActiveStoreIntegrationsAsync(brand);' ''
Replace-Once 'BaseCredential squareCredential = await GetSquareCredentialAsync(brand);' @'
List<StoreIntegration> storeIntegrations = await GetActiveStoreIntegrationsAsync(brand, pilot);
            if (pilot != null && storeIntegrations.Count != 1)
                throw new InvalidOperationException("The nightly pilot does not match its active Square store and location mapping.");
            BaseCredential squareCredential = await GetSquareCredentialAsync(brand);
'@
Replace-Once 'jobCorrelationId, asOfUtc);' 'jobCorrelationId, asOfUtc, pilot);'
Replace-Once 'string jobCorrelationId, DateTimeOffset asOfUtc)' 'string jobCorrelationId, DateTimeOffset asOfUtc, SquareSalesNightlyPilot pilot)'
Replace-Once 'SquareStoreConfig squareConfig = array[0];' @'
SquareStoreConfig squareConfig = array[0];
            if (pilot != null && !string.Equals(squareConfig.LocationId, pilot.SquareLocationId, StringComparison.Ordinal))
                throw new InvalidOperationException("The nightly pilot no longer matches its configured Square location.");
'@
Replace-Once 'SquareAttendanceReadMode squareAttendanceReadMode = SquareOAuthReadScopes.AttendanceMode(' 'SquareAttendanceReadMode squareAttendanceReadMode = pilot != null ? SquareAttendanceReadMode.Disabled : SquareOAuthReadScopes.AttendanceMode('
Replace-Once 'transactionDate = salesClock.TradingDate(normalSalesStart).ToDateTime(TimeOnly.MinValue);' @'
transactionDate = salesClock.TradingDate(normalSalesStart).ToDateTime(TimeOnly.MinValue);
            if (pilot != null && !pilot.Includes(DateOnly.FromDateTime(transactionDate)))
            {
                await SavePipelineEventAsync(brand, storeIntegration, squareLocationId, fourthConfig, jobCorrelationId, null,
                    "SalesCsv", "Window", "BeforePilotStart", "Skipped", "Square", "Fourth", startDateUtc, endDateUtc,
                    transactionDate, null, null, null, null, null, null, null,
                    "Trading day is before the nightly pilot start. No sales file was generated or sent.");
                return;
            }
'@
Replace-Once 'if (section2.GetValue<bool>("Enabled") && !hasSalesOverride)' 'if (pilot == null && section2.GetValue<bool>("Enabled") && !hasSalesOverride)'
Replace-Once 'List<string> payloadHolds = ReviewCsv();' @'
List<string> payloadHolds = ReviewCsv();
                        if (pilot != null && payloadHolds.Count == 0)
                        {
                            try
                            {
                                using var reviewDeadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                                var reviewOptions = new DbContextOptionsBuilder<FourthPipelineContext>()
                                    .UseSqlServer(_configuration.GetConnectionString("FourthSalesPipelineContext")).Options;
                                await using var reviewDb = new FourthPipelineContext(reviewOptions);
                                var refreshed = await SquarePosSalesPreview.BuildAsync(reviewDb, brand.Id, storeIntegration.Id,
                                    PosGatewayConnections.Production, tradingDay, salesClock.Cutover, asOfUtc, reviewDeadline.Token);
                                if (!await NightlySalesReconciliation.SaveMatchAsync(reviewDb, pilot, submission,
                                    posConnection.ApprovedMappingSha256, salesClock.Cutover, asOfUtc,
                                    brand.Name, storeIntegration.StoreId, storeName, refreshed, reviewDeadline.Token))
                                    payloadHolds.Add("NightlySquareApiReconciliationMismatch");
                            }
                            catch (Exception ex)
                            {
                                _logger.LogWarning("Nightly Square API reconciliation failed for run {CorrelationId} ({FailureType}); delivery is held.",
                                    jobCorrelationId, ex.GetType().Name);
                                payloadHolds.Add("NightlySquareApiReconciliationFailed");
                            }
                        }
'@
Replace-Once 'GetActiveStoreIntegrationsAsync(Brand brand)' 'GetActiveStoreIntegrationsAsync(Brand brand, SquareSalesNightlyPilot pilot)'
Replace-Once 'return await (from x in _fourthPipelineContext.StoreIntegrations' 'var storesQuery = (from x in _fourthPipelineContext.StoreIntegrations'
Replace-Once 'select x).ToListAsync();' @'
select x);
        return await (pilot == null ? storesQuery : pilot.ScopeStores(storesQuery)).ToListAsync();
'@
[IO.File]::WriteAllText($job,$script:code,[Text.UTF8Encoding]::new($false))
& dotnet build "$PSScriptRoot/WorkerAlertsOverlay.csproj" -c Release -o "$Output/build" "-p:BaselineSource=$src" `
    "-p:ReferenceDirectory=$ReferenceDirectory" '-p:CamdenPilotOverlay=true' -v:q
if($LASTEXITCODE){throw 'Pinned Camden nightly worker overlay failed to build.'}
