using System.Text.Json;
using System.Text.Json.Serialization;

namespace WinMotion;

internal sealed class AppSettings
{
    public const string ModeOfficial = "official";
    public const string ModeWinmotion = "winmotion";

    public const string PresetMacos = "macos";
    public const string PresetIos = "ios";
    public const string PresetCustom = "custom";

    /// <summary>Schema version of config.json. A migration runs only when the file on disk
    /// is older than this, and the bumped value is written back immediately — so a one-shot
    /// correction can never re-fire on a user who deliberately tuned the value it targets
    /// (v0.9.2's StartScale 0.36→0.42 used to run on EVERY load, which made 0.30
    /// unreachable for anyone editing config.json by hand).</summary>
    private const int CurrentConfigVersion = 3;

    /// <summary>Absent in pre-v0.9.6 configs → deserialises to 0 → migration runs once.
    /// A brand-new settings object is already current and nothing is migrated.</summary>
    public int ConfigVersion { get; set; } = CurrentConfigVersion;

    public bool Enabled { get; set; } = true;

    /// <summary>macos | ios | custom</summary>
    public string Preset { get; set; } = PresetMacos;

    /// <summary>340 == the macOS preset. The default used to be 320 while the preset the
    /// app labels itself with said 340, so "reset to defaults" and "apply macOS" produced
    /// two different motions — 20ms apart, i.e. indistinguishable to a user but two
    /// different configs to a diff. One number, one source of truth: a fresh install IS
    /// the macOS preset.</summary>
    public int OpenDurationMs { get; set; } = 340;
    /// <summary>
    /// A window transition is a physical object: it accelerates from rest, travels, and
    /// settles. That is a damped spring, not OutQuint — OutQuint covers 67% of the
    /// distance in the first 20% of the time and then crawls the rest, which reads as
    /// "snapped into place, then drifted". Spring starts at zero velocity, which is
    /// what makes the first frames feel like the window is being *placed*.
    /// </summary>
    public string OpenCurve { get; set; } = nameof(CurveKind.Spring);

    /// <summary>
    /// official = Windows' own minimize/restore; winmotion = fly to/from the taskbar icon.
    /// Defaults to official: taking minimize/restore over means flipping the system-wide
    /// MinAnimate flag, and a fresh install should not touch a system setting until the
    /// user explicitly opts in.
    /// </summary>
    public string MinimizeRestoreMode { get; set; } = ModeOfficial;
    public int MinimizeDurationMs { get; set; } = 320;
    public int RestoreDurationMs { get; set; } = 320;

    /// <summary>
    /// LEGACY — parsed and written for older settings files, but it no longer affects any
    /// animation. The open seed is the rectangle of the thing the user actually clicked
    /// (taskbar button / desktop item), which is a geometric fact, not a preference.
    /// Exposing it as a slider meant the UI promised something the engine ignored.
    /// Kept only so an existing config.json round-trips without losing a value.
    /// </summary>
    public double StartScale { get; set; } = 0.42;

    /// <summary>Overshoot for OutBack/Spring curves (0 - 0.35). For Spring this is the
    /// peak overshoot of a real damped spring, in percent of the flight distance.</summary>
    public double Overshoot { get; set; } = 0.0;

    /// <summary>
    /// Opacity the flying copy holds once its fade-in ramp completes (0.3 - 1.0).
    /// 1.0 = fully opaque flight, only the first frames ramp up; anything less lets the
    /// desktop show through the moving window, which reads as a ghost rather than as a
    /// window being placed.
    /// </summary>
    public double StartOpacity { get; set; } = 1.0;

    /// <summary>Fallback when no launch origin was detected: center (scale in place) or taskbar.</summary>
    public string UnknownOriginFallback { get; set; } = "center"; // center | taskbar

    /// <summary>
    /// Launch card at the click point for cold-starting apps. Off by default: a card
    /// materialising out of nowhere is itself a small flash, and with the dim now
    /// usually landing before the window's first composition, the flying copy — not a
    /// placeholder card — is the first thing on screen.
    /// </summary>
    public bool CardEnabled { get; set; } = false;

    /// <summary>
    /// Set once the desktop shortcut has been offered. Without it, "first run only" was a
    /// comment rather than a behaviour: the check was "does the .lnk exist", so deleting
    /// the shortcut made it come back on the next launch — the one thing the user had
    /// just told us they did not want. The tray menu's "创建桌面快捷方式" is the way back.
    /// </summary>
    public bool ShortcutOffered { get; set; }

