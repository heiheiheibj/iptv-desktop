$ErrorActionPreference = 'Stop'
$env:IPTV_WHISPER_WORKER_DIR = 'd:\iptv\publish\app'
$exe = 'd:\iptv\tools\LiveCaptionE2EProbe\bin\Release\net8.0-windows\win-x64\LiveCaptionE2EProbe.exe'
$sw = [System.Diagnostics.Stopwatch]::StartNew()
$p = Start-Process -FilePath $exe -PassThru -RedirectStandardOutput "$env:TEMP\iptv-e2e-out.txt" -RedirectStandardError "$env:TEMP\iptv-e2e-err.txt" -WindowStyle Hidden
if (-not $p.WaitForExit(180000)) {
    Write-Host "TIMEOUT after 180s, killing probe"
    Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
} else {
    Write-Host "EXIT=$($p.ExitCode) elapsed=$([int]$sw.Elapsed.TotalSeconds)s"
}
Get-Content "$env:TEMP\iptv-e2e-out.txt" -ErrorAction SilentlyContinue | Select-Object -Last 8
Write-Host "=== stderr ==="
Get-Content "$env:TEMP\iptv-e2e-err.txt" -ErrorAction SilentlyContinue | Select-Object -Last 4
Get-Process WhisperWorker -ErrorAction SilentlyContinue | Select-Object Id, StartTime
