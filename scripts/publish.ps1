param(
    [ValidateSet('All', 'Lite', 'Subtitle', 'Full', 'Patch')]
    [string]$Variant = 'All',
    [ValidatePattern('^[a-zA-Z0-9_-]+$')]
    [string]$OutputName,
    [switch]$NoRestore
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'src\IptvDesktop\IptvDesktop.csproj'
$publishRoot = Join-Path $root 'publish'
$seedStore = Join-Path $publishRoot 'logo-seed-store'
if ($OutputName) {
    $publishRoot = Join-Path $publishRoot $OutputName
    if (Test-Path -LiteralPath $publishRoot) { throw "独立发布目录已存在：$publishRoot" }
    New-Item -ItemType Directory -Path $publishRoot | Out-Null
}
$runId = [guid]::NewGuid().ToString('N')
$stage = Join-Path $publishRoot "_stage-$runId"
$patchStage = Join-Path $publishRoot "_patch-$runId"
$liteOut = Join-Path $publishRoot 'IPTV-纯净版'
$subtitleOut = Join-Path $publishRoot 'IPTV-字幕版'
$fullOut = Join-Path $publishRoot 'IPTV-完整翻译版'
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

# 临时目录和成品目录均限定为本次发布根目录下的直接子目录。
function Assert-PublishDirectory {
    param([string]$Path)
    $full = [IO.Path]::GetFullPath($Path)
    if ([IO.Path]::GetDirectoryName($full) -ne [IO.Path]::GetFullPath($publishRoot) -or
        $full -notin @($stage, $patchStage, $liteOut, $subtitleOut, $fullOut)) {
        throw "发布路径超出预期范围：$full"
    }
    if ((Test-Path -LiteralPath $full) -and
        ((Get-Item -LiteralPath $full -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "发布路径不能为链接：$full"
    }
}

function Assert-PublishFiles {
    param([string]$Directory, [string[]]$Files)
    foreach ($file in $Files) {
        $path = Join-Path $Directory $file
        if (-not (Test-Path -LiteralPath $path -PathType Leaf) -or (Get-Item -LiteralPath $path).Length -eq 0) {
            throw "发布产物缺失或为空：$path"
        }
    }
}

function Assert-Edition {
    param([string]$Directory, [switch]$WithSubtitles)
    Assert-PublishFiles $Directory ($requiredPublishFiles + @(
        'vlc\libvlc.dll', 'vlc\libvlccore.dll', 'vlc\plugins\access\libhttp_plugin.dll',
        'vlc\plugins\access\libhttps_plugin.dll', 'vlc\plugins\audio_output\libamem_plugin.dll',
        'data\index.m3u', 'Resources\country-language-map.json'
    ))
    if (Test-Path -LiteralPath (Join-Path $Directory 'vlc\plugins\plugins')) {
        throw "VLC 插件目录重复嵌套：$Directory"
    }
    if (-not (Get-ChildItem -LiteralPath (Join-Path $Directory 'themes') -Filter '*.json' -File |
            Where-Object { $_.Length -gt 0 } | Select-Object -First 1)) {
        throw "缺少主题文件：$Directory"
    }
    if ($seedCount -gt 0) { Assert-PublishFiles $Directory @('logos-seed.zip') }
    if ($WithSubtitles) {
        Assert-PublishFiles $Directory @('Config\subtitle.json', 'Whisper.net.dll',
            'runtimes\win-x64\whisper.dll', 'runtimes\win-x64\ggml-whisper.dll',
            'runtimes\win-x64\ggml-base-whisper.dll', 'runtimes\win-x64\ggml-cpu-whisper.dll')
        $models = Join-Path $Directory 'Models'
        if (-not (Test-Path -LiteralPath $models -PathType Container) -or
            (Get-ChildItem -LiteralPath $models -Force | Select-Object -First 1)) {
            throw "字幕版和完整版应包含空 Models 目录：$Directory"
        }
    } else {
        foreach ($sub in @('Config', 'Models', 'runtimes')) {
            if (Test-Path -LiteralPath (Join-Path $Directory $sub)) { throw "纯净版包含额外目录：$sub" }
        }
    }
    Write-Host "已验证自包含多文件发布目录 $Directory"
}

Write-Host 'Publishing self-contained multi-file app to stage (runtime DLLs as separate files for small DLL-only patches)...'
$publishArgs = @('publish', $project, '-c', 'Release', '-o', $stage)
if ($NoRestore) { $publishArgs += '--no-restore' }
# win-x64、自包含、多文件均从 IptvDesktop.csproj 继承。
& dotnet @publishArgs
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed: $LASTEXITCODE" }

$requiredPublishFiles = @('IptvDesktop.exe', 'IptvDesktop.dll', 'IptvDesktop.deps.json',
    'IptvDesktop.runtimeconfig.json', 'hostfxr.dll', 'hostpolicy.dll', 'coreclr.dll',
    'System.Private.CoreLib.dll', 'System.Windows.Forms.dll', 'LibVLCSharp.dll', 'LibVLCSharp.WinForms.dll')
Assert-PublishFiles $stage $requiredPublishFiles
Add-Type -AssemblyName System.IO.Compression.FileSystem

if ($Variant -ne 'Patch') {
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

    Assert-PublishDirectory $TargetDir
    if (Test-Path -LiteralPath $TargetDir) {
        Remove-Item -LiteralPath $TargetDir -Recurse -Force
    }
    New-Item -ItemType Directory -Path $TargetDir | Out-Null
    Get-ChildItem -LiteralPath $stage | Where-Object { $_.Name -notin @('Config', 'Models', 'runtimes') } |
        Copy-Item -Destination $TargetDir -Recurse -Force
}

function Copy-SubtitleBundle {
    param([string]$TargetDir)
    Copy-StageToTarget -TargetDir $TargetDir
    Copy-Item -LiteralPath (Join-Path $stage 'Config') -Destination $TargetDir -Recurse
    New-Item -ItemType Directory -Path (Join-Path $TargetDir 'Models') | Out-Null
    # 使用本项目实际还原的版本，避免从全局 NuGet 缓存挑选了其他版本。
    foreach ($relative in @('runtimes\win-x64', 'runtimes\vulkan\win-x64')) {
        $from = Join-Path $stage $relative
        if (Test-Path -LiteralPath (Join-Path $from 'whisper.dll')) {
            $to = Join-Path $TargetDir $relative
            New-Item -ItemType Directory -Path $to -Force | Out-Null
            Get-ChildItem -LiteralPath $from -Filter '*.dll' -File | Copy-Item -Destination $to
        }
    }
    Assert-Edition $TargetDir -WithSubtitles
}

if ($Variant -in @('All', 'Lite')) {
    Write-Host "Creating Lite edition -> $liteOut"
    Copy-StageToTarget -TargetDir $liteOut
    Assert-Edition $liteOut
}

if ($Variant -in @('All', 'Subtitle')) {
    Write-Host "Creating Subtitle edition (empty Models directory; models downloaded separately) -> $subtitleOut"
    Copy-SubtitleBundle -TargetDir $subtitleOut
}

if ($Variant -in @('All', 'Full')) {
    Write-Host "Creating Full Subtitle & Translation edition (empty Models directory; models downloaded separately) -> $fullOut"
    Copy-SubtitleBundle -TargetDir $fullOut
}

# 生成轻量级增量更新包：只含应用代码 IptvDesktop.dll + 依赖/运行时清单 + 主题/资源/配置。
# 运行库 DLL（System.*.dll / coreclr.dll 等）已在完整版目录中，补丁不再重复下发（体积从 ~126MB 降到 ~1MB）。
# 前提：用户已安装多文件版（v1.13.0+）；单文件版用户需重装完整包一次，不再做形态迁移。
[xml]$csprojXml = Get-Content $project
$appVersion = ($csprojXml.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ } | Select-Object -First 1)
if ([string]::IsNullOrWhiteSpace($appVersion)) { $appVersion = '1.0.0' }
$patchZip = Join-Path $publishRoot "IptvDesktop-v$appVersion-Patch-win-x64.zip"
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
Assert-PublishFiles $patchStage @('IptvDesktop.dll', 'IptvDesktop.deps.json',
    'IptvDesktop.runtimeconfig.json', 'Config\subtitle.json', 'Resources\country-language-map.json')
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    $patchStage,
    $patchZip,
    [System.IO.Compression.CompressionLevel]::Optimal,
    $false)
$patchSizeMB = [math]::Round(((Get-Item $patchZip).Length) / 1MB, 1)
Write-Host ("Created small patch package -> {0} ({1} MB)" -f $patchZip, $patchSizeMB)
foreach ($dir in @($patchStage, $stage)) {
    Assert-PublishDirectory $dir
    Remove-Item -LiteralPath $dir -Recurse -Force
}
Write-Host 'Publish completed.'
