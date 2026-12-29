# Run interactively from Windows PowerShell on the workstation. The prompt is
# masked; the password travels only on the verified SSH connection's stdin.
$ErrorActionPreference = 'Stop'
$keyPath = Join-Path $env:USERPROFILE '.ssh\hopprfy_windows_ed25519'
if (!(Test-Path -LiteralPath $keyPath -PathType Leaf)) { throw 'The approved production SSH key was not found.' }

$remote = @'
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$destination = $null
$plain = $null
$roundTrip = $null
try {
    $worker = Get-CimInstance Win32_Service -Filter "Name='SquareToFourthWorker'"
    if (!$worker -or $worker.StartName -ne 'LocalSystem') { throw 'Unexpected worker service identity.' }
    $parent = Join-Path $env:ProgramFiles 'SquareToFourth'
    $dir = Join-Path $parent 'WorkerSecrets'
    $allowed = @('S-1-5-18', 'S-1-5-32-544')
    foreach ($path in @($parent, $dir)) {
        $item = Get-Item -LiteralPath $path
        $acl = Get-Acl -LiteralPath $path
        if (!$item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            !$acl.AreAccessRulesProtected -or $acl.GetOwner([Security.Principal.SecurityIdentifier]).Value -notin $allowed) {
            throw 'Unsafe worker secret directory.'
        }
        foreach ($rule in $acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])) {
            if ($rule.IdentityReference.Value -notin $allowed) { throw 'Unexpected worker secret directory access.' }
        }
    }
    $destination = Join-Path $dir 'gmail-alerts.dpapi'
    if (Test-Path -LiteralPath $destination) { throw 'A credential already exists; use a separate rotation procedure.' }
    $inputLine = [Console]::ReadLine()
    if (!$inputLine -or $inputLine -cnotmatch '^[A-Za-z0-9]{16}$') { throw 'Invalid Gmail app password format.' }
    Add-Type -AssemblyName System.Security
    $plain = [Text.Encoding]::ASCII.GetBytes($inputLine)
    $inputLine = $null
    $scope = [Security.Cryptography.DataProtectionScope]::LocalMachine
    $cipher = [Security.Cryptography.ProtectedData]::Protect($plain, $null, $scope)
    $roundTrip = [Security.Cryptography.ProtectedData]::Unprotect($cipher, $null, $scope)
    if ($roundTrip.Length -ne $plain.Length) { throw 'Protection check failed.' }
    for ($i = 0; $i -lt $plain.Length; $i++) {
        if ($roundTrip[$i] -ne $plain[$i]) { throw 'Protection check failed.' }
    }
    $file = [IO.File]::Open($destination, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try { $file.Write($cipher, 0, $cipher.Length); $file.Flush($true) } finally { $file.Dispose() }
    Write-Output 'Gmail credential staged in the protected worker directory. No service was restarted and no mail was sent.'
} catch {
    # Do not emit exception text or the SSH input.
    [Console]::Error.WriteLine('Gmail credential staging failed. Check the worker identity, protected directory, existing credential and input format.')
    exit 1
} finally {
    if ($plain) { [Array]::Clear($plain, 0, $plain.Length) }
    if ($roundTrip) { [Array]::Clear($roundTrip, 0, $roundTrip.Length) }
}
'@

$encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($remote))
$secret = Read-Host 'Paste the Gmail app password (masked)' -AsSecureString
$bstr = [IntPtr]::Zero
try {
    $bstr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secret)
    $value = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr) -replace '\s', ''
    if ($value -cnotmatch '^[A-Za-z0-9]{16}$') { throw 'Enter the 16-character Google app password, not your Google account password.' }
    $value | ssh.exe -o BatchMode=yes -o StrictHostKeyChecking=yes -o ConnectTimeout=10 -i $keyPath Administrator@173.212.231.129 powershell.exe -NoProfile -NonInteractive -EncodedCommand $encoded
    if ($LASTEXITCODE -ne 0) { throw 'The server did not confirm protected credential storage.' }
} finally {
    $value = $null
    if ($bstr -ne [IntPtr]::Zero) { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr) }
    $secret.Dispose()
}
