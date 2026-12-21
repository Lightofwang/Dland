# Build both distribution formats from the exact portable executable.
param([Parameter(Mandatory)][string]$Iscc)
$ErrorActionPreference = 'Stop'
$dist = Join-Path $PSScriptRoot '../dist'
$exe = Join-Path $dist 'Shima.exe'
if (!(Test-Path -LiteralPath $exe)) { throw 'Run tools/pack.ps1 first' }
$br = "$exe.br"
$source = [IO.File]::OpenRead($exe)
try {
    $output = [IO.File]::Create($br)
    try {
        $encoder = [IO.Compression.BrotliStream]::new($output, [IO.Compression.CompressionLevel]::Optimal)
        try { $source.CopyTo($encoder) } finally { $encoder.Dispose() }
    } finally { $output.Dispose() }
} finally { $source.Dispose() }

& $Iscc /Qp (Join-Path $PSScriptRoot 'Shima.iss')
if ($LASTEXITCODE) { throw "Inno Setup exited $LASTEXITCODE" }
$files = 'Shima.exe','Shima.exe.br','Shima-Setup.exe'
$lines = foreach ($name in $files) {
    $path = Join-Path $dist $name
    $hash = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
    '{0}  {1}' -f $hash, $name
}
[IO.File]::WriteAllText((Join-Path $dist 'SHA256SUMS.txt'), ($lines -join [char]10) + [char]10)
Get-ChildItem $dist -File | Select-Object Name,Length
