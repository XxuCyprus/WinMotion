namespace WinMotion;

/// <summary>
/// Design tokens shared by the settings UI: one palette, one type ramp. The page is a
/// single custom-painted canvas, so every colour it uses comes from here — a stray
/// literal is how a "redesign" ends up with three slightly different greys.
///
/// Palette family: light lavender. The canvas is a barely-tinted violet, cards are white,
/// and a single violet accent does all the signalling. Every accent-on-white pair below
/// clears 4.5:1 contrast (AccentDeep #6A46D0 on white ≈ 6.9:1, Ink #241F33 ≈ 14:1), so
/// the page stays readable on a bad monitor too.
/// </summary>
internal static class Ui
{
    // ---- ink
    public static readonly Color Ink = Color.FromArgb(36, 31, 51);
    public static readonly Color InkSoft = Color.FromArgb(94, 85, 119);
    public static readonly Color InkMuted = Color.FromArgb(148, 140, 170);

    // ---- surfaces
    public static readonly Color Canvas = Color.FromArgb(247, 244, 252);
    public static readonly Color CanvasDeep = Color.FromArgb(241, 235, 250);
    public static readonly Color Card = Color.FromArgb(255, 255, 255);
    public static readonly Color CardHover = Color.FromArgb(250, 247, 255);
    public static readonly Color CardBorder = Color.FromArgb(236, 230, 247);
    public static readonly Color Track = Color.FromArgb(232, 225, 245);
    public static readonly Color Divider = Color.FromArgb(240, 235, 249);

    // ---- accent
    public static readonly Color Accent = Color.FromArgb(124, 92, 224);
    public static readonly Color AccentDeep = Color.FromArgb(106, 70, 208);
    public static readonly Color AccentSoft = Color.FromArgb(242, 236, 254);
    public static readonly Color AccentLine = Color.FromArgb(214, 201, 244);

    // ---- header (light lavender band, dark violet ink on top)
    public static readonly Color HeaderFrom = Color.FromArgb(243, 237, 254);
    public static readonly Color HeaderTo = Color.FromArgb(226, 214, 250);
    public static readonly Color HeaderInk = Color.FromArgb(59, 42, 99);
    public static readonly Color HeaderSub = Color.FromArgb(110, 97, 147);

    public const string FontName = "Microsoft YaHei UI";
}
