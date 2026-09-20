[CmdletBinding(DefaultParameterSetName = 'Enable')]
param(
    [Parameter(ParameterSetName = 'Enable')]
    [string]$Model = 'gpt-5.6-luna',

    [Parameter(ParameterSetName = 'Enable')]
    [ValidateRange(400, 2000)]
    [int]$MaxOutputTokens = 1000,

    [Parameter(ParameterSetName = 'Enable')]
    [ValidateRange(1, 500)]
    [int]$DailyWorkspaceRequestLimit = 40,

    [Parameter(Mandatory, ParameterSetName = 'Disable')]
    [switch]$Disable
)

$ErrorActionPreference = 'Stop'
$live = 'C:\inetpub\wwwroot\SquareToFourth'
$configPath = Join-Path $live 'appsettings.json'

Import-Module WebAdministration
$sitePath = [IO.Path]::GetFullPath((Get-Item 'IIS:\Sites\SquareToFourth').physicalPath).TrimEnd('\')
if ($sitePath -ne $live.TrimEnd('\')) { throw "Unexpected IIS path: $sitePath" }
if (-not (Test-Path -LiteralPath $configPath -PathType Leaf)) { throw "Missing appsettings.json: $configPath" }

$backupDirectory = 'C:\Deploy\SquareToFourth\configuration-backups'
New-Item -ItemType Directory -Path $backupDirectory -Force | Out-Null
$backupPath = Join-Path $backupDirectory ('appsettings.json-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '.bak')
Copy-Item -LiteralPath $configPath -Destination $backupPath

$configuration = Get-Content -LiteralPath $configPath -Raw | ConvertFrom-Json
if ($null -eq $configuration.SapAssistant) {
    $configuration | Add-Member -NotePropertyName SapAssistant -NotePropertyValue ([pscustomobject]@{})
}
$assistant = $configuration.SapAssistant
function Set-AssistantSetting([string]$Name, $Value) {
    if ($null -eq $assistant.PSObject.Properties[$Name]) {
        $assistant | Add-Member -NotePropertyName $Name -NotePropertyValue $Value
    } else {
        $assistant.$Name = $Value
    }
}

if ($Disable) {
    Set-AssistantSetting 'Enabled' $false
    Set-AssistantSetting 'ApiKey' ''
} else {
    $secureKey = Read-Host 'OpenAI project API key' -AsSecureString
    $pointer = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secureKey)
    try { $apiKey = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($pointer) }
    finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($pointer) }
    if ([string]::IsNullOrWhiteSpace($apiKey)) { throw 'An API key is required.' }
    Set-AssistantSetting 'Enabled' $true
    Set-AssistantSetting 'ApiKey' $apiKey.Trim()
    Set-AssistantSetting 'Model' $Model.Trim()
    Set-AssistantSetting 'MaxOutputTokens' $MaxOutputTokens
    Set-AssistantSetting 'DailyWorkspaceRequestLimit' $DailyWorkspaceRequestLimit
    $apiKey = $null
}

$json = $configuration | ConvertTo-Json -Depth 20
[IO.File]::WriteAllText($configPath, $json + [Environment]::NewLine, [Text.UTF8Encoding]::new($false))

if ((Get-WebAppPoolState 'SquareToFourth').Value -eq 'Started') { Restart-WebAppPool 'SquareToFourth' }

$state = if ($Disable) { 'disabled' } else { "enabled with model $Model in appsettings.json" }
Write-Output "SAP requirements guide $state. Backup: $backupPath"
