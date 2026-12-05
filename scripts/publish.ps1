param(
    [ValidateSet('All', 'Lite', 'Subtitle', 'Full')]
    [string]$Variant = 'All'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'src\IptvDesktop\IptvDesktop.csproj'
$publishRoot = Join-Path $root 'publish'
$stage = Join-Path $publishRoot '_stage'
$liteOut = Join-Path $publishRoot 'IPTV-纯净版'
$subtitleOut = Join-Path $publishRoot 'IPTV-字幕版'
$fullOut = Join-Path $publishRoot 'IPTV-完整翻译版'
$addonOut = Join-Path $publishRoot 'IPTV-日韩语字幕扩展包'
$seedStore = Join-Path $publishRoot 'logo-seed-store'
$logoSeedSrc = Join-Path $env:LOCALAPPDATA 'IptvDesktop\v1\logos'
$zip = Join-Path $root 'vendor\vlc-3.0.24-win64.zip'
$vlc = Join-Path $root 'vendor\vlc'
$sevenZip = 'C:\Program Files\7-Zip\7z.exe'

if (-not (Test-Path (Join-Path $vlc 'libvlc.dll')) -and (Test-Path $zip)) {
    Write-Host 'Unpacking portable VLC runtime...'
    & $sevenZip x $zip "-o$vlc" -y | Out-Null
    $nested = Join-Path $vlc 'vlc-3.0.24'
    if (Test-Path $nested) {
        Get-ChildItem $nested | Move-Item -Destination $vlc -Force
    }
}

# 合并历史发布包中的台标种子到持久种子库
if (-not (Test-Path $seedStore)) { New-Item -ItemType Directory -Path $seedStore | Out-Null }
foreach ($legacyDir in @((Join-Path $publishRoot 'app'), $liteOut, $subtitleOut)) {
    $oldSeed = Join-Path $legacyDir 'logos-seed'
    if (Test-Path $oldSeed) {
        Write-Host "Merging logo seed from $legacyDir..."
        Get-ChildItem $oldSeed -Filter '*.img' | ForEach-Object {
            $dst = Join-Path $seedStore $_.Name
            if (-not (Test-Path $dst)) { Copy-Item $_.FullName $dst }
        }
    }
}

# 清理旧版 publish\app 与本次待重建目录
foreach ($dir in @((Join-Path $publishRoot 'app'), $stage)) {
    if (Test-Path $dir) { cmd /c rd /s /q $dir }
}
if ($Variant -in @('All', 'Lite') -and (Test-Path $liteOut)) { cmd /c rd /s /q $liteOut }
if ($Variant -in @('All', 'Subtitle')) {
    foreach ($dir in @($subtitleOut, $addonOut)) {
        if (Test-Path $dir) { cmd /c rd /s /q $dir }
    }
}
if ($Variant -eq 'Full' -and (Test-Path $fullOut)) { cmd /c rd /s /q $fullOut }

Write-Host 'Publishing self-contained single-file app to stage...'
& dotnet publish $project -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o $stage
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed: $LASTEXITCODE" }

# 剥离 stage 里的 Models/runtimes/Config，保证 stage 是纯粹基座
foreach ($sub in @('Models', 'runtimes', 'Config')) {
    $p = Join-Path $stage $sub
    if (Test-Path $p) { cmd /c rd /s /q $p }
}

if (-not (Test-Path (Join-Path $vlc 'libvlc.dll'))) {
    Write-Warning 'VLC runtime not found; embedded player will be unavailable.'
} else {
    $vlcOut = Join-Path $stage 'vlc'
    New-Item -ItemType Directory -Path $vlcOut -Force | Out-Null
    Copy-Item (Join-Path $vlc 'libvlc.dll') $vlcOut -Force
    Copy-Item (Join-Path $vlc 'libvlccore.dll') $vlcOut -Force
    Copy-Item (Join-Path $vlc 'plugins') (Join-Path $vlcOut 'plugins') -Recurse -Force
}

$themesSrc = Join-Path $root 'themes'
if (Test-Path $themesSrc) {
    $themesOut = Join-Path $stage 'themes'
    New-Item -ItemType Directory -Path $themesOut -Force | Out-Null
    Copy-Item (Join-Path $themesSrc '*') $themesOut -Force
}

$m3uSrc = Join-Path $root 'data\index.m3u'
if (Test-Path $m3uSrc) {
    $dataOut = Join-Path $stage 'data'
    New-Item -ItemType Directory -Path $dataOut -Force | Out-Null
    Copy-Item $m3uSrc (Join-Path $dataOut 'index.m3u') -Force
    Write-Host ("Bundled M3U: {0:N1} MB" -f ((Get-Item $m3uSrc).Length / 1MB))
}

Write-Host 'Bundling logo seed cache into stage...'
if (Test-Path $logoSeedSrc) {
    Get-ChildItem $logoSeedSrc -Filter '*.img' | ForEach-Object {
        $dst = Join-Path $seedStore $_.Name
        if (-not (Test-Path $dst)) { Copy-Item $_.FullName $dst }
    }
}
$logoSeedOut = Join-Path $stage 'logos-seed'
New-Item -ItemType Directory -Path $logoSeedOut -Force | Out-Null
Get-ChildItem $seedStore -Filter '*.img' | ForEach-Object { Copy-Item $_.FullName $logoSeedOut -Force }
$seedFiles = Get-ChildItem $logoSeedOut -Filter '*.img'
$seedSizeMB = [math]::Round((($seedFiles | Measure-Object Length -Sum).Sum) / 1MB, 1)
Write-Host ("Logo seed bundled: {0} files, {1} MB" -f $seedFiles.Count, $seedSizeMB)

function Copy-SubtitleBundle {
    param(
        [string]$TargetDir,
        [bool]$IncludeMultilingual
    )

    Copy-Item $stage $TargetDir -Recurse -Force

    $cfgSrc = Join-Path $root 'Config'
    if (Test-Path $cfgSrc) {
        Copy-Item $cfgSrc (Join-Path $TargetDir 'Config') -Recurse -Force
    }

    $modelsOut = Join-Path $TargetDir 'Models'
    New-Item -ItemType Directory -Force -Path $modelsOut | Out-Null
    $baseEn = Join-Path $root 'Models\ggml-base.en.bin'
    if (Test-Path $baseEn) {
        Copy-Item $baseEn (Join-Path $modelsOut 'ggml-base.en.bin') -Force
        Write-Host "Bundled Models/ggml-base.en.bin -> $TargetDir"
    } else {
        Write-Warning 'Models/ggml-base.en.bin not found; English subtitle recognition will be unavailable.'
    }

    if ($IncludeMultilingual) {
        $small = Join-Path $root 'Models\ggml-small.bin'
        if (Test-Path $small) {
            Copy-Item $small (Join-Path $modelsOut 'ggml-small.bin') -Force
            Write-Host "Bundled Models/ggml-small.bin -> $TargetDir"
        } else {
            Write-Warning 'Models/ggml-small.bin not found; Japanese/Korean subtitle recognition will be unavailable.'
        }
    }

    $whisperOut = Join-Path $TargetDir 'runtimes\win-x64'
    $whisperPkgDir = Get-ChildItem (Join-Path $env:USERPROFILE '.nuget\packages\whisper.net.runtime') -Directory -ErrorAction SilentlyContinue |
        Sort-Object Name -Descending |
        Select-Object -First 1
    if ($whisperPkgDir) {
        $whisperSrc = Join-Path $whisperPkgDir.FullName 'build\win-x64'
        if (Test-Path (Join-Path $whisperSrc 'whisper.dll')) {
            New-Item -ItemType Directory -Force -Path $whisperOut | Out-Null
            Copy-Item (Join-Path $whisperSrc '*.dll') $whisperOut -Force
            Write-Host "Bundled Whisper.net.Runtime win-x64 DLLs -> $TargetDir"
        }
    }
}

if ($Variant -in @('All', 'Lite')) {
    Write-Host "Creating Lite edition -> $liteOut"
    Copy-Item $stage $liteOut -Recurse -Force
}

if ($Variant -in @('All', 'Subtitle')) {
    Write-Host "Creating Subtitle (English base.en) edition -> $subtitleOut"
    Copy-SubtitleBundle -TargetDir $subtitleOut -IncludeMultilingual $false

    # 分离日韩语多语种模型扩展包，控制字幕版基础包体积
    $smallModel = Join-Path $root 'Models\ggml-small.bin'
    if (Test-Path $smallModel) {
        $addonModels = Join-Path $addonOut 'Models'
        New-Item -ItemType Directory -Force -Path $addonModels | Out-Null
        Copy-Item $smallModel (Join-Path $addonModels 'ggml-small.bin') -Force
        @'
IPTV 播放器 — 日语 / 韩语字幕扩展模型包
==========================================

使用方法：
1. 将本文件夹内的 Models 目录复制到「IPTV-字幕版」根目录中合并（确保生成 Models\ggml-small.bin）。
2. 启动播放器，右键点击底部「字幕」按钮，即可切换：
   - 识别语言：日语 (ja · small)
   - 识别语言：韩语 (ko · small)
'@ | Set-Content (Join-Path $addonOut '使用说明.txt') -Encoding UTF8
        Write-Host "Created Japanese/Korean addon pack -> $addonOut"
    }
}

if ($Variant -eq 'Full') {
    Write-Host "Creating Full Subtitle & Translation (en/ja/ko) edition -> $fullOut"
    Copy-SubtitleBundle -TargetDir $fullOut -IncludeMultilingual $true
}

if (Test-Path $stage) { cmd /c rd /s /q $stage }
Write-Host 'Publish completed.'
