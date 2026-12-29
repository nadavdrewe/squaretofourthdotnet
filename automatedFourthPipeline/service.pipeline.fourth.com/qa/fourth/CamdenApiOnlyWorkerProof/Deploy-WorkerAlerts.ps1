param([Parameter(Mandatory)][ValidatePattern('^[A-F0-9]{64}$')][string]$WorkerSha,
      [Parameter(Mandatory)][ValidatePattern('^[A-F0-9]{64}$')][string]$GuardSha)
$ErrorActionPreference='Stop'
$ProgressPreference='SilentlyContinue'
$guardDir='C:\ProgramData\SquareToFourth\worker-api-only-20261210'
$guardFile=Join-Path $guardDir 'Deploy-ApiOnlyWorker.ps1'
$candidate=Join-Path $PSScriptRoot 'squareservice.pipeline.fourth.com.dll'
if ((Get-FileHash -LiteralPath $guardFile).Hash -ne $GuardSha) { throw 'Production guard wrapper was changed.' }
$guard=Get-Content -LiteralPath $guardFile -Raw
$split=[regex]::Match($guard,'(?m)^Check-Worker \$old \$oldSha').Index
if ($split -le 0) { throw 'Could not load the read-only checks.' }
$libSha='762D35923E9F2F137DA4E80F06B34BBE3437C336E665AB5BC886D77065EAB974'
. ([scriptblock]::Create($guard.Substring(0,$split).Replace('$PSScriptRoot',"'$guardDir'"))) -CandidateSha $libSha
$sourceRoot='C:\Services\SquareToFourthWorker-releases\20261210-api-only-sales'
$targetRoot='C:\Services\SquareToFourthWorker-releases\20261210-sales-alerts'
$workerDll='squareservice.pipeline.fourth.com.dll'
$localSettings='appsettings.Local.json'
$exe='squareservice.pipeline.fourth.com.exe'

function ConfirmWorker([string]$root,[string]$jobSha){
    $running=Worker
    Require ($running.State -eq 'Running' -and $running.PathName -eq "$root\$exe" -and
        (Get-Process -Id $running.ProcessId).Path -eq "$root\$exe") 'Unexpected running worker.'
    Require ((Hash "$root\$workerDll") -eq $jobSha -and (Hash "$root\domain.pipeline.fourth.com.dll") -eq $libSha) 'Unexpected loaded worker release.'
    Check-Switches $root
    Check-Portal
}
ConfirmWorker $sourceRoot $oldJobSha
Require ((Hash $candidate) -eq $WorkerSha -and $WorkerSha -ne $oldJobSha) 'Alert candidate checksum mismatch.'
Require ((Get-PSDrive C).Free -gt 1200MB -and !(Test-Path -LiteralPath $targetRoot)) 'The staging destination or disk space check failed.'
Require ((Get-Item -LiteralPath $sourceRoot).FullName -eq $sourceRoot -and
    !((Get-Item -LiteralPath $sourceRoot).Attributes -band [IO.FileAttributes]::ReparsePoint) -and
    !(Get-ChildItem -LiteralPath $sourceRoot -Recurse -Force -Attributes ReparsePoint | Select-Object -First 1)) 'Unexpected release target.'

$secrets=Join-Path $env:ProgramFiles 'SquareToFourth\WorkerSecrets'
$credentials=Join-Path $secrets 'gmail-alerts.dpapi'
Require ((Worker).StartName -eq 'LocalSystem' -and (Test-Path -LiteralPath $credentials -PathType Leaf)) 'Protected Gmail credential not ready.'
$allowed=@('S-1-5-18','S-1-5-32-544')
foreach ($path in (Split-Path $secrets),$secrets,$credentials) {
    $acl=Get-Acl -LiteralPath $path
    Require (!((Get-Item -LiteralPath $path).Attributes -band [IO.FileAttributes]::ReparsePoint) -and
        $acl.GetOwner([Security.Principal.SecurityIdentifier]).Value -in $allowed -and
        !($acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier]) | Where-Object {$_.IdentityReference.Value -notin $allowed})) 'Worker secrets ACL differs.'
}
Invoke-ReadOnlyProof $sourceRoot
& robocopy.exe $sourceRoot $targetRoot /E /COPY:DATS /DCOPY:DAT /MT:12 /R:1 /W:1 /XJ /NP /NFL /NDL /NJH /NJS | Out-Null
Require ($LASTEXITCODE -lt 8) 'Could not stage worker files.'
Copy-Item -LiteralPath $candidate -Destination "$targetRoot\$workerDll" -Force
$path=Join-Path $targetRoot $localSettings
$config=Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
$existing=Get-Content -LiteralPath "$sourceRoot\$localSettings" -Raw | ConvertFrom-Json
Require (!$existing.PipelineAlerts.Enabled -and [string]::IsNullOrWhiteSpace($existing.PipelineAlerts.Smtp.Password)) 'Unexpected prior alert settings.'
$alerts=[pscustomobject]@{
    Enabled=$true;ToAddress='nadavdrewe@gmail.com';FromAddress='nadavdrewe@gmail.com';AlertOnZeroSales=$true
    Smtp=[pscustomobject]@{Host='smtp.gmail.com';Port=587;EnableSsl=$true;TimeoutSeconds=15;Username='nadavdrewe@gmail.com';Password='';UseDefaultCredentials=$false}
}
$config | Add-Member -NotePropertyName PipelineAlerts -NotePropertyValue $alerts -Force
[IO.File]::WriteAllText($path,($config|ConvertTo-Json -Depth 90),[Text.UTF8Encoding]::new($false))
$copy=Get-Content -LiteralPath $path -Raw|ConvertFrom-Json
$copy.PSObject.Properties.Remove('PipelineAlerts')
$existing.PSObject.Properties.Remove('PipelineAlerts')
Require (($copy|ConvertTo-Json -Depth 90 -Compress) -ceq ($existing|ConvertTo-Json -Depth 90 -Compress)) 'A non-alert setting changed.'
$before=Manifest $sourceRoot
$after=Manifest $targetRoot
$different=@($before.Keys | Where-Object{!$after.ContainsKey($_) -or $before[$_] -ne $after[$_]})
Require ($before.Count -eq $after.Count -and $different.Count -eq 2 -and $workerDll -in $different -and $localSettings -in $different) 'Unexpected release changes.'
Check-Switches $targetRoot

