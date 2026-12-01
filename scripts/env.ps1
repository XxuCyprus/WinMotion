Add-Type -AssemblyName System.Windows.Forms
$screens = [System.Windows.Forms.Screen]::AllScreens
foreach ($s in $screens) {
    Write-Output ("SCREEN: " + $s.DeviceName + " " + $s.Bounds.ToString() + " Primary=" + $s.Primary)
}
$applied = (Get-ItemProperty 'HKCU:\Control Panel\Desktop\WindowMetrics' -Name AppliedDPI -ErrorAction SilentlyContinue).AppliedDPI
Write-Output ("AppliedDPI: " + $applied + "  (scale = " + [math]::Round($applied / 96.0 * 100) + "%)")
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class DpiProbe {
    [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr h);
    [DllImport("gdi32.dll")] public static extern int GetDeviceCaps(IntPtr h, int i);
    [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr h, IntPtr d);
}
'@
$dc = [DpiProbe]::GetDC([IntPtr]::Zero)
$dpi = [DpiProbe]::GetDeviceCaps($dc, 88)
[DpiProbe]::ReleaseDC([IntPtr]::Zero, $dc) | Out-Null
Write-Output ("DesktopDPI: " + $dpi)
