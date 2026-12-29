param([Parameter(Mandatory)][ValidatePattern('^[A-F0-9]{64}$')][string]$WorkerSha)
$ErrorActionPreference='Stop'
$ProgressPreference='SilentlyContinue'
$service='SquareToFourthWorker'
$source='C:\Services\SquareToFourthWorker-releases\20261210-sales-alerts'
$target='C:\Services\SquareToFourthWorker-releases\20261211-camden-nightly-preview-r2'
$portal='C:\inetpub\wwwroot\SquareToFourth-releases\20261210-catalog-history'
$exe='squareservice.pipeline.fourth.com.exe'
$dll='squareservice.pipeline.fourth.com.dll'
$settings='appsettings.Local.json'
$baselineSha='F3C424C017D9F5C33BF7C44CBFDF61BC61165F3BA268D0BC4274FAF970E24402'
$oldDomainSha='762D35923E9F2F137DA4E80F06B34BBE3437C336E665AB5BC886D77065EAB974'
$candidate=Join-Path $PSScriptRoot $dll
$location='L5G96FAQ3PSC1'
$previewFloor='2026-12-09' # Not an agreed cutover: this rollout cannot enable delivery.
$cron='0 30 4 * * ?'

function Require([bool]$passed,[string]$message){if(!$passed){throw $message}}
function Hash([string]$path){(Get-FileHash -LiteralPath $path).Hash}
function Worker{Get-CimInstance Win32_Service -Filter "Name='SquareToFourthWorker'"}
function Check-Worker([string]$root,[string]$sha){
    $s=Worker
    Require ($s.State -eq 'Running' -and $s.StartMode -eq 'Auto' -and $s.StartName -eq 'LocalSystem' -and
        $s.PathName -eq "$root\$exe" -and (Get-Process -Id $s.ProcessId).Path -eq "$root\$exe" -and
        (Hash "$root\$dll") -eq $sha -and (Hash "$root\domain.pipeline.fourth.com.dll") -eq $oldDomainSha) 'Unexpected running worker.'
}
function Check-Portal{
    $site=Get-Website -Name SquareToFourth
    Require ($site.State -eq 'Started' -and $site.PhysicalPath -eq $portal) 'The production portal changed during rollout.'
}
function Stop-Worker{
    if((Worker).State -ne 'Stopped'){
        Stop-Service -Name $service
        (Get-Service -Name $service).WaitForStatus('Stopped',[TimeSpan]::FromSeconds(30))
    }
}
function Use-Worker([string]$root){
    & sc.exe config $service 'binPath=' "$root\$exe" | Out-Null
    Require ($LASTEXITCODE -eq 0 -and (Worker).PathName -eq "$root\$exe") 'Could not set worker service path.'
    Start-Service -Name $service
    (Get-Service -Name $service).WaitForStatus('Running',[TimeSpan]::FromSeconds(30))
}
function Manifest([string]$root){
    $entries=@{}
    $hasher=[Security.Cryptography.SHA256]::Create()
    try{
        foreach($file in Get-ChildItem -LiteralPath $root -File -Recurse -Force){
            $stream=[IO.File]::OpenRead($file.FullName)
            try{$entries[$file.FullName.Substring($root.Length+1)]=[BitConverter]::ToString($hasher.ComputeHash($stream)).Replace('-','')}
            finally{$stream.Dispose()}
        }
    }finally{$hasher.Dispose()}
    return $entries
}
function Read-Rows([string]$sql){
    $cmd=$db.CreateCommand()
    $cmd.CommandTimeout=8
    $cmd.CommandText=$sql
    $reader=$cmd.ExecuteReader()
    try{
        while($reader.Read()){
            $row=[ordered]@{}
            for($i=0;$i -lt $reader.FieldCount;$i++){
                $value=$reader.GetValue($i)
                $row[$reader.GetName($i)]=if($value -is [DBNull]){$null}else{$value}
            }
            [pscustomobject]$row
        }
    }finally{$reader.Close();$cmd.Dispose()}
}
function Read-Receipt{
    $rows=@(Read-Rows "SELECT Id, TradingDate, Status, HttpStatusCode, PayloadSha256 FROM dbo.PosSalesSubmissions WHERE BrandId=5 AND StoreIntegrationId=3 ORDER BY Id")
    Require ($rows.Count -eq 1 -and $rows[0].Id -eq 1 -and $rows[0].TradingDate.ToString('yyyy-MM-dd') -eq '2026-12-08' -and
        $rows[0].Status -eq 'FileReceived' -and $rows[0].HttpStatusCode -eq 200 -and
        $rows[0].PayloadSha256 -eq '0264AACE22082DB572B09AA78EC4B01331689FAE2C2B30325C41159D6AFE8D71') 'Unexpected Camden receipt history.'
    return ($rows | ConvertTo-Json -Compress)
}
function Check-DeliveryOff{
    $route=Read-Rows "SELECT COUNT(*) AS Enabled FROM dbo.PosGatewayConnections WHERE Enabled=1"
    Require ($route.Enabled -eq 0) 'A Fourth route is enabled. This is a generate-only rollout.'
}
function Check-PreviewConfig([bool]$startup){
    $actual=(Get-Content -LiteralPath "$target\$settings" -Raw | ConvertFrom-Json).SquareToFourthSales
    $scope=$actual.NightlyPilot
    Require ($actual.CronExpression -ceq $cron -and $actual.ScheduleEnabled -eq $true -and $actual.UploadToFourth -eq $false -and $actual.RunOnStartup -eq $startup -and
        $scope.BrandId -eq 5 -and $scope.StoreIntegrationId -eq 3 -and $scope.SquareLocationId -ceq $location -and
        [string]$scope.FirstTradingDate -eq $previewFloor -and [string]$actual.StoreTradingDayCutovers.'3' -eq '04:00') 'Camden-only preview config mismatch.'
}
function Write-PreviewConfig([bool]$startup){
    $cfg.SquareToFourthSales.RunOnStartup=$startup
    if(Test-Path -LiteralPath "$target\$settings.next"){throw 'Unexpected staged settings file.'}
    [IO.File]::WriteAllText("$target\$settings.next",($cfg|ConvertTo-Json -Depth 90),[Text.UTF8Encoding]::new($false))
    $replaced=Join-Path $PSScriptRoot ('camden-nightly-config-replaced-'+[guid]::NewGuid().ToString('N')+'.json')
    [IO.File]::Replace("$target\$settings.next","$target\$settings",$replaced)
    Check-PreviewConfig $startup
}

