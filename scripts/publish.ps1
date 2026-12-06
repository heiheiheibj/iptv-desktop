param(
    [ValidateSet('All', 'Lite', 'Subtitle', 'Full', 'Patch')]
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

Add-Type -AssemblyName System.IO.Compression.FileSystem

$themesSrc = Join-Path $root 'themes'
if (Test-Path $themesSrc) {
    $themesOut = Join-Path $stage 'themes'
    New-Item -ItemType Directory -Path $themesOut -Force | Out-Null
    Copy-Item (Join-Path $themesSrc '*') $themesOut -Force
}

if ($Variant -ne 'Patch') {
    if (-not (Test-Path (Join-Path $vlc 'libvlc.dll'))) {
        Write-Warning 'VLC runtime not found; embedded player will be unavailable.'
    } else {
        $vlcOut = Join-Path $stage 'vlc'
        New-Item -ItemType Directory -Path $vlcOut -Force | Out-Null
        Copy-Item (Join-Path $vlc 'libvlc.dll') $vlcOut -Force
        Copy-Item (Join-Path $vlc 'libvlccore.dll') $vlcOut -Force
        Copy-Item (Join-Path $vlc 'plugins') (Join-Path $vlcOut 'plugins') -Recurse -Force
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
    $seedZipOut = Join-Path $stage 'logos-seed.zip'
    if (Test-Path $seedZipOut) { Remove-Item $seedZipOut -Force }
    $seedCount = (Get-ChildItem $seedStore -Filter '*.img').Count
    if ($seedCount -gt 0) {
        [System.IO.Compression.ZipFile]::CreateFromDirectory(
            $seedStore,
            $seedZipOut,
            [System.IO.Compression.CompressionLevel]::Fastest,
            $false)
        $zipSizeMB = [math]::Round(((Get-Item $seedZipOut).Length) / 1MB, 1)
        Write-Host ("Logo seed bundled: {0} files -> logos-seed.zip ({1} MB)" -f $seedCount, $zipSizeMB)
    } else {
        Write-Host 'Logo seed store empty; skipped logos-seed.zip.'
    }
}

function Copy-StageToTarget {
    param([string]$TargetDir)

    New-Item -ItemType Directory -Force -Path $TargetDir | Out-Null
    & robocopy $stage $TargetDir /MIR /R:3 /W:1 /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) {
        throw "robocopy failed for $TargetDir (exit code $LASTEXITCODE)"
    }
}

function Copy-SubtitleBundle {
    param(
        [string]$TargetDir,
        [bool]$IncludeMultilingual
    )

    Copy-StageToTarget -TargetDir $TargetDir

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
        foreach ($extra in @('ggml-small.bin', 'ggml-small-cantonese.bin')) {
            $src = Join-Path $root "Models\$extra"
            if (Test-Path $src) {
                Copy-Item $src (Join-Path $modelsOut $extra) -Force
                Write-Host "Bundled Models/$extra -> $TargetDir"
            } else {
                Write-Warning "Models/$extra not found; some languages may fall back."
            }
        }
    }

    foreach ($runtime in @(
        @{ Package = 'whisper.net.runtime'; RelTarget = 'runtimes\win-x64'; Label = 'Whisper CPU win-x64 DLLs' },
        @{ Package = 'whisper.net.runtime.vulkan'; RelTarget = 'runtimes\vulkan\win-x64'; Label = 'Whisper Vulkan GPU win-x64 DLLs' }
    )) {
        $pkgDir = Get-ChildItem (Join-Path $env:USERPROFILE ".nuget\packages\$($runtime.Package)") -Directory -ErrorAction SilentlyContinue |
            Sort-Object Name -Descending |
            Select-Object -First 1
        if ($pkgDir) {
            $srcDir = Join-Path $pkgDir.FullName 'build\win-x64'
            if (Test-Path (Join-Path $srcDir 'whisper.dll')) {
                $dstDir = Join-Path $TargetDir $runtime.RelTarget
                New-Item -ItemType Directory -Force -Path $dstDir | Out-Null
                Copy-Item (Join-Path $srcDir '*.dll') $dstDir -Force
                Write-Host "Bundled $($runtime.Label) -> $TargetDir"
            }
        }
    }
}

