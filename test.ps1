# Functional and stress test for the installed app.
# It minimizes/restores the Claude window and moves the mouse, so do not touch the PC while it runs.
$ErrorActionPreference = 'Stop'
Add-Type -Namespace AppTest -Name N -MemberDefinition @'
[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
public struct RECT { public int L; public int T; public int R; public int B; }
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern System.IntPtr FindWindow(string cls, string title);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool ShowWindow(System.IntPtr h, int n);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool IsIconic(System.IntPtr h);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool IsWindowVisible(System.IntPtr h);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern System.IntPtr GetForegroundWindow();
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool GetWindowRect(System.IntPtr h, out RECT r);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern void mouse_event(uint f, uint dx, uint dy, uint d, System.IntPtr e);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern uint GetGuiResources(System.IntPtr process, uint flags);
'@
[void][AppTest.N]::SetProcessDPIAware()

$exe  = Join-Path $env:LOCALAPPDATA 'Programs\ClaudeSessionWidget\ClaudeSessionWidget.exe'
$link = Join-Path ([Environment]::GetFolderPath('Programs')) 'Claude Session Widget.lnk'
$claude = Get-Process -Name claude | Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
if (-not $claude) { throw 'Claude window not found' }
$ch = $claude.MainWindowHandle

$results = New-Object System.Collections.ArrayList
function Check($name, $ok, $detail) {
    [void]$results.Add([pscustomobject]@{ Test = $name; Result = $(if ($ok) { 'PASS' } else { 'FAIL' }); Detail = $detail })
}
function Get-App { @(Get-Process -Name ClaudeSessionWidget -ErrorAction SilentlyContinue) }
function Get-Win { [AppTest.N]::FindWindow([NullString]::Value, 'Claude Session Widget') }
function Test-Shown { $h = Get-Win; ($h -ne [IntPtr]::Zero) -and [AppTest.N]::IsWindowVisible($h) -and -not [AppTest.N]::IsIconic($h) }
function Wait-For([scriptblock]$cond, [double]$maxSec = 5) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt $maxSec) {
        if (& $cond) { return [math]::Round($sw.Elapsed.TotalSeconds, 2) }
        Start-Sleep -Milliseconds 100
    }
    return $null
}
function Click-Widget([double]$lx, [double]$ly) {      # logical (unscaled) widget coordinates
    $r = New-Object AppTest.N+RECT
    [void][AppTest.N]::GetWindowRect((Get-Win), [ref]$r)
    $scale = ($r.R - $r.L) / 300.0
    [void][AppTest.N]::SetCursorPos([int]($r.L + $lx * $scale), [int]($r.T + $ly * $scale))
    Start-Sleep -Milliseconds 150
    [AppTest.N]::mouse_event(2, 0, 0, 0, [IntPtr]::Zero)
    [AppTest.N]::mouse_event(4, 0, 0, 0, [IntPtr]::Zero)
    Start-Sleep -Milliseconds 300
}
function Min-Claude  { [void][AppTest.N]::ShowWindow($ch, 6) }
function Open-Claude { [void][AppTest.N]::ShowWindow($ch, 9) }
function Quit-App {
    try { $e = [Threading.EventWaitHandle]::OpenExisting('Local\ClaudeSessionWidget.Quit'); [void]$e.Set(); $e.Dispose() } catch { }
}

