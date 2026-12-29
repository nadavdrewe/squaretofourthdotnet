param([Parameter(Mandatory)][string]$BaselineSource,
      [Parameter(Mandatory)][string]$ReferenceDirectory,
      [Parameter(Mandatory)][string]$Output)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path "$PSScriptRoot/../../..").Path
if (Test-Path -LiteralPath $Output) { throw 'Use a new temporary output directory.' }
New-Item -ItemType Directory -Path $Output | Out-Null
$source = Join-Path $Output 'src'
Copy-Item -LiteralPath $BaselineSource -Destination $source -Recurse
$source = (Resolve-Path $source).Path

function ReplaceOnce([string]$Text, [string]$From, [string]$To) {
    $count = [regex]::Matches($Text, [regex]::Escape($From)).Count
    if ($count -ne 1) { throw "Unexpected alert overlay anchor count: $count" }
    return $Text.Replace($From, $To)
}
function AfterLine([string]$Text,[string]$Suffix,[string]$Code) {
    $m=[regex]::Matches($Text,'(?m)^([^\r\n]*'+[regex]::Escape($Suffix)+')[ \t]*$')
    if($m.Count -ne 1){throw "Unexpected alert overlay line count: $($m.Count): $Suffix"}
    return $Text.Insert($m[0].Index+$m[0].Length,"`n"+$Code)
}
function Put([string]$Path,[string]$Text) { [IO.File]::WriteAllText($Path,$Text.Replace("`r`n","`n")) }
$program = Join-Path $source 'squareservice.pipeline.fourth.com/Program.cs'
$text = (Get-Content -LiteralPath $program -Raw).Replace("`r`n","`n")
$text = ReplaceOnce $text 'services.AddSingleton<IPipelineAlertService, PipelineAlertService>();' @'
services.AddSingleton<IPipelineAlertTransport, SmtpPipelineAlertTransport>();
            services.AddSingleton<PipelineAlertService>();
            services.AddSingleton<IPipelineAlertService>(provider => provider.GetRequiredService<PipelineAlertService>());
            services.AddHostedService(provider => provider.GetRequiredService<PipelineAlertService>());
'@
Put $program $text

$job = Join-Path $source 'squareservice.pipeline.fourth.com.Job/PushNightlyDataToSquareUSTimeZoneJob.cs'
$text = (Get-Content -LiteralPath $job -Raw).Replace("`r`n","`n")
# Normalize the decompiler's expression of the original async-dispose handler.
$text = ReplaceOnce $text 'catch (object obj2)' 'catch (Exception obj2)'
$text = ReplaceOnce $text 'throw obj3;' 'throw (Exception)obj3;'
$pattern='(?ms)await _alertService\.NotifyFailureAsync\(new PipelineFailureAlert\n(\s*\{.*?\n\s*\})\);'
if([regex]::Matches($text,$pattern).Count -ne 5){throw 'Expected five original alert call sites.'}
$text=[regex]::Replace($text,$pattern,{
    param($m)
    $block=$m.Groups[1].Value
    $block=[regex]::Replace($block,'(?m)^\s*FourthResponseBody = responseBody,\n','')
    $block=[regex]::Replace($block,'(?m)^(\s*)Exception = (ex2|ex|exception|exception3)$','$1FailureType = $2.GetType().Name,')
    $block=$block.Replace('Exception = new InvalidOperationException("POS Gateway delivery: " + deliveryStatus + ".")',
        'Summary = "Fourth gateway outcome: " + deliveryStatus + ". Verify the recorded result before any resend.",')
    $last=$block.LastIndexOf("`n")
    $block=$block.Insert($last,"`n                    CorrelationId = jobCorrelationId")
    return 'await _alertService.NotifySafelyAsync(new PipelineFailureAlert' + "`n" + $block + ', _logger);'
})
$text=AfterLine $text 'transactionDate = salesClock.TradingDate(salesStartDateUtc).ToDateTime(TimeOnly.MinValue);' @'
            var alertOnZero = SalesAlertPolicy.AlertOnZero(_configuration[$"PipelineAlerts:ZeroSalesByStore:{storeIntegration.Id}"],
                _configuration["PipelineAlerts:AlertOnZeroSales"]);
            var verified = squareAuthorization?.SquareOAuthApplicationId is > 0 && squareAuthorization.SquareEnvironment == "Production" &&
                SquareStoreLocationVerifier.IsActiveSellerLocation(squareLocation, squareLocationId, squareAuthorization.SquareMerchantId);
            var alertOnWindow = SalesAlertPolicy.AlertOnWindow(recoveryPreview, hasSalesOverride,
                squareBaseUrl == SquareOAuthEnvironment.ProductionBaseUrl, verified, _uploadSalesCsv);
            Task AlertWindowAsync(SalesAlertNotice notice, string file = null)
            {
                if (!alertOnWindow || notice == null) return Task.CompletedTask;
                return _alertService.NotifySafelyAsync(new PipelineFailureAlert
                {
                    Scope = "Store", BrandName = brand.Name, StoreName = storeName, DataType = "SalesCsv",
                    Status = notice.Status, Summary = notice.Summary, CorrelationId = jobCorrelationId,
                    PeriodStartUtc = salesStartDateUtc, PeriodEndUtc = salesEndDateUtc, TransactionDate = transactionDate,
                    OutputFullPath = file
                }, _logger);
            }
