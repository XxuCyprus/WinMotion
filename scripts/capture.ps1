#requires -Version 5.1
<#
.SYNOPSIS
    Frame-burst capture of a live window transition, for eyeballing animation quality.

.DESCRIPTION
    Starts (or attaches to) a test application, drives minimize/restore/open through
    Win32, and grabs a burst of PNGs around the target window.

    Replaces four near-identical scripts (live-test 1..4 + fast-test) that each hard
    coded coordinates for one monitor size and unconditionally killed every mspaint
    process on the machine. This one never touches a process it did not start.

.PARAMETER App
    Executable to launch for the test. Default: notepad.exe

.PARAMETER Phase
    open | minimize | restore | close | all.  Default: all

.PARAMETER Frames
    Frames per phase. Default: 12

.PARAMETER IntervalMs
    Delay between frames. Default: 55

.PARAMETER OutDir
    Where the PNGs go. Default: %TEMP%\winmotion-capture
#>
[CmdletBinding()]
param(
    [string]$App = 'notepad.exe',
    # attach to an already-running window instead of launching $App. Useful when the
    # caller owns the process lifecycle (CI, a debugger, a poisoned shell where
    # Start-Process cannot build an environment block).
    [long]$Hwnd = 0,
    [ValidateSet('none', 'open', 'minimize', 'restore', 'close', 'all')]
    [string]$Phase = 'all',
    [int]$Frames = 12,
    [int]$IntervalMs = 55,
    # capture the whole virtual desktop instead of the window (+padding). Useful for
    # judging what the animation looks like in context, and for artifacts that extend
    # beyond the window rect (maximized UWP frames, drop shadows).
    [switch]$FullScreen,
    [string]$OutDir = (Join-Path $env:TEMP 'winmotion-capture')
)

$ErrorActionPreference = 'Continue'

Add-Type -Namespace WinMotion -Name Native -MemberDefinition @'
[DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
[DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
[DllImport("user32.dll")] public static extern bool ShowWindowAsync(IntPtr hWnd, int nCmdShow);
[DllImport("user32.dll")] public static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
[DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
[DllImport("user32.dll")] public static extern void mouse_event(uint dwFlags, uint dx, uint dy, uint dwData, UIntPtr dwExtraInfo);
[StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
'@
[WinMotion.Native]::SetProcessDPIAware() | Out-Null

Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
if (Test-Path -LiteralPath $OutDir) {
    Get-ChildItem -LiteralPath $OutDir -Filter '*.png' -File -ErrorAction SilentlyContinue |
        ForEach-Object { Remove-Item -LiteralPath $_.FullName -Force -ErrorAction SilentlyContinue }
}

function Get-CaptureRect {
    param([IntPtr]$Hwnd)

    if ($FullScreen) {
        $vs = [System.Windows.Forms.SystemInformation]::VirtualScreen
        return New-Object System.Drawing.Rectangle($vs.X, $vs.Y, $vs.Width, $vs.Height)
    }

    if ($Hwnd -ne [IntPtr]::Zero) {
        $r = New-Object WinMotion.Native+RECT
        if ([WinMotion.Native]::GetWindowRect($Hwnd, [ref]$r)) {
            $w = $r.Right - $r.Left
            $h = $r.Bottom - $r.Top
            if ($w -gt 0 -and $h -gt 0) {
                $pad = 80
                return New-Object System.Drawing.Rectangle(($r.Left - $pad), ($r.Top - $pad), ($w + $pad * 2), ($h + $pad * 2))
            }
        }
    }
    $vs = [System.Windows.Forms.SystemInformation]::VirtualScreen
    return New-Object System.Drawing.Rectangle($vs.X, $vs.Y, $vs.Width, $vs.Height)
}

function Invoke-Burst {
    param([string]$Name, [System.Drawing.Rectangle]$Rect)

    for ($i = 0; $i -lt $Frames; $i++) {
        $bmp = New-Object System.Drawing.Bitmap($Rect.Width, $Rect.Height)
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        try {
            $g.CopyFromScreen($Rect.X, $Rect.Y, 0, 0, $bmp.Size)
            $bmp.Save((Join-Path $OutDir ('{0}_{1:d2}.png' -f $Name, $i)))
        } finally {
            $g.Dispose(); $bmp.Dispose()
        }
        if ($IntervalMs -gt 0) { Start-Sleep -Milliseconds $IntervalMs }
    }
}

function Wait-MainWindow {
    param([System.Diagnostics.Process]$Process, [int]$TimeoutMs = 4000)

    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($sw.ElapsedMilliseconds -lt $TimeoutMs) {
        try { $Process.Refresh() } catch { return [IntPtr]::Zero }
        if ($Process.HasExited) { return [IntPtr]::Zero }
        if ($Process.MainWindowHandle -ne 0) { return $Process.MainWindowHandle }
        Start-Sleep -Milliseconds 40
    }
    return [IntPtr]::Zero
}

$started = $null
try {
    $target = [IntPtr]::Zero
    if ($Hwnd -ne 0) {
        # attach mode: never touch a process we did not start
        $target = [IntPtr]$Hwnd
        Write-Output ("attached 0x{0:X}" -f $Hwnd)
    }
    else {
        if ($Phase -eq 'open' -or $Phase -eq 'all') {
            # a real click gives the animation a real origin to fly from
            [WinMotion.Native]::SetCursorPos(500, 400) | Out-Null
            Start-Sleep -Milliseconds 60
            [WinMotion.Native]::mouse_event(0x02, 0, 0, 0, [UIntPtr]::Zero)
            [WinMotion.Native]::mouse_event(0x04, 0, 0, 0, [UIntPtr]::Zero)
            Start-Sleep -Milliseconds 30
        }

        $started = Start-Process -FilePath $App -PassThru
        Write-Output "launched $App (pid $($started.Id))"

        $target = Wait-MainWindow -Process $started -TimeoutMs 8000
    }
    if ($target -eq [IntPtr]::Zero) { Write-Output 'NO-WINDOW (the app produced no top-level window)'; return }
    $hwnd = $target
    $rect = Get-CaptureRect -Hwnd $hwnd
    Write-Output ("window 0x{0:X} rect {1}" -f [long]$hwnd, $rect)

    if ($Phase -eq 'open' -or $Phase -eq 'all') {
        Invoke-Burst 'open' $rect
        Start-Sleep -Milliseconds 900
    }

    if ($Phase -eq 'none') {
        Invoke-Burst 'still' $rect
        Write-Output "frames written to $OutDir"
        return
    }

    if ($Phase -eq 'minimize' -or $Phase -eq 'all') {
        [WinMotion.Native]::ShowWindowAsync($hwnd, 6) | Out-Null   # SW_MINIMIZE
        Invoke-Burst 'minimize' $rect
        Start-Sleep -Milliseconds 900
    }

    if ($Phase -eq 'restore' -or $Phase -eq 'all') {
        [WinMotion.Native]::ShowWindowAsync($hwnd, 9) | Out-Null   # SW_RESTORE
        Invoke-Burst 'restore' $rect
        Start-Sleep -Milliseconds 900
    }

    if ($Phase -eq 'close' -or $Phase -eq 'all') {
        [WinMotion.Native]::SendMessage($hwnd, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero) | Out-Null  # WM_CLOSE
        Invoke-Burst 'close' $rect
    }

    Write-Output "frames written to $OutDir"
} finally {
    # only ever the process this script started
    if ($started -and -not $started.HasExited) {
        try { $started.Kill() } catch { }
    }
}
