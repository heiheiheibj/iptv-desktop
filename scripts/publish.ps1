$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'src\IptvDesktop\IptvDesktop.csproj'
$out = Join-Path $root 'publish\app'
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

# 内置台标种子：把本机已缓存的归一化台标打进发布包（logos-seed），
# 运行时 LogoStore 会先查种子目录，命中即不再联网下载。
$logoSeedSrc = Join-Path $env:LOCALAPPDATA 'IptvDesktop\v1\logos'
if (Test-Path $logoSeedSrc) {
    Write-Host 'Bundling logo seed cache...'
    $logoSeedOut = Join-Path $out 'logos-seed'
    if (-not (Test-Path $logoSeedOut)) { New-Item -ItemType Directory -Path $logoSeedOut | Out-Null }
    Get-ChildItem $logoSeedSrc -Filter '*.img' | ForEach-Object {
        Copy-Item $_.FullName (Join-Path $logoSeedOut $_.Name) -Force
    }
    $seedFiles = Get-ChildItem $logoSeedOut -Filter '*.img'
    $seedSizeMB = [math]::Round((($seedFiles | Measure-Object Length -Sum).Sum) / 1MB, 1)
    Write-Host ("Logo seed bundled: {0} files, {1} MB" -f $seedFiles.Count, $seedSizeMB)
} else {
    Write-Warning "Logo cache not found at $logoSeedSrc; publish without logo seed."
}

Write-Host "Publish done: $out"
