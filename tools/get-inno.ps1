# Install an isolated, pinned compiler without registering it on the machine.
param([Parameter(Mandatory)][string]$Directory)
$ErrorActionPreference = 'Stop'
$dir = [IO.Path]::GetFullPath($Directory)
[IO.Directory]::CreateDirectory($dir) | Out-Null
$file = Join-Path $dir 'innosetup-7.1.1-x64.exe'
$hash = '8a5a6711c3766a6e5fb74f280ba0e3551e719ce94538d901fdbd1f8f9920b3f0'
if (!(Test-Path -LiteralPath $file)) {
    Invoke-WebRequest 'https://github.com/jrsoftware/issrc/releases/download/is-7_1_1/innosetup-7.1.1-x64.exe' -OutFile $file
}
if ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $hash) { throw 'Compiler checksum mismatch' }
$compiler = Join-Path $dir 'compiler'
$p = Start-Process -FilePath $file -ArgumentList "/PORTABLE=1 /CURRENTUSER /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /DIR=""$compiler""" -WindowStyle Hidden -Wait -PassThru
if ($p.ExitCode -or !(Test-Path "$compiler/ISCC.exe")) { throw "Inno Setup failed: $($p.ExitCode)" }
Write-Output "$compiler/ISCC.exe"
