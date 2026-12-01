[CmdletBinding()]
param(
    [switch]$SkipBuild,
    [string]$ProcessName = 'WinMotionDemo',
    [int]$DragPixels = -150
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$exeDir = Join-Path $root 'src\WinMotion\bin\Release\net10.0-windows'
$exe = Join-Path $exeDir 'WinMotion.exe'
$probe = Join-Path $root 'tools\ClickProbe\bin\Release\net10.0-windows\ClickProbe.exe'
$dumpPath = Join-Path $env:LOCALAPPDATA 'WinMotion\probe.log'
$log = Join-Path $env:LOCALAPPDATA 'WinMotion\winmotion.log'

$started = @()
function Stop-All {
    foreach ($p in $started) { try { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } catch { } }
}

function Get-Buttons {
    & $exe --taskbar-dump | Out-Null
    Start-Sleep -Milliseconds 260
    $out = @()
    foreach ($line in (Get-Content $dumpPath -Encoding UTF8)) {
        if ($line -notmatch 'TaskListButton') { continue }
        $m = [regex]::Match($line, "name='([^']*)'.*?\((-?\d+),(-?\d+) (\d+)x(\d+)\)")
        if ($m.Success) {
            $out += [pscustomobject]@{
                Name = $m.Groups[1].Value
                X    = [int]$m.Groups[2].Value
                Y    = [int]$m.Groups[3].Value
                W    = [int]$m.Groups[4].Value
                H    = [int]$m.Groups[5].Value
            }
        }
    }
    return $out
}

function Find-Button($buttons, $pattern) {
    return $buttons | Where-Object { $_.Name -match $pattern } | Select-Object -First 1
}

$dotnet = Join-Path $env:LOCALAPPDATA 'dotnet\dotnet.exe'
if (-not (Test-Path -LiteralPath $dotnet)) { $dotnet = 'dotnet' }

if (-not $SkipBuild) {
    Push-Location $root
    & $dotnet build 'src\WinMotion\WinMotion.csproj' -c Release -v q --nologo
    if ($LASTEXITCODE -ne 0) { Pop-Location; throw 'build failed' }
    Pop-Location
}

Get-Process WinMotion, $ProcessName -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 500

try {
    $wm = Start-Process $exe -ArgumentList '--verbose' -PassThru
    $started += $wm
    Start-Sleep -Seconds 2

    $demo = Start-Process (Join-Path $exeDir ($ProcessName + '.exe')) -PassThru
    $started += $demo
    Start-Sleep -Seconds 2
    $demo.Refresh()
    $hwnd = '0x{0:X}' -f $demo.MainWindowHandle.ToInt64()

    & $probe min $hwnd | Out-Null
    Start-Sleep -Milliseconds 1500
    $stateAfterMin = & $probe state $hwnd
    Write-Output "after minimize: $stateAfterMin"

    # --- baseline order, then drag the icon and release ---
    $before = Get-Buttons
    $btn = Find-Button $before 'WinMotionDemo|WinMotion Demo'
    if (-not $btn) { $btn = $before | Select-Object -Last 1 }
    if (-not $btn) { throw 'no taskbar button found' }
    $cx = $btn.X + [int]($btn.W / 2)
    $cy = $btn.Y + [int]($btn.H / 2)
    Write-Output "drag '$($btn.Name)' from ($cx,$cy) by $DragPixels px"
    # The demo icon is the RIGHTMOST button: dragging it right has nowhere to go and the
    # shell legitimately leaves it in place. Drag towards the middle of the bar instead.

    & $probe drag $cx $cy ($cx + $DragPixels) $cy 18
    Start-Sleep -Milliseconds 900

    $stateAfterDrag = & $probe state $hwnd
    Write-Output "after drag+release: $stateAfterDrag"
    $afterDrag = Get-Buttons

    # --- THE STUCK TEST ---
    # Release every synthetic button state defensively, then move the pointer with NO
    # button down at all. If Explorer still holds the capture, the dragged icon keeps
    # following the cursor and the button geometry changes on its own.
    & $probe cursor > $null
    & $probe move 400 400 | Out-Null
    Start-Sleep -Milliseconds 500
    $afterMove = Get-Buttons
    & $probe move ($cx + $DragPixels) 300 | Out-Null
    Start-Sleep -Milliseconds 500
    $afterMove2 = Get-Buttons

    $sig = {
        param($list)
        ($list | ForEach-Object { "$($_.Name)@$($_.X)" }) -join '|'
    }
    $s1 = & $sig $afterDrag
    $s2 = & $sig $afterMove
    $s3 = & $sig $afterMove2

    $stuck = ($s1 -ne $s2) -or ($s2 -ne $s3)
    $stillIconic = $stateAfterDrag -match 'iconic=True'

    Write-Output '--- button order ---'
    Write-Output "after release : $s1"
    Write-Output "after move 1  : $s2"
    Write-Output "after move 2  : $s3"

    # --- a plain click must still animate (we did not break the click path) ---
    $btn2 = Find-Button (Get-Buttons) 'WinMotionDemo|WinMotion Demo'
    if ($btn2) {
        $c2x = $btn2.X + [int]($btn2.W / 2)
        $c2y = $btn2.Y + [int]($btn2.H / 2)
        & $probe click $c2x $c2y 70
        Start-Sleep -Milliseconds 1500
        $stateAfterClick = & $probe state $hwnd
        Write-Output "after click: $stateAfterClick"
    }

    Start-Sleep -Milliseconds 200
    $mark = 0
    if (Test-Path $log) {
        $slice = Get-Content $log -Tail 60 -Encoding UTF8
        $slice | Where-Object { $_ -match 'hand-off|owning|press ' } | Select-Object -Last 6 | ForEach-Object { Write-Output $_ }
    }

    if ($stuck) {
        Write-Output 'DRAG-FAIL: the shell is still dragging after the release (stuck capture)'
        exit 1
    }
    if (-not $stillIconic) {
        Write-Output 'DRAG-FAIL: the drag restored the window'
        exit 1
    }
    Write-Output 'DRAG-PASS'
    exit 0
}
finally {
    & $exe --quit 2>$null | Out-Null
    Start-Sleep -Milliseconds 300
    Stop-All
}
