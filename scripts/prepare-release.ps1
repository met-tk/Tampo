param(
    [string]$Version = "",
    [string]$Tag = "",
    [string]$WindowsSetupPath = "",
    [string]$WindowsUpdatePath = "",
    [string]$AndroidApkPath = "",
    [string]$NotesFile = "",
    [string]$PreviousManifestPath = "",
    [string]$OutputDir = "",
    [switch]$Prerelease
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$githubOwner = "met-tk"
$githubRepo = "Tampo"
$releasesBase = "https://github.com/$githubOwner/$githubRepo/releases"

if ([string]::IsNullOrWhiteSpace($Version)) {
    $csproj = Get-Content -LiteralPath (Join-Path $repoRoot "Tampo.csproj") -Raw -Encoding UTF8
    if ($csproj -match '<Version>(\d+\.\d+\.\d+)</Version>') {
        $Version = $matches[1]
    } else {
        throw "无法从 Tampo.csproj 解析版本号，请显式传入 -Version 参数。"
    }
}
if ($Version -notmatch '^\d+\.\d+\.\d+$') {
    throw "版本号格式无效：$Version（应为 X.Y.Z）"
}
if ([string]::IsNullOrWhiteSpace($Tag)) {
    $Tag = "v$Version"
}
if ($Tag -notmatch '^v?\d+\.\d+\.\d+$') {
    throw "标签格式无效：$Tag（应为 vX.Y.Z 或 X.Y.Z）"
}
if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $repoRoot "Setup"
}
if (-not (Test-Path -LiteralPath $OutputDir)) {
    New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
}

function Assert-RegularNonEmptyFile([string]$filePath, [string]$label) {
    if (-not (Test-Path -LiteralPath $filePath -PathType Leaf)) {
        throw "$label 不存在：$filePath"
    }
    $item = Get-Item -LiteralPath $filePath -Force
    if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw "$label 不能是符号链接：$filePath"
    }
    if ($item.Length -le 0) {
        throw "$label 文件为空：$filePath"
    }
    return $item
}

function Describe-Asset([string]$filePath, [string]$targetTag) {
    $item = Assert-RegularNonEmptyFile $filePath "发布资产"
    $hash = (Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($hash -notmatch '^[0-9a-f]{64}$') {
        throw "SHA-256 计算结果异常：$($item.FullName)"
    }
    return [ordered]@{
        name = $item.Name
        size = [int64]$item.Length
        digest = "sha256:$hash"
        state = "uploaded"
        browser_download_url = "$releasesBase/download/$targetTag/$($item.Name)"
    }
}

$assetFiles = New-Object System.Collections.Generic.List[string]
if (-not [string]::IsNullOrWhiteSpace($WindowsSetupPath)) { $assetFiles.Add($WindowsSetupPath) }
if (-not [string]::IsNullOrWhiteSpace($WindowsUpdatePath)) { $assetFiles.Add($WindowsUpdatePath) }
if (-not [string]::IsNullOrWhiteSpace($AndroidApkPath)) { $assetFiles.Add($AndroidApkPath) }

if ($assetFiles.Count -eq 0) {
    throw "请至少指定一个发布资产（-WindowsSetupPath、-WindowsUpdatePath 或 -AndroidApkPath）。"
}

$assets = New-Object System.Collections.Generic.List[object]
$sumsLines = New-Object System.Collections.Generic.List[string]
$seenNames = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)

foreach ($file in $assetFiles) {
    $desc = Describe-Asset $file $Tag
    if ($seenNames.Add($desc.name)) {
        $assets.Add($desc)
        $sha = $desc.digest.Substring(7)
        $sumsLines.Add("$sha  $($desc.name)")
    }
}

$sumsName = "Tampo-v$Version-SHA256SUMS.txt"
$sumsPath = Join-Path $OutputDir $sumsName
[IO.File]::WriteAllText($sumsPath, ($sumsLines -join "`n") + "`n", (New-Object System.Text.UTF8Encoding($false)))
$sumsDesc = Describe-Asset $sumsPath $Tag
$assets.Add($sumsDesc)

$body = ""
if (-not [string]::IsNullOrWhiteSpace($NotesFile)) {
    Assert-RegularNonEmptyFile $NotesFile "发布说明文件" | Out-Null
    $body = [IO.File]::ReadAllText($NotesFile, [System.Text.Encoding]::UTF8).Trim()
}

