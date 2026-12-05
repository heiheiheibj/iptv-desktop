$ErrorActionPreference = 'Stop'
$exe = 'd:\iptv\publish\IPTV-完整翻译版\IptvDesktop.exe'
$proc = Start-Process -FilePath $exe -PassThru
$sw = [System.Diagnostics.Stopwatch]::StartNew()
try {
    $deadline = (Get-Date).AddSeconds(40)
    while ((Get-Date) -lt $deadline -and $proc.MainWindowHandle -eq 0) {
        Start-Sleep -Milliseconds 500
        $proc.Refresh()
        if ($proc.HasExited) { throw "App exited during startup, code=$($proc.ExitCode)" }
    }
    if ($proc.MainWindowHandle -eq 0) { throw 'No main window within 40s' }
    Write-Host "MainWindow ready in $([int]$sw.Elapsed.TotalSeconds)s PID=$($proc.Id)"
    Start-Sleep -Seconds 5
    $proc.Refresh()
    if ($proc.HasExited) { throw "App exited after showing window, code=$($proc.ExitCode)" }
    Write-Host "App alive after 5s, responding=$($proc.Responding)"
    # 检查关键窗口元素：标题、字幕按钮
    Add-Type -AssemblyName UIAutomationClient
    Add-Type -AssemblyName UIAutomationTypes
    $root = [System.Windows.Automation.AutomationElement]::FromHandle($proc.MainWindowHandle)
    Write-Host "Window title: $($root.Current.Name)"
    $all = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
    $names = @()
    for ($i = 0; $i -lt $all.Count; $i++) { $n = $all.Item($i).Current.Name; if ($n) { $names += $n } }
    Write-Host "Total UIA elements: $($all.Count)"
    Write-Host "Caption-related: $(($names | Where-Object { $_ -match '字幕|caption' } | Select-Object -First 5) -join ' | ')"
    Write-Host 'SMOKE TEST OK'
    exit 0
}
catch {
    Write-Host "SMOKE TEST FAIL: $($_.Exception.Message)"
    exit 1
}
finally {
    if (-not $proc.HasExited) { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue }
}
