<#
.SYNOPSIS
    打包 Shima 为单文件、免安装运行时的可执行文件。

.DESCRIPTION
    产物是**一个 exe**，目标机器不需要装 .NET。

    默认不压缩。这不是疏忽 —— 压缩把体积从 189MB 降到 78MB，
    代价是**内存从 182MB 涨到 341MB**：压缩的单文件启动时要把程序集解压到内存并常驻，
    不压缩的则能直接内存映射、按需分页。对一个开机就挂着的常驻小工具来说，
    天天多占 160MB 换一次性省下的 110MB 下载量，不划算。

    要小体积就加 -Compress。

.PARAMETER Compress
    压缩单文件。体积 189MB → 78MB，常驻内存 182MB → 341MB。

.PARAMETER Arch
    目标架构：x64（默认）或 arm64。arm64 产出 Windows on ARM 原生单文件，其余开关不变。

.PARAMETER Output
    输出目录，默认 dist（位于仓库根目录下）。该目录每次打包前会被整个删除，因此会拒绝
    盘符根、仓库根及其上级、用户目录及其上级；仓库 dist\ / artifacts\ 之外的已存在非空目录，
    只有带 .shima-pack-output 标记（上次打包写入）时才会清理。

.PARAMETER Deploy
    部署打包产物到目标路径，覆盖前自动备份旧版，并在校验 SHA-256 后自动清理超出 -MaxBackups 上限的旧备份。
    目标路径优先级：-DeployPath > $env:SHIMA_DEPLOY_DIR\Shima.exe > <repo>\out\Shima.exe。

.PARAMETER DeployPath
    部署目标路径（可传入完整 .exe 路径或目录）。未指定时依次回退至 $env:SHIMA_DEPLOY_DIR 与仓库下的 out\Shima.exe。

.PARAMETER DotnetExe
    可选：显式指定 dotnet.exe 路径（或所在目录）。未指定时依次检查 $env:DOTNET、$env:DOTNET_ROOT 与 PATH。

.PARAMETER MaxBackups
    部署目录最多保留的历史备份数（含 .backup-* / .bak* / .orig*），默认 3。

.PARAMETER PruneBackupsOnly
    仅按 -MaxBackups 清理部署目标同目录下的旧备份，不编译、不终止运行中的进程、不覆盖目标 exe。
    （不带 -Deploy 的普通打包同样不会终止运行中的进程。）

.EXAMPLE
    .\tools\pack.ps1
    .\tools\pack.ps1 -Compress
    .\tools\pack.ps1 -Deploy
    .\tools\pack.ps1 -Deploy -DeployPath .\out\Shima.exe
    .\tools\pack.ps1 -PruneBackupsOnly
