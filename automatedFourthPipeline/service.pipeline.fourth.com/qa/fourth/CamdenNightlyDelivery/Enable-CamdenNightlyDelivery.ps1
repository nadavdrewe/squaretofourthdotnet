$ErrorActionPreference='Stop'
$ProgressPreference='SilentlyContinue'
$service='SquareToFourthWorker'
$release='C:\Services\SquareToFourthWorker-releases\20261211-camden-nightly-preview-r2'
$jobSha='637E77D0C4DDBE61613047A7A8DB408BD033D2854BDCF8BBA5A4225DA0C7AFE3'
$domainSha='762D35923E9F2F137DA4E80F06B34BBE3437C336E665AB5BC886D77065EAB974'
$program=Join-Path $PSScriptRoot 'app\CamdenNightlyDelivery.dll'
$config=Join-Path $release 'appsettings.Local.json'
$exe=Join-Path $release 'squareservice.pipeline.fourth.com.exe'
$dotnet=(Get-Command dotnet.exe).Source

function Need([bool]$value,[string]$reason){if(!$value){throw $reason}}
function Worker{Get-CimInstance Win32_Service -Filter "Name='SquareToFourthWorker'"}
function Check-Worker{
    $s=Worker
    Need ($s.State -eq 'Running' -and $s.StartMode -eq 'Auto' -and $s.PathName -ceq $exe -and
        (Get-Process -Id $s.ProcessId).Path -ceq $exe) 'Unexpected production worker.'
}
function Check-Scope([bool]$live,[bool]$startup){
    $sales=(Get-Content -LiteralPath $config -Raw|ConvertFrom-Json).SquareToFourthSales
    $pilot=$sales.NightlyPilot
    Need ($sales.CronExpression -ceq '0 30 4 * * ?' -and $sales.ScheduleEnabled -eq $true -and $sales.UploadToFourth -eq $live -and $sales.RunOnStartup -eq $startup -and
        $pilot.BrandId -eq 5 -and $pilot.StoreIntegrationId -eq 3 -and $pilot.SquareLocationId -ceq 'L5G96FAQ3PSC1' -and
        $pilot.FirstTradingDate -eq '2026-12-09' -and $sales.StoreTradingDayCutovers.'3' -eq '04:00' -and
        [string]::IsNullOrWhiteSpace($sales.OverrideStartUtc) -and [string]::IsNullOrWhiteSpace($sales.OverrideEndUtc)) 'Camden scope, switches or trading day limits changed.'
}
function Write-Config([bool]$live,[bool]$startup){
    $settings.SquareToFourthSales.UploadToFourth=$live
    $settings.SquareToFourthSales.RunOnStartup=$startup
    $id=[guid]::NewGuid().ToString('N')
    $next=Join-Path $release "$id.settings.next"
    $backup=Join-Path $PSScriptRoot "$id.settings.previous"
    [IO.File]::WriteAllText($next,($settings|ConvertTo-Json -Depth 90),[Text.UTF8Encoding]::new($false))
    [IO.File]::Replace($next,$config,$backup)
    Check-Scope $live $startup
}
function Stop-Worker{
    if((Worker).State -ne 'Stopped'){
        Stop-Service -Name $service
        (Get-Service -Name $service).WaitForStatus('Stopped',[TimeSpan]::FromSeconds(25))
    }
}
function Start-Worker{
    Start-Service -Name $service
    (Get-Service -Name $service).WaitForStatus('Running',[TimeSpan]::FromSeconds(25))
}
function Route([string]$action){
    $result=& $dotnet $program $action
    Need ($LASTEXITCODE -eq 0) ('Camden route check failed for '+$action+'.')
    return $result
}
function Rows([string]$text){
    $cmd=$db.CreateCommand();$cmd.CommandTimeout=8;$cmd.CommandText=$text
    $r=$cmd.ExecuteReader()
    try{
        while($r.Read()){
            $values=[ordered]@{}
            for($i=0;$i -lt $r.FieldCount;$i++){
                $v=$r.GetValue($i)
                $values[$r.GetName($i)]=if($v -is [DateTime]){$v.ToString('s')}elseif($v -is [DBNull]){$null}else{$v}
            }
            [pscustomobject]$values
        }
    }finally{$r.Close();$cmd.Dispose()}
}

Check-Worker
Check-Scope $false $false
Need ((Get-FileHash -LiteralPath "$release\squareservice.pipeline.fourth.com.dll").Hash -ceq $jobSha -and
    (Get-FileHash -LiteralPath "$release\domain.pipeline.fourth.com.dll").Hash -ceq $domainSha) 'Installed worker differs from validated release.'
foreach($file in 'domain.pipeline.fourth.com.dll','data.pipeline.fourth.com.dll','com.fourth.pipeline.pos.dll','shared.pipeline.fouth.com.dll','square.pipeline.fourth.com.dll'){
    Need ((Get-FileHash -LiteralPath "$release\$file").Hash -ceq (Get-FileHash -LiteralPath "$PSScriptRoot\app\$file").Hash) 'Route helper references differ from installed worker dependencies.'
}
$base=Get-Content -LiteralPath "$release\appsettings.json" -Raw|ConvertFrom-Json
$settings=Get-Content -LiteralPath $config -Raw|ConvertFrom-Json
Need ($settings.SquareToFourthSales.CronExpression -ceq '0 30 4 * * ?' -and $settings.PipelineAlerts.Enabled) 'Unexpected worker schedule or alert settings.'
$envOverride=(Get-ItemProperty -LiteralPath "HKLM:\SYSTEM\CurrentControlSet\Services\$service" -Name Environment -ErrorAction SilentlyContinue).Environment
Need (!($envOverride | Where-Object {$_ -match '^SquareToFourthSales__'}) -and
    !([Environment]::GetEnvironmentVariables('Machine').Keys | Where-Object {$_ -match '^SquareToFourthSales__'})) 'Unexpected sales environment overrides.'