    [JsonIgnore]
    public static string ConfigPath
    {
        get
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinMotion");
            return Path.Combine(dir, "config.json");
        }
    }

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(ConfigPath));
                if (s != null) { Migrate(s); Sanitize(s); return s; }
            }
        }
        catch (Exception ex)
        {
            Log.Error($"settings load failed: {ex.Message}");
        }
        return new AppSettings();
    }

    /// <summary>
    /// Clamp values that the UI cannot express but a hand-edited (or older) config can.
    ///
    /// Durations are the one that bites: the flight scheduler floors a burst at 150ms and
    /// a restore shorter than that used to make Math.Clamp throw on the UI thread, which
    /// the global handler answers by dropping every dim in the session. The slider itself
    /// offers 80ms, so this is not a theoretical input.
    /// </summary>
    private static void Sanitize(AppSettings s)
    {
        const int MinFlightMs = 150;
        s.OpenDurationMs = Math.Clamp(s.OpenDurationMs, 80, 2000);
        s.MinimizeDurationMs = Math.Clamp(s.MinimizeDurationMs, MinFlightMs, 2000);
        s.RestoreDurationMs = Math.Clamp(s.RestoreDurationMs, MinFlightMs, 2000);
        s.Overshoot = Math.Clamp(s.Overshoot, 0, 0.35);
        s.StartOpacity = Math.Clamp(s.StartOpacity, 0.3, 1.0);
        s.StartScale = Math.Clamp(s.StartScale, 0.1, 1.0);
    }

    /// <summary>
    /// One-shot migrations, gated by <see cref="ConfigVersion"/>. Fires once for a config
    /// file written by an older build, then bumps the version so it never runs again — a
    /// user who deliberately sets StartScale to 0.30 keeps it from then on.
    /// </summary>
    private static void Migrate(AppSettings s)
    {
        // persisted immediately: without this the file on disk stays at the old version
        // until the user happens to touch a setting, and the migration would fire again
        if (MigrateValues(s)) s.Save();
    }

    /// <summary>
    /// The migration itself, without the disk write — pure so <see cref="SelfTest"/> can
    /// assert "runs once, then never again" without touching the user's real config.json.
    /// Returns true when anything changed (i.e. the caller must persist).
    /// </summary>
    internal static bool MigrateValues(AppSettings s)
    {
        if (s.ConfigVersion >= CurrentConfigVersion) return false;

        // v0.9.2: macOS start scale 0.30/0.35 → 0.42 (see ApplyPreset for why)
        if (s.Preset == PresetMacos && s.StartScale <= 0.36)
            s.StartScale = 0.42;

        // v0.9.25: the macOS preset shipped OutQuint. Its shape is wrong for a window:
        // 67% of the travel in the first 20% of the time, then a long crawl, which reads
        // as barely animated. Only that exact shipped value is migrated; a curve the user
        // picked deliberately is never touched.
        if (s.Preset == PresetMacos
            && string.Equals(s.OpenCurve, nameof(CurveKind.OutQuint), StringComparison.OrdinalIgnoreCase))
            s.OpenCurve = nameof(CurveKind.Spring);

        // v0.9.35: the desktop shortcut was re-created whenever the .lnk went missing, so
        // "first run only" did not hold. Any config older than this one belongs to a user
        // who has already been offered the shortcut — possibly deleted it on purpose — so
        // the offer is marked as spent here rather than on the next launch.
        s.ShortcutOffered = true;

        s.ConfigVersion = CurrentConfigVersion;
        return true;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
            // atomic: a half-written config.json would fail to load on the next start
            // and silently reset every setting the user had tuned
            AtomicFile.WriteAllText(ConfigPath, JsonSerializer.Serialize(this, new JsonSerializerOptions
            {
                WriteIndented = true,
            }));
        }
        catch (Exception ex)
        {
            Log.Error($"settings save failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Applies a preset's parameters AND records which preset it was. Leaving the name
    /// to the caller meant a preset could be applied without the label following it, so
    /// config.json claimed "macos" while carrying iOS numbers — and the settings radios
    /// then highlighted the wrong preset on the next open.
    /// </summary>
    public static void ApplyPreset(AppSettings s, string preset)
    {
        switch (preset)
        {
            case PresetMacos:
                // 340ms, critically damped, and the seed is the dock icon itself (see
                // ResolveOpenStartRect). OutQuint used to be here and it was the single
                // worst thing about the open animation: 67% of the distance in the first
                // fifth of the time, so the copy "teleported" most of the way and then
                // crawled. A spring accelerates from rest — that is the difference
                // between a window being placed and a rectangle being scaled.
                s.OpenDurationMs = 340;
                s.OpenCurve = nameof(CurveKind.Spring);
                s.StartScale = 0.42;
                s.Overshoot = 0.0;
                s.StartOpacity = 1.0;
                s.MinimizeDurationMs = 320;
                s.RestoreDurationMs = 320;
                s.Preset = PresetMacos;
                break;

            case PresetIos:
                s.OpenDurationMs = 480;
                s.OpenCurve = nameof(CurveKind.Spring);
                s.StartScale = 0.4;
                // 8% peak overshoot ≈ damping ratio 0.63 — one gentle settle, the
                // character of an iOS app-open, not a trampoline
                s.Overshoot = 0.08;
                s.StartOpacity = 1.0;
                s.MinimizeDurationMs = 420;
                s.RestoreDurationMs = 480;
                s.Preset = PresetIos;
                break;
        }
    }

    /// <summary>
    /// Display names + one honest line each, so choosing a curve is a decision and not a
    /// guess. The wording is deliberately mechanical ("起步最快、末段极缓") because the
    /// previous labels were guesses that did not survive contact with the math:
    /// "先快后慢" was <see cref="CurveKind.InOutCubic"/>, which starts SLOW, speeds up in
    /// the middle and slows down again — a user who picked it for a fast launch got the
    /// opposite. Must stay in sync with <see cref="Easing.Names"/>: a curve the engine can
    /// parse but this table omits would silently display as the wrong one.
    /// </summary>
    public static readonly (string Label, string Value, string Desc)[] CurveOptions =
    {
        ("平滑减速", nameof(CurveKind.OutQuint),
            "起步最快、末段极缓，像被吸进目标位置。macOS 打开窗口的手感。"),
        ("柔和减速", nameof(CurveKind.OutCubic),
            "比平滑减速更松弛，收尾更软；大窗口用它不会显得仓促。"),
        ("急速减速", nameof(CurveKind.OutExpo),
            "前 30% 就走完大半路程，最干脆；小窗口上会略觉突兀。"),
        ("两端减速", nameof(CurveKind.InOutCubic),
            "起步和收尾都慢、中段加速，像被手托着放下去。"),
        ("缓冲停止", nameof(CurveKind.InOutQuart),
            "两端更慢、中段更急，落点几乎没有惯性。"),
        ("弹簧回弹", nameof(CurveKind.Spring),
            "从静止被弹簧拉动，末尾轻微过冲；回弹强度直接决定过冲多少。"),
        ("轻微过冲", nameof(CurveKind.OutBack),
            "冲过终点再退回一点，比弹簧更「硬」的存在感。"),
        ("匀速", nameof(CurveKind.Linear),
            "机械等速、没有加减速；只适合做对照，不建议日常使用。"),
    };

    /// <summary>Description for a curve value; empty when the name is unknown.</summary>
    public static string DescribeCurve(string? value)
    {
        foreach (var (label, v, desc) in CurveOptions)
            if (string.Equals(v, value, StringComparison.OrdinalIgnoreCase))
                return $"{label} — {desc}";
        return string.Empty;
    }

    /// <summary>
    /// Restores every user-facing preference to a factory state.
    ///
    /// This is NOT the same operation as applying a preset, and the old UI was wrong to
    /// show them as three peers: a preset writes five animation numbers, while this also
    /// returns the minimize mode, the no-origin fallback and both switches — settings no
    /// preset touches. <see cref="Enabled"/> is deliberately excluded: it is a runtime
    /// switch owned by the tray menu, and silently re-enabling the whole app because
    /// someone reset the animation numbers would be a surprise. Autostart is OS state,
    /// not config, and is left alone for the same reason.
    /// </summary>
    public static void ResetAll(AppSettings s)
    {
        var d = new AppSettings();
        s.OpenDurationMs = d.OpenDurationMs;
        s.OpenCurve = d.OpenCurve;
        s.StartScale = d.StartScale;
        s.Overshoot = d.Overshoot;
        s.StartOpacity = d.StartOpacity;
        s.MinimizeRestoreMode = d.MinimizeRestoreMode;
        s.MinimizeDurationMs = d.MinimizeDurationMs;
        s.RestoreDurationMs = d.RestoreDurationMs;
        s.UnknownOriginFallback = d.UnknownOriginFallback;
        s.CardEnabled = d.CardEnabled;
        s.Preset = d.Preset;
    }

    /// <summary>Derived from <see cref="OpenCurve"/>; never persisted (it used to leak
    /// into config.json as a second source of truth for the same setting).</summary>
    [JsonIgnore]
    public CurveKind OpenCurveKind => ParseCurve(OpenCurve);

    /// <summary>Overshoot a bounce curve needs to actually bounce.</summary>
    public const double BounceSeed = 0.12;

    /// <summary>
    /// A "spring" curve with overshoot 0 is a straight line: the easing math is correct
    /// and the flight still reads as a plain ease-out. Measured in the field — the user's
    /// own config had OpenCurve=Spring with Overshoot=0, and the honest conclusion from
    /// watching it was "调曲线一点用都没有". Selecting a bounce curve must therefore
    /// seed a real bounce the first time.
    /// A pure function so the rule is regression-tested instead of living in a UI branch.
    /// </summary>
    public static double SeedOvershoot(CurveKind kind, double requested)
        => IsElastic(kind) && requested < 0.02 ? BounceSeed : requested;

    public static bool IsElastic(CurveKind kind)
        => kind is CurveKind.Spring or CurveKind.OutBack;

    private static CurveKind ParseCurve(string name)
        => Easing.TryParse(name, out var k) ? k : CurveKind.OutQuint;
}
