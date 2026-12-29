# One-off production worker-only rollout. Staging cannot send to Fourth.
param([Parameter(Mandatory)][ValidateSet('Stage','Activate')][string]$Action,
      [Parameter(Mandatory)][string]$CandidateSha)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$service = 'SquareToFourthWorker'
$root = 'C:\Services\SquareToFourthWorker-releases'
$old = "$root\20261211-camden-nightly-preview-r2"
$new = "$root\20261213-camden-morning-guard"
$stage = 'C:\ProgramData\SquareToFourth\camden-morning-guard-20261213'
$tool = 'C:\ProgramData\SquareToFourth\camden-nightly-delivery-20261212\app\CamdenNightlyDelivery.dll'
$dll = 'squareservice.pipeline.fourth.com.dll'
$exe = 'squareservice.pipeline.fourth.com.exe'
$domain = 'domain.pipeline.fourth.com.dll'
$digest = '0264AACE22082DB572B09AA78EC4B01331689FAE2C2B30325C41159D6AFE8D71'
$preview = "$stage\camden-dec08-read-only.csv"
function Need([bool]$ok,[string]$msg){ if(!$ok){throw $msg} }
function Hash($f){ (Get-FileHash -LiteralPath $f).Hash }
function Worker{ Get-CimInstance Win32_Service -Filter "Name='SquareToFourthWorker'" }
function Running($path){
    $s=Worker
    Need ($s.State -eq 'Running' -and $s.StartName -eq 'LocalSystem' -and $s.StartMode -eq 'Auto' -and
        $s.PathName -ceq "$path\$exe" -and (Get-Process -Id $s.ProcessId).Path -ceq $s.PathName) 'Worker path/state mismatch.'
}
function CheckRoute {
    $result = & dotnet $tool --check-camden
    Need ($LASTEXITCODE -eq 0 -and ($result|ConvertFrom-Json).Enabled) 'Camden route or original receipt changed.'
}
function Scalar($sql) {
    $c = $db.CreateCommand()
    try { $c.CommandText=$sql; $c.CommandTimeout=10; return $c.ExecuteScalar() } finally { $c.Dispose() }
}
function SwitchTo($path) {
    if((Worker).State -ne 'Stopped') {
        Stop-Service -Name $service
        (Get-Service $service).WaitForStatus('Stopped',[TimeSpan]::FromSeconds(30))
    }
    & sc.exe config $service 'binPath=' "$path\$exe" | Out-Null
    Need ($LASTEXITCODE -eq 0 -and (Worker).PathName -ceq "$path\$exe") 'Service path change failed.'
    Start-Service -Name $service
    (Get-Service $service).WaitForStatus('Running',[TimeSpan]::FromSeconds(25))
    Running $path
}

Running $old
Need ((Hash "$old\$dll") -ceq '637E77D0C4DDBE61613047A7A8DB408BD033D2854BDCF8BBA5A4225DA0C7AFE3' -and
      (Hash "$old\$domain") -ceq '762D35923E9F2F137DA4E80F06B34BBE3437C336E665AB5BC886D77065EAB974' -and
      (Hash "$old\appsettings.Local.json") -ceq '5783B1D504B8725428186965262B73297FAAC3AC4D6A6EBE849832247C9B3E0B' -and
      (Hash "$old\appsettings.json") -ceq 'DCED0ADC02A22D51480DB7EBF638969E92DC25F9D3C417EB77F4F9AE8BCA8F6E' -and
      (Hash "$stage\$dll") -ceq $CandidateSha) 'Pinned release or settings changed.'
$local=Get-Content "$old\appsettings.Local.json" -Raw|ConvertFrom-Json
$sales=$local.SquareToFourthSales
Need ($sales.ScheduleEnabled -and $sales.UploadToFourth -and !$sales.RunOnStartup -and
    $sales.CronExpression -ceq '0 30 4 * * ?' -and $sales.StoreTradingDayCutovers.'3' -ceq '04:00' -and
    $sales.NightlyPilot.BrandId -eq 5 -and $sales.NightlyPilot.StoreIntegrationId -eq 3 -and
    $sales.NightlyPilot.FirstTradingDate -eq '2026-12-09' -and $sales.NightlyPilot.SquareLocationId -ceq 'L5G96FAQ3PSC1' -and
    $local.PipelineAlerts.Enabled -and $local.PipelineAlerts.ToAddress -eq 'nadavdrewe@gmail.com') 'Camden scope mismatch.'