Import-Module WebAdministration
$variables=(Get-WebConfiguration -PSPath 'MACHINE/WEBROOT/APPHOST' -Filter "system.applicationHost/applicationPools/add[@name='SquareToFourth']/environmentVariables").Collection
foreach($e in $variables){
    if($e.name -match '^SquareOAuthStorage__(?:ActiveKey|Key_[A-Za-z0-9_]+)$'){
        [Environment]::SetEnvironmentVariable([string]$e.name,[string]$e.value,'Process')
    }
}
$env:ConnectionStrings__FourthSalesPipelineContext=$base.ConnectionStrings.FourthSalesPipelineContext
$db=[System.Data.SqlClient.SqlConnection]::new($env:ConnectionStrings__FourthSalesPipelineContext)
$db.Open()
try{
    $check=Route '--check-camden'|ConvertFrom-Json
    Need (!$check.Enabled -and $check.OriginalReceipt -eq 1) 'Camden must be disabled before enabling.'
    $receiptSql="SELECT Id, TradingDate, FileName, Status, PayloadSha256, OutcomeAtUtc FROM dbo.PosSalesSubmissions WHERE BrandId=5 AND StoreIntegrationId=3 AND TradingDate<='2026-12-08' ORDER BY Id"
    $receipt=@(Rows $receiptSql)|ConvertTo-Json -Compress
    $runBase=(Rows "SELECT ISNULL(MAX(Id),0) MaxId FROM dbo.PipelineRunRecords").MaxId
    $eventBase=(Rows "SELECT ISNULL(MAX(Id),0) MaxId FROM dbo.PipelineEventLogs").MaxId
    Need ($null -ne $runBase -and $null -ne $eventBase) 'Could not pin the previous run.'
    $phase='prepare worker and exact route'
    try{
        Stop-Worker
        $approval=Route '--enable-camden'|ConvertFrom-Json
        Need ($approval.Enabled -and $approval.OriginalReceipt -eq 1) 'Camden production route did not approve.'
        Write-Config $true $true
        Start-Worker
        Check-Worker
        $phase='verify the scoped post-activation run'
        $done=$null
        for($i=0;$i -lt 24;$i++){
            $done=Rows "SELECT TOP (1) CorrelationId, Status FROM dbo.PipelineEventLogs WHERE Id>$eventBase AND Stage='Job' AND DataType='SquareToFourth' AND EventType IN ('Completed','Failed') ORDER BY Id DESC"
            if($done){break}
            Start-Sleep -Seconds 2
        }
        Write-Config $true $false
        Need ($done.Status -eq 'Succeeded' -and $done.CorrelationId -match '^[a-f0-9]{32}$') 'Could not verify job completion.'
        $corr=$done.CorrelationId
        $events=@(Rows "SELECT BrandId, StoreIntegrationId, Stage, EventType, Status, ItemCount FROM dbo.PipelineEventLogs WHERE Id>$eventBase AND CorrelationId='$corr' ORDER BY Id")
        Need (!($events | Where-Object {($_.BrandId -and $_.BrandId -ne 5) -or ($_.StoreIntegrationId -and $_.StoreIntegrationId -ne 3) -or $_.Status -eq 'Failed'}) -and
            @($events | Where-Object {$_.EventType -eq 'BrandsLoaded' -and $_.ItemCount -eq 1}).Count -eq 1 -and
            @($events | Where-Object {$_.EventType -eq 'StoreIntegrationsLoaded' -and $_.ItemCount -eq 1}).Count -eq 1 -and
            @($events | Where-Object {$_.EventType -eq 'OrdersPaymentsRefundsRead' -and $_.StoreIntegrationId -eq 3 -and $_.Status -in @('OrderEmpty','Complete')}).Count -eq 1) 'Post-activation scope or Square read check failed.'
        $runs=@(Rows "SELECT Id, Status, TransactionDate, [RowCount] FROM dbo.PipelineRunRecords WHERE Id>$runBase AND DataType='SalesCsv' AND BrandId=5 AND StoreIntegrationId=3 ORDER BY Id")
        Need ($runs.Count -eq 1 -and $runs[0].TransactionDate -ge '2026-12-09' -and
            $runs[0].Status -in @('SkippedNoData','SkippedNoRows','FileReceived','Held')) 'Unexpected Camden run outcome; verify the ledger before any retry.'
        $current=Route '--check-camden'|ConvertFrom-Json
        Need ($current.Enabled -and $current.OriginalReceipt -eq 1 -and ((@(Rows $receiptSql)|ConvertTo-Json -Compress) -ceq $receipt)) 'The active route or historic receipt could not be verified.'
        Check-Worker
        Check-Scope $true $false
        [pscustomobject]@{Enabled=$true;DailyAtUk='04:30';Brand='B Bagel';Store='Camden';EarliestTradingDate='2026-12-09';
            ExistingReceipt=1;PostActivationRun=$runs[0];OnlyCamdenRoute=$true;RunOnStartup=$false}|ConvertTo-Json -Depth 4 -Compress
    }catch{
        $reason=$_.Exception.Message
        try{
            Stop-Worker
            Route '--rollback-camden'|Out-Null
            Write-Config $false $false
            Start-Worker
            Check-Worker
        }catch{throw "Activation failed during $phase; check the worker and Camden switch immediately."}
        throw "Camden delivery was rolled back during ${phase}: $reason"
    }
}finally{$db.Dispose()}
