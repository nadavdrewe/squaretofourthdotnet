param([switch]$Send, [switch]$Audit)
$ErrorActionPreference = 'Stop'
$web = 'C:\inetpub\wwwroot\SquareToFourth-releases\20261210-catalog-history'
$worker = 'C:\Services\SquareToFourthWorker-releases\20261210-catalog-history'
$service = 'SquareToFourthWorker'
$appcmd = "$env:windir\system32\inetsrv\appcmd.exe"
$saved = @{}
$phase = 'Verify installed release'
try {
    $actual = (& $appcmd list vdir 'SquareToFourth/' /text:physicalPath).Trim()
    if ($actual -ne $web -or (Get-CimInstance Win32_Service -Filter "Name='$service'").PathName.Trim('"') -ne "$worker\squareservice.pipeline.fourth.com.exe") {
        throw 'Wrong release.'
    }
    foreach ($library in 'data.pipeline.fourth.com.dll','domain.pipeline.fourth.com.dll','com.fourth.pipeline.pos.dll','square.pipeline.fourth.com.dll') {
        if ((Get-FileHash -LiteralPath "$PSScriptRoot\$library").Hash -ne (Get-FileHash -LiteralPath "$web\$library").Hash) { throw 'Release assembly differs.' }
    }
    $phase = 'Verify nightly delivery is off'
    $items = (Get-ItemProperty -LiteralPath "HKLM:\SYSTEM\CurrentControlSet\Services\$service" -Name Environment -ErrorAction SilentlyContinue).Environment
    function WorkerSetting([string]$section, [string]$field) {
        $key = $section + '__' + $field
        $override = $items | Where-Object { $_ -like "$key=*" } | Select-Object -First 1
        if ($override) { return ($override -split '=',2)[1] }
        $machine = [Environment]::GetEnvironmentVariable($key,'Machine')
        if ($null -ne $machine) { return $machine }
        foreach ($file in 'appsettings.Local.json','appsettings.Production.json','appsettings.json') {
            $path = Join-Path $worker $file
            if (Test-Path -LiteralPath $path) {
                $settings = (Get-Content -LiteralPath $path -Raw | ConvertFrom-Json).$section
                if ($settings -and $settings.PSObject.Properties.Name -contains $field) { return $settings.$field }
            }
        }
    }
    if (([string](WorkerSetting SquareToFourthSales UploadToFourth)) -ne 'False' -or
        ([string](WorkerSetting SquareToFourthSales RunOnStartup)) -ne 'False') { throw 'Worker delivery settings have changed.' }
    $phase = 'Load credentials only into the child process'
    [xml]$iis = Get-Content -LiteralPath "$env:windir\System32\inetsrv\config\applicationHost.config" -Raw
    $runEnv = @{}
    foreach ($entry in $iis.SelectSingleNode("//applicationPools/add[@name='SquareToFourth']").SelectNodes('./environmentVariables/add')) {
        if ($entry.name -match '^SquareOAuthStorage__(ActiveKey|Key_[A-Za-z0-9_]+)$') {
            $runEnv[[string]$entry.name] = [string]$entry.value
        }
    }
    if (!$runEnv.ContainsKey('SquareOAuthStorage__ActiveKey') -or !$runEnv.ContainsKey('SquareOAuthStorage__Key_' + $runEnv['SquareOAuthStorage__ActiveKey'])) { throw 'Key ring unavailable.' }
    $runEnv['ConnectionStrings__FourthSalesPipelineContext'] = [string](WorkerSetting ConnectionStrings FourthSalesPipelineContext)
    if (!$runEnv['ConnectionStrings__FourthSalesPipelineContext']) { throw 'Database unavailable.' }
    foreach ($key in $runEnv.Keys) {
        $saved[$key] = [Environment]::GetEnvironmentVariable($key,'Process')
        [Environment]::SetEnvironmentVariable($key,$runEnv[$key],'Process')
    }
    $phase = 'Run scoped Camden check'
    if ($Send -and $Audit) { throw 'Audit cannot send.' }
    $mode = if ($Send) { '--send-camden-dec08-once' } elseif ($Audit) { '--audit-camden-dec08-receipt' } else { '--verify-camden-dec08' }
    & dotnet.exe "$PSScriptRoot\CamdenDec08Pilot.dll" $mode
    $code = $LASTEXITCODE
} catch {
    [Console]::Error.WriteLine('Camden pilot stopped: ' + $phase + ' (' + $_.Exception.GetType().Name + ')')
    $code = 1
} finally {
    foreach ($key in $saved.Keys) { [Environment]::SetEnvironmentVariable($key,$saved[$key],'Process') }
}
exit $code
