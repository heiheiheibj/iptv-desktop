$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'src\IptvDesktop\IptvDesktop.csproj'
$out = Join-Path $root 'publish\app'
$seedStore = Join-Path $root 'publish\logo-seed-store'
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

# 删除输出目录前，把上一次发布包的台标种子并入持久种子库（避免重打包时种子缩水）。
if (-not (Test-Path $seedStore)) { New-Item -ItemType Directory -Path $seedStore | Out-Null }
$oldSeed = Join-Path $out 'logos-seed'
if (Test-Path $oldSeed) {
    Write-Host 'Merging previous logo seed into persistent store...'
    Get-ChildItem $oldSeed -Filter '*.img' | ForEach-Object {
        $dst = Join-Path $seedStore $_.Name
        if (-not (Test-Path $dst)) { Copy-Item $_.FullName $dst }
    }
}

if (Test-Path $out) {
    cmd /c rd /s /q $out
}

Write-Host 'Publishing self-contained single-file app...'
& dotnet publish $project -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o $out
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed: $LASTEXITCODE" }

if (-not (Test-Path (Join-Path $vlc 'libvlc.dll'))) {
    Write-Warning 'VLC runtime not found; embedded player will be unavailable.'
} else {
    $vlcOut = Join-Path $out 'vlc'
    if (-not (Test-Path $vlcOut)) { New-Item -ItemType Directory -Path $vlcOut | Out-Null }
    Copy-Item (Join-Path $vlc 'libvlc.dll') $vlcOut -Force
    Copy-Item (Join-Path $vlc 'libvlccore.dll') $vlcOut -Force
    $pluginSrc = Join-Path $vlc 'plugins'
    $pluginDst = Join-Path $vlcOut 'plugins'
    Copy-Item $pluginSrc $pluginDst -Recurse -Force
}

$themesSrc = Join-Path $root 'themes'
if (Test-Path $themesSrc) {
    $themesOut = Join-Path $out 'themes'
    if (-not (Test-Path $themesOut)) { New-Item -ItemType Directory -Path $themesOut | Out-Null }
    Copy-Item (Join-Path $themesSrc '*') $themesOut -Force
}

# 内置台标种子：持久种子库 ∪ 本机当前缓存（去重取并集），
# 这样清空缓存/按需拷回后重新打包也不会丢失已有台标。
Write-Host 'Bundling logo seed cache...'
if (Test-Path $logoSeedSrc) {
    Get-ChildItem $logoSeedSrc -Filter '*.img' | ForEach-Object {
        $dst = Join-Path $seedStore $_.Name
        if (-not (Test-Path $dst)) { Copy-Item $_.FullName $dst }
    }
}
$logoSeedOut = Join-Path $out 'logos-seed'
if (-not (Test-Path $logoSeedOut)) { New-Item -ItemType Directory -Path $logoSeedOut | Out-Null }
Get-ChildItem $seedStore -Filter '*.img' | ForEach-Object { Copy-Item $_.FullName $logoSeedOut -Force }
$seedFiles = Get-ChildItem $logoSeedOut -Filter '*.img'
$seedSizeMB = [math]::Round((($seedFiles | Measure-Object Length -Sum).Sum) / 1MB, 1)
Write-Host ("Logo seed bundled: {0} files, {1} MB" -f $seedFiles.Count, $seedSizeMB)

Write-Host "Publish done: $out"