Import-Module WebAdministration
Check-Worker $source $baselineSha
Check-Portal
Require ((Hash $candidate) -eq $WorkerSha -and $WorkerSha -ne $baselineSha) 'Candidate assembly hash mismatch.'
Require ((Get-PSDrive C).Free -gt 1200MB -and !(Test-Path -LiteralPath $target)) 'Staging path or disk-space check failed.'
Require ((Get-Item -LiteralPath $source).FullName -eq $source -and
    !((Get-Item -LiteralPath $source).Attributes -band [IO.FileAttributes]::ReparsePoint) -and
    !(Get-ChildItem -LiteralPath $source -Recurse -Force -Attributes ReparsePoint | Select-Object -First 1)) 'Unexpected release path.'
$envOverride=(Get-ItemProperty -LiteralPath "HKLM:\SYSTEM\CurrentControlSet\Services\$service" -Name Environment -ErrorAction SilentlyContinue).Environment
Require (!($envOverride | Where-Object {$_ -match '^SquareToFourthSales__'}) -and
    !([Environment]::GetEnvironmentVariables('Machine').Keys | Where-Object {$_ -match '^SquareToFourthSales__'})) 'Unexpected sales environment overrides.'
$base=Get-Content -LiteralPath "$source\appsettings.json" -Raw | ConvertFrom-Json
$cfg=Get-Content -LiteralPath "$source\$settings" -Raw | ConvertFrom-Json
# Only the archived release's base setting was 11:00. The new local setting is mandatory.
Require ($base.SquareToFourthSales.CronExpression -in @('0 0 11 * * ?', $cron) -and $cfg.SquareToFourthSales.UploadToFourth -eq $false -and
    $cfg.SquareToFourthSales.ScheduleEnabled -eq $false -and $cfg.SquareToFourthSales.RunOnStartup -eq $false -and
    !$cfg.SquareToFourthSales.NightlyPilot -and !$cfg.SquareToFourthSales.StoreTradingDayCutovers) 'Unexpected baseline scheduler configuration.'
