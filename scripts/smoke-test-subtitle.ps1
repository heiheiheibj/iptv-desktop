$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

$exe = 'd:\iptv\publish\IPTV-完整翻译版\IptvDesktop.exe'
$proc = Start-Process -FilePath $exe -PassThru
try {
    $deadline = (Get-Date).AddSeconds(40)
    while ((Get-Date) -lt $deadline -and $proc.MainWindowHandle -eq 0) {
        Start-Sleep -Milliseconds 500
        $proc.Refresh()
        if ($proc.HasExited) { throw "exited early code=$($proc.ExitCode)" }
    }
    $root = [System.Windows.Automation.AutomationElement]::FromHandle($proc.MainWindowHandle)
    $cond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::NameProperty, '开启或关闭实时字幕')
    $btn = $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
    if (-not $btn) { throw 'caption button not found' }
    $invoke = $btn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)

    $sw = [Diagnostics.Stopwatch]::StartNew()
    $invoke.Invoke()
    Write-Host "caption ON invoke=$($sw.ElapsedMilliseconds)ms"
    Start-Sleep -Seconds 15
    $proc.Refresh()
    if ($proc.HasExited) { throw "CRASH after caption ON, code=$($proc.ExitCode)" }
    Write-Host "alive after ON, responding=$($proc.Responding)"

    $sw.Restart()
    $invoke.Invoke()
    Write-Host "caption OFF invoke=$($sw.ElapsedMilliseconds)ms"
    Start-Sleep -Seconds 5
    $proc.Refresh()
    if ($proc.HasExited) { throw "CRASH after caption OFF, code=$($proc.ExitCode)" }
    Write-Host "alive after OFF, responding=$($proc.Responding)"

    # 检查日志
    $log = "$env:LOCALAPPDATA\IptvDesktop\v1\logs\app-$(Get-Date -Format yyyyMMdd).log"
    if (Test-Path $log) {
        Get-Content $log -Tail 15 | Where-Object { $_ -match '\[Audio\]|\[Speech\]|\[Translate\]|\[Subtitle\]|字幕|WASAPI|fallback' }
    }
    Write-Host 'SUBTITLE TOGGLE TEST OK'
    exit 0
}
catch {
    Write-Host "SUBTITLE TOGGLE TEST FAIL: $($_.Exception.Message)"
    exit 1
}
finally {
    if (-not $proc.HasExited) { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue }
}
