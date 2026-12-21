[CmdletBinding()]
param(
    [string]$ProjectName = 'shima',
    [string]$Branch = 'main',
    [string]$SiteDir = '',
    [switch]$DryRun,
    [switch]$SkipVerify,
    [string]$VerifyUrl = 'https://shima.miruku.tech/update.json'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($SiteDir)) {
    $SiteDir = Join-Path $repoRoot 'site'
}
$SiteDir = [IO.Path]::GetFullPath($SiteDir)

if (-not (Test-Path -LiteralPath $SiteDir -PathType Container)) {
    throw "Site directory not found: $SiteDir"
}

$indexPath = Join-Path $SiteDir 'index.html'
$manifestPath = Join-Path $SiteDir 'update.json'
$sigPath = Join-Path $SiteDir 'update.json.sig'
$signScript = Join-Path $repoRoot 'tools\sign-update.mjs'
if (-not (Test-Path -LiteralPath $indexPath -PathType Leaf)) {
    throw "Missing index.html in $SiteDir"
}
if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
    throw "Missing update.json in $SiteDir (generate/update site/update.json before deploying)"
}
if (-not (Test-Path -LiteralPath $sigPath -PathType Leaf)) {
    throw "Missing update.json.sig in $SiteDir (sign update.json via: node tools/sign-update.mjs --sign --in site/update.json --out site/update.json.sig --key <private.pem>)"
}
if (-not (Test-Path -LiteralPath $signScript -PathType Leaf)) {
    throw "Missing signing tool: $signScript"
}

$localManifestBytes = [IO.File]::ReadAllBytes($manifestPath)
$localSigBytes = [IO.File]::ReadAllBytes($sigPath)
if ($localSigBytes.Length -ne 64) {
    throw "Invalid update.json.sig in ${SiteDir}: expected 64 bytes, got $($localSigBytes.Length)"
}

$nodeCmd = Get-Command node -ErrorAction SilentlyContinue
if (-not $nodeCmd) {
    throw "node CLI not found on PATH (required to verify update.json.sig)"
}

& $nodeCmd.Source $signScript --verify --in $manifestPath --sig $sigPath
if ($LASTEXITCODE -ne 0) {
    throw "Pre-deploy Ed25519 signature verification failed for $manifestPath + $sigPath (exit $LASTEXITCODE)"
}

$manifest = [Text.UTF8Encoding]::new($false).GetString($localManifestBytes) | ConvertFrom-Json
$localVersion = if ($manifest.PSObject.Properties['version'] -and $manifest.version) { ([string]$manifest.version).Trim() } else { '' }
$localTag = if ($manifest.PSObject.Properties['tag'] -and $manifest.tag) { ([string]$manifest.tag).Trim() } else { '' }
$localSha = if ($manifest.PSObject.Properties['exeSha256'] -and $manifest.exeSha256) { ([string]$manifest.exeSha256).Trim().ToLowerInvariant() } else { '' }
$localSize = if ($manifest.PSObject.Properties['exeSize'] -and $null -ne $manifest.exeSize) { [int64]$manifest.exeSize } else { 0L }

if ([string]::IsNullOrWhiteSpace($localVersion) -or [string]::IsNullOrWhiteSpace($localTag) -or $localSha -notmatch '^[0-9a-f]{64}$' -or $localSize -le 0) {
    throw "Invalid site/update.json: missing or invalid version, tag, exeSha256, or exeSize"
}

$functionsDir = Join-Path $repoRoot 'functions'
$mirrorFunction = Join-Path $functionsDir 'download\[[path]].js'
if (-not (Test-Path -LiteralPath $mirrorFunction -PathType Leaf)) {
    throw "Missing Cloudflare Pages download proxy function: $mirrorFunction"
}

Write-Host "[deploy-site] site=$SiteDir functions=$functionsDir project=$ProjectName branch=$Branch version=$localVersion tag=$localTag sig=64B"

$wrangler = Get-Command wrangler -ErrorAction SilentlyContinue
if (-not $wrangler) {
    throw "wrangler CLI not found on PATH. Install via: npm install -g wrangler"
}