$db=[System.Data.SqlClient.SqlConnection]::new($base.ConnectionStrings.FourthSalesPipelineContext)
$db.Open()
try{
    Check-DeliveryOff
    $receiptBefore=Read-Receipt
    $map=@(Read-Rows "SELECT SC.LocationId FROM dbo.SquareStoreConfigs SC JOIN dbo.StoreIntegrations SI ON SI.Id=SC.StoreIntegrationId JOIN dbo.Stores ST ON ST.Id=SI.StoreId JOIN dbo.Brands B ON B.Id=ST.BrandId JOIN dbo.FourthSalesApiStoreConfig FS ON FS.StoreIntegrationId=SI.Id WHERE SC.Active=1 AND SI.Active=1 AND ST.Active=1 AND B.Active=1 AND B.Id=5 AND SI.Id=3 AND B.Name='B Bagel' AND ST.Name='Camden' AND FS.Active=1 AND FS.MappingsConfirmed=1 AND FS.SiteLocationCode='CAMDEN' AND FS.RevenueCenter='CAMDEN'")
    Require ($map.Count -eq 1 -and $map[0].LocationId -ceq $location) 'B Bagel Camden mapping changed.'
    $eventBase=(Read-Rows 'SELECT ISNULL(MAX(Id),0) AS MaxId FROM dbo.PipelineEventLogs').MaxId
    $runBase=(Read-Rows 'SELECT ISNULL(MAX(Id),0) AS MaxId FROM dbo.PipelineRunRecords').MaxId
    $from=(Get-Date).ToUniversalTime()
    $zone=[TimeZoneInfo]::FindSystemTimeZoneById('GMT Standard Time')
    $local=[TimeZoneInfo]::ConvertTimeFromUtc($from,$zone)
    $day=($local.Date.AddDays($(if($local.TimeOfDay.TotalHours -lt 4){-2}else{-1}))).ToString('yyyy-MM-dd')

    & robocopy.exe $source $target /E /COPY:DATS /DCOPY:DAT /MT:12 /R:1 /W:1 /XJ /NP /NFL /NDL /NJH /NJS | Out-Null
    Require ($LASTEXITCODE -lt 8) 'Could not stage worker files.'
    Copy-Item -LiteralPath $candidate -Destination "$target\$dll" -Force
    $cfg.SquareToFourthSales.ScheduleEnabled=$true
    $cfg.SquareToFourthSales | Add-Member -NotePropertyName CronExpression -NotePropertyValue $cron -Force
    $cfg.SquareToFourthSales | Add-Member -NotePropertyName NightlyPilot -NotePropertyValue ([pscustomobject]@{
        BrandId=5;StoreIntegrationId=3;SquareLocationId=$location;FirstTradingDate=$previewFloor})
    $cfg.SquareToFourthSales | Add-Member -NotePropertyName StoreTradingDayCutovers -NotePropertyValue ([pscustomobject]@{'3'='04:00'})
    Write-PreviewConfig $true
    $old=Manifest $source
    $new=Manifest $target
    $changes=@($old.Keys | Where-Object{!$new.ContainsKey($_) -or $old[$_] -ne $new[$_]})
    Require ($old.Count -eq $new.Count -and $changes.Count -eq 2 -and $dll -in $changes -and $settings -in $changes) 'Unrelated release files changed.'
    Check-Worker $source $baselineSha
    Check-DeliveryOff
    Check-Portal

    try{
        Stop-Worker
        Use-Worker $target
        Check-Worker $target $WorkerSha
        # The commissioned start has already queued its one scoped run. Future starts must not queue one.
        $finished=@()
        for($i=0;$i -lt 24;$i++){
            $finished=@(Read-Rows "SELECT TOP (1) Id, CorrelationId, Status FROM dbo.PipelineEventLogs WHERE Id>$eventBase AND Stage='Job' AND DataType='SquareToFourth' AND EventType IN ('Completed','Failed') ORDER BY Id DESC")
            if($finished.Count){break}
            Start-Sleep -Seconds 2
        }
        Write-PreviewConfig $false
        Require ($finished.Count -eq 1 -and $finished[0].Status -eq 'Succeeded' -and $finished[0].CorrelationId -match '^[a-f0-9]{32}$') 'The scoped job did not finish successfully.'
        $corr=$finished[0].CorrelationId
        $events=@(Read-Rows "SELECT BrandId, StoreIntegrationId, Stage, EventType, Status, ItemCount, DetailsJson FROM dbo.PipelineEventLogs WHERE Id>$eventBase AND CorrelationId='$corr' ORDER BY Id")
        Require (!($events | Where-Object {($_.BrandId -and $_.BrandId -ne 5) -or ($_.StoreIntegrationId -and $_.StoreIntegrationId -ne 3) -or $_.Status -eq 'Failed' -or $_.Stage -eq 'FourthUpload'})) 'Worker reported a scope, job, or upload error.'
        Require (@($events | Where-Object {$_.EventType -eq 'BrandsLoaded' -and $_.ItemCount -eq 1}).Count -eq 1 -and
            @($events | Where-Object {$_.EventType -eq 'StoreIntegrationsLoaded' -and $_.ItemCount -eq 1}).Count -eq 1) 'Worker did not select exactly one brand and one store.'
        $read=@($events | Where-Object {$_.EventType -eq 'OrdersPaymentsRefundsRead' -and $_.BrandId -eq 5 -and $_.StoreIntegrationId -eq 3})
        $run=@(Read-Rows "SELECT Id, Status, [RowCount], TransactionDate, PeriodStartUtc, PeriodEndUtc FROM dbo.PipelineRunRecords WHERE Id>$runBase AND DataType='SalesCsv' AND BrandId=5 AND StoreIntegrationId=3 ORDER BY Id")
        Require ($read.Count -eq 1 -and $read[0].Status -in @('Complete','OrderEmpty') -and $run.Count -eq 1 -and
            $run[0].Status -in @('SkippedNoData','SkippedNoRows','Generated','Preview') -and
            $run[0].TransactionDate.ToString('yyyy-MM-dd') -eq $day) 'Expected Camden-only closed-day read evidence was not found.'
        Check-DeliveryOff
        Require ((Read-Receipt) -ceq $receiptBefore) 'The original Fourth receipt changed.'
        Check-Worker $target $WorkerSha
        Check-Portal
        $counts=$read[0].DetailsJson|ConvertFrom-Json
        [pscustomobject]@{Release=$target; WorkerDllSha256=$WorkerSha; FilesCompared=$old.Count; ChangedFiles=$changes;
            ScheduleEnabled=$true; UploadToFourth=$false; RunOnStartup=$false; Cron=$cron; TimeZone='Europe/London';
            Brand='B Bagel'; Store='Camden'; ScopedBrands=1; ScopedStores=1; TradingDate=$day; RunId=$run[0].Id;
            Status=$run[0].Status; SquareOrders=$counts.completedOrders; CsvRows=$run[0].RowCount;
            OriginalReceipt=1; FourthRequests=0; PortalChanged=$false}|ConvertTo-Json -Depth 4 -Compress
    }catch{
        $reason=$_.Exception.Message
        try{Stop-Worker; Use-Worker $source; Check-Worker $source $baselineSha; Check-DeliveryOff; Check-Portal}
        catch{throw 'Camden preview rollout failed and worker rollback requires attention.'}
        throw "Camden preview rollout was rolled back: $reason"
    }
}finally{$db.Dispose()}