if ($Variant -in @('All', 'Lite')) {
    Write-Host "Creating Lite edition -> $liteOut"
    Copy-StageToTarget -TargetDir $liteOut
}

if ($Variant -in @('All', 'Subtitle')) {
    Write-Host "Creating Subtitle (English base.en) edition -> $subtitleOut"
    Copy-SubtitleBundle -TargetDir $subtitleOut -IncludeMultilingual $false

    # 分离日韩粤语多语种模型扩展包，控制字幕版基础包体积
    $addonModels = Join-Path $addonOut 'Models'
    $copiedAddon = $false
    foreach ($extra in @('ggml-small.bin', 'ggml-small-cantonese.bin')) {
        $srcModel = Join-Path $root "Models\$extra"
        if (Test-Path $srcModel) {
            New-Item -ItemType Directory -Force -Path $addonModels | Out-Null
            Copy-Item $srcModel (Join-Path $addonModels $extra) -Force
            $copiedAddon = $true
        }
    }
    if ($copiedAddon) {
        @'
IPTV 播放器 — 日语 / 韩语 / 粤语字幕扩展模型包
=================================================

使用方法：
1. 将本文件夹内的 Models 目录复制到「IPTV-字幕版」根目录中合并。
2. 启动播放器，右键点击底部「字幕」按钮，即可切换：
   - 识别语言：日语 (ja · small)
   - 识别语言：韩语 (ko · small)
   - 识别语言：粤语 (yue · 社区微调)
'@ | Set-Content (Join-Path $addonOut '使用说明.txt') -Encoding UTF8
        Write-Host "Created Japanese/Korean/Cantonese addon pack -> $addonOut"
    }
}

if ($Variant -eq 'Full') {
    Write-Host "Creating Full Subtitle & Translation (en/ja/ko) edition -> $fullOut"
    Copy-SubtitleBundle -TargetDir $fullOut -IncludeMultilingual $true
}

# 生成轻量级增量更新包（仅主程序 IptvDesktop.exe + 主题/资源配置，不含 VLC/Models/台标种子），
# 供已安装任意版本的用户通过内置更新器一键小包升级。
[xml]$csprojXml = Get-Content $project
$appVersion = ($csprojXml.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ } | Select-Object -First 1)
if ([string]::IsNullOrWhiteSpace($appVersion)) { $appVersion = '1.0.0' }
$patchZip = Join-Path $publishRoot "IptvDesktop-v$appVersion-Patch-win-x64.zip"
$patchStage = Join-Path $publishRoot '_patch_stage'
if (Test-Path $patchStage) { cmd /c rd /s /q $patchStage }
if (Test-Path $patchZip) { Remove-Item $patchZip -Force }
New-Item -ItemType Directory -Force -Path $patchStage | Out-Null
Copy-Item (Join-Path $stage 'IptvDesktop.exe') $patchStage -Force
foreach ($lightSub in @('themes', 'Resources')) {
    $srcSub = Join-Path $stage $lightSub
    if (Test-Path $srcSub) {
        Copy-Item $srcSub (Join-Path $patchStage $lightSub) -Recurse -Force
    }
}
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    $patchStage,
    $patchZip,
    [System.IO.Compression.CompressionLevel]::Optimal,
    $false)
$patchSizeMB = [math]::Round(((Get-Item $patchZip).Length) / 1MB, 1)
Write-Host ("Created small patch package -> {0} ({1} MB)" -f $patchZip, $patchSizeMB)
if (Test-Path $patchStage) { cmd /c rd /s /q $patchStage }

if (Test-Path $stage) { cmd /c rd /s /q $stage }
Write-Host 'Publish completed.'
