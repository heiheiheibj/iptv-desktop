$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

$exe = 'd:\iptv\publish\app\IptvDesktop.exe'
$proc = Start-Process -FilePath $exe -PassThru
Write-Host "Started app PID=$($proc.Id)"

try {
    $deadline = (Get-Date).AddSeconds(30)
    while ((Get-Date) -lt $deadline -and $proc.MainWindowHandle -eq 0) {
        Start-Sleep -Milliseconds 500
        $proc.Refresh()
    }
    if ($proc.HasExited) { throw 'app exited early' }
    $root = [System.Windows.Automation.AutomationElement]::FromHandle($proc.MainWindowHandle)
    $cond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::NameProperty, '开启或关闭实时字幕')
    $btn = $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
    if (-not $btn) { throw 'caption button not found' }
    $invoke = $btn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)

    $invoke.Invoke()
    Write-Host 'caption ON'
    Start-Sleep -Seconds 12
    $w1 = Get-Process WhisperWorker -ErrorAction SilentlyContinue
    Write-Host "worker after ON: $($w1.Count) pid=$($w1.Id -join ',')"

    $invoke.Invoke()
    Write-Host 'caption OFF'
    Start-Sleep -Seconds 3
    $w2 = Get-Process WhisperWorker -ErrorAction SilentlyContinue
    Write-Host "worker after OFF: $($w2.Count) pid=$($w2.Id -join ',')"

    $invoke.Invoke()
    Write-Host 'caption ON again'
    Start-Sleep -Seconds 5
    $w3 = Get-Process WhisperWorker -ErrorAction SilentlyContinue
    Write-Host "worker after ON#2: $($w3.Count) pid=$($w3.Id -join ',')"

    $okWorker = ($w1.Count -eq 1) -and ($w2.Count -eq 1) -and ($w3.Count -eq 1) -and ($w1.Id -eq $w3.Id)
    Write-Host "worker persists across toggles: $okWorker"

    $proc.Refresh()
    $okApp = -not $proc.HasExited
    Write-Host "app alive: $okApp"

    if ($okWorker -and $okApp) { Write-Host 'WORKER LIFECYCLE OK' } else { Write-Host 'WORKER LIFECYCLE FAIL' }
    exit $(if ($okWorker -and $okApp) { 0 } else { 1 })
}
finally {
    if (-not $proc.HasExited) { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue }
    Start-Sleep -Seconds 2
    $remain = Get-Process WhisperWorker -ErrorAction SilentlyContinue
    Write-Host "worker after app killed: $($remain.Count)"
}
