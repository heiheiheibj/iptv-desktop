$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

$exe = 'd:\iptv\publish\app\IptvDesktop.exe'
$proc = Start-Process -FilePath $exe -PassThru
Write-Host "Started PID=$($proc.Id)"

function Invoke-Timed($pattern, $label) {
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    try { $pattern.Invoke(); $ms = $sw.ElapsedMilliseconds } catch { $ms = -1 }
    if ($ms -ge 0) { Write-Host "$label Invoke=${ms}ms" } else { Write-Host "$label Invoke=TIMEOUT(freeze)" }
    return $ms
}

try {
    $deadline = (Get-Date).AddSeconds(30)
    while ((Get-Date) -lt $deadline -and $proc.MainWindowHandle -eq 0) {
        Start-Sleep -Milliseconds 500
        $proc.Refresh()
    }
    if ($proc.HasExited) { throw "App exited early, code=$($proc.ExitCode)" }
    $root = [System.Windows.Automation.AutomationElement]::FromHandle($proc.MainWindowHandle)
    $cond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::NameProperty, '开启或关闭实时字幕')
    $btn = $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
    if (-not $btn) { throw 'Caption button not found via UIA' }
    $invoke = $btn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)

    # 1) 开启字幕（模型加载在后台），UI Invoke 必须立刻返回
    $r1 = Invoke-Timed $invoke 'toggle-on#1'
    Start-Sleep -Seconds 40

    # 2) 关闭字幕 —— 修复前此处死锁（Invoke 超时/卡死 UI）
    $r2 = Invoke-Timed $invoke 'toggle-off#1'
    Start-Sleep -Seconds 3

    # 3) 关闭后再点开启 —— 证明 UI 线程未卡死
    $r3 = Invoke-Timed $invoke 'toggle-on#2'
    Start-Sleep -Seconds 40

    # 4) 再次关闭
    $r4 = Invoke-Timed $invoke 'toggle-off#2'
    Start-Sleep -Seconds 3

    # 5) 压力：识别进行中反复开关 15 次 —— 原先必崩的场景
    $stressFail = 0
    for ($i = 1; $i -le 15; $i++) {
        $on = Invoke-Timed $invoke "stress-on#$i"
        Start-Sleep -Milliseconds 500
        $off = Invoke-Timed $invoke "stress-off#$i"
        Start-Sleep -Milliseconds 500
        if ($on -lt 0 -or $off -lt 0 -or $on -gt 5000 -or $off -gt 5000) { $stressFail++ }
    }
    Write-Host "stress: 15 cycles, slow/timeouts=$stressFail"

    $proc.Refresh()
    if ($proc.HasExited) { throw "CRASHED: process exited, code=$($proc.ExitCode)" }
    $wer = Get-ChildItem "$env:LOCALAPPDATA\Microsoft\Windows\WER\ReportArchive" -Directory -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -like '*IptvDesktop*' -and $_.LastWriteTime -gt (Get-Date).AddMinutes(-5) }
    if ($wer) { throw "WER crash report found" }

    $ok = ($r1 -ge 0 -and $r1 -lt 5000) -and ($r2 -ge 0 -and $r2 -lt 5000) -and
          ($r3 -ge 0 -and $r3 -lt 5000) -and ($r4 -ge 0 -and $r4 -lt 5000) -and
          ($stressFail -eq 0)
    if ($ok) { Write-Host 'CAPTION TOGGLE TEST OK (no freeze, no crash)' } else { Write-Host 'CAPTION TOGGLE TEST FAIL (some Invoke timed out/slow)' }
    exit $(if ($ok) { 0 } else { 1 })
}
finally {
    if (-not $proc.HasExited) { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue }
}
