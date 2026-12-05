$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $root 'publish\IPTV-字幕版\IptvDesktop.exe'
if (-not (Test-Path $exe)) { $exe = Join-Path $root 'publish\IPTV-纯净版\IptvDesktop.exe' }

if (-not (Test-Path $exe)) { throw "Missing published app: $exe" }
$vlcCheck = Join-Path (Split-Path -Parent $exe) 'vlc\libvlc.dll'
if (-not (Test-Path $vlcCheck)) {
    Write-Warning 'VLC runtime missing; embedded player check skipped.'
}

$proc = Start-Process -FilePath $exe -PassThru
try {
    Start-Sleep -Seconds 12
    $proc.Refresh()
    if ($proc.HasExited) { throw "App exited immediately with code $($proc.ExitCode)" }

    $title = $proc.MainWindowTitle
    if ($title -notlike '*IPTV*' -or $title.Length -lt 12) { throw "Unexpected window title: $title" }

    $cache = Join-Path $env:LOCALAPPDATA 'IptvDesktop\v1\catalog.json'
    if (Test-Path $cache) {
        Write-Host "Catalog cache generated: $cache"
    } else {
        Write-Warning 'No catalog cache within 12 seconds; source may be slow or unreachable.'
    }

    Write-Host "SMOKE OK: $title"
} finally {
    if (-not $proc.HasExited) { Stop-Process -Id $proc.Id -Force }
}
