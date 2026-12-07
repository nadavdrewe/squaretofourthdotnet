# Run once, locally as the production worker identity. No key is passed on the command line.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
if ([Security.Principal.WindowsIdentity]::GetCurrent().User.Value -ne 'S-1-5-18') { throw 'LocalSystem is required.' }
$parent = Join-Path $env:ProgramFiles 'SquareToFourth'
$dir = Join-Path $parent 'WorkerSecrets'
$dest = Join-Path $dir 'oauth-ring.dpapi'
foreach ($path in @($parent, $dir)) {
    $item = Get-Item -LiteralPath $path
    if (!$item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Unsafe key directory.' }
    $acl = Get-Acl -LiteralPath $path
    $allowed = @('S-1-5-18', 'S-1-5-32-544')
    if (!$acl.AreAccessRulesProtected -or $acl.GetOwner([Security.Principal.SecurityIdentifier]).Value -notin $allowed) { throw 'Unsafe directory owner or inheritance.' }
    foreach ($rule in $acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier])) {
        if ($rule.IdentityReference.Value -notin $allowed) { throw 'Unexpected directory access rule.' }
    }
}
if (Test-Path -LiteralPath $dest) { throw 'Refusing to replace an existing key ring.' }
Add-Type -AssemblyName System.Security
Add-Type -Path "$env:windir\System32\inetsrv\Microsoft.Web.Administration.dll"
$mgr = New-Object Microsoft.Web.Administration.ServerManager
try {
    $ring = @{}
    foreach ($v in $mgr.ApplicationPools['SquareToFourth'].GetCollection('environmentVariables')) {
        $name = [string]$v.GetAttributeValue('name')
        if ($name -cmatch '^SquareOAuthStorage__Key_[A-Za-z0-9_]{1,32}$') {
            $value = [string]$v.GetAttributeValue('value')
            $decoded = [Convert]::FromBase64String($value)
            try { if ($decoded.Length -ne 32) { throw 'Invalid key size.' } }
            finally { [Array]::Clear($decoded,0,$decoded.Length) }
            $ring.Add($name,$value)
        } elseif ($name -ceq 'SquareOAuthStorage__ActiveKey') {
            $ring.Add($name,[string]$v.GetAttributeValue('value'))
        }
    }
    $active = $ring['SquareOAuthStorage__ActiveKey']
    if (!$active -or $active -cnotmatch '^[A-Za-z0-9_]{1,32}$' -or !$ring.ContainsKey("SquareOAuthStorage__Key_$active")) { throw 'Active version missing.' }
    $plain = [Text.Encoding]::UTF8.GetBytes(($ring | ConvertTo-Json -Compress))
    try {
        $scope = [Security.Cryptography.DataProtectionScope]::CurrentUser
        $cipher = [Security.Cryptography.ProtectedData]::Protect($plain,$null,$scope)
        $stream = [IO.File]::Open($dest,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
        try { $stream.Write($cipher,0,$cipher.Length); $stream.Flush($true) } finally { $stream.Dispose() }
        $check = [Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($dest),$null,$scope)
        try {
            if ($check.Length -ne $plain.Length) { throw 'Round trip failed.' }
            for ($i=0; $i -lt $plain.Length; $i++) { if ($check[$i] -ne $plain[$i]) { throw 'Round trip failed.' } }
        }
        finally { [Array]::Clear($check,0,$check.Length) }
    } finally { [Array]::Clear($plain,0,$plain.Length) }
} finally { $mgr.Dispose() }