$currentEntry = [ordered]@{
    tag_name = $Tag
    html_url = "$releasesBase/tag/$Tag"
    draft = $false
    prerelease = [bool]$Prerelease
    published_at = (Get-Date).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ")
    body = $body
    assets = $assets.ToArray()
}

function Has-WindowsAsset($entry) {
    if ($null -eq $entry.assets) { return $false }
    foreach ($a in $entry.assets) {
        if ($a.name -match '^Tampo_(Update|Setup)_v\d+\.\d+\.\d+\.exe$') { return $true }
    }
    return $false
}

function Has-AndroidAsset($entry) {
    if ($null -eq $entry.assets) { return $false }
    foreach ($a in $entry.assets) {
        if ($a.name -match '^Tampo(_v\d+\.\d+\.\d+|-\d+\.\d+\.\d+-android(-release)?)\.apk$') { return $true }
    }
    return $false
}

$history = New-Object System.Collections.Generic.List[object]
if (-not [string]::IsNullOrWhiteSpace($PreviousManifestPath) -and (Test-Path -LiteralPath $PreviousManifestPath -PathType Leaf)) {
    Assert-RegularNonEmptyFile $PreviousManifestPath "历史清单文件" | Out-Null
    $rawPrev = [IO.File]::ReadAllText($PreviousManifestPath, [System.Text.Encoding]::UTF8) | ConvertFrom-Json
    foreach ($item in $rawPrev) {
        if ($item.tag_name -eq $Tag) { continue }
        $history.Add($item)
    }
}

# 滑动窗口：保留最新 10 条正式发布，并确保最新 Windows 有效条目与最新 Android 有效条目同时存在。
$combined = New-Object System.Collections.Generic.List[object]
$combined.Add($currentEntry)

$latestWinKept = (-not $Prerelease) -and (Has-WindowsAsset $currentEntry)
$latestAndroidKept = (-not $Prerelease) -and (Has-AndroidAsset $currentEntry)

foreach ($old in $history) {
    $isFormal = (-not [bool]$old.draft) -and (-not [bool]$old.prerelease)
    $needWin = $isFormal -and (-not $latestWinKept) -and (Has-WindowsAsset $old)
    $needAndroid = $isFormal -and (-not $latestAndroidKept) -and (Has-AndroidAsset $old)
    if ($combined.Count -lt 10 -or $needWin -or $needAndroid) {
        $combined.Add($old)
        if ($needWin) { $latestWinKept = $true }
        if ($needAndroid) { $latestAndroidKept = $true }
    }
}

$manifestPath = Join-Path $OutputDir "Tampo-updates.json"
$jsonText = $combined.ToArray() | ConvertTo-Json -Depth 10
# PowerShell 5.1 单个对象时 ConvertTo-Json 不包裹数组，强制确保为 JSON 数组。
if (-not $jsonText.TrimStart().StartsWith("[")) {
    $jsonText = "[$jsonText]"
}
[IO.File]::WriteAllText($manifestPath, $jsonText + "`n", (New-Object System.Text.UTF8Encoding($false)))

# 离线自检
$parsedCheck = [IO.File]::ReadAllText($manifestPath, [System.Text.Encoding]::UTF8) | ConvertFrom-Json
if ($null -eq $parsedCheck -or $parsedCheck.Count -lt 1) {
    throw "清单自检失败：生成的 Tampo-updates.json 为空。"
}
foreach ($entry in $parsedCheck) {
    if ($entry.html_url -notmatch "^https://github\.com/$githubOwner/$githubRepo/releases/tag/") {
        throw "清单自检失败：非法的 html_url ($($entry.html_url))"
    }
    foreach ($asset in $entry.assets) {
        if ($asset.browser_download_url -notmatch "^https://github\.com/$githubOwner/$githubRepo/releases/download/") {
            throw "清单自检失败：非法的资产下载链接 ($($asset.browser_download_url))"
        }
        if ($asset.digest -notmatch '^sha256:[0-9a-f]{64}$') {
            throw "清单自检失败：非法的 SHA-256 摘要 ($($asset.name))"
        }
    }
}

Write-Output "已生成并校验清单与校验和："
foreach ($asset in $assets) {
    Write-Output "  - $($asset.name) ($($asset.size) bytes)"
}
Write-Output "  - Tampo-updates.json ($($parsedCheck.Count) entries)"
Write-Output "输出路径：$manifestPath"
Write-Output "校验路径：$sumsPath"