try {
    Open-Claude; Start-Sleep -Seconds 1

    # cold start
    Quit-App
    $t = Wait-For { (Get-App).Count -eq 0 }
    Check 'quit closes the app cleanly' ($null -ne $t) "after ${t}s"
    Start-Process explorer.exe "`"$link`""
    $t = Wait-For { Test-Shown } 20
    Check 'cold start shows window within 3s' (($null -ne $t) -and ($t -lt 3)) "after ${t}s"

    # a launch made while the app is still starting must not be lost
    Quit-App; $null = Wait-For { (Get-App).Count -eq 0 }
    Start-Process $exe -ArgumentList '--background'
    Start-Sleep -Milliseconds 250
    Start-Process $exe
    $t = Wait-For { Test-Shown } 20
    Check 'launch during startup is honoured' ($null -ne $t) "after ${t}s"

    # start-at-login mode: tray only
    Quit-App; $null = Wait-For { (Get-App).Count -eq 0 }
    Start-Process $exe -ArgumentList '--background'
    Start-Sleep -Seconds 3
    Check 'background start: running, no window' (((Get-App).Count -eq 1) -and -not (Test-Shown)) "processes=$((Get-App).Count) shown=$(Test-Shown)"

    # opening it again by hand shows the window, without a second copy
    Start-Process explorer.exe "`"$link`""
    $t = Wait-For { Test-Shown }
    Start-Sleep -Seconds 1
    Check 'open from Start menu shows window' ($null -ne $t) "after ${t}s"
    Check 'single instance' ((Get-App).Count -eq 1) "processes=$((Get-App).Count)"

    $app = (Get-App)[0]
    $kids = @(Get-CimInstance Win32_Process -Filter "ParentProcessId=$($app.Id)")
    Check 'no terminal or helper processes' ($kids.Count -eq 0) "child processes=$($kids.Count)"

    # header buttons
    Click-Widget 282 17
    Check 'x button hides, app keeps running' ((-not (Test-Shown)) -and ((Get-App).Count -eq 1)) "shown=$(Test-Shown)"
    Start-Process $exe
    $null = Wait-For { Test-Shown }
    Click-Widget 256 17
    $h = Get-Win
    Check 'minimize button minimizes to taskbar' ([AppTest.N]::IsIconic($h) -and [AppTest.N]::IsWindowVisible($h)) "iconic=$([AppTest.N]::IsIconic($h))"
    [void][AppTest.N]::ShowWindow($h, 9)
    $t = Wait-For { Test-Shown }
    Check 'restores from taskbar' ($null -ne $t) "after ${t}s"

    # auto follow
    Click-Widget 282 17; Start-Sleep -Milliseconds 700   # start from hidden
    Min-Claude; $t = Wait-For { Test-Shown }
    Check 'Claude minimized: widget shows' ($null -ne $t) "after ${t}s"
    Start-Sleep -Seconds 1
    Open-Claude; $t = Wait-For { -not (Test-Shown) }
    Check 'Claude restored: widget hides' ($null -ne $t) "after ${t}s"

    # click every session row
    $probe = Join-Path $env:TEMP 'csw-probe.txt'
    Start-Process $exe -ArgumentList '--probe', "`"$probe`"" -Wait
    $rows = @(Get-Content -LiteralPath $probe | Where-Object { $_ })
    Remove-Item -LiteralPath $probe
    for ($i = 0; $i -lt [Math]::Min($rows.Count, 8); $i++) {
        Min-Claude
        if ($null -eq (Wait-For { Test-Shown })) { Check "row $($i+1) click" $false 'widget did not show'; continue }
        Start-Sleep -Milliseconds 500
        Click-Widget 150 (34 + 21 + 48 * $i)
        $ok = Wait-For { (-not [AppTest.N]::IsIconic($ch)) -and ([AppTest.N]::GetForegroundWindow() -eq $ch) } 4
        $hid = Wait-For { -not (Test-Shown) }
        Check "row $($i+1) click opens Claude, widget hides" (($null -ne $ok) -and ($null -ne $hid)) ($rows[$i] -split "`t")[1]
        Open-Claude; Start-Sleep -Milliseconds 700
    }

    # stress
    $app = (Get-App)[0]; $app.Refresh()
    $gdi0 = [AppTest.N]::GetGuiResources($app.Handle, 0); $usr0 = [AppTest.N]::GetGuiResources($app.Handle, 1)
    $mem0 = $app.PrivateMemorySize64; $hnd0 = $app.HandleCount
    $fails = 0; $lat = @()
    for ($i = 0; $i -lt 30; $i++) {
        Min-Claude;  $a = Wait-For { Test-Shown };        if ($null -eq $a) { $fails++ } else { $lat += $a }
        Open-Claude; $b = Wait-For { -not (Test-Shown) }; if ($null -eq $b) { $fails++ } else { $lat += $b }
    }
    Check 'stress: 30 minimize/restore cycles' ($fails -eq 0) "failed=$fails max=$(($lat | Measure-Object -Maximum).Maximum)s avg=$([math]::Round(($lat | Measure-Object -Average).Average, 2))s"

    for ($i = 0; $i -lt 40; $i++) { Min-Claude; Start-Sleep -Milliseconds 150; Open-Claude; Start-Sleep -Milliseconds 150 }
    Min-Claude; $a = Wait-For { Test-Shown }; Open-Claude; $b = Wait-For { -not (Test-Shown) }
    Check 'stress: 40 rapid toggles then correct state' (($null -ne $a) -and ($null -ne $b)) "show=${a}s hide=${b}s"

    1..25 | ForEach-Object { Start-Process $exe }
    Start-Sleep -Seconds 4
    Check 'stress: 25 launches stay one instance' ((Get-App).Count -eq 1) "processes=$((Get-App).Count)"

    Start-Sleep -Seconds 20
    $app.Refresh()
    $gdi1 = [AppTest.N]::GetGuiResources($app.Handle, 0); $usr1 = [AppTest.N]::GetGuiResources($app.Handle, 1)
    $mem1 = $app.PrivateMemorySize64; $hnd1 = $app.HandleCount
    Check 'no GDI/USER object leak' ((($gdi1 - [int]$gdi0) -lt 50) -and (($usr1 - [int]$usr0) -lt 50)) "GDI $gdi0->$gdi1, USER $usr0->$usr1"
    Check 'memory and handles stay reasonable' ((($mem1 - $mem0) -lt 40MB) -and (($hnd1 - $hnd0) -lt 200)) "private MB $([int]($mem0/1MB))->$([int]($mem1/1MB)), handles $hnd0->$hnd1"
    Check 'still the same live process' (-not $app.HasExited) "pid $($app.Id)"
}
finally {
    Open-Claude
    if ((Get-App).Count -eq 0) { Start-Process explorer.exe "`"$link`"" }
}
$results | Format-Table -AutoSize -Wrap | Out-String -Width 200
"$(@($results | Where-Object Result -eq 'PASS').Count) of $($results.Count) passed"
