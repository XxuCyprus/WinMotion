#requires -Version 5.1
<#
.SYNOPSIS
    One command that answers "is this build actually good?" — build, selftest, live smoke.

.DESCRIPTION
    Exit code 0 = PASS. Any other code names the failing stage.

    Stages
      1. build     dotnet build, must return 0 and emit no warnings
      2. selftest  WinMotion.exe --selftest (pure assertions, no desktop side effects)
      3. smoke     start with --verbose, open a real window, assert the log chain,
                   ask the instance to exit cleanly, assert no state was left behind

.PARAMETER SkipBuild
    Reuse the existing Release output (faster inner loop).

.PARAMETER KeepRunning
    Leave the instance running after the smoke test instead of quitting it.

.PARAMETER QuitRunning
    Ask an already-running WinMotion instance to exit (single-instance lock) so the
    smoke run is ours. Without it the script refuses to touch a running instance —
    it never kills by name and never replaces a binary that is in use.
#>
[CmdletBinding()]
param(
    [switch]$SkipBuild,
    [switch]$KeepRunning,
    [switch]$QuitRunning
)

$ErrorActionPreference = 'Continue'

$repo = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repo 'src\WinMotion\WinMotion.csproj'
# E2E/harness builds go to a private directory, NEVER over the deployed
# src\WinMotion\bin\Release output: running a script with no instance active used to
# silently rebuild and overwrite the binaries the user had installed.
$exeDir = Join-Path $repo 'artifacts\e2e'
$exe = Join-Path $exeDir 'WinMotion.exe'
$demo = Join-Path $exeDir 'WinMotionDemo.exe'
$stateDir = Join-Path $env:LOCALAPPDATA 'WinMotion'
$log = Join-Path $stateDir 'winmotion.log'
$dimLedger = Join-Path $stateDir 'dim-state.json'
$selfTestLog = Join-Path $env:TEMP 'winmotion-selftest.log'

function Resolve-DotNet {
    # PATH often holds a bare dotnet host with no SDK installed; pick the first
    # candidate that can actually list an SDK instead of trusting the name.
    # GetFolderPath (SHGetFolderPath) is used instead of $env:LOCALAPPDATA because a
    # stripped/odd session can hand us an empty variable while the folder still exists.
    $candidates = @()
    $localAppData = [Environment]::GetFolderPath('LocalApplicationData')
    if ($localAppData) {
        $local = Join-Path $localAppData 'dotnet\dotnet.exe'
        if (Test-Path $local) { $candidates += $local }
    }
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($cmd) { $candidates += $cmd.Source }

    foreach ($candidate in $candidates) {
        $sdks = & $candidate --list-sdks 2>$null
        if ($LASTEXITCODE -eq 0 -and $sdks) { return $candidate }
    }
    throw 'No .NET SDK found. Run scripts\install-dotnet.ps1 first.'
}

function Read-From {
    param([string]$Path, [long]$Offset)

    if (-not (Test-Path $Path)) { return '' }
    $length = (Get-Item $Path).Length
    if ($Offset -gt $length) { $Offset = 0 }   # the file was rotated under us
    $fs = [System.IO.File]::Open($Path, 'Open', 'Read', 'ReadWrite')
    try {
        $fs.Seek($Offset, 'Begin') | Out-Null
        $reader = New-Object System.IO.StreamReader($fs, [System.Text.Encoding]::UTF8)
        try { return $reader.ReadToEnd() } finally { $reader.Dispose() }
    } finally {
        $fs.Dispose()
    }
}

