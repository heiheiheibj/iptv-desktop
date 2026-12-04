$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

$exe = 'd:\iptv\publish\app\IptvDesktop.exe'
$proc = Start-Process -FilePath $exe -PassThru
Write-Host "Started PID=$($proc.Id)"

try {
    # Wait for the main window
    $deadline = (Get-Date).AddSeconds(30)
    while ((Get-Date) -lt $deadline -and $proc.MainWindowHandle -eq 0) {
        Start-Sleep -Milliseconds 500
        $proc.Refresh()
    }
    if ($proc.HasExited) { throw "App exited early, code=$($proc.ExitCode)" }
    if ($proc.MainWindowHandle -eq 0) { throw 'Main window not found' }
    Write-Host "MainWindow: $($proc.MainWindowTitle)"

    $root = [System.Windows.Automation.AutomationElement]::FromHandle($proc.MainWindowHandle)

    # Find the caption button (AccessibleName)
    $cond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::NameProperty, '开启或关闭实时字幕')
    $btn = $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
    if (-not $btn) {
        # Fallback: any button whose name contains 字幕
        $cond2 = New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
            [System.Windows.Automation.ControlType]::Button)
        $buttons = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $cond2)
        foreach ($b in $buttons) {
            if ($b.Current.Name -like '*字幕*') { $btn = $b; break }
        }
    }
    if (-not $btn) { throw 'Caption button not found via UIA' }
    Write-Host "Found button: '$($btn.Current.Name)'"

    $invoke = $btn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
    $invoke.Invoke()
    Write-Host 'Caption button clicked.'

    # Give whisper model load + ollama health + capture startup time to run
    Start-Sleep -Seconds 90
    $proc.Refresh()
    if ($proc.HasExited) {
        throw "CRASHED: process exited, code=$($proc.ExitCode)"
    }
    Write-Host "STILL ALIVE after 90s: $($proc.MainWindowTitle)"

    # Check no WER crash report was written for this process
    $wer = Get-ChildItem "$env:LOCALAPPDATA\Microsoft\Windows\WER\ReportArchive" -Directory -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -like '*IptvDesktop*' -and $_.LastWriteTime -gt (Get-Date).AddMinutes(-3) }
    if ($wer) { throw "WER crash report found: $($wer.Name)" }
    Write-Host 'No WER crash reports.'

    # Toggle caption off again, verify still alive
    # UIA Invoke can time out when the UI thread is busy (whisper load on many threads);
    # a timeout here is NOT a crash - only process liveness matters.
    try { $invoke.Invoke() } catch { Write-Host "toggle-off Invoke warning: $($_.Exception.Message)" }
    Start-Sleep -Seconds 10
    $proc.Refresh()
    if ($proc.HasExited) { throw "CRASHED on toggle-off, code=$($proc.ExitCode)" }
    Write-Host 'STILL ALIVE after toggle-off.'

    Write-Host 'CAPTION BUTTON TEST OK'
}
finally {
    if (-not $proc.HasExited) { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue }
}
