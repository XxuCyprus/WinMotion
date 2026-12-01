using System.Runtime.InteropServices;
using System.Text.Json;

namespace WinMotion;

/// <summary>What we did to the system's minimize/restore animation flag.</summary>
internal sealed class AnimationLease
{
    public bool Owned { get; set; }
    /// <summary>The value the user actually had, before we touched anything.</summary>
    public int Original { get; set; }
    /// <summary>The value we wrote last — lets us tell "still ours" from "user changed it".</summary>
    public int LastWritten { get; set; }
}

/// <summary>
/// Owns the system-wide "animate windows when minimizing and maximizing" flag
/// (<c>SPI_SETANIMATION</c> / <c>HKCU\Control Panel\Desktop\MinAnimate</c>).
///
/// The old implementation read the current value at startup and called it "the
/// user's preference". After one crash the leftover 0 became indistinguishable from
/// a deliberate user choice, and the flag was restored to off forever. That is not a
/// theoretical race: the shipped log showed <c>was off</c> on 100% of 32 startups
/// while the registry held no MinAnimate value at all.
///
/// Fix: the original value is written to a lease file BEFORE the system flag is
/// changed. Startup reads the lease, not the (possibly already poisoned) live value.
///
/// Changes are applied with <c>fWinIni = 0</c> on purpose: this must never be
/// persisted into the user's profile, so a hard kill can at worst affect the current
/// logon session and never survives a reboot.
/// </summary>
internal static class NativeAnimation
{
    private static string LeasePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WinMotion", "animation-lease.json");

    public static bool TryGet(out bool enabled)
    {
        enabled = true;
        var size = Marshal.SizeOf<NativeMethods.ANIMATIONINFO>();

        // uiParam: the docs say "not used" for SPI_GETANIMATION, but the shipped code
        // has to work against real user32 implementations — try the size form first and
        // fall back to 0, then report honestly if neither works.
        foreach (var uiParam in new[] { (uint)size, 0u })
        {
            var ai = new NativeMethods.ANIMATIONINFO { cbSize = size };
            if (!NativeMethods.SystemParametersInfoW(NativeMethods.SPI_GETANIMATION, uiParam, ref ai, 0)) continue;
            enabled = ai.iMinAnimate != 0;
            return true;
        }
        return false;
    }

    private static bool Set(bool enabled)
    {
        var size = Marshal.SizeOf<NativeMethods.ANIMATIONINFO>();
        var ai = new NativeMethods.ANIMATIONINFO
        {
            cbSize = size,
            iMinAnimate = enabled ? 1 : 0,
        };
        // fWinIni = 0: session-only. Deliberately never written to the user profile.
        return NativeMethods.SystemParametersInfoW(NativeMethods.SPI_SETANIMATION, (uint)size, ref ai, 0);
    }

    /// <summary>
    /// Works out the value the user actually had, before any of our writes. This is the
    /// single decision the whole "don't destroy the user's settings" guarantee rests on,
    /// so it lives on its own and is asserted in <see cref="SelfTest"/>:
    /// if a lease exists but the live value is no longer the one we wrote, the user
    /// changed it themselves — their new value becomes the original.
    /// </summary>
    public static int ResolveOriginal(bool leaseOwned, int leaseOriginal, int leaseLastWritten, bool current)
    {
        var live = current ? 1 : 0;
        if (!leaseOwned) return live;
        return live == (leaseLastWritten != 0 ? 1 : 0) ? leaseOriginal : live;
    }

    /// <summary>
    /// Gives the user's original value back — but only if the live value is still the
    /// one we wrote. Safe to call at any time, on any thread, more than once.
    /// </summary>
    public static void Restore()
    {
        var lease = LoadLease();
        if (lease is not { Owned: true })
        {
            AtomicFile.Delete(LeasePath);
            return;
        }

        if (!TryGet(out var current))
        {
            Log.Error("could not read the system animation flag — cannot restore it");
            return;
        }

        if (current == (lease.LastWritten != 0))
        {
            if (Set(lease.Original != 0))
            {
                Log.Info($"native animation restored to the user's original ({(lease.Original != 0 ? "on" : "off")})");
                AtomicFile.Delete(LeasePath);
            }
            else
            {
                // KEEP the lease. Deleting it here was the difference between "we will try
                // again on the next start" and "the user's setting is gone for good": this
                // file is the only remaining record of what it used to be.
                Log.Error("restoring the system animation flag failed — keeping the lease so the next start can retry");
            }
        }
        else
        {
            Log.Info("native animation left alone — it was changed outside WinMotion while running");
            AtomicFile.Delete(LeasePath);
        }
    }

    private static AnimationLease? LoadLease()
    {
        if (!AtomicFile.TryReadAllText(LeasePath, out var json)) return null;
        try
        {
            return JsonSerializer.Deserialize<AnimationLease>(json);
        }
        catch (Exception ex)
        {
            // A corrupt lease must never justify touching a system setting: drop it and
            // behave as if we had never written anything.
            Log.Error($"animation lease unreadable ({ex.Message}) — ignoring it");
            AtomicFile.Delete(LeasePath);
            return null;
        }
    }
}