# A running instance owns the single-instance lock AND the bin binaries. Building over
# it fails, and the smoke run must measure OUR build, so a pre-existing instance is
# either explicitly released (-QuitRunning) or the script exits without touching it.
if (Get-Process WinMotion -ErrorAction SilentlyContinue) {
    if (-not $QuitRunning) {
        Write-Output 'VERIFY-FAIL (a WinMotion instance is already running — pass -QuitRunning to ask it to exit)'
        exit 9
    }
    & $exe --quit | Out-Null
    for ($i = 0; $i -lt 40; $i++) {
        if (-not (Get-Process WinMotion -ErrorAction SilentlyContinue)) { break }
        Start-Sleep -Milliseconds 100
    }
    if (Get-Process WinMotion -ErrorAction SilentlyContinue) {
        Write-Output 'VERIFY-FAIL (a WinMotion instance is running and did not exit — close it and retry)'
        exit 9
    }
}

# ---------------------------------------------------------------- 1. build
if (-not $SkipBuild) {
    $dotnet = Resolve-DotNet
    Write-Output '== build =='
    $build = & $dotnet build $project -c Release -o $exeDir --nologo 2>&1
    $buildCode = $LASTEXITCODE
    if ($buildCode -ne 0) {
        $build | Select-Object -Last 25 | ForEach-Object { Write-Output "  $_" }
        Write-Output "VERIFY-FAIL (build, exit $buildCode)"
        exit 2
    }
    $build | Select-Object -Last 6 | ForEach-Object { Write-Output "  $_" }

    # MSBuild emits the diagnostic word "warning" untranslated in every locale
    $warnings = @($build | Select-String -Pattern 'warning [A-Z]+[0-9]+')
    if ($warnings.Count -gt 0) {
        Write-Output "VERIFY-FAIL (build emitted $($warnings.Count) warning(s))"
        $warnings | Select-Object -First 5 | ForEach-Object { Write-Output "  $_" }
        exit 3
    }
    Write-Output '  build clean: 0 warnings, 0 errors'
}

if (-not (Test-Path $exe)) { Write-Output "VERIFY-FAIL (missing $exe)"; exit 2 }

