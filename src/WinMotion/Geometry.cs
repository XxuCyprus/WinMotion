namespace WinMotion;

/// <summary>Double-precision rectangle in physical screen pixels.</summary>
internal readonly record struct DRect(double X, double Y, double W, double H)
{
    public double Right => X + W;
    public double Bottom => Y + H;
    public double CenterX => X + W / 2;
    public double CenterY => Y + H / 2;
    public bool IsValid => W > 2 && H > 2;

    /// <summary>
    /// True only for a rectangle that can actually be somewhere on a desktop.
    ///
    /// A MINIMIZED window answers the -32000 sentinel to every live query, and the
    /// sentinel is a plausible-SIZED rectangle (measured 314x50) parked at x,y = -32000,
    /// so <see cref="IsValid"/> says yes. Recording it as "where the window was" aims the
    /// NEXT restore flight at it: measured on WorkBuddy, the copy flew to
    /// (-32000,-32000 314x50), the reveal then "realigned 32618px", and the window came
    /// back with no animation and a flash. Electron re-announces its iconic state with
    /// LOCATIONCHANGE, which is why this hit some applications and not others.
    /// </summary>
    public bool IsOnScreen => IsValid && X > -30000 && Y > -30000;

    public static DRect From(NativeMethods.RECT r) => new(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);

    public static DRect Lerp(DRect a, DRect b, double t) => new(
        a.X + (b.X - a.X) * t,
        a.Y + (b.Y - a.Y) * t,
        a.W + (b.W - a.W) * t,
        a.H + (b.H - a.H) * t);

    /// <summary>Scale this rect around an anchor point (the anchor stays fixed).</summary>
    public DRect ScaledAround(DPoint anchor, double s) => new(
        anchor.X + (X - anchor.X) * s,
        anchor.Y + (Y - anchor.Y) * s,
        W * s,
        H * s);

    /// <summary>
    /// A rect of the given size whose CENTRE is exactly <paramref name="center"/>.
    ///
    /// Note the difference to <see cref="ScaledAround"/>: scaling the target rect around
    /// the anchor keeps the anchor fixed *in the coordinate transform* but moves the
    /// resulting rect's centre to <c>anchor + s*(to.centre - anchor)</c> — i.e. only 35%
    /// of the way from the click to the window. The flight then visibly starts in mid-air
    /// instead of at the icon that was clicked. This is what "从哪来" actually needs.
    /// </summary>
    public static DRect CenteredAt(DPoint center, double w, double h)
        => new(center.X - w / 2, center.Y - h / 2, w, h);

    public DPoint Center => new(CenterX, CenterY);

    /// <summary>Point-in-rect with a tolerance in pixels (taskbar buttons and caption
    /// buttons are bigger than their drawn glyphs, and a click often lands on the edge).</summary>
    public bool Contains(DPoint p, double tolerance = 0) => p.X >= X - tolerance && p.X <= Right + tolerance
                                                          && p.Y >= Y - tolerance && p.Y <= Bottom + tolerance;
}

/// <summary>
/// Per-component velocity of a rect, in pixels per millisecond.
///
/// It exists for ONE reason: an interrupted animation must continue at the speed the
/// copy already had. Restarting a gesture from rest (the old behaviour) makes the copy
/// visibly stop for a frame and then set off again — "连点 dock 图标，它顿一下再弹回来".
/// Apple's dock does not do that, and neither should this.
/// </summary>
internal readonly record struct DVec(double VX, double VY, double VW, double VH)
{
    public static DVec Zero => default;

    public double Length => Math.Sqrt(VX * VX + VY * VY);

    /// <summary>Clamp the translational part so a hand-off cannot fling the copy
    /// across the screen. Scale is clamped separately and much tighter.</summary>
    public DVec Clamped(double maxTranslatePxPerMs, double maxScalePxPerMs) => new(
        Math.Clamp(VX, -maxTranslatePxPerMs, maxTranslatePxPerMs),
        Math.Clamp(VY, -maxTranslatePxPerMs, maxTranslatePxPerMs),
        Math.Clamp(VW, -maxScalePxPerMs, maxScalePxPerMs),
        Math.Clamp(VH, -maxScalePxPerMs, maxScalePxPerMs));

    public static DVec FromDelta(DRect a, DRect b, double dtMs)
    {
        if (dtMs <= 0.5) return Zero;
        return new DVec(
            (b.X - a.X) / dtMs,
            (b.Y - a.Y) / dtMs,
            (b.W - a.W) / dtMs,
            (b.H - a.H) / dtMs);
    }
}

/// <summary>Double-precision point in physical screen pixels.</summary>
internal readonly record struct DPoint(double X, double Y)
{
    public static DPoint From(NativeMethods.POINT p) => new(p.X, p.Y);

    public DPoint ClampedTo(DRect bounds) => new(
        Math.Clamp(X, bounds.X, bounds.Right),
        Math.Clamp(Y, bounds.Y, bounds.Bottom));
}
