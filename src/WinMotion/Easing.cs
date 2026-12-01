namespace WinMotion;

internal enum CurveKind
{
    Linear,
    OutCubic,
    OutQuint,
    OutExpo,
    InOutCubic,
    InOutQuart,
    OutBack,
    Spring,
}

/// <summary>Easing curves. All functions map t in [0,1] to roughly [0,1]
/// (OutBack/Spring may overshoot slightly above 1).</summary>
internal static class Easing
{
    public static double Evaluate(CurveKind kind, double t, double overshoot)
    {
        t = Math.Clamp(t, 0.0, 1.0);
        return kind switch
        {
            CurveKind.Linear => t,
            CurveKind.OutCubic => 1 - Math.Pow(1 - t, 3),
            CurveKind.OutQuint => 1 - Math.Pow(1 - t, 5),
            CurveKind.OutExpo => t >= 1 ? 1 : 1 - Math.Pow(2, -10 * t),
            CurveKind.InOutCubic => t < 0.5 ? 4 * t * t * t : 1 - Math.Pow(-2 * t + 2, 3) / 2,
            CurveKind.InOutQuart => t < 0.5 ? 8 * t * t * t * t : 1 - Math.Pow(-2 * t + 2, 4) / 2,
            CurveKind.OutBack => OutBack(t, overshoot),
            CurveKind.Spring => Spring(t, overshoot),
            _ => t,
        };
    }

    /// <summary>Overshoot in [0, 0.35]. 0 = no overshoot, 0.12 = subtle pop.</summary>
    private static double OutBack(double t, double overshoot)
    {
        var c1 = Math.Clamp(overshoot, 0, 0.35) * 6.0;
        var c3 = c1 + 1;
        return 1 + c3 * Math.Pow(t - 1, 3) + c1 * Math.Pow(t - 1, 2);
    }

    /// <summary>
    /// A real second-order spring, solved in closed form — the curve family Apple builds
    /// window and sheet transitions from.
    ///
    /// The reference: WWDC 2018 "Designing Fluid Interfaces" gives two designer-facing
    /// parameters — damping ratio (1.0 = no overshoot) and response (0.3–0.4s) — for
    /// default UI appearance, and Apple's own design system approximates exactly this
    /// with `--ease-spring: cubic-bezier(0.32, 0.72, 0, 1)` ("fast start, long settle").
    /// Critically damped at ω = 6.9/T lands in the same family: f(0.2) = 0.40,
    /// f(0.5) = 0.86, f(0.8) = 0.98. Compare OutQuint, which covers 67% of the distance
    /// in the first fifth of the time and then crawls — the "snapped, then drifted"
    /// shape this project spent a version undoing.
    ///
    /// The previous implementation (<c>1 - e^(-6.5t)·cos(wt)</c>) is NOT a spring response:
    /// it leaves the start at maximum velocity (f'(0) = 6.5), which reads as "the window
    /// teleports off the launch pad, then floats". Every real spring starts at REST
    /// (f'(0) = 0) and is accelerated by its own stiffness — that acceleration phase is
    /// precisely what makes iOS motion feel physical instead of slid.
    ///
    /// Mapping: the user-facing "overshoot" slider is the PEAK overshoot M (a physical
    /// quantity, 0 = no bounce), not a raw coefficient. M → damping ratio
    /// ζ = ln(1/M)/√(π² + ln²(1/M)); the frequency ω is then chosen so the oscillation
    /// envelope decays to 0.1% exactly at t = 1 — the user's duration stays the
    /// authoritative settle time for every ζ.
    /// </summary>
    private static double Spring(double t, double overshoot)
    {
        // the closed form never lands exactly on 1 (exponential residue), which would
        // make the final frame a fraction of a pixel short of the real window
        if (t >= 1.0) return 1.0;

        var m = Math.Clamp(overshoot, 0.0, 0.35);
        if (m <= 0.0)
        {
            // critically damped: fastest arrival with no bounce
            const double w = SettleRate / 1.0; // ζ = 1
            return 1 - Math.Exp(-w * t) * (1 + w * t);
        }

        // peak overshoot M of a step response: M = exp(-πζ/√(1-ζ²)) — inverted for ζ
        var lnm = Math.Log(1.0 / m);
        var zeta = lnm / Math.Sqrt(Math.PI * Math.PI + lnm * lnm);
        var omega = SettleRate / zeta;          // envelope hits 0.1% at t = 1
        var wd = omega * Math.Sqrt(1 - zeta * zeta);
        var k = zeta * omega / wd;
        return 1 - Math.Exp(-zeta * omega * t) * (Math.Cos(wd * t) + k * Math.Sin(wd * t));
    }

    /// <summary>e^{-x} = 0.1% residue ⇒ x ≈ 6.9 — the spring is settled at t = 1.</summary>
    private const double SettleRate = 6.90775527898214;

    public static readonly string[] Names =
    {
        "OutQuint", "OutCubic", "OutExpo", "InOutCubic", "InOutQuart", "OutBack", "Spring", "Linear",
    };

    public static bool TryParse(string? name, out CurveKind kind)
    {
        kind = CurveKind.OutQuint;
        if (string.IsNullOrWhiteSpace(name)) return false;
        foreach (var n in Names)
        {
            if (!string.Equals(n, name, StringComparison.OrdinalIgnoreCase)) continue;
            kind = Enum.Parse<CurveKind>(n);
            return true;
        }
        return false;
    }
}
