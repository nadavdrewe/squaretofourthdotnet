# One-time change on the installed pilot. Does not enable a route or trigger a sales run.
param([Parameter(Mandatory)][string] $ExpectedLocalSha256)
$ErrorActionPreference = 'Stop'
$service = 'SquareToFourthWorker'
$dir = 'C:\Services\SquareToFourthWorker-releases\20261211-camden-nightly-preview-r2'
$exe = Join-Path $dir 'squareservice.pipeline.fourth.com.exe'
$cfg = Join-Path $dir 'appsettings.Local.json'
$cron = '0 30 4 * * ?'
function Need($ok, $reason) { if (!$ok) { throw $reason } }
function CheckWorker {
    $w = Get-CimInstance Win32_Service -Filter "Name='SquareToFourthWorker'"
    Need ($w.State -eq 'Running' -and $w.StartMode -eq 'Auto' -and $w.PathName -ceq $exe -and
          (Get-Process -Id $w.ProcessId).Path -ceq $exe) 'Unexpected worker instance.'
    return $w.ProcessId
}
$oldPid = CheckWorker
$uk = [TimeZoneInfo]::ConvertTimeBySystemTimeZoneId([DateTime]::UtcNow, 'GMT Standard Time')
Need ($uk.Hour -ge 12) 'Switch only after the old morning run and before the next trading date.'
Need ((Get-FileHash $cfg).Hash -ceq $ExpectedLocalSha256) 'Local settings changed since inspection.'
$raw = [IO.File]::ReadAllText($cfg)
$settings = $raw | ConvertFrom-Json
$sales = $settings.SquareToFourthSales
Need ($sales.ScheduleEnabled -and $sales.UploadToFourth -and !$sales.RunOnStartup -and
      !$sales.CronExpression -and !$sales.OverrideStartUtc -and !$sales.OverrideEndUtc -and
      $sales.StoreTradingDayCutovers.'3' -eq '04:00' -and $sales.NightlyPilot.BrandId -eq 5 -and
      $sales.NightlyPilot.StoreIntegrationId -eq 3 -and $sales.NightlyPilot.SquareLocationId -ceq 'L5G96FAQ3PSC1' -and
      $sales.NightlyPilot.FirstTradingDate -eq '2026-12-09') 'Unexpected Camden scope or settings.'
$base = Get-Content -Raw -LiteralPath (Join-Path $dir 'appsettings.json') | ConvertFrom-Json
Need ($base.SquareToFourthSales.CronExpression -eq '0 0 11 * * ?') 'Unexpected base schedule.'
$db = [System.Data.SqlClient.SqlConnection]::new($base.ConnectionStrings.FourthSalesPipelineContext)
try {
    $db.Open()
    $cmd = $db.CreateCommand()
    $cmd.CommandText = @'
SELECT CASE WHEN
 (SELECT COUNT(*) FROM dbo.PosGatewayConnections WHERE Enabled=1)=1
 AND EXISTS (SELECT 1 FROM dbo.PosGatewayConnections WHERE Enabled=1 AND StoreIntegrationId=3 AND Environment='Production' AND SiteLocationCode='CAMDEN')
 AND EXISTS (SELECT 1 FROM dbo.PipelineRunRecords WHERE BrandId=5 AND StoreIntegrationId=3 AND DataType='SalesCsv' AND TransactionDate=@day AND Status IN ('FileReceived','SkippedNoData'))
 AND NOT EXISTS (SELECT 1 FROM dbo.PosSalesSubmissions WHERE BrandId=5 AND StoreIntegrationId=3 AND Status='DispatchClaimed')
 THEN 1 ELSE 0 END
'@
    $cmd.Parameters.Add('@day',[System.Data.SqlDbType]::Date).Value = $uk.Date.AddDays(-1)
    Need ($cmd.ExecuteScalar() -eq 1) 'Route, prior night or outstanding claim needs review.'
} finally { $db.Dispose() }

# Insert a single property rather than reserialising SMTP settings or other values.
$anchor = [regex]::Matches($raw, '"SquareToFourthSales"\s*:\s*\{')
Need ($anchor.Count -eq 1) 'Cannot safely patch this file.'
$updated = $raw.Insert($anchor[0].Index + $anchor[0].Length, [Environment]::NewLine + '    "CronExpression": "' + $cron + '",')
$check = $updated | ConvertFrom-Json
Need ($check.SquareToFourthSales.CronExpression -ceq $cron) 'Cron not applied.'
$check.SquareToFourthSales.PSObject.Properties.Remove('CronExpression')
Need (($check | ConvertTo-Json -Depth 80 -Compress) -ceq ($settings | ConvertTo-Json -Depth 80 -Compress)) 'Other settings differ.'
$unique = [guid]::NewGuid().ToString('N')
$next = Join-Path $dir "$unique.new"
$backup = Join-Path $dir "$unique.previous"
New-Item -ItemType File -Path $next | Out-Null
Set-Acl -LiteralPath $next -AclObject (Get-Acl -LiteralPath $cfg)
[IO.File]::WriteAllText($next,$updated,[Text.UTF8Encoding]::new($false))
$newSha = (Get-FileHash $next).Hash
Need ((Get-FileHash $cfg).Hash -ceq $ExpectedLocalSha256 -and (CheckWorker) -eq $oldPid) 'Concurrent settings or worker change.'
[IO.File]::Replace($next,$cfg,$backup)
try {
    Restart-Service -Name $service
    (Get-Service $service).WaitForStatus('Running',[TimeSpan]::FromSeconds(20))
    Start-Sleep -Seconds 5
    $newPid = CheckWorker
    Need ($newPid -ne $oldPid -and (Get-FileHash $cfg).Hash -ceq $newSha) 'Restart or schedule verification failed.'
    [pscustomobject]@{Worker=$newPid; Cron=$cron; OnlyCronChanged=$true; Cutover='04:00'; StartupSales=$false; Previous=$backup} | ConvertTo-Json -Compress
} catch {
    if ((Get-FileHash $cfg).Hash -ceq $newSha) {
        [IO.File]::Replace($backup,$cfg,$next)
        Restart-Service -Name $service
    }
    throw
}