#>
[CmdletBinding()]
param(
    [switch]$Compress,
    # 目标架构。x64 为默认（历史产物）；arm64 产出骁龙等 ARM64 设备的原生单文件。
    # 托管代码本身与架构无关，这里只决定 apphost 与 WPF 原生 DLL 用哪一套。
    [ValidateSet('x64', 'arm64')]
    [string]$Arch = 'x64',
    [string]$Output = 'dist',
    [switch]$Deploy,
    [string]$DeployPath = '',
    [string]$DotnetExe = '',
    [ValidateRange(0, 100)]
    [int]$MaxBackups = 3,
    [switch]$PruneBackupsOnly
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot

function Resolve-DeployPath {
    param(
        [string]$ExplicitPath,
        [string]$RepoRoot
    )

    if (-not [string]::IsNullOrWhiteSpace($ExplicitPath)) {
        $trimmed = $ExplicitPath.Trim()
        if ((Test-Path -LiteralPath $trimmed -PathType Container) -or $trimmed.EndsWith('\') -or $trimmed.EndsWith('/')) {
            return Join-Path $trimmed 'Shima.exe'
        }
        return $trimmed
    }

    if (-not [string]::IsNullOrWhiteSpace($env:SHIMA_DEPLOY_DIR)) {
        $envDir = $env:SHIMA_DEPLOY_DIR.Trim()
        if ($envDir.EndsWith('.exe', [StringComparison]::OrdinalIgnoreCase)) {
            return $envDir
        }
        return Join-Path $envDir 'Shima.exe'
    }

    return Join-Path $RepoRoot 'out\Shima.exe'
}

function Get-DeployBackupSortKey {
    param(
        [Parameter(Mandatory = $true)]
        [IO.FileInfo]$File,
        [Parameter(Mandatory = $true)]
        [string]$DeployName
    )

    $tsPattern = '^' + [regex]::Escape($DeployName) + '\.backup-(\d{8}-\d{6})(?:-(\d+))?$'
    if ($File.Name -imatch $tsPattern) {
        $dt = [DateTime]::MinValue
        if ([DateTime]::TryParseExact(
                $Matches[1],
                'yyyyMMdd-HHmmss',
                [Globalization.CultureInfo]::InvariantCulture,
                [Globalization.DateTimeStyles]::AssumeLocal,
                [ref]$dt)) {
            if ($Matches[2]) {
                $dt = $dt.AddTicks([long]$Matches[2])
            }
            return $dt
        }
    }

    return $File.LastWriteTime
}

function Invoke-PruneDeployBackups {
    param(
        [Parameter(Mandatory = $true)]
        [string]$TargetPath,
        [Parameter(Mandatory = $true)]
        [int]$Limit
    )

    $fullTarget = [IO.Path]::GetFullPath($TargetPath)
    $deployDir = Split-Path -Parent $fullTarget
    $deployName = Split-Path -Leaf $fullTarget

    if ([string]::IsNullOrWhiteSpace($deployDir) -or -not (Test-Path -LiteralPath $deployDir -PathType Container)) {
        return [pscustomobject]@{
            Remaining = 0
            Removed   = @()
        }
    }

    $pattern = '^' + [regex]::Escape($deployName) + '\.(?:backup-[^\\/:*?"<>|]+|bak(?:-.*)?|orig(?:-.*)?)$'
    $backups = @(
        Get-ChildItem -LiteralPath $deployDir -File |
            Where-Object { $_.Name -imatch $pattern } |
            Sort-Object -Property @(
                @{ Expression = { Get-DeployBackupSortKey -File $_ -DeployName $deployName }; Descending = $true },
                @{ Expression = { $_.LastWriteTimeUtc }; Descending = $true },
                @{ Expression = { $_.Name }; Descending = $true }
            )
    )

    $toRemove = if ($backups.Count -gt $Limit) {
        @($backups | Select-Object -Skip $Limit)
    } else {
        @()
    }

    $removed = New-Object 'System.Collections.Generic.List[string]'
    foreach ($old in $toRemove) {
        Remove-Item -LiteralPath $old.FullName -Force -ErrorAction Stop
        $removed.Add($old.Name)
        Write-Host ("  清理旧备份 : {0} ({1:F1} MB)" -f $old.Name, ($old.Length / 1MB)) -ForegroundColor DarkGray
    }

    $remaining = $backups.Count - $removed.Count
    return [pscustomobject]@{
        Remaining = $remaining
        Removed   = $removed.ToArray()
    }
}

$resolvedDeployPath = Resolve-DeployPath -ExplicitPath $DeployPath -RepoRoot $root

if ($PruneBackupsOnly) {
    $result = Invoke-PruneDeployBackups -TargetPath $resolvedDeployPath -Limit $MaxBackups
    Write-Host ("备份清理完成：保留 {0}/{1} 个，已删除 {2} 个。" -f $result.Remaining, $MaxBackups, $result.Removed.Count) -ForegroundColor Green
    return
}

$project = Join-Path $root 'src\Shima.App\Shima.App.csproj'

if (-not (Test-Path $project)) { throw "找不到项目：$project" }

function Resolve-DotnetExe {
    param([string]$ExplicitDotnet)

    $candidates = New-Object System.Collections.Generic.List[string]
    if (-not [string]::IsNullOrWhiteSpace($ExplicitDotnet)) {
        $p = $ExplicitDotnet.Trim()
        $candidates.Add($(if (Test-Path -LiteralPath $p -PathType Container) { Join-Path $p 'dotnet.exe' } else { $p }))
    }
    if (-not [string]::IsNullOrWhiteSpace($env:DOTNET)) {
        $p = $env:DOTNET.Trim()
        $candidates.Add($(if (Test-Path -LiteralPath $p -PathType Container) { Join-Path $p 'dotnet.exe' } else { $p }))
    }
    if (-not [string]::IsNullOrWhiteSpace($env:DOTNET_ROOT)) {
        $candidates.Add((Join-Path $env:DOTNET_ROOT 'dotnet.exe'))
    }
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($cmd -and -not [string]::IsNullOrWhiteSpace($cmd.Source)) {
        $candidates.Add($cmd.Source)
    }

    $seen = @{}
    foreach ($candidate in $candidates) {
        if ([string]::IsNullOrWhiteSpace($candidate)) { continue }
        $full = [IO.Path]::GetFullPath($candidate)
        if ($seen.ContainsKey($full)) { continue }
        $seen[$full] = $true
        if (-not (Test-Path $full -PathType Leaf)) { continue }

        $sdks = & $full --list-sdks 2>$null
        if ($LASTEXITCODE -eq 0 -and @($sdks | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }).Count -gt 0) {
            return $full
        }
    }

    throw "找不到带可用 SDK 的 dotnet.exe（已检查 -DotnetExe、DOTNET、DOTNET_ROOT 与 PATH）。"
}

$dotnetExe = Resolve-DotnetExe -ExplicitDotnet $DotnetExe
$outDir = if ([IO.Path]::IsPathRooted($Output)) { $Output } else { Join-Path $root $Output }
$outDir = [IO.Path]::GetFullPath($outDir).TrimEnd('\', '/')

# 输出目录会被整个递归删除，所以先确认它确实是一个可以删的打包输出目录：
#   - 绝不删：盘符根、仓库根及其祖先、用户目录及其祖先；
#   - 只删：仓库内 dist\ / artifacts\ 之下的目录、空目录、或带本脚本标记文件（上次打包写入）的目录。
$packMarkerName = '.shima-pack-output'

function Test-IsSameOrAncestorPath {
    param([string]$Candidate, [string]$Path)
    if ([string]::IsNullOrWhiteSpace($Candidate) -or [string]::IsNullOrWhiteSpace($Path)) { return $false }
    $c = [IO.Path]::GetFullPath($Candidate).TrimEnd('\', '/')
    $p = [IO.Path]::GetFullPath($Path).TrimEnd('\', '/')
    if ([string]::Equals($c, $p, [StringComparison]::OrdinalIgnoreCase)) { return $true }
    return $p.StartsWith($c + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)
}

function Assert-SafeOutputDir {
    param([string]$Dir, [string]$RepoRoot, [string]$MarkerName)

    $driveRoot = [IO.Path]::GetPathRoot($Dir)
    if ([string]::IsNullOrWhiteSpace($Dir) -or
        ($driveRoot -and [string]::Equals($driveRoot.TrimEnd('\', '/'), $Dir, [StringComparison]::OrdinalIgnoreCase))) {
        throw "拒绝使用盘符根目录作为输出目录：$Dir"
    }
    if (Test-IsSameOrAncestorPath -Candidate $Dir -Path $RepoRoot) {
        throw "拒绝使用仓库根目录或其上级目录作为输出目录：$Dir"
    }
    $userProfile = [Environment]::GetFolderPath('UserProfile')
    if (Test-IsSameOrAncestorPath -Candidate $Dir -Path $userProfile) {
        throw "拒绝使用用户目录或其上级目录作为输出目录：$Dir"
    }

    if (-not (Test-Path -LiteralPath $Dir)) { return }
    if (-not (Test-Path -LiteralPath $Dir -PathType Container)) {
        throw "输出路径已存在且不是目录：$Dir"
    }

    $repoFull = [IO.Path]::GetFullPath($RepoRoot).TrimEnd('\', '/')
    foreach ($allowed in @('dist', 'artifacts')) {
        if (Test-IsSameOrAncestorPath -Candidate (Join-Path $repoFull $allowed) -Path $Dir) { return }
    }
    if (Test-Path -LiteralPath (Join-Path $Dir $MarkerName) -PathType Leaf) { return }
    if (@(Get-ChildItem -LiteralPath $Dir -Force).Count -eq 0) { return }

    throw "输出目录 $Dir 已存在、非空，且不像是 pack.ps1 的输出（不在仓库 dist\ / artifacts\ 下，也没有 $MarkerName 标记）。为避免误删，已中止；请换一个目录或手动清理。"
}

Assert-SafeOutputDir -Dir $outDir -RepoRoot $root -MarkerName $packMarkerName

if (Test-Path -LiteralPath $outDir) {
    try {
        Remove-Item -LiteralPath $outDir -Recurse -Force -ErrorAction Stop
    } catch {
        throw "无法清理输出目录 $outDir（可能有文件被占用，例如正在运行的 Shima.exe）：$($_.Exception.Message)"
    }
}

$props = @(
    '--self-contained', 'true'
    '-p:PublishSingleFile=true'
    # WPF 的 5 个原生 DLL（wpfgfx / D3DCompiler / PresentationNative / PenImc / vcruntime）
    # 默认会留在 exe 旁边。要真正的单文件必须开这个，代价是首次启动解压到 %TEMP%\.net
    '-p:IncludeNativeLibrariesForSelfExtract=true'
    "-p:EnableCompressionInSingleFile=$($Compress.IsPresent.ToString().ToLower())"
    '-p:DebugType=none'
    # 不做 PublishTrimmed：SDK 直接拒绝（NETSDK1175，WinForms/WPF 不支持剪裁）。
    # 也不做 PublishReadyToRun：实测体积 +17MB、内存 +120MB、启动反而慢 0.2s，三项全输。
)

Write-Host "打包中（win-$Arch，$(if ($Compress) { '压缩，小体积' } else { '不压缩，低内存' })，SDK: $dotnetExe）…" -ForegroundColor Cyan

$sw = [Diagnostics.Stopwatch]::StartNew()
& $dotnetExe publish $project -c Release -r "win-$Arch" -o $outDir --nologo @props
if ($LASTEXITCODE -ne 0) { throw "打包失败（退出码 $LASTEXITCODE）" }

# 仓库 dist\ / artifacts\ 之外的自定义输出目录写一个标记文件，下次打包才敢清理它。
# 标记文件不计入产物统计（CI 用的 dist 不写标记，保持目录里只有 exe）。
$repoFullForMarker = [IO.Path]::GetFullPath($root).TrimEnd('\', '/')
$inRepoPackDir = @('dist', 'artifacts') | Where-Object { Test-IsSameOrAncestorPath -Candidate (Join-Path $repoFullForMarker $_) -Path $outDir }
if (-not $inRepoPackDir) {
    Set-Content -LiteralPath (Join-Path $outDir $packMarkerName) -Value 'Created by tools/pack.ps1. This directory is wiped on the next pack.' -Encoding utf8
}

$files = @(Get-ChildItem -LiteralPath $outDir -Recurse -File | Where-Object Name -ne $packMarkerName)
$exe = $files | Where-Object Name -eq 'Shima.exe' | Select-Object -First 1
if (-not $exe) { throw "打包成功但输出目录中找不到 Shima.exe：$outDir" }

Write-Host ''
Write-Host ("完成，用时 {0:F1}s" -f $sw.Elapsed.TotalSeconds) -ForegroundColor Green
Write-Host ("  产物   : {0}" -f $exe.FullName)
Write-Host ("  体积   : {0:F1} MB" -f ($exe.Length / 1MB))
Write-Host ("  文件数 : {0}{1}" -f $files.Count, $(if ($files.Count -eq 1) { '（真·单文件）' } else { '（应为 1，多出来的是没打进去的依赖）' }))

if ($files.Count -ne 1) {
    Write-Warning "输出不止一个文件，检查 IncludeNativeLibrariesForSelfExtract 是否生效："
    $files | Where-Object Name -ne 'Shima.exe' | ForEach-Object { Write-Host ("    " + $_.Name) }
}

if ($Deploy) {
    $fullDeployPath = [IO.Path]::GetFullPath($resolvedDeployPath)
    $deployDir = Split-Path -Parent $fullDeployPath
    if (-not [string]::IsNullOrWhiteSpace($deployDir) -and -not (Test-Path -LiteralPath $deployDir -PathType Container)) {
        New-Item -ItemType Directory -Path $deployDir -Force | Out-Null
    }

    # Never interrupt an unrelated instance. The application can flush and release
    # its state only on normal exit. If a tray host has no main HWND, leave it alone.
    $targetName = [IO.Path]::GetFileNameWithoutExtension($fullDeployPath)
    $srcHash = (Get-FileHash -LiteralPath $exe.FullName -Algorithm SHA256).Hash
    if ($exe.Length -le 0 -or $files.Count -ne 1) { throw '部署前需要有效的单文件产物。' }
    $running = @(Get-Process -ErrorAction Stop | Where-Object {
        $_.ProcessName -eq $targetName -and $_.Path -and
        [string]::Equals([IO.Path]::GetFullPath($_.Path), $fullDeployPath, [StringComparison]::OrdinalIgnoreCase)
    })
    foreach ($instance in $running) {
        if ($instance.HasExited) { continue }
        if (-not $instance.CloseMainWindow() -or -not $instance.WaitForExit(8000)) {
            throw '目标实例仍在运行，请从托盘退出后重新部署。尚未覆盖程序。'
        }
    }

    $backupCreated = $null
    if (-not [string]::Equals($exe.FullName, $fullDeployPath, [StringComparison]::OrdinalIgnoreCase)) {
        if ((Test-Path -LiteralPath $fullDeployPath -PathType Leaf) -and ($MaxBackups -gt 0)) {
            $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
            $backupPath = "$fullDeployPath.backup-$stamp"
            $suffix = 1
            while (Test-Path -LiteralPath $backupPath -PathType Leaf) {
                $backupPath = "$fullDeployPath.backup-$stamp-$suffix"
                $suffix++
            }
            Copy-Item -LiteralPath $fullDeployPath -Destination $backupPath -Force -ErrorAction Stop
            $backupCreated = $backupPath
        }

        $stagedPath = "$fullDeployPath.install-$([Guid]::NewGuid().ToString('N'))"
        try {
            Copy-Item -LiteralPath $exe.FullName -Destination $stagedPath -ErrorAction Stop
            if ((Get-FileHash -LiteralPath $stagedPath -Algorithm SHA256).Hash -ne $srcHash) {
                throw '暂存文件校验失败，未覆盖原文件。'
            }
            if (Test-Path -LiteralPath $fullDeployPath -PathType Leaf) {
                [IO.File]::Replace($stagedPath, $fullDeployPath, [NullString]::Value)
            } else {
                [IO.File]::Move($stagedPath, $fullDeployPath)
            }
        } finally {
            if (Test-Path -LiteralPath $stagedPath -PathType Leaf) { Remove-Item -LiteralPath $stagedPath -Force }
        }
    }

    $dstHash = (Get-FileHash -LiteralPath $fullDeployPath -Algorithm SHA256).Hash
    if ($srcHash -ne $dstHash) {
        throw "部署校验失败：SHA-256 不匹配（源=$srcHash，目标=$dstHash）"
    }

    $pruneResult = Invoke-PruneDeployBackups -TargetPath $fullDeployPath -Limit $MaxBackups

    Write-Host ''
    Write-Host '部署完成：' -ForegroundColor Green
    Write-Host ("  目标   : {0}" -f $fullDeployPath)
    Write-Host ("  SHA256 : {0}" -f $dstHash)
    if ($backupCreated) {
        Write-Host ("  新备份 : {0}" -f $backupCreated)
    } elseif ($MaxBackups -eq 0) {
        Write-Host '  新备份 : 已跳过（MaxBackups=0）'
    } else {
        Write-Host '  新备份 : 无（目标原文件不存在或与源同路径）'
    }
    Write-Host ("  备份数 : {0}/{1}" -f $pruneResult.Remaining, $MaxBackups)
}
