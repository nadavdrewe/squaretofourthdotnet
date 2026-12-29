param([Parameter(Mandatory)][ValidatePattern('^[A-F0-9]{64}$')][string]$CandidateSha)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$service = 'SquareToFourthWorker'
$old = 'C:\Services\SquareToFourthWorker-releases\20261210-catalog-history'
$new = 'C:\Services\SquareToFourthWorker-releases\20261210-api-only-sales'
$portal = 'C:\inetpub\wwwroot\SquareToFourth-releases\20261210-catalog-history'
$appcmd = "$env:windir\System32\inetsrv\appcmd.exe"
$exe = 'squareservice.pipeline.fourth.com.exe'
$domain = 'domain.pipeline.fourth.com.dll'
$oldSha = '18D056763348A53142263E27C3924F5CA7B540F0CC3C448423199A66657B4B9B'
$oldJobSha = '8D162AF842F016679197E09C99C2BE53888944DF6FDB744BB7B12C5D9DD5AF6B'
$portalSha = 'C26DAB453725449F5219D9A53D7E9D0CE46D2ADD196359EF9C60DE57E8092BD8'
$proof = Join-Path $PSScriptRoot 'proof'

function Require([bool]$ok, [string]$message) { if (!$ok) { throw $message } }
function Hash([string]$file) { (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash }
function Worker { Get-CimInstance Win32_Service -Filter "Name='SquareToFourthWorker'" }
function Check-Portal {
    Require ((& $appcmd list vdir 'SquareToFourth/' /text:physicalPath).Trim() -eq $portal -and
        (Hash "$portal\$domain") -eq $portalSha) 'Portal application differs from the baseline.'
}
function Check-Worker([string]$root, [string]$sha) {
    $s = Worker
    Require ($s.State -eq 'Running' -and $s.PathName -eq "$root\$exe" -and
        (Get-Process -Id $s.ProcessId).Path -eq "$root\$exe") 'Worker is not running the expected release.'
    Require ((Hash "$root\$domain") -eq $sha -and (Hash "$root\squareservice.pipeline.fourth.com.dll") -eq $oldJobSha) 'Installed worker assembly hash differs.'
}
function WorkerSetting([string]$root, [string]$section, [string]$field) {
    $key = $section+'__'+$field
    $overrides = (Get-ItemProperty -LiteralPath "HKLM:\SYSTEM\CurrentControlSet\Services\$service" -Name Environment -ErrorAction SilentlyContinue).Environment
    $item = $overrides | Where-Object {$_ -like "$key=*"} | Select-Object -First 1
    if ($item) { return ($item -split '=',2)[1] }
    $machine = [Environment]::GetEnvironmentVariable($key,'Machine')
    if ($null -ne $machine) { return $machine }
    foreach ($filename in 'appsettings.Local.json','appsettings.Production.json','appsettings.json') {
        $path = Join-Path $root $filename
        if (Test-Path -LiteralPath $path) {
            $config = (Get-Content -LiteralPath $path -Raw | ConvertFrom-Json).$section
            if ($config -and $config.PSObject.Properties.Name -contains $field) { return $config.$field }
        }
    }
}
function Check-Switches([string]$root) {
    Require (([string](WorkerSetting $root 'SquareToFourthSales' 'UploadToFourth')) -eq 'False') 'Nightly upload is not off.'
    Require (([string](WorkerSetting $root 'SquareToFourthSales' 'RunOnStartup')) -eq 'False') 'Run-on-startup is not off.'
}
function Manifest([string]$root) {
    $entries=@{}
    $hasher=[Security.Cryptography.SHA256]::Create()
    try {
        foreach ($file in Get-ChildItem -LiteralPath $root -File -Recurse -Force) {
            $stream=[IO.File]::OpenRead($file.FullName)
            try {$entries[$file.FullName.Substring($root.Length+1)]=[BitConverter]::ToString($hasher.ComputeHash($stream)).Replace('-','')}
            finally {$stream.Dispose()}
        }
    } finally {$hasher.Dispose()}
    return $entries
}
function Set-WorkerPath([string]$root) {
    & sc.exe config $service 'binPath=' "$root\$exe" | Out-Null
    Require ($LASTEXITCODE -eq 0 -and (Worker).PathName -eq "$root\$exe") 'Worker service path update failed.'
}
function Stop-Worker {
    if ((Worker).State -ne 'Stopped') {
        Stop-Service -Name $service
        (Get-Service -Name $service).WaitForStatus('Stopped',[TimeSpan]::FromSeconds(35))
    }
}
function Start-Worker {
    Start-Service -Name $service
    (Get-Service -Name $service).WaitForStatus('Running',[TimeSpan]::FromSeconds(35))
}
function Invoke-ReadOnlyProof([string]$workerRoot) {
    foreach ($file in $domain,'data.pipeline.fourth.com.dll','square.pipeline.fourth.com.dll','com.fourth.pipeline.pos.dll','shared.pipeline.fouth.com.dll') {
        Require ((Hash "$proof\$file") -eq (Hash "$workerRoot\$file")) 'Proof runner does not use the candidate release assemblies.'
    }
    $proofEnv = @{}
    $saved = @{}
    try {
        [xml]$iis = Get-Content -LiteralPath "$env:windir\System32\inetsrv\config\applicationHost.config" -Raw
        foreach ($entry in $iis.SelectSingleNode("//applicationPools/add[@name='SquareToFourth']").SelectNodes('./environmentVariables/add')) {
            if ($entry.name -match '^SquareOAuthStorage__(ActiveKey|Key_[A-Za-z0-9_]+)$') {
                $proofEnv[[string]$entry.name] = [string]$entry.value
            }
        }
        Require ($proofEnv.ContainsKey('SquareOAuthStorage__ActiveKey') -and
            $proofEnv.ContainsKey('SquareOAuthStorage__Key_'+$proofEnv['SquareOAuthStorage__ActiveKey'])) 'Proof key ring is not configured.'
        $proofEnv['ConnectionStrings__FourthSalesPipelineContext']=[string](WorkerSetting $workerRoot 'ConnectionStrings' 'FourthSalesPipelineContext')
        Require (![string]::IsNullOrWhiteSpace($proofEnv['ConnectionStrings__FourthSalesPipelineContext'])) 'Proof database connection is not configured.'
        foreach ($key in $proofEnv.Keys) {
            $saved[$key]=[Environment]::GetEnvironmentVariable($key,'Process')
            [Environment]::SetEnvironmentVariable($key,$proofEnv[$key],'Process')
        }
        & dotnet.exe "$proof\CamdenApiOnlyWorkerProof.dll" --read-only-camden-proof
        Require ($LASTEXITCODE -eq 0) 'Read-only live Camden proof did not pass.'
    } finally {
        foreach ($key in $saved.Keys) { [Environment]::SetEnvironmentVariable($key,$saved[$key],'Process') }
        $proofEnv.Clear()
    }
}

Check-Worker $old $oldSha
Check-Portal
Check-Switches $old
Require ((Get-PSDrive C).Free -gt 1200MB -and !(Test-Path -LiteralPath $new)) 'Candidate release path or disk-space check failed.'
Require ((Get-Item -LiteralPath $old).FullName -eq $old -and
    !((Get-Item -LiteralPath $old).Attributes -band [IO.FileAttributes]::ReparsePoint) -and
    !(Get-ChildItem -LiteralPath $old -Recurse -Force -Attributes ReparsePoint | Select-Object -First 1)) 'Unexpected release target.'
Require ((Hash "$proof\$domain") -eq $CandidateSha -and $CandidateSha -ne $oldSha) 'Candidate hash mismatch.'
& robocopy.exe $old $new /E /COPY:DATS /DCOPY:DAT /MT:12 /R:1 /W:1 /XJ /NP /NFL /NDL /NJH /NJS | Out-Null
Require ($LASTEXITCODE -lt 8) 'Candidate release could not be staged.'
Copy-Item -LiteralPath "$proof\$domain" -Destination "$new\$domain" -Force
$before=Manifest $old
$after=Manifest $new
$changed=@($before.Keys | Where-Object{!$after.ContainsKey($_) -or $before[$_] -ne $after[$_]})
Require ($before.Count -eq $after.Count -and $changed.Count -eq 1 -and
    $changed[0] -eq $domain -and $after[$domain] -eq $CandidateSha) 'Staged release has unexpected file differences.'
Check-Switches $new
Write-Output 'Staged release; verifying the candidate against live read-only evidence before restart.'
Invoke-ReadOnlyProof $new
Check-Worker $old $oldSha
Check-Switches $old
try {
    Stop-Worker
    Set-WorkerPath $new
    Start-Worker
    Check-Worker $new $CandidateSha
    Check-Switches $new
    Check-Portal
    Write-Output 'Worker is running the candidate; verifying again without enabling delivery.'
    Invoke-ReadOnlyProof $new
    Check-Worker $new $CandidateSha
    Check-Switches $new
    Check-Portal
    [pscustomobject]@{Worker=(Worker).PathName; PID=(Worker).ProcessId; CandidateSha=$CandidateSha;
        FilesCompared=$before.Count; ChangedFile=$domain; PortalChanged=$false; UploadToFourth=$false; RunOnStartup=$false}|ConvertTo-Json -Compress
} catch {
    $reason=$_.Exception.Message
    try {
        Stop-Worker
        Set-WorkerPath $old
        Start-Worker
        Check-Worker $old $oldSha
        Check-Switches $old
    } catch { throw 'Worker rollout failed and the rollback requires attention.' }
    throw "Worker rollout rolled back to the prior release: $reason"
}
