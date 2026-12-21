# Test a real current-user install in a fresh folder. Leave existing installs alone.
$ErrorActionPreference = 'Stop'
$key = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\Miruku-H.Shima_is1'
$shortcut = Join-Path ([Environment]::GetFolderPath('Programs')) 'Shima.lnk'
if ((Test-Path $key) -or (Test-Path -LiteralPath $shortcut)) { throw 'Existing installation or shortcut, use a clean test account' }
$dist = Join-Path $PSScriptRoot '../dist'
$target = Join-Path ([IO.Path]::GetTempPath()) ("Shima install test " + [guid]::NewGuid())
$exe = Join-Path $target 'Shima.exe'
$uninstall = Join-Path $target 'unins000.exe'
$flags = '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /NOCLOSEAPPLICATIONS'
function Invoke-SetupAndWait([string]$Path, [string]$Options) {
    $p = Start-Process -FilePath $Path -ArgumentList $Options -WindowStyle Hidden -Wait -PassThru
    if ($p.ExitCode) { throw "Setup failed: $($p.ExitCode)" }
}
try {
    Invoke-SetupAndWait (Join-Path $dist 'Shima-Setup.exe') "$flags /DIR=""$target"" /TASKS="""""
    if (!(Test-Path $key) -or !(Test-Path -LiteralPath $shortcut)) { throw 'Missing shortcut or registration' }
    if ((Get-FileHash -LiteralPath $exe).Hash -ne (Get-FileHash (Join-Path $dist 'Shima.exe')).Hash) {
        throw 'Installed binary differs from portable app'
    }
} finally {
    if (Test-Path -LiteralPath $uninstall) { Invoke-SetupAndWait $uninstall $flags }
}
if ((Test-Path -LiteralPath $exe) -or (Test-Path $key) -or (Test-Path -LiteralPath $shortcut)) {
    throw 'Uninstall left the app, registration or shortcut behind'
}
Write-Host 'Setup, Start menu shortcut, installed hash and uninstall OK'
