<#
.SYNOPSIS
    准备 Shima 新版本发布：校验 SemVer、核对 docs/CHANGELOG.md 章节并更新 Shima.App.csproj 版本号。

.DESCRIPTION
    本脚本不自动提交、不自动打 tag、不自动 push，仅完成发布前版本同步与前置核对，
    并输出下一步建议命令；传入 -DryRun 时只校验不修改任何文件。

.PARAMETER Version
    目标 SemVer 版本号，例如 1.1.0 或 v1.1.0（自动去除前缀 v）。

.PARAMETER DryRun
    演练模式：执行全部格式与 CHANGELOG 校验并打印变更预览，不写入文件。

.EXAMPLE
    .\tools\release.ps1 -Version 1.1.0 -DryRun
    .\tools\release.ps1 -Version 1.1.0
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$Version,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)

$cleanVersion = $Version.Trim()
if ($cleanVersion.StartsWith('v', [StringComparison]::OrdinalIgnoreCase)) {
    $cleanVersion = $cleanVersion.Substring(1)
}

if ($cleanVersion -notmatch '^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(?:-([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?$') {
    throw "版本号不符合 SemVer 规范（期望 X.Y.Z 或 X.Y.Z-prerelease）：$Version"
}

$tag = "v$cleanVersion"
$repoRoot = Split-Path -Parent $PSScriptRoot
$csprojPath = Join-Path $repoRoot 'src\Shima.App\Shima.App.csproj'
$changelogPath = Join-Path $repoRoot 'docs\CHANGELOG.md'

if (-not [IO.File]::Exists($csprojPath)) {
    throw "找不到项目文件：$csprojPath"
}
if (-not [IO.File]::Exists($changelogPath)) {
    throw "找不到更新日志：$changelogPath"
}

# 1. 核对 docs/CHANGELOG.md 已包含「## vX.Y.Z」章节
$changelogLines = [IO.File]::ReadAllLines($changelogPath, $utf8NoBom)
$headingRegex = '^##\s+' + [regex]::Escape($tag) + '(\s|$)'
$sectionIndex = -1
for ($i = 0; $i -lt $changelogLines.Length; $i++) {
    if ($changelogLines[$i] -match $headingRegex) {
        $sectionIndex = $i
        break
    }
}

if ($sectionIndex -lt 0) {
    throw "docs/CHANGELOG.md 中缺少「## $tag」章节，请先补充版本说明再执行发布。"
}

# 2. 读取 Shima.App.csproj 的当前 <Version>
$csprojContent = [IO.File]::ReadAllText($csprojPath, $utf8NoBom)
$versionPattern = '(<Version>)([^<]+)(</Version>)'
$match = [regex]::Match($csprojContent, $versionPattern)
if (-not $match.Success) {
    throw "Shima.App.csproj 中找不到 <Version>...</Version> 节点。"
}

$oldVersion = $match.Groups[2].Value.Trim()
$updatedContent = [regex]::Replace(
    $csprojContent,
    $versionPattern,
    { param($m) $m.Groups[1].Value + $cleanVersion + $m.Groups[3].Value },
    1)

Write-Host ("目标版本  : {0} ({1})" -f $cleanVersion, $tag) -ForegroundColor Cyan
Write-Host ("当前版本  : {0}" -f $oldVersion)
Write-Host ("CHANGELOG : 已找到第 {0} 行「{1}」" -f ($sectionIndex + 1), $changelogLines[$sectionIndex]) -ForegroundColor Green

if ($DryRun) {
    Write-Host ''
    Write-Host '[DryRun] 校验通过，未修改任何文件。' -ForegroundColor Yellow
    if ($oldVersion -eq $cleanVersion) {
        Write-Host ("  Shima.App.csproj <Version> 已是 {0}，无需修改。" -f $cleanVersion)
    } else {
        Write-Host ("  将把 Shima.App.csproj <Version> 从 {0} 更新为 {1}。" -f $oldVersion, $cleanVersion)
    }
} else {
    if ($oldVersion -eq $cleanVersion) {
        Write-Host ("Shima.App.csproj <Version> 已是 {0}，保持不变。" -f $cleanVersion) -ForegroundColor Green
    } else {
        [IO.File]::WriteAllText($csprojPath, $updatedContent, $utf8NoBom)
        $verifyContent = [IO.File]::ReadAllText($csprojPath, $utf8NoBom)
        $verifyMatch = [regex]::Match($verifyContent, $versionPattern)
        if (-not $verifyMatch.Success -or $verifyMatch.Groups[2].Value.Trim() -ne $cleanVersion) {
            throw "写入后回读校验失败：Shima.App.csproj <Version> 未等于 $cleanVersion"
        }
        Write-Host ("已更新 Shima.App.csproj：<Version>{0}</Version> -> <Version>{1}</Version>" -f $oldVersion, $cleanVersion) -ForegroundColor Green
    }
}

Write-Host ''
Write-Host '下一步发布命令：' -ForegroundColor Cyan
Write-Host '  dotnet build Shima.slnx -c Release --nologo'
Write-Host '  dotnet run --project tools/WeatherProbe/WeatherProbe.csproj -c Release --no-build -- --selftest'
Write-Host ("  git add src/Shima.App/Shima.App.csproj docs/CHANGELOG.md; git commit -m `"release: {0}`"" -f $tag)
Write-Host ("  git tag -a {0} -m `"Shima {0}`"" -f $tag)
Write-Host ("  git push origin main; git push origin {0}" -f $tag)
