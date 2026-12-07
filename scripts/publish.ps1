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

# 发布前检查是否有正在运行的 IptvDesktop 进程，避免清理或 robocopy 被文件锁打断
$runningIptv = Get-Process -Name 'IptvDesktop' -ErrorAction SilentlyContinue
if ($runningIptv) {
    $pids = ($runningIptv | ForEach-Object { $_.Id }) -join ', '
    throw "检测到正在运行的 IptvDesktop.exe（PID: $pids），请先完全关闭播放器后再执行发布脚本。"
}

# 清理旧版 publish\app 与本次待重建目录（路径统一加双引号，避免工作区含空格时 rd 误拆参）
foreach ($dir in @((Join-Path $publishRoot 'app'), $stage)) {
    if (Test-Path $dir) { & cmd.exe /c "rd /s /q `"$dir`"" }
}
if ($Variant -in @('All', 'Lite') -and (Test-Path $liteOut)) { & cmd.exe /c "rd /s /q `"$liteOut`"" }
if ($Variant -in @('All', 'Subtitle')) {
    foreach ($dir in @($subtitleOut, $addonOut)) {
        if (Test-Path $dir) { & cmd.exe /c "rd /s /q `"$dir`"" }
    }
}
if ($Variant -in @('All', 'Full') -and (Test-Path $fullOut)) { & cmd.exe /c "rd /s /q `"$fullOut`"" }

Write-Host 'Publishing self-contained multi-file app to stage (runtime DLLs as separate files for small DLL-only patches)...'
& dotnet publish $project -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -p:IncludeNativeLibrariesForSelfExtract=false -o $stage
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed: $LASTEXITCODE" }

# 剥离 stage 里的 Models/runtimes/Config，保证 stage 是纯粹基座
foreach ($sub in @('Models', 'runtimes', 'Config')) {
    $p = Join-Path $stage $sub
    if (Test-Path $p) { & cmd.exe /c "rd /s /q `"$p`"" }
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
        throw "缺少关键运行库：$vlc\libvlc.dll（请先确认 vendor\vlc 或 vlc-3.0.24-win64.zip 完整），已中止构建以免产出无播放器残次包。"
    }
    $vlcOut = Join-Path $stage 'vlc'
    New-Item -ItemType Directory -Path $vlcOut -Force | Out-Null
    Copy-Item (Join-Path $vlc 'libvlc.dll') $vlcOut -Force
    Copy-Item (Join-Path $vlc 'libvlccore.dll') $vlcOut -Force
    Copy-Item (Join-Path $vlc 'plugins') (Join-Path $vlcOut 'plugins') -Recurse -Force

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
    if (-not (Test-Path $baseEn)) {
        throw "缺少英文语音模型：$baseEn，已中止构建以免产出无字幕能力残次包。"
    }
    Copy-Item $baseEn (Join-Path $modelsOut 'ggml-base.en.bin') -Force
    Write-Host "Bundled Models/ggml-base.en.bin -> $TargetDir"

    if ($IncludeMultilingual) {
        foreach ($extra in @('ggml-small.bin', 'ggml-small-cantonese.bin')) {
            $src = Join-Path $root "Models\$extra"
            if (-not (Test-Path $src)) {
                throw "完整翻译版缺少多语种模型：$src，已中止构建。"
            }
            Copy-Item $src (Join-Path $modelsOut $extra) -Force
            Write-Host "Bundled Models/$extra -> $TargetDir"
        }
    }

    foreach ($runtime in @(
        @{ Package = 'whisper.net.runtime'; RelTarget = 'runtimes\win-x64'; Label = 'Whisper CPU win-x64 DLLs'; Required = $true },
        @{ Package = 'whisper.net.runtime.vulkan'; RelTarget = 'runtimes\vulkan\win-x64'; Label = 'Whisper Vulkan GPU win-x64 DLLs'; Required = $false }
    )) {
        $pkgDir = Get-ChildItem (Join-Path $env:USERPROFILE ".nuget\packages\$($runtime.Package)") -Directory -ErrorAction SilentlyContinue |
            Sort-Object Name -Descending |
            Select-Object -First 1
        $srcDir = if ($pkgDir) { Join-Path $pkgDir.FullName 'build\win-x64' } else { $null }
        if ($srcDir -and (Test-Path (Join-Path $srcDir 'whisper.dll'))) {
            $dstDir = Join-Path $TargetDir $runtime.RelTarget
            New-Item -ItemType Directory -Force -Path $dstDir | Out-Null
            Copy-Item (Join-Path $srcDir '*.dll') $dstDir -Force
            Write-Host "Bundled $($runtime.Label) -> $TargetDir"
        } elseif ($runtime.Required) {
            throw "缺少关键原生运行库 $($runtime.Package)（whisper.dll），请先执行 dotnet restore。"
        } else {
            Write-Warning "可选 GPU 运行库 $($runtime.Package) 未找到，跳过 Vulkan 加速库打包。"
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

if ($Variant -in @('All', 'Full')) {
    Write-Host "Creating Full Subtitle & Translation (en/ja/ko) edition -> $fullOut"
    Copy-SubtitleBundle -TargetDir $fullOut -IncludeMultilingual $true
}

# 生成轻量级增量更新包：只含应用代码 IptvDesktop.dll + 依赖/运行时清单 + 主题/资源/配置。
# 运行库 DLL（System.*.dll / coreclr.dll 等）已在完整版目录中，补丁不再重复下发（体积从 ~126MB 降到 ~1MB）。
# 前提：用户已安装多文件版（v1.13.0+）；单文件版用户需重装完整包一次，不再做形态迁移。
[xml]$csprojXml = Get-Content $project
$appVersion = ($csprojXml.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ } | Select-Object -First 1)
if ([string]::IsNullOrWhiteSpace($appVersion)) { $appVersion = '1.0.0' }
$patchZip = Join-Path $publishRoot "IptvDesktop-v$appVersion-Patch-win-x64.zip"
$patchStage = Join-Path $publishRoot '_patch_stage'
if (Test-Path $patchStage) { & cmd.exe /c "rd /s /q `"$patchStage`"" }
if (Test-Path $patchZip) { Remove-Item $patchZip -Force }
New-Item -ItemType Directory -Force -Path $patchStage | Out-Null
foreach ($lightFile in @('IptvDesktop.dll', 'IptvDesktop.deps.json', 'IptvDesktop.runtimeconfig.json')) {
    $srcFile = Join-Path $stage $lightFile
    if (Test-Path $srcFile) {
        Copy-Item $srcFile (Join-Path $patchStage $lightFile) -Force
    } else {
        throw "缺少补丁必需文件：$srcFile"
    }
}
foreach ($lightSub in @('themes', 'Resources')) {
    $srcSub = Join-Path $stage $lightSub
    if (Test-Path $srcSub) {
        Copy-Item $srcSub (Join-Path $patchStage $lightSub) -Recurse -Force
    }
}
# 配置模板随补丁下发（用户实际配置在 LocalAppData，不会被覆盖）。
$patchConfigSrc = Join-Path $root 'Config'
if (Test-Path $patchConfigSrc) {
    Copy-Item $patchConfigSrc (Join-Path $patchStage 'Config') -Recurse -Force
}
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    $patchStage,
    $patchZip,
    [System.IO.Compression.CompressionLevel]::Optimal,
    $false)
$patchSizeMB = [math]::Round(((Get-Item $patchZip).Length) / 1MB, 1)
Write-Host ("Created small patch package -> {0} ({1} MB)" -f $patchZip, $patchSizeMB)
if (Test-Path $patchStage) { & cmd.exe /c "rd /s /q `"$patchStage`"" }

if (Test-Path $stage) { & cmd.exe /c "rd /s /q `"$stage`"" }
Write-Host 'Publish completed.'
