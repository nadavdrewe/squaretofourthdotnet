# Build against the exact installed worker dependencies. Only scheduling, the
# early-window guard and the independent read-only monitor are promoted.
param([Parameter(Mandatory)][string]$Baseline,
      [Parameter(Mandatory)][string]$Output)
$ErrorActionPreference='Stop'
$refs=Join-Path $Baseline 'build'
$baseSource=Join-Path $Baseline 'src'
$worker='squareservice.pipeline.fourth.com'
if ((Get-FileHash "$refs/$worker.dll").Hash -cne '637E77D0C4DDBE61613047A7A8DB408BD033D2854BDCF8BBA5A4225DA0C7AFE3' -or
    (Get-FileHash "$refs/domain.pipeline.fourth.com.dll").Hash -cne '762D35923E9F2F137DA4E80F06B34BBE3437C336E665AB5BC886D77065EAB974') {
    throw 'Baseline worker release mismatch.'
}
$files = Get-ChildItem -LiteralPath $baseSource -Recurse -File -Filter '*.cs' | Sort-Object FullName
$digests = ($files | ForEach-Object { (Get-FileHash -LiteralPath $_.FullName).Hash }) -join ';'
if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($digests))) -cne
    '85DC2BF42D4E26A30E20691935EF54B35F0689647F1706B36B7FB0CC18DFACB7') { throw 'Baseline worker source changed.' }
if (Test-Path -LiteralPath $Output) { throw 'A new build directory is required.' }
New-Item -ItemType Directory -Path $Output | Out-Null
$src=Join-Path $Output 'src'
Copy-Item -Recurse -LiteralPath $baseSource -Destination $src
$project = (Resolve-Path (Join-Path $PSScriptRoot "../../../$worker")).Path
function Insert-Before([string]$path, [string]$anchor, [string]$text) {
    $data = [IO.File]::ReadAllText($path)
    if ([regex]::Matches($data,[regex]::Escape($anchor)).Count -ne 1) { throw "Unexpected anchor in $path" }
    [IO.File]::WriteAllText($path,$data.Replace($anchor,$text+[Environment]::NewLine+$anchor))
}
$job='PushNightlyDataToSquareUSTimeZoneJob.cs'
$text=[IO.File]::ReadAllText("$project/Job/$job")
$block=[regex]::Matches($text,'(?s)if \(_uploadSalesCsv && !hasSalesOverride &&\s*SquareWorkerSchedules\.UnclosedPreviousDay.*?(?=var normalSalesStart =)')
if ($block.Count -ne 1) { throw 'Early-run guard changed shape.' }
Insert-Before "$src/$worker.Job/$job" 'DateTime normalSalesStart = ' $block[0].Value
Insert-Before "$src/$worker/Program.cs" 'services.AddHostedService<QuartzHostedService>();' 'services.AddHostedService<NightlyPilotMonitor>();'
Copy-Item -LiteralPath "$project/JobSchedule/SquareWorkerSchedules.cs" -Destination "$src/$worker/SquareWorkerSchedules.cs" -Force
Copy-Item -LiteralPath "$project/QuartzHostedService.cs" -Destination "$src/$worker/QuartzHostedService.cs" -Force
Copy-Item -LiteralPath "$project/Services/NightlyPilotMonitor.cs" -Destination "$src/$worker.Services/"
dotnet build "$PSScriptRoot/WorkerAlertsOverlay.csproj" -c Release -o "$Output/build" "-p:BaselineSource=$src" "-p:ReferenceDirectory=$refs" '-p:CamdenPilotOverlay=true' -v:q -clp:ErrorsOnly
if ($LASTEXITCODE) { throw 'Pinned worker build failed.' }