# Print the binary under test and refuse a stale output directory that does not match
# the project's declared version.
$declared = ([xml](Get-Content $project -Raw)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
$actual = (Get-Item $exe).VersionInfo.ProductVersion
Write-Output "under test: $exe  version=$actual  csproj=$declared"
if ($declared -and ($actual -notlike "$declared*")) {
    Write-Output "VERIFY-FAIL (binary version '$actual' does not match csproj '$declared' — rebuild into $exeDir)"
    exit 2
}

# ------------------------------------------------------------- 2. selftest
Write-Output '== selftest =='
if (Test-Path $selfTestLog) { Remove-Item $selfTestLog -Force }
$self = Start-Process -FilePath $exe -ArgumentList '--selftest' -Wait -PassThru
if ($self.ExitCode -ne 0) {
    Write-Output "VERIFY-FAIL (selftest, exit $($self.ExitCode))"
    if (Test-Path $selfTestLog) { Get-Content $selfTestLog | Select-Object -Last 25 }
    exit 4
}
$selfSummary = ''
if (Test-Path $selfTestLog) {
    $selfSummary = (Get-Content $selfTestLog | Where-Object { $_ -match '^\d+ passed' } | Select-Object -Last 1)
}
Write-Output "  selftest: $selfSummary"

# ---------------------------------------------------------------- 3. smoke
Write-Output '== smoke =='

$mark = 0
if (Test-Path $log) { $mark = (Get-Item $log).Length }

$instance = Start-Process -FilePath $exe -ArgumentList '--verbose' -PassThru
if (-not $instance) { Write-Output 'VERIFY-FAIL (could not start WinMotion)'; exit 5 }
Start-Sleep -Seconds 2

if (-not (Test-Path $demo)) {
    Write-Output "VERIFY-FAIL (missing $demo)"
    exit 5
}
$demoProc = Start-Process -FilePath $demo -ArgumentList '"verify.ps1 smoke"' -PassThru
Start-Sleep -Seconds 3

$slice = Read-From -Path $log -Offset $mark
$lines = @($slice -split "`r?`n" | Where-Object { $_ -ne '' })
$animations = @($lines | Where-Object { $_ -match 'open anim' })
# takeover happens at SHOW or via the background create-dim (CREATE is delivered late
# or not at all on modern Windows) — count every successful takeover flavour
$dims = @($lines | Where-Object {
        $_ -match 'create 0x[0-9A-F]+ .*dimmed' -or
        $_ -match 'dimmed at show' -or
        $_ -match 'landed before first show' -or
        $_ -match 'background dim had already landed' })
$errors = @($lines | Where-Object { $_ -match '\[ERR ' })
$recovery = @($lines | Where-Object { $_ -match 'dim recovery:' })

$lines | Select-Object -Last 14 | ForEach-Object { Write-Output "  $_" }
Write-Output "  dims: $($dims.Count)  animations: $($animations.Count)  errors: $($errors.Count)"

try {
    # ------------------------------------------------------- 4. clean shutdown
    if (-not $KeepRunning) {
        & $exe --quit | Out-Null
        $timer = [System.Diagnostics.Stopwatch]::StartNew()
        while (-not $instance.HasExited -and $timer.ElapsedMilliseconds -lt 6000) {
            Start-Sleep -Milliseconds 100
        }
        if (-not $instance.HasExited) {
            Write-Output 'VERIFY-WARN (instance ignored --quit; killing, state may be stale)'
            $instance.Kill()
            Start-Sleep -Milliseconds 500
        }
    }

    if ($errors.Count -gt 0) {
        Write-Output 'VERIFY-FAIL (error lines in the log)'
        $errors | ForEach-Object { Write-Output "  $_" }
        exit 6
    }
    if ($animations.Count -lt 1) {
        Write-Output 'VERIFY-FAIL (no open animation was played)'
        exit 7
    }
    if ($dims.Count -lt 1) {
        Write-Output 'VERIFY-FAIL (no window was ever taken over)'
        exit 7
    }
    if ($recovery.Count -lt 1) {
        Write-Output 'VERIFY-FAIL (startup did not report a dim-recovery pass)'
        exit 7
    }
    if (-not $KeepRunning -and (Test-Path $dimLedger)) {
        # A ledger after a clean exit is legitimate ONLY for windows we could not
        # restore because their owner THREAD was wedged (IsHungAppWindow — probed on
        # the ledger entry's OWN hwnd: a multi-threaded app's helper thread can be
        # frozen while the main window answers fine, which is exactly the WPS case).
        # Those stay for the next start's RecoverFromDisk by design. Anything else —
        # a dead window or a live window with a pumping owner — is a real leftover.
        if (-not ('HungProbe' -as [type])) {
            Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class HungProbe {
    [DllImport("user32.dll")] public static extern bool IsHungAppWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
}
'@
        }
        $stale = @()
        try {
            $entries = Get-Content $dimLedger -Raw | ConvertFrom-Json
            foreach ($e in $entries) {
                $h = [IntPtr]$e.Hwnd
                if ([HungProbe]::IsWindow($h) -and [HungProbe]::IsHungAppWindow($h)) { continue }
                $stale += $e
            }
        } catch { $stale = @('unreadable ledger') }
        if ($stale.Count -gt 0) {
            Write-Output 'VERIFY-FAIL (dim ledger survived a clean exit — windows may be left dimmed)'
            $stale | ForEach-Object { Write-Output ("  {0}" -f ($_ | ConvertTo-Json -Compress)) }
            exit 8
        }
        Write-Output '  ledger: only hung-owner deferrals remain (legal crash-recovery state)'
    }

    Write-Output 'VERIFY-PASS'
    exit 0
} finally {
    if ($demoProc -and -not $demoProc.HasExited) {
        try { $demoProc.Kill() } catch { }
    }
    if (-not $KeepRunning -and $instance -and -not $instance.HasExited) {
        try { $instance.Kill() } catch { }
    }
}