$raw=[IO.File]::ReadAllText("$old\appsettings.json")
Need ([regex]::Matches($raw, [regex]::Escape('"0 0 11 * * ?"')).Count -eq 1) 'Unexpected base cron.'
$baseNew=$raw.Replace('"0 0 11 * * ?"','"0 30 4 * * ?"')
Import-Module WebAdministration
$portal=(Get-Website -Name 'SquareToFourth').PhysicalPath
$pool=(Get-WebConfiguration -PSPath 'MACHINE/WEBROOT/APPHOST' -Filter "system.applicationHost/applicationPools/add[@name='SquareToFourth']/environmentVariables").Collection
foreach($e in $pool) {
    if ($e.name -match '^SquareOAuthStorage__(?:ActiveKey|Key_[A-Za-z0-9_]+)$') {
        [Environment]::SetEnvironmentVariable([string]$e.name,[string]$e.value,'Process')
    }
}
$env:ConnectionStrings__FourthSalesPipelineContext=($raw|ConvertFrom-Json).ConnectionStrings.FourthSalesPipelineContext
CheckRoute
if($Action -eq 'Stage'){
    Need (!(Test-Path -LiteralPath $new) -and !(Test-Path -LiteralPath $preview)) 'Staging target exists.'
    Need ((Get-PSDrive C).Free -gt 1GB) 'Insufficient space for side-by-side release.'
    & robocopy.exe $old $new /E /XJ /COPY:DATS /DCOPY:DAT /XF *.previous /R:1 /W:1 /NFL /NDL /NJH /NJS | Out-Null
    Need ($LASTEXITCODE -lt 8) 'Could not stage worker.'
    Copy-Item -LiteralPath "$stage\$dll" -Destination "$new\$dll" -Force
    [IO.File]::WriteAllText("$new\appsettings.json",$baseNew,[Text.UTF8Encoding]::new($false))
}
$files=@(Get-ChildItem -LiteralPath $old -Recurse -File -Force | Where-Object {$_.Extension -ne '.previous'})
Need ($files.Count -eq @(Get-ChildItem -LiteralPath $new -Recurse -File -Force).Count) 'Release file count mismatch.'
foreach($f in $files) {
    $rel=$f.FullName.Substring($old.Length+1)
    if ($rel -notin @($dll,'appsettings.json')) {
        Need ((Hash $f.FullName) -ceq (Hash "$new\$rel")) "Unexpected dependency change: $rel"
    }
}
Need ((Hash "$new\$dll") -ceq $CandidateSha -and [IO.File]::ReadAllText("$new\appsettings.json") -ceq $baseNew) 'Candidate mismatch.'
if($Action -eq 'Stage'){
    $data = & "$new\$exe" --preview-pos-sales 5 3 Production 2026-12-08 04:00 $preview
    Need ($LASTEXITCODE -eq 0) 'Read-only worker preview failed.'
    $proof = $data | ConvertFrom-Json
    Need ($proof.Rows -eq 52 -and $proof.Groups.UnclassifiedRows -eq 0 -and !$proof.TenderIssues -and
          !$proof.DetailIssues -and !$proof.Holds -and $proof.PayloadSha256 -ceq $digest -and (Hash $preview) -ceq $digest) 'Preview differs from live receipt.'
    Running $old
    [pscustomobject]@{Staged=$true;Compared=$files.Count;Rows=$proof.Rows;ExactHash=$digest;Holds=0;GatewayRequests=0}|ConvertTo-Json -Compress
    return
}
Need ((Hash $preview) -ceq $digest) 'Staged live preview is missing or changed.'
$uk = [TimeZoneInfo]::ConvertTimeBySystemTimeZoneId([DateTime]::UtcNow,'GMT Standard Time')
Need ($uk.ToString('yyyy-MM-dd') -eq '2026-12-13' -and $uk.Hour -ge 20) 'New approval window required.'
$db=[System.Data.SqlClient.SqlConnection]::new($env:ConnectionStrings__FourthSalesPipelineContext)
try {
    $db.Open()
    $lastLog=[long](Scalar "SELECT MAX(Id) FROM dbo.Log")
    $lastRun=[long](Scalar "SELECT MAX(Id) FROM dbo.PipelineRunRecords WHERE DataType='SalesCsv'")
    $claims='SELECT COUNT(*) FROM dbo.PosSalesSubmissions WHERE BrandId=5 AND StoreIntegrationId=3'
    Need ((Scalar $claims) -eq 1) 'Unexpected Camden dispatch history.'
    Running $old
    try {
        SwitchTo $new
        $ok=$false
        for($i=0;$i -lt 30;$i++) {
            Start-Sleep -Seconds 2
            $scheduled = Scalar "SELECT COUNT(*) FROM dbo.Log WHERE Id>$lastLog AND Message LIKE 'Scheduled %PushNightlyDataToSquareUSTimeZoneJob%Europe/London%2026-12-14T04:30:00%False%'"
            $monitored = Scalar "SELECT COUNT(*) FROM dbo.Log WHERE Id>$lastLog AND Message LIKE 'Nightly pilot monitor brand 5 store 3:%2026-12-12%unresolved 0%'"
            $started = Scalar "SELECT COUNT(*) FROM dbo.Log WHERE Id>$lastLog AND Message LIKE 'Scheduler DefaultQuartzScheduler%started.%'"
            if ($scheduled -eq 1 -and $monitored -eq 1 -and $started -eq 1) { $ok=$true; break }
        }
        Need $ok 'Live schedule/monitor log confirmation missing.'
        Need ((Scalar "SELECT COUNT(*) FROM dbo.Log WHERE Id>$lastLog AND [Level] IN ('Error','Fatal')") -eq 0) 'Startup errors logged.'
        Need ((Scalar $claims) -eq 1 -and (Scalar "SELECT MAX(Id) FROM dbo.PipelineRunRecords WHERE DataType='SalesCsv'") -eq $lastRun) 'Unexpected startup sales activity.'
        CheckRoute
        Running $new
        Need ((Get-Website -Name 'SquareToFourth').PhysicalPath -ceq $portal -and (Get-Website -Name 'SquareToFourth').State -eq 'Started') 'Portal changed.'
        [pscustomobject]@{Release=$new;Pid=(Worker).ProcessId;WorkerSha=$CandidateSha;Scope='B Bagel Camden';NextUtc='2026-12-14T04:30:00Z';Unresolved=0;StartupSalesRuns=0;CamdenReceipts=1;LogAfter=$lastLog}|ConvertTo-Json -Compress
    } catch {
        SwitchTo $old
        throw
    }
} finally { $db.Dispose() }