$probeId=[guid]::NewGuid()
$outbox=Join-Path $secrets 'AlertOutbox'
Write-Output 'Worker release staged; restarting only the worker with Fourth delivery disabled.'
try {
    ConfirmWorker $sourceRoot $oldJobSha
    Stop-Worker
    Set-WorkerPath $targetRoot
    Start-Worker
    ConfirmWorker $targetRoot $WorkerSha
    for($i=0;$i -lt 18 -and !(Test-Path -LiteralPath $outbox -PathType Container);$i++){Start-Sleep -Seconds 1}
    Require ((Test-Path -LiteralPath $outbox -PathType Container) -and !((Get-Item -LiteralPath $outbox).Attributes -band [IO.FileAttributes]::ReparsePoint)) 'Worker did not open its protected alert outbox.'
    $outboxAcl=Get-Acl -LiteralPath $outbox
    Require (!($outboxAcl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier]) |
        Where-Object {$_.IdentityReference.Value -notin $allowed})) 'Alert outbox permissions are too broad.'
    $probeKey=$probeId.ToString('N')
    $probe=[pscustomobject]@{Id=$probeId.ToString();Failures=0;NotBeforeUtc=[DateTimeOffset]::UtcNow.ToString('O')
        Alert=[pscustomobject]@{ Scope='Commissioning';BrandName='Worker';StoreName='Production'; DataType='Email';
          Status='Alert rollout test';CorrelationId=$probeKey;Summary='The production worker sent this test from its alert queue. No Square or Fourth sales were changed.' }}
    $pending=Join-Path $outbox "$probeKey.pending"
    $sent=Join-Path $outbox "$probeKey.sent"
    $tmp=Join-Path $outbox "$probeKey.commissioning"
    [IO.File]::WriteAllText($tmp,($probe|ConvertTo-Json -Compress -Depth 8),[Text.UTF8Encoding]::new($false))
    [IO.File]::Move($tmp,$pending)
    for($i=0;$i -lt 27 -and (!(Test-Path -LiteralPath $sent) -or (Test-Path -LiteralPath $pending));$i++){Start-Sleep -Seconds 1}
    Require ((Test-Path -LiteralPath $sent) -and !(Test-Path -LiteralPath $pending) -and
        (Get-Content -LiteralPath $sent -Raw).Trim() -eq 'Accepted by SMTP') 'Live worker did not record SMTP acceptance of the test alert.'
    ConfirmWorker $targetRoot $WorkerSha
    Invoke-ReadOnlyProof $targetRoot
    ConfirmWorker $targetRoot $WorkerSha
    [pscustomobject]@{ Worker=$targetRoot; Pid=(Worker).ProcessId; WorkerDllSha256=$WorkerSha; AlertsEnabled=$true
        GmailAcceptedWorkerAlert=$true; CommissioningId=$probeKey; OnlyReleaseFilesChanged=$different
        FourthRequests=0; NightlyDeliveryEnabled=$false; PortalChanged=$false }|ConvertTo-Json -Compress
} catch {
    $reason=$_.Exception.Message
    try {
        Stop-Worker
        Set-WorkerPath $sourceRoot
        Start-Worker
        ConfirmWorker $sourceRoot $oldJobSha
    } catch { throw 'Alert rollout failed and the worker rollback requires attention.' }
    throw "Alert rollout was rolled back: $reason"
}