'@
$text=AfterLine $text '"No Square orders returned for sales window.");' @'
                await AlertWindowAsync(SalesAlertPolicy.EmptySource(0, alertOnZero));
'@
$text=AfterLine $text '"Square data produced no Fourth sales rows.");' @'
                    await AlertWindowAsync(new("NoCsvRows", "Source activity produced no Fourth sales rows. No file was sent."));
'@
$text=AfterLine $text 'DateOnly tradingDay = DateOnly.FromDateTime(transactionDate);' @'
                    var csvNetTenders = dataToSend.Where(x => x.TransactionTypeCode == "TENDER").Sum(x => x.TenderAmount);
                    List<string> ReviewCsv()
                    {
                        PosGatewayGroupManifest manifest = null;
                        try { using var reader = new StringReader(csvPayload); manifest = PosGatewayGroupManifest.Read(reader); }
                        catch (InvalidDataException) { }
                        catch (CsvHelperException) { }
                        var holds = SquarePosPayloadPolicy.Review(tenderReport, detailReport, manifest, csvBytes.LongLength,
                            salesDestination, tradingDay, SquarePosCsvStructure.Check(csvBytes),
                            SquareUkSalesCurrency.IsUkPoundPayload(storeDataGenerator._squareLocationDatasets)).ToList();
                        var audit = SquareDailySalesAudit.Compare(storeDataGenerator._squareLocationDatasets, csvBytes,
                            salesStartDateUtc, salesEndDateUtc, tenderReport, detailReport);
                        if (audit.RawIssueCount > 0) holds.Add("SquareSourceAnomalies");
                        if (audit.CsvRefundIssueCount > 0) holds.Add("RefundIdentityOrTenderMismatch");
                        if (audit.Measures.Any(x => x.Difference is decimal d && d != 0)) holds.Add("DailyTotalsMismatch");
                        return holds;
                    }
'@
$text=AfterLine $text '"Generated Fourth sales CSV without upload.");' @'
                        if (alertOnWindow && bool.TryParse(_configuration["PipelineAlerts:Enabled"], out var enabled) && enabled)
                        {
                            SalesAlertNotice notice;
                            try
                            {
                                var holds = ReviewCsv();
                                notice = holds.Count == 0
                                    ? SalesAlertPolicy.Preview(true, false, _uploadSalesCsv && posConnection == null, csvNetTenders, alertOnZero)
                                    : new("PreviewPayloadHeld", "No file was sent. Checks: " + string.Join(", ", holds));
                            }
                            catch (Exception ex)
                            {
                                _logger.LogWarning("Preview alert checks failed for run {CorrelationId} ({FailureType}).", jobCorrelationId, ex.GetType().Name);
                                notice = new("PreviewChecksFailed", "A preview was saved, but its alert-only checks did not complete.");
                            }
                            await AlertWindowAsync(notice, csvName);
                        }
'@
$begin=$text.IndexOf('PosGatewayGroupManifest groups = null;', [StringComparison]::Ordinal)
$end=$text.IndexOf('if (!(await SquareDailySalesDispatchReview.HasMatchingReviewAsync', $begin, [StringComparison]::Ordinal)
if($begin -le 0 -or $end -le $begin -or !$text.Substring($begin,$end-$begin).Contains('DailyTotalsMismatch')){
    throw 'Could not isolate the original payload rule.'
}
$text=$text.Remove($begin,$end-$begin).Insert($begin,"List<string> payloadHolds = ReviewCsv();`n")
$text=ReplaceOnce $text 'payloadHolds.Add("IndependentSquareReportMissingOrChanged");' 'payloadHolds.Add("SquareApiReconciliationMissingOrChanged");'
$text=AfterLine $text '"POS payload checks did not pass; no Fourth request was sent.", status2);' @'
                            await AlertWindowAsync(new("PayloadHeld", "No file was sent. Checks: " + string.Join(", ", payloadHolds)), csvName);
'@
$text=AfterLine $text 'detailsJson2, null, detailsJson4, detailsJson3);' @'
                                await AlertWindowAsync(SalesAlertPolicy.DispatchHold(claim), csvName);
'@
$text=AfterLine $text '"POS approval, credentials, mapping or reconciliation changed before upload. No Fourth request was sent.");' @'
                                await AlertWindowAsync(new("ApprovalChanged", "The route or reconciliation changed before upload. No file was sent."), csvName);
'@
$text=AfterLine $text 'pushed {RowCount} Fourth hospitality sales rows for {TransactionDate:yyyy-MM-dd}. CSV: {CsvFullPath}", storeName, brand.Name, dataToSend.Count, transactionDate, csvFullPath);' @'
                                            await AlertWindowAsync(SalesAlertPolicy.ZeroNet(csvNetTenders, alertOnZero), csvName);
'@
Put $job $text
$renew=Join-Path $source 'squareservice.pipeline.fourth.com.Job/RenewSquareOAuthConnectionsJob.cs'
Copy-Item -LiteralPath "$repo/squareservice.pipeline.fourth.com/Job/RenewSquareOAuthConnectionsJob.cs" -Destination $renew -Force
dotnet build "$PSScriptRoot/WorkerAlertsOverlay.csproj" -c Release -o "$Output/build" "-p:BaselineSource=$source" "-p:ReferenceDirectory=$ReferenceDirectory" -v:q
if($LASTEXITCODE){throw 'Pinned worker overlay failed to build'}