if ($DryRun) {
    Write-Host "[deploy-site] DryRun OK: would run (cwd=$repoRoot): wrangler pages deploy `"$SiteDir`" --project-name=$ProjectName --branch=$Branch"
    if (-not $SkipVerify) {
        Write-Host "[deploy-site] DryRun OK: would verify $VerifyUrl, $VerifyUrl.sig, and /download/$localTag/Shima.exe against local site/update.json(.sig) (version=$localVersion tag=$localTag exeSize=$localSize exeSha256=$localSha)"
    }
    exit 0
}

Push-Location -LiteralPath $repoRoot
try {
    & $wrangler.Source pages deploy $SiteDir --project-name=$ProjectName --branch=$Branch --commit-dirty=true
    if ($LASTEXITCODE -ne 0) {
        throw "wrangler pages deploy failed (exit $LASTEXITCODE)"
    }
}
finally {
    Pop-Location
}

if ($SkipVerify) {
    Write-Host "[deploy-site] SkipVerify set; skipping remote readback verification."
    exit 0
}

# Ensure TLS 1.2+ on Windows PowerShell 5.1 before querying HTTPS edge endpoint
try {
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
} catch { }

Add-Type -AssemblyName System.Net.Http

function Get-RemoteBytesNoCache {
    param(
        [Parameter(Mandatory = $true)][System.Net.Http.HttpClient]$Client,
        [Parameter(Mandatory = $true)][string]$Url
    )
    $req = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Get, $Url)
    $req.Headers.TryAddWithoutValidation('Cache-Control', 'no-cache') | Out-Null
    $req.Headers.TryAddWithoutValidation('Pragma', 'no-cache') | Out-Null
    $resp = $null
    try {
        $resp = $Client.SendAsync($req).GetAwaiter().GetResult()
        $resp.EnsureSuccessStatusCode() | Out-Null
        return [byte[]]$resp.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()
    }
    finally {
        if ($null -ne $resp) { $resp.Dispose() }
        $req.Dispose()
    }
}

$verifySigUrl = "$VerifyUrl.sig"
$maxRetries = 4
$retryDelaySec = 3
$lastError = ''
$verified = $false

$httpClient = [System.Net.Http.HttpClient]::new()
$httpClient.Timeout = [TimeSpan]::FromSeconds(15)
try {
    for ($attempt = 0; $attempt -le $maxRetries; $attempt++) {
        if ($attempt -gt 0) {
            Write-Host "[deploy-site] Waiting ${retryDelaySec}s for edge propagation (retry $attempt/$maxRetries)..."
            Start-Sleep -Seconds $retryDelaySec
        }

        try {
            $remoteManifestBytes = Get-RemoteBytesNoCache -Client $httpClient -Url $VerifyUrl
            $remoteSigBytes = Get-RemoteBytesNoCache -Client $httpClient -Url $verifySigUrl

            if ($remoteSigBytes.Length -ne 64) {
                $lastError = "remote signature length mismatch (expected 64, got $($remoteSigBytes.Length))"
                continue
            }

            if (-not [System.Linq.Enumerable]::SequenceEqual([byte[]]$remoteManifestBytes, [byte[]]$localManifestBytes)) {
                $lastError = "remote update.json bytes differ from local $manifestPath (remoteLen=$($remoteManifestBytes.Length), localLen=$($localManifestBytes.Length))"
                continue
            }

            if (-not [System.Linq.Enumerable]::SequenceEqual([byte[]]$remoteSigBytes, [byte[]]$localSigBytes)) {
                $lastError = "remote update.json.sig bytes differ from local $sigPath"
                continue
            }

            $tmpVerifyDir = Join-Path ([IO.Path]::GetTempPath()) ("shima-deploy-verify-" + [Guid]::NewGuid().ToString('N'))
            [IO.Directory]::CreateDirectory($tmpVerifyDir) | Out-Null
            try {
                $tmpRemoteManifest = Join-Path $tmpVerifyDir 'update.json'
                $tmpRemoteSig = Join-Path $tmpVerifyDir 'update.json.sig'
                [IO.File]::WriteAllBytes($tmpRemoteManifest, $remoteManifestBytes)
                [IO.File]::WriteAllBytes($tmpRemoteSig, $remoteSigBytes)
                & $nodeCmd.Source $signScript --verify --in $tmpRemoteManifest --sig $tmpRemoteSig | Out-Null
                if ($LASTEXITCODE -ne 0) {
                    $lastError = "sign-update.mjs --verify failed on remote bytes (exit $LASTEXITCODE)"
                    continue
                }
            }
            finally {
                if (Test-Path -LiteralPath $tmpVerifyDir) {
                    Remove-Item -LiteralPath $tmpVerifyDir -Recurse -Force -ErrorAction SilentlyContinue
                }
            }

            $remote = [Text.UTF8Encoding]::new($false).GetString($remoteManifestBytes) | ConvertFrom-Json
            if ($null -eq $remote -or $remote -is [string]) {
                $lastError = "unexpected non-JSON response from $VerifyUrl"
                continue
            }

            $remoteVersion = if ($remote.PSObject.Properties['version'] -and $remote.version) { ([string]$remote.version).Trim() } else { '' }
            $remoteTag = if ($remote.PSObject.Properties['tag'] -and $remote.tag) { ([string]$remote.tag).Trim() } else { '' }
            $remoteSha = if ($remote.PSObject.Properties['exeSha256'] -and $remote.exeSha256) { ([string]$remote.exeSha256).Trim().ToLowerInvariant() } else { '' }
            $remoteSize = if ($remote.PSObject.Properties['exeSize'] -and $null -ne $remote.exeSize) { [int64]$remote.exeSize } else { 0L }

            if ($remoteVersion -ceq $localVersion -and
                $remoteTag -ceq $localTag -and
                $remoteSha -ceq $localSha -and
                $remoteSize -eq $localSize) {
                $verified = $true
                break
            }

            $lastError = "mismatch (expected version=$localVersion tag=$localTag exeSha256=$localSha exeSize=$localSize; got version=$remoteVersion tag=$remoteTag exeSha256=$remoteSha exeSize=$remoteSize)"
        }
        catch {
            $lastError = $_.Exception.Message
        }
    }
}
finally {
    $httpClient.Dispose()
}

if (-not $verified) {
    throw "[deploy-site] Remote update.json / update.json.sig verification failed at ${VerifyUrl}: $lastError"
}

Write-Host "[deploy-site] Verified remote update.json + update.json.sig OK: version=$localVersion tag=$localTag exeSize=$localSize exeSha256=$localSha (Ed25519 verified)"

# Verify /download/<tag>/Shima.exe Pages Function mirror (HEAD size + 16-byte Range MZ header)
$verifyOrigin = ([Uri]$VerifyUrl).GetLeftPart([UriPartial]::Authority)
$mirrorVerifyUrl = "$verifyOrigin/download/$localTag/Shima.exe"
$mirrorVerified = $false
$mirrorLastError = ''
$mirrorClient = [System.Net.Http.HttpClient]::new()
$mirrorClient.Timeout = [TimeSpan]::FromSeconds(20)
try {
    for ($attempt = 0; $attempt -le $maxRetries; $attempt++) {
        if ($attempt -gt 0) {
            Write-Host "[deploy-site] Waiting ${retryDelaySec}s for download mirror propagation (retry $attempt/$maxRetries)..."
            Start-Sleep -Seconds $retryDelaySec
        }
        try {
            $headReq = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Head, $mirrorVerifyUrl)
            $headReq.Headers.TryAddWithoutValidation('Cache-Control', 'no-cache') | Out-Null
            $headResp = $mirrorClient.SendAsync($headReq).GetAwaiter().GetResult()
            try {
                if ([int]$headResp.StatusCode -ne 200) {
                    $mirrorLastError = "HEAD status $([int]$headResp.StatusCode)"
                    continue
                }
                $mirrorTag = ''
                if ($headResp.Headers.Contains('X-Shima-Mirror')) {
                    $mirrorTag = ($headResp.Headers.GetValues('X-Shima-Mirror') | Select-Object -First 1)
                }
                if ($mirrorTag -cne 'cf-pages') {
                    $mirrorLastError = "missing/unexpected X-Shima-Mirror header ('$mirrorTag')"
                    continue
                }
                $headLen = $headResp.Content.Headers.ContentLength
                if ($null -eq $headLen -or [int64]$headLen -ne $localSize) {
                    $mirrorLastError = "HEAD Content-Length mismatch (expected $localSize, got $headLen)"
                    continue
                }
            }
            finally {
                $headResp.Dispose()
                $headReq.Dispose()
            }

            $rangeReq = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Get, $mirrorVerifyUrl)
            $rangeReq.Headers.TryAddWithoutValidation('Range', 'bytes=0-15') | Out-Null
            $rangeReq.Headers.TryAddWithoutValidation('Cache-Control', 'no-cache') | Out-Null
            $rangeResp = $mirrorClient.SendAsync($rangeReq).GetAwaiter().GetResult()
            try {
                if ([int]$rangeResp.StatusCode -ne 206) {
                    $mirrorLastError = "Range GET status $([int]$rangeResp.StatusCode) (expected 206)"
                    continue
                }
                $chunk = [byte[]]$rangeResp.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()
                if ($chunk.Length -ne 16 -or $chunk[0] -ne 0x4D -or $chunk[1] -ne 0x5A) {
                    $mirrorLastError = "Range GET payload mismatch (len=$($chunk.Length), magic=0x$($chunk[0].ToString('X2'))$($chunk[1].ToString('X2')))"
                    continue
                }
            }
            finally {
                $rangeResp.Dispose()
                $rangeReq.Dispose()
            }

            $mirrorVerified = $true
            break
        }
        catch {
            $mirrorLastError = $_.Exception.Message
        }
    }
}
finally {
    $mirrorClient.Dispose()
}

if (-not $mirrorVerified) {
    throw "[deploy-site] Remote download mirror verification failed at ${mirrorVerifyUrl}: $mirrorLastError"
}

Write-Host "[deploy-site] Verified download mirror OK: $mirrorVerifyUrl (HTTP 200 HEAD len=$localSize + HTTP 206 Range 16B MZ + X-Shima-Mirror=cf-pages)"

# Also verify Shima-Setup.exe and Shima.exe.br when present in site/update.json (HEAD + 16B MZ only)
$extraAssets = @()
$localSetupSize = if ($manifest.PSObject.Properties['setupSize'] -and $null -ne $manifest.setupSize) { [int64]$manifest.setupSize } else { 0L }
$localBrSize = if ($manifest.PSObject.Properties['brSize'] -and $null -ne $manifest.brSize) { [int64]$manifest.brSize } else { 0L }
if ($localSetupSize -gt 0) { $extraAssets += @{ Name = 'Shima-Setup.exe'; Size = $localSetupSize; CheckMz = $true } }
if ($localBrSize -gt 0) { $extraAssets += @{ Name = 'Shima.exe.br'; Size = $localBrSize; CheckMz = $false } }

if ($extraAssets.Count -gt 0) {
    $extraClient = [System.Net.Http.HttpClient]::new()
    $extraClient.Timeout = [TimeSpan]::FromSeconds(20)
    try {
        foreach ($asset in $extraAssets) {
            $assetUrl = "$verifyOrigin/download/$localTag/$($asset.Name)"
            $assetOk = $false
            $assetErr = ''
            for ($attempt = 0; $attempt -le $maxRetries; $attempt++) {
                if ($attempt -gt 0) { Start-Sleep -Seconds $retryDelaySec }
                try {
                    $hReq = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Head, $assetUrl)
                    $hReq.Headers.TryAddWithoutValidation('Cache-Control', 'no-cache') | Out-Null
                    $hResp = $extraClient.SendAsync($hReq).GetAwaiter().GetResult()
                    try {
                        if ([int]$hResp.StatusCode -ne 200) { $assetErr = "HEAD $([int]$hResp.StatusCode)"; continue }
                        $mTag = if ($hResp.Headers.Contains('X-Shima-Mirror')) { $hResp.Headers.GetValues('X-Shima-Mirror') | Select-Object -First 1 } else { '' }
                        if ($mTag -cne 'cf-pages') { $assetErr = "X-Shima-Mirror='$mTag'"; continue }
                        $len = $hResp.Content.Headers.ContentLength
                        if ($null -eq $len -or [int64]$len -ne $asset.Size) { $assetErr = "HEAD len=$len expected=$($asset.Size)"; continue }
                    } finally { $hResp.Dispose(); $hReq.Dispose() }

                    if ($asset.CheckMz) {
                        $rReq = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Get, $assetUrl)
                        $rReq.Headers.TryAddWithoutValidation('Range', 'bytes=0-15') | Out-Null
                        $rReq.Headers.TryAddWithoutValidation('Cache-Control', 'no-cache') | Out-Null
                        $rResp = $extraClient.SendAsync($rReq).GetAwaiter().GetResult()
                        try {
                            if ([int]$rResp.StatusCode -ne 206) { $assetErr = "Range $([int]$rResp.StatusCode)"; continue }
                            $chunk = [byte[]]$rResp.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()
                            if ($chunk.Length -ne 16 -or $chunk[0] -ne 0x4D -or $chunk[1] -ne 0x5A) { $assetErr = "Range MZ mismatch"; continue }
                        } finally { $rResp.Dispose(); $rReq.Dispose() }
                    }
                    $assetOk = $true
                    break
                } catch { $assetErr = $_.Exception.Message }
            }
            if (-not $assetOk) {
                throw "[deploy-site] Remote download mirror verification failed at ${assetUrl}: $assetErr"
            }
            Write-Host "[deploy-site] Verified download mirror OK: $assetUrl (HTTP 200 HEAD len=$($asset.Size)$(if ($asset.CheckMz) { ' + HTTP 206 Range 16B MZ' }) + X-Shima-Mirror=cf-pages)"
        }
    } finally {
        $extraClient.Dispose()
    }
}
