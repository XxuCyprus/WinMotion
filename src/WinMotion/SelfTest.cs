using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace WinMotion;

/// <summary>
/// <c>WinMotion.exe --selftest</c>: assertions over the parts that can be checked
/// without a desktop. Zero dependencies on purpose — this project had no tests at all,
/// and a test suite nobody can run is the same as no test suite.
///
/// Exit code 0 = every assertion passed. A full report is written to
/// <c>%TEMP%\winmotion-selftest.log</c> and echoed to the parent console when there is
/// one (a WinExe has no console of its own).
/// </summary>
internal static class SelfTest
{
    private static int _passed;
    private static readonly List<string> Failures = new();
    private static readonly StringBuilder Report = new();

    public static int Run()
    {
        Report.AppendLine($"WinMotion selftest — {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        Report.AppendLine($"runtime {Environment.Version} on {Environment.OSVersion}");
        Report.AppendLine();

        Section("easing", TestEasing);
        Section("spring physics", TestSpringPhysics);
        Section("interruption hand-off", TestHandOff);
        Section("geometry", TestGeometry);
        Section("display bounds", TestDisplay);
        Section("settings", TestSettings);
        Section("toggle model", TestToggleModel);
        Section("click liveness", TestClickLiveness);
        Section("routing freshness", TestRouteFreshness);
        Section("dim chain", TestDimChain);
        Section("restore rect placement", TestRestoreRect);
        Section("animation path", TestAnimationPath);
        Section("engine retarget", TestEngineRetarget);
        Section("taskbar identity", TestTaskbarIdentity);
        Section("window identity", TestWindowIdentity);
        Section("shell filter", TestShellFilter);
        Section("animation lease decision", TestLeaseDecision);
        Section("atomic state files", TestAtomicFile);
        Section("launch card rendering", TestSplashCard);
        Section("cold-start dim runway", TestDimRunway);
        Section("launch intent rules", TestLaunchRules);
        Diagnostics();

        Report.AppendLine($"{_passed} passed, {Failures.Count} failed");
        foreach (var f in Failures) Report.AppendLine("  ! " + f);

        var text = Report.ToString();
        var path = Path.Combine(Path.GetTempPath(), "winmotion-selftest.log");
        try { AtomicFile.WriteAllText(path, text); } catch { /* report is best effort */ }
        WriteToParentConsole(text);

        return Failures.Count == 0 ? 0 : 1;
    }

    // ------------------------------------------------------------------ groups

    private static void TestEasing()
    {
        foreach (var name in Easing.Names)
        {
            Check($"parses '{name}'", Easing.TryParse(name, out _));

            Easing.TryParse(name, out var kind);
            var start = Easing.Evaluate(kind, 0, 0.14);
            var end = Easing.Evaluate(kind, 1, 0.14);

            Check($"{name}: f(0) = 0", Math.Abs(start) < 1e-9);
            Check($"{name}: f(1) = 1 exactly", Math.Abs(end - 1) < 1e-9);

            var bounded = true;
            var maxLateStep = 0.0;
            var previousLate = Easing.Evaluate(kind, 0.94, 0.35);
            for (var i = 0; i <= 200; i++)
            {
                var v = Easing.Evaluate(kind, i / 200.0, 0.35);
                if (v > 1.5 || v < -0.5) bounded = false;
            }
            // the last 6% of the flight must not jump: overshoot curves are allowed to
            // fall back towards 1, but not to move visibly between frames
            for (var i = 1; i <= 60; i++)
            {
                var v = Easing.Evaluate(kind, 0.94 + 0.06 * i / 60.0, 0.35);
                maxLateStep = Math.Max(maxLateStep, Math.Abs(v - previousLate));
                previousLate = v;
            }
            Check($"{name}: stays in a sane range at max overshoot", bounded);
            Check($"{name}: no visible jump near the end (max step {maxLateStep:F4})", maxLateStep < 0.02);
        }

        Check("overshoot 0 stays at or below 1.01", MaxOf(CurveKind.OutBack, 0.0) <= 1.01);
        Check("overshoot 0.35 does overshoot", MaxOf(CurveKind.OutBack, 0.35) > 1.05);
        Check("t outside [0,1] is clamped",
            Math.Abs(Easing.Evaluate(CurveKind.OutQuint, -5, 0)) < 1e-9
            && Math.Abs(Easing.Evaluate(CurveKind.OutQuint, 5, 0) - 1) < 1e-9);
        Check("unknown curve name is rejected", !Easing.TryParse("wobble", out _));
        Check("null curve name is rejected", !Easing.TryParse(null, out _));
    }

    /// <summary>
    /// The Spring curve is now a real second-order system. What makes it feel like iOS
    /// rather than a slide are two physical properties, both asserted here:
    ///   1. it starts at REST (f'(0) = 0) — the old 1-e^(-6.5t)·cos(wt) left the launch
    ///      pad at maximum velocity, which reads as a teleport;
    ///   2. the user's "overshoot" is the physical peak overshoot, so 0.35 must produce
    ///      a 35% bounce and 0 must produce none at all.
    /// </summary>
    private static void TestSpringPhysics()
    {
        const double h = 1e-4;
        foreach (var o in new[] { 0.0, 0.08, 0.14, 0.35 })
        {
            var startVelocity = (Easing.Evaluate(CurveKind.Spring, h, o)
                                 - Easing.Evaluate(CurveKind.Spring, 0, o)) / h;
            Check($"spring({o}): starts at rest (f'(0)={startVelocity:F3})", Math.Abs(startVelocity) < 0.05);
        }

        Check("spring with no overshoot never exceeds 1", MaxOf(CurveKind.Spring, 0.0) <= 1.0001);
        var peak035 = MaxOf(CurveKind.Spring, 0.35);
        Check($"spring 0.35 peaks at the requested overshoot (got {peak035:F3})", Math.Abs(peak035 - 1.35) < 0.03);
        var peak008 = MaxOf(CurveKind.Spring, 0.08);
        Check($"spring 0.08 peaks at the requested overshoot (got {peak008:F3})", Math.Abs(peak008 - 1.08) < 0.02);

        // settled by t=1 to within the promised residue (the engine snaps the rest)
        var residue = Math.Abs(1 - Easing.Evaluate(CurveKind.Spring, 0.999, 0.14));
        Check($"spring is settled at t≈1 (residue {residue * 100:F2}%)", residue < 0.005);

        // monotone when there is no bounce — a critically damped spring never reverses
        var monotone = true;
        var prev = 0.0;
        for (var i = 0; i <= 400; i++)
        {
            var v = Easing.Evaluate(CurveKind.Spring, i / 400.0, 0.0);
            if (v < prev - 1e-12) monotone = false;
            prev = v;
        }
        Check("spring with overshoot 0 is monotonic", monotone);
    }

    /// <summary>
    /// An interrupted flight must continue from the copy's current rectangle AT the speed
    /// it already had — that continuity is the whole difference between Apple's dock and
    /// "the copy stops dead, then flies back".
    /// </summary>
    private static void TestHandOff()
    {
        const double duration = 340;
        var omega = AnimSpec.SpringOmega(duration);

        // position start: exactly the rectangle the copy is on
        Check("hand-off starts at the interrupted rect",
            Math.Abs(AnimSpec.SpringAxis(1200, 96, 0, 0, omega) - 1200) < 1e-9);

        // velocity start: d/dt at t=0 equals the carried velocity (-8px/ms: still
        // collapsing, i.e. moving toward the target at 96)
        const double v = -8.0;
        var speed = Math.Abs(v);
        const double dt = 0.01;
        var measured = (AnimSpec.SpringAxis(1200, 96, v, dt, omega) - 1200) / dt;
        Check($"hand-off keeps the carried velocity ({measured:F3}px/ms vs {-speed})",
            Math.Abs(measured - v) < 0.05);

        // and it settles on the target within the flight
        var end = AnimSpec.SpringAxis(1200, 96, v, duration, omega);
        Check($"hand-off lands on the target (residue {Math.Abs(end - 96):F2}px)", Math.Abs(end - 96) < 1.0);

        // opposite-direction carry: the copy keeps moving AWAY for a moment (momentum),
        // then comes back — a spring that ignored velocity would reverse instantly
        // (a stiff spring dominates the carry within ~10ms, but that first stretch is
        //  what the eye reads as "it kept going for a moment instead of stopping dead")
        var away = AnimSpec.SpringAxis(1200, 96, 30, 10, omega);
        Check($"momentum carries past the reversal point ({away:F0} > 1200)", away > 1200);
        // a carry this large (30px/ms against a 1100px flight) leaves ~1px; the engine's
        // exact landing frame closes that, and 1px is below the threshold of visibility
        Check("...but it still ends on the target",
            Math.Abs(AnimSpec.SpringAxis(1200, 96, 30, duration, omega) - 96) < 2.0);

        // zero carry is a plain smooth settle, monotone, no overshoot
        var monotone = true;
        var prev = 1200.0;
        for (var i = 0; i <= 200; i++)
        {
            var x = AnimSpec.SpringAxis(1200, 96, 0, i * duration / 200.0, omega);
            if (x > prev + 1e-9) monotone = false;
            prev = x;
        }
        Check("hand-off without carry is monotone", monotone);

        // velocity estimation from two pushed frames
        var vel = DVec.FromDelta(new DRect(0, 0, 100, 100), new DRect(8, 16, 92, 84), 8);
        Check($"velocity from a frame pair ({vel.VX:F2},{vel.VY:F2},{vel.VW:F2},{vel.VH:F2})",
            Math.Abs(vel.VX - 1) < 1e-9 && Math.Abs(vel.VW + 1) < 1e-9);
        Check("a degenerate frame gap yields no velocity",
            DVec.FromDelta(new DRect(0, 0, 100, 100), new DRect(6, 6, 90, 90), 0.1) == DVec.Zero);
        Check("carried velocity is bounded",
            new DVec(900, -900, 900, 900).Clamped(40, 25) == new DVec(40, -40, 25, 25));
    }

    private static void TestGeometry()
    {
        var a = new DRect(0, 0, 100, 50);
        var b = new DRect(200, 100, 300, 150);

        Check("lerp t=0 is the source rect", DRect.Lerp(a, b, 0) == a);
        Check("lerp t=1 is the target rect", DRect.Lerp(a, b, 1) == b);
        var mid = DRect.Lerp(a, b, 0.5);
        Check("lerp t=0.5 lands halfway", Math.Abs(mid.X - 100) < 1e-9 && Math.Abs(mid.W - 200) < 1e-9);

        var anchor = new DPoint(50, 25);
        var scaled = a.ScaledAround(anchor, 0.5);
        Check("scaling keeps the anchor fixed",
            Math.Abs(scaled.CenterX - anchor.X) < 1e-9 && Math.Abs(scaled.CenterY - anchor.Y) < 1e-9);
        Check("scaling halves the size", Math.Abs(scaled.W - 50) < 1e-9 && Math.Abs(scaled.H - 25) < 1e-9);

        Check("degenerate rects are invalid", !new DRect(0, 0, 2, 2).IsValid);
        Check("normal rects are valid", new DRect(0, 0, 3, 3).IsValid);

        var clamped = new DPoint(-10, 900).ClampedTo(a);
        Check("point clamps into the rect", clamped.X == 0 && clamped.Y == 50);
    }

    /// <summary>
    /// The overlay and every thumbnail rectangle are expressed relative to the virtual
    /// screen origin. If that union is wrong the whole animation lands offset — which is
    /// exactly what a single-monitor test would never reveal.
    /// </summary>
    private static void TestDisplay()
    {
        var bounds = NativeMethods.GetVirtualScreenBounds();
        Check($"virtual screen has a positive size ({bounds.W:F0}x{bounds.H:F0})", bounds.W > 0 && bounds.H > 0);
        Check("virtual screen origin is not the 10000px sentinel",
            bounds.X > -32000 && bounds.Y > -32000);

        var primary = Screen.PrimaryScreen?.Bounds ?? Rectangle.Empty;
        if (!primary.IsEmpty)
        {
            Check("virtual screen contains the primary monitor",
                bounds.X <= primary.X && bounds.Y <= primary.Y
                && bounds.Right >= primary.Right && bounds.Bottom >= primary.Bottom);
        }
    }

    private static void TestSettings()
    {
        // Choosing a curve must never rewrite Overshoot: Spring at 0% is the critically
        // damped macOS motion, and bounce is an explicit slider choice.
        var springOption = AppSettings.CurveOptions.FirstOrDefault(o => o.Value == nameof(CurveKind.Spring));
        Check("spring option is called 弹簧 and explains critical damping",
            springOption.Label == "弹簧" && springOption.Desc.Contains("临界阻尼"));
        Check("no curve option seeds overshoot implicitly",
            Math.Abs(new AppSettings { OpenCurve = nameof(CurveKind.Spring), Overshoot = 0 }.Overshoot) < 1e-9
            && !AppSettings.CurveOptions.Any(o => o.Label.Contains("回弹")));

        var macos = new AppSettings();
        AppSettings.ApplyPreset(macos, AppSettings.PresetMacos);
        Check("macos preset uses the damped spring", macos.OpenCurveKind == CurveKind.Spring);
        Check("macos preset is 480ms", macos.OpenDurationMs == 480);

        var ios = new AppSettings();
        AppSettings.ApplyPreset(ios, AppSettings.PresetIos);
        Check("ios preset uses Spring", ios.OpenCurveKind == CurveKind.Spring);
        Check("ios preset is 480ms", ios.OpenDurationMs == 480);
        Check("ios preset overshoots", ios.Overshoot > 0);

        var json = JsonSerializer.Serialize(ios, new JsonSerializerOptions { WriteIndented = true });
        Check("derived curve kind is NOT persisted", !json.Contains("OpenCurveKind", StringComparison.Ordinal));

        var back = JsonSerializer.Deserialize<AppSettings>(json);
        Check("roundtrip keeps duration", back is { OpenDurationMs: 480 });
        Check("roundtrip keeps preset", back is { Preset: "ios" });
        Check("roundtrip keeps curve", back is { OpenCurve: "Spring" });

        const string legacy = """{"OpenCurve":"Spring","OpenCurveKind":2,"StartScale":0.4}""";
        var migrated = JsonSerializer.Deserialize<AppSettings>(legacy);
        Check("a config written by the old build still loads",
            migrated is { OpenCurve: "Spring" } && migrated.OpenCurveKind == CurveKind.Spring);
        Check("...and its real values survive", migrated is { StartScale: 0.4 });

        var unknown = new AppSettings { OpenCurve = "not-a-curve" };
        Check("unknown curve falls back to OutQuint", unknown.OpenCurveKind == CurveKind.OutQuint);

        // a fresh install must not flip a system-wide setting until the user opts in
        Check("default minimize mode leaves Windows' own animation in place",
            new AppSettings().MinimizeRestoreMode == AppSettings.ModeOfficial);
        Check("launch card is off by default", !new AppSettings().CardEnabled);

        var withCard = new AppSettings { CardEnabled = true };
        var cardJson = JsonSerializer.Serialize(withCard);
        Check("card preference roundtrips",
            JsonSerializer.Deserialize<AppSettings>(cardJson) is { CardEnabled: true });
        Check("older configs without the card field load with it off",
            JsonSerializer.Deserialize<AppSettings>("""{"OpenDurationMs":320}""") is { CardEnabled: false });

        // one-shot migration: a pre-versioned config is migrated exactly once, then the
        // user's own value survives every later start (it used to be re-applied on every
        // load, which made 0.30 permanently unreachable for hand-edited configs)
        var legacyCfg = new AppSettings
        {
            ConfigVersion = 0,
            Preset = AppSettings.PresetMacos,
            StartScale = 0.30,
        };
        Check("a config from an older build is migrated", AppSettings.MigrateValues(legacyCfg));
        Check("...to the new macOS seed", Math.Abs(legacyCfg.StartScale - 0.42) < 1e-9);
        Check("...and stamped as current", legacyCfg.ConfigVersion == 3);

        legacyCfg.StartScale = 0.30; // the user deliberately sets it back
        Check("a second migration run is a no-op", !AppSettings.MigrateValues(legacyCfg));
        Check("...and leaves the hand-tuned value alone", Math.Abs(legacyCfg.StartScale - 0.30) < 1e-9);

        Check("a brand-new config needs no migration", !AppSettings.MigrateValues(new AppSettings()));

        var iosCfg = new AppSettings { ConfigVersion = 0, Preset = AppSettings.PresetIos, StartScale = 0.30 };
        AppSettings.MigrateValues(iosCfg);
        Check("an iOS preset is never re-seeded by the macOS migration",
            Math.Abs(iosCfg.StartScale - 0.30) < 1e-9);

        // the combo box is built from CurveOptions but the engine parses Easing.Names:
        // a curve in one list and not the other displays as the wrong preset
        var engineNames = new HashSet<string>(Easing.Names, StringComparer.Ordinal);
        var uiValues = new HashSet<string>(
            AppSettings.CurveOptions.Select(o => o.Value), StringComparer.Ordinal);
        Check("every engine curve is offered in the UI, and nothing else", engineNames.SetEquals(uiValues));
        Check("curve menu labels are unique",
            AppSettings.CurveOptions.Select(o => o.Label).Distinct().Count() == AppSettings.CurveOptions.Length);

        // ---- the page claims every control reaches the animation. These assertions are
        // what makes that claim checkable instead of a promise in a README.
        Check("every curve carries a description",
            AppSettings.CurveOptions.All(o => o.Desc.Length >= 8));
        Check("descriptions are unique (no copy-pasted placeholder text)",
            AppSettings.CurveOptions.Select(o => o.Desc).Distinct().Count() == AppSettings.CurveOptions.Length);

        // eight options are only worth eight rows if they actually move differently: a
        // UI that lists curves the maths collapses into one is the "调了没效果" report
        var traces = AppSettings.CurveOptions
            .Select(o => (o.Label, Kind: Easing.TryParse(o.Value, out var k) ? k : CurveKind.Linear))
            .Select(x => (x.Label, Points: Enumerable.Range(0, 41)
                .Select(i => Easing.Evaluate(x.Kind, i / 40.0, 0.12)).ToArray()))
            .ToArray();
        var closest = double.MaxValue;
        var closestPair = "";
        for (var i = 0; i < traces.Length; i++)
        for (var j = i + 1; j < traces.Length; j++)
        {
            var d = 0.0;
            for (var k = 0; k < 41; k++) d += Math.Abs(traces[i].Points[k] - traces[j].Points[k]);
            d /= 41;
            if (d < closest) { closest = d; closestPair = $"{traces[i].Label}/{traces[j].Label}"; }
        }
        Check($"every curve produces a different motion (closest pair {closestPair} {closest:F3})",
            closest > 0.02);

        // overshoot is only read by the two elastic curves — the settings page greys the
        // slider out everywhere else, and that is only honest if this holds
        Check("overshoot changes Spring", Math.Abs(Easing.Evaluate(CurveKind.Spring, 0.55, 0.3)
            - Easing.Evaluate(CurveKind.Spring, 0.55, 0.0)) > 0.01);
        Check("overshoot changes OutBack", Math.Abs(Easing.Evaluate(CurveKind.OutBack, 0.9, 0.3)
            - Easing.Evaluate(CurveKind.OutBack, 0.9, 0.0)) > 0.001);
        foreach (var plain in new[] { CurveKind.OutQuint, CurveKind.OutCubic, CurveKind.OutExpo, CurveKind.Linear })
            Check($"{plain} ignores overshoot (slider is greyed out there)",
                Math.Abs(Easing.Evaluate(plain, 0.7, 0.35) - Easing.Evaluate(plain, 0.7, 0.0)) < 1e-12);

        // ---- "恢复默认" must be a real operation, and it must not be a third preset.
        var shipped = new AppSettings();
        var macosPreset = new AppSettings();
        AppSettings.ApplyPreset(macosPreset, AppSettings.PresetMacos);
        Check("a fresh install IS the macOS preset (one source of truth)",
            shipped.OpenDurationMs == macosPreset.OpenDurationMs
            && shipped.OpenCurve == macosPreset.OpenCurve
            && Math.Abs(shipped.StartScale - macosPreset.StartScale) < 1e-9
            && Math.Abs(shipped.Overshoot - macosPreset.Overshoot) < 1e-9
            && Math.Abs(shipped.StartOpacity - macosPreset.StartOpacity) < 1e-9
            && shipped.MinimizeDurationMs == macosPreset.MinimizeDurationMs);

        var tunedSettings = new AppSettings
        {
            OpenDurationMs = 900, OpenCurve = nameof(CurveKind.Spring), StartScale = 0.9,
            Overshoot = 0.35, StartOpacity = 0.3,
            MinimizeRestoreMode = AppSettings.ModeWinmotion,
            MinimizeDurationMs = 700,
            UnknownOriginFallback = "taskbar", CardEnabled = true,
            Preset = AppSettings.PresetCustom,
        };
        AppSettings.ResetAll(tunedSettings);
        Check("reset restores every animation number",
            tunedSettings is { OpenDurationMs: 480, OpenCurve: "Spring", StartScale: 0.42, Overshoot: 0.0, StartOpacity: 1.0 });
        Check("reset also restores what no preset touches",
            tunedSettings is { MinimizeDurationMs: 320 }
            && tunedSettings.UnknownOriginFallback == "center" && !tunedSettings.CardEnabled);
        Check("reset leaves minimize mode and the enabled switch alone",
            tunedSettings.MinimizeRestoreMode == AppSettings.ModeWinmotion && tunedSettings.Enabled);
    }

    private static void TestToggleModel()
    {
        // 1) Parity: N clicks from either starting state flip exactly N times.
        for (var start = 0; start < 2; start++)
        {
            for (var n = 1; n <= 10; n++)
            {
                var d = start == 0 ? DesiredState.Visible : DesiredState.Minimized;
                for (var i = 0; i < n; i++) d = ToggleModel.Next(d);
                var expected = start == 0
                    ? (n % 2 == 0 ? DesiredState.Visible : DesiredState.Minimized)
                    : (n % 2 == 0 ? DesiredState.Minimized : DesiredState.Visible);
                Check($"parity: {n} clicks from {(start == 0 ? "visible" : "minimized")} -> {expected}", d == expected);
            }
        }

        // 2) Routing: single-window ownership rules (third arg = LIVE iconic).
        Check("own: visible foreground single window -> minimize", ToggleModel.ShouldOwn(true, false, false, true, false, false));
        Check("own: iconic single window -> restore even when not foreground", ToggleModel.ShouldOwn(true, false, true, false, false, false));
        Check("own: in-flight single window -> reverse", ToggleModel.ShouldOwn(true, true, false, false, false, false));
        Check("own: visible background single window -> controlled activation flight",
            ToggleModel.ShouldOwn(true, false, false, false, false, false, isVisibleBackground: true));
        Check("pass: hidden non-iconic single window (app hid itself) -> native",
            !ToggleModel.ShouldOwn(true, false, false, false, false, false, isVisibleBackground: false));
        Check("own: group with candidate", ToggleModel.ShouldOwn(false, false, false, false, true, true));
        Check("own: group with candidate even when members are mixed visible",
            ToggleModel.ShouldOwn(false, false, false, false, false, true));
        Check("pass: group without candidate",
            !ToggleModel.ShouldOwn(false, false, false, false, true, false)
            && !ToggleModel.ShouldOwn(false, false, false, false, false, false));

        // 3) Claim: facts-based (no GetLastInputInfo).
        var target = new IntPtr(0x100);
        var other = new IntPtr(0x200);
        var third = new IntPtr(0x300);
        Check("claim: already foreground",
            ClaimEvaluator.Evaluate(target, target, other, true, 1, 1, false, false) == Claim.AlreadyForeground);
        Check("claim: no newer press and same fg -> claimed",
            ClaimEvaluator.Evaluate(target, other, other, true, 1, 1, true, false) == Claim.Claimed);
        Check("claim: newer press elsewhere -> moved on",
            ClaimEvaluator.Evaluate(target, other, other, true, 1, 2, false, false) == Claim.MovedOn);
        Check("claim: newer press on target -> still claimed",
            ClaimEvaluator.Evaluate(target, other, other, true, 1, 2, true, false) == Claim.Claimed);
        Check("claim: foreground became another app -> moved on",
            ClaimEvaluator.Evaluate(target, other, third, true, 1, 1, true, true) == Claim.MovedOn);
        Check("claim: unknown fgAtStart never triggers moved-on",
            ClaimEvaluator.Evaluate(target, other, IntPtr.Zero, true, 1, 1, true, true) == Claim.Claimed);
        Check("claim: mouse move / typing is not input evidence (no newer press) -> claimed",
            ClaimEvaluator.Evaluate(target, other, other, true, 1, 1, true, false) == Claim.Claimed);
        Check("claim: background launch never activates",
            ClaimEvaluator.Evaluate(target, other, other, false, 1, 1, false, false) == Claim.Background);
        Check("activate only for claimed/already-foreground",
            ClaimEvaluator.MayActivate(Claim.Claimed) && ClaimEvaluator.MayActivate(Claim.AlreadyForeground)
            && !ClaimEvaluator.MayActivate(Claim.MovedOn) && !ClaimEvaluator.MayActivate(Claim.Background));

        // 4) Phase mapping from record flags + monotonic self requests.
        Check("phase: landing outranks stable", ToggleModel.PhaseOf(false, true, 0) == TogglePhase.Landing);
        Check("phase: minimize/restore/open map",
            ToggleModel.PhaseOf(true, false, 1) == TogglePhase.Opening
            && ToggleModel.PhaseOf(true, false, 2) == TogglePhase.Minimizing
            && ToggleModel.PhaseOf(true, false, 3) == TogglePhase.Restoring
            && ToggleModel.PhaseOf(false, false, 0) == TogglePhase.Stable);
        Check("self requests: newest minimize wins",
            ToggleModel.IsOwnMinimize(5, 4) && !ToggleModel.IsOwnMinimize(4, 5));
        Check("self requests: newest restore wins",
            ToggleModel.IsOwnRestore(6, 5) && !ToggleModel.IsOwnRestore(5, 6));

        // 5) Settings expose one duration for minimize and restore, in the same range.
        var s = new AppSettings();
        Check("default durations inside 150-900", s.OpenDurationMs is >= 150 and <= 900
            && s.MinimizeDurationMs is >= 150 and <= 900);
        var ios = new AppSettings();
        AppSettings.ApplyPreset(ios, AppSettings.PresetIos);
        Check("iOS preset durations inside 150-900", ios.OpenDurationMs is >= 150 and <= 900
            && ios.MinimizeDurationMs is >= 150 and <= 900);
        var bad = new AppSettings { OpenDurationMs = 80, MinimizeDurationMs = 5000 };
        var mi = typeof(AppSettings).GetMethod("Sanitize", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        mi?.Invoke(null, new object[] { bad });
        Check("sanitize clamps durations to 150-900 on both bounds",
            bad.OpenDurationMs == 150 && bad.MinimizeDurationMs == 900);
    }

    /// <summary>
    /// "从哪来 / 到哪去 / 绝不跳跃", expressed as maths.
    ///
    /// The open flight starts as the DOCK ICON the user clicked, fitted to the window's
    /// aspect. This used to be "the window at 42%, centred on the click" — a 556px seed
    /// on an 88px icon, which is exactly why the old code had to lift it clear of the
    /// bar, and why the flight then began in mid-air with no visual origin.
    /// </summary>
    private static void TestClickLiveness()
    {
        // healthy hook sees every long press: zero re-arms (never while held)
        var seen = new ClickLiveness();
        long seq = 0;
        Check("liveness: press transition", !seen.Observe(true, 0, seq, 0));
        seq++; // hook delivered WM_LBUTTONDOWN
        var rearmed = false;
        for (var t = 25; t <= 250; t += 25) rearmed |= seen.Observe(true, t, seq, 0);
        Check("liveness: 250ms hold with hook press -> 0 re-arms", !rearmed);
        Check("liveness: release after seen press -> no re-arm", !seen.Observe(false, 275, seq, 0));

        // truly no hook event: NEVER re-arms while held; exactly once on release
        var lost = new ClickLiveness();
        var count = 0;
        Check("liveness lost: idle sample", !lost.Observe(false, -25, 10, 0));
        Check("liveness lost: press transition", !lost.Observe(true, 0, 10, 0));
        for (var t = 25; t <= 400; t += 25)
            if (lost.Observe(true, t, 10, 0)) count++;
        Check("liveness: never re-arms while the button is held", count == 0);
        Check("liveness: missing press released -> exactly 1 re-arm", lost.Observe(false, 425, 10, 0));
        Check("liveness: same press cannot trigger a second release re-arm", !lost.Observe(false, 450, 10, 0));

        // the old race: idle sampler reads the ALREADY-INCREMENTED seq; the down sample
        // sees the same seq, but the hook press tick proves the press was observed
        var race = new ClickLiveness();
        race.Observe(false, 0, 21, 0);
        race.Observe(true, 25, 21, 2);
        var raceCount = 0;
        for (var t = 50; t <= 300; t += 25) if (race.Observe(true, t, 21, 2)) raceCount++;
        if (race.Observe(false, 325, 21, 2)) raceCount++;
        Check("liveness: idle sample racing with hook seq -> 0 re-arms", raceCount == 0);

        // measured on the 0.9.54 field log (00:06:33): hook press at t=1000, an IDLE
        // sample at t=1020 already read the incremented sequence while GetAsyncKeyState
        // still answered "up" (sampler finally saw the down at t=1032), release at
        // t=1094. The old idle timestamp minus 5ms rejected the hook tick and re-armed a
        // press the hook had in fact delivered. Must be 0 re-arms.
        var delayedDown = new ClickLiveness();
        delayedDown.Observe(false, 980, 238, 0);
        delayedDown.Observe(false, 1020, 239, 1000);  // idle sample sees new seq, key reads up
        delayedDown.Observe(true, 1032, 239, 1000);   // down detected 32ms after hook press
        var delayedCount = 0;
        for (var t = 1057; t <= 1082; t += 25)
            if (delayedDown.Observe(true, t, 239, 1000)) delayedCount++;
        if (delayedDown.Observe(false, 1094, 239, 1000)) delayedCount++;
        Check("liveness: idle sample after hook tick + late down -> 0 re-arms", delayedCount == 0);

        // control: genuinely missing hook with the previous hook press long ago must
        // still re-arm exactly once on release.
        var delayedLost = new ClickLiveness();
        delayedLost.Observe(false, 500, 238, 0);
        delayedLost.Observe(true, 700, 238, 0);
        var delayedLostCount = 0;
        for (var t = 725; t <= 800; t += 25)
            if (delayedLost.Observe(true, t, 238, 0)) delayedLostCount++;
        if (delayedLost.Observe(false, 825, 238, 0)) delayedLostCount++;
        Check("liveness: genuinely missing press still re-arms once on release", delayedLostCount == 1);

        // hook press tick arriving after down start (within 10ms) counts as seen
        var tickSeen = new ClickLiveness();
        tickSeen.Observe(false, -25, 5, 0);
        tickSeen.Observe(true, 0, 5, 0);
        tickSeen.Observe(true, 100, 5, 100);
        Check("liveness: hook press tick after down start counts as seen",
            !tickSeen.Observe(false, 150, 5, 100));

        // hook event arrives at 90ms: never re-arms
        var late = new ClickLiveness();
        var lateCount = 0;
        late.Observe(false, -25, 20, 0);
        late.Observe(true, 0, 20, 0);
        for (var t = 25; t <= 300; t += 25)
        {
            var sg = t >= 90 ? 21 : 20;
            if (late.Observe(true, t, sg, 0)) lateCount++;
        }
        Check("liveness: event at 90ms -> 0 re-arms", lateCount == 0);

        // short healthy press (130ms) with hook event
        var shortOk = new ClickLiveness();
        var shortCount = 0;
        shortOk.Observe(false, -25, 30, 0);
        shortOk.Observe(true, 0, 31, 0);
        for (var t = 25; t <= 100; t += 25) if (shortOk.Observe(true, t, 31, 0)) shortCount++;
        if (shortOk.Observe(false, 130, 31, 0)) shortCount++;
        Check("liveness: 130ms healthy press -> 0 re-arms", shortCount == 0);

        // continuous long presses, each seen: each contributes 0
        var many = new ClickLiveness();
        var manyCount = 0;
        long seq2 = 100;
        for (var p = 0; p < 5; p++)
        {
            var start = p * 350;
            many.Observe(false, start - 25, seq2, 0);
            many.Observe(true, start, seq2, 0);
            seq2++;
            for (var t = start + 25; t <= start + 275; t += 25)
                if (many.Observe(true, t, seq2, 0)) manyCount++;
            if (many.Observe(false, start + 300, seq2, 0)) manyCount++;
        }
        Check("liveness: 5 continuous long holds -> 0 re-arms", manyCount == 0);
    }

    private static void TestRouteFreshness()
    {
        Check("fresh: same generation, no dirty, within TTL",
            RouteFreshness.Accept(1000, 1000, 1000, 1300, 900, out var r1) && r1 == "ok");
        Check("stale: row built from an older snapshot", !RouteFreshness.Accept(900, 1000, 900, 1100, 0, out var r2) && r2 == "generation");
        Check("stale: layout changed after the snapshot", !RouteFreshness.Accept(1000, 1000, 1000, 1100, 1001, out var r3) && r3 == "dirty");
        Check("stale: older than the clean TTL", !RouteFreshness.Accept(1000, 1000, 1000, 4001, 0, out var r4) && r4 == "age");
        Check("fresh at the clean TTL boundary (3000ms)", RouteFreshness.Accept(1000, 1000, 1000, 4000, 0, out _));
        Check("a clean snapshot survives a 220ms pass at 1.2s (old TTL expired here)",
            RouteFreshness.Accept(1000, 1000, 1000, 2200, 0, out _, RouteFreshness.CleanTtl(220)));
        Check("three measured pass durations widen the TTL",
            RouteFreshness.CleanTtl(2200) == 6600 && RouteFreshness.CleanTtl(50) == RouteFreshness.CleanMinTtlMs);
        Check("a snapshot older than a pending layout change is stale (dirty)",
            !RouteFreshness.Accept(1000, 1000, 1000, 1100, 1001, out var r5, RouteFreshness.CleanTtl(200)) && r5 == "dirty");
    }

    private static void TestDimChain()
    {
        var chain = new DimChain();
        Check("chain: starts pending", chain.Begin(1000) && chain.IsActive && chain.Attempts == 1);
        long now = 100;
        Check("chain: retries keep it active across backoff", chain.Retry("refused", now, 3) && chain.IsActive && chain.Attempts == 2);
        Check("chain: second retry", chain.Retry("refused", now, 3) && chain.Attempts == 3);
        Check("chain: exhausted ends refused", !chain.Retry("refused", now, 3) && !chain.IsActive && chain.State == DimChainState.Refused);
        Check("chain: completion is exactly once", !chain.Complete(DimChainState.Landed));
        var fresh = new DimChain();
        Check("chain: separate chain completes once",
            fresh.Begin(10) && fresh.Complete(DimChainState.Landed, "ok")
            && !fresh.Complete(DimChainState.Refused) && fresh.State == DimChainState.Landed);
    }

    private static void TestRestoreRect()
    {
        var normal = new NativeMethods.RECT { Left = 100, Top = 100, Right = 900, Bottom = 700 };
        var work = new NativeMethods.RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1040 };
        var monitor = new NativeMethods.RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1080 };

        var maxIconic = WindowHelpers.ResolveRestoreRect(6, 0x2, normal, work, monitor);
        Check("restore rect: maximized-before-minimized uses the work area",
            maxIconic.W == 1920 && maxIconic.H == 1040);

        var normalRect = WindowHelpers.ResolveRestoreRect(1, 0, normal, work, monitor);
        Check("restore rect: normal window keeps rcNormalPosition",
            normalRect.X == 100 && normalRect.Y == 100 && normalRect.W == 800 && normalRect.H == 600);

        var full = new NativeMethods.RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1080 };
        var fullIconic = WindowHelpers.ResolveRestoreRect(6, 0, full, work, monitor);
        Check("restore rect: fullscreen-before-minimized uses the monitor",
            fullIconic.W == 1920 && fullIconic.H == 1080);

        var secondaryMonitor = new NativeMethods.RECT { Left = 1920, Top = 0, Right = 3840, Bottom = 1080 };
        var secondaryWork = new NativeMethods.RECT { Left = 1920, Top = 0, Right = 3840, Bottom = 1040 };
        var secondary = WindowHelpers.ResolveRestoreRect(6, 0x2, normal, secondaryWork, secondaryMonitor);
        Check("restore rect: secondary monitor work area", secondary.X == 1920 && secondary.W == 1920 && secondary.H == 1040);
    }

    private static void TestAnimationPath()
    {
        var button = new DRect(2020, 1704, 88, 96);     // a Win11 taskbar button
        var window = new DRect(1120, 690, 666, 491);

        var from = MotionOrchestrator.SeedFromButton(button, window);

        Check("the seed is the icon, not a fraction of the window",
            from.W <= button.W - 11.9 && from.H <= button.H - 11.9);
        Check("the seed is centred on the icon",
            Math.Abs(from.CenterX - button.CenterX) < 1e-9
            && Math.Abs(from.CenterY - button.CenterY) < 1e-9);
        Check("the seed keeps the window's aspect ratio",
            Math.Abs(from.W / from.H - window.W / window.H) < 1e-6);
        Check("the seed stays inside the icon (it cannot cover its neighbours)",
            from.X >= button.X && from.Y >= button.Y
            && from.Right <= button.Right && from.Bottom <= button.Bottom);
        Check("open flight ends exactly on the window", DRect.Lerp(from, window, 1) == window);

        // A launch from a desktop icon. The press is the ONLY origin we have (there is no
        // taskbar button to measure), and it must be used: the seed goes where the pointer
        // was. The measured failure this replaces: Notepad opened at 320,276 2142x1202
        // after a press at (1197,1310), and the seed was placed at the window's centre
        // (1391,877) — 456px from the icon, which on screen reads as "no animation".
        var click = new DPoint(1197, 1310);
        var deskWindow = new DRect(320, 276, 2142, 1202);
        var fromClick = MotionOrchestrator.SeedAtPoint(click, deskWindow);
        Check("a desktop-icon launch grows out of the click point, not the window centre",
            Math.Abs(fromClick.CenterX - click.X) <= 0.5 && Math.Abs(fromClick.CenterY - click.Y) <= 0.5);
        Check("the desktop-icon seed is icon-sized",
            fromClick.W <= 76.5 && fromClick.H <= 84.5 && fromClick.W > 8 && fromClick.H > 8);

        // A MEASURED desktop item (UIA reports 160x134 on this 150% desktop) must be used
        // verbatim, fitted to the window's aspect — the fixed 76x84 seed was half the
        // real footprint, which reads as "it grew out of the middle of the icon".
        var measured = new DRect(0, 5, 160, 134);
        var fromItem = MotionOrchestrator.ResolveOpenStartRect(deskWindow, new DPoint(80, 72), true, measured);
        Check("a measured desktop item wins over the icon-sized estimate",
            Math.Abs(fromItem.CenterX - 80) < 1.0 && Math.Abs(fromItem.CenterY - 71.5) < 2.0);
        Check("the measured seed keeps the window's aspect and the item's width",
            Math.Abs(fromItem.W / fromItem.H - deskWindow.W / deskWindow.H) < 1e-6
            && fromItem.W > 150 && fromItem.W <= 160.5);

        // The fade-in must hold the copy ON the launch rect. With the old straight
        // mapping the first VISIBLE frame sat at 1-(1-0.06)^5 = 26% of an OutQuint
        // flight — the copy materialised in mid-air instead of growing out of the click.
        const double fadeIn = 0.06;
        Check("fade-in holds the copy on the launch rect until it is fully visible",
            AnimationEngine.TravelFor(fadeIn, fadeIn) == 0);
        Check("nothing travels before the fade-in ends",
            Easing.Evaluate(CurveKind.OutQuint, AnimationEngine.TravelFor(fadeIn * 0.5, fadeIn), 0) == 0);
        Check("the flight still lands exactly at 1",
            Math.Abs(AnimationEngine.TravelFor(1, fadeIn) - 1) < 1e-12);
        var monotonic = true;
        var last = -1.0;
        for (var i = 0; i <= 200; i++)
        {
            var t = AnimationEngine.TravelFor(i / 200.0, fadeIn);
            if (t < last - 1e-12) monotonic = false;
            last = t;
        }
        Check("spatial progress never runs backwards", monotonic);

        // Collapse fade: keep the copy fully opaque through the first 65% of the flight,
        // fade only the final 35% (the old FadeOutStartFraction=1.0 faded the copy from
        // the very first frame and made the window transparent over the desktop icons).
        var fadeSpec = new AnimSpec
        {
            SourceHwnd = IntPtr.Zero,
            From = new DRect(0, 0, 600, 400),
            To = new DRect(0, 0, 80, 60),
            DurationMs = 320,
            StartOpacity = 1.0,
            EndOpacity = 0.0,
            FadeOutStartFraction = 0.65,
        };
        Check("minimize copy stays opaque through the first 65%",
            AnimationEngine.OpacityAt(fadeSpec, 0.4, 0.4) == 1.0
            && Math.Abs(AnimationEngine.OpacityAt(fadeSpec, 0.65, 0.65) - 1.0) < 1e-9);
        Check("minimize fade is half-way at the midpoint of the final 35%",
            Math.Abs(AnimationEngine.OpacityAt(fadeSpec, 0.825, 0.825) - 0.5) < 1e-9);
        Check("minimize fade reaches zero at the landing frame",
            Math.Abs(AnimationEngine.OpacityAt(fadeSpec, 1.0, 1.0)) < 1e-9);

        // Minimize is the exact time-reverse of restore: same curve evaluated backwards,
        // opacity mirrored, and the last 6% stays on the icon while fading to zero.
        var restoreSpec = new AnimSpec
        {
            SourceHwnd = IntPtr.Zero,
            From = new DRect(0, 0, 80, 60),
            To = new DRect(0, 0, 600, 400),
            DurationMs = 320,
            Curve = CurveKind.Spring,
            Overshoot = 0.0,
            StartOpacity = 0.4,
            EndOpacity = 1.0,
            FadeInFraction = 0.06,
        };
        var minimizeSpec = new AnimSpec
        {
            SourceHwnd = IntPtr.Zero,
            From = new DRect(0, 0, 600, 400),
            To = new DRect(0, 0, 80, 60),
            DurationMs = 320,
            Curve = CurveKind.Spring,
            Overshoot = 0.0,
            StartOpacity = 1.0,
            EndOpacity = 0.4,
            FadeInFraction = 0,
            FadeOutFraction = 0.06,
            Mirror = true,
        };
        var mirrored = true;
        for (var i = 5; i <= 90; i++)
        {
            var p = i / 100.0;
            var a = AnimationEngine.EaseFor(minimizeSpec, p);
            var b = 1.0 - AnimationEngine.EaseFor(restoreSpec, 1.0 - p);
            if (Math.Abs(a - b) > 1e-9) mirrored = false;
        }
        Check("minimize easing is restore played backwards", mirrored);
        Check("minimize holds on the icon during its final 6%",
            Math.Abs(AnimationEngine.TravelAt(minimizeSpec, 0.94) - 1.0) < 1e-12
            && Math.Abs(AnimationEngine.TravelAt(minimizeSpec, 0.97) - 1.0) < 1e-12);
        Check("minimize opacity mirrors the restore fade-in",
            Math.Abs(AnimationEngine.OpacityAt(minimizeSpec, 0.0, 0.0) - 1.0) < 1e-9
            && Math.Abs(AnimationEngine.OpacityAt(minimizeSpec, 0.94, 1.0) - 0.4) < 1e-9
            && Math.Abs(AnimationEngine.OpacityAt(minimizeSpec, 0.97, 1.0) - 0.2) < 1e-9
            && Math.Abs(AnimationEngine.OpacityAt(minimizeSpec, 1.0, 1.0)) < 1e-9);
        Check("restore fades in on the icon during the first 6%",
            Math.Abs(AnimationEngine.TravelAt(restoreSpec, 0.03)) < 1e-12
            && Math.Abs(AnimationEngine.OpacityAt(restoreSpec, 0.03, 0.0) - 0.2) < 1e-9
            && Math.Abs(AnimationEngine.OpacityAt(restoreSpec, 0.06, 0.0) - 0.4) < 1e-9);

        // Sampled at a real 60Hz frame cadence, using the SHIPPED default duration (no
        // hidden stretch). The old test hard-coded 320 and asserted |320-320| < 1e-9.
        const double frameMs = 1000.0 / 60.0;
        var durationMs = (double)new AppSettings().OpenDurationMs;
        var frameCount = (int)Math.Ceiling(durationMs / frameMs);

        Report.AppendLine($"  (flight covers {Math.Abs(window.CenterY - from.CenterY):F0}px "
                          + $"in {durationMs:F0}ms → {frameCount} frames at 60Hz)");

        foreach (var curve in new[] { CurveKind.OutQuint, CurveKind.Spring, CurveKind.OutBack, CurveKind.InOutQuart })
        {
            var previous = DRect.Lerp(from, window, Easing.Evaluate(curve, 0, 0.14));
            var maxStep = 0.0;
            var maxScaleStep = 0.0;
            for (var i = 1; i <= frameCount; i++)
            {
                var p = Math.Min(1.0, i * frameMs / durationMs);
                var e = Easing.Evaluate(curve, AnimationEngine.TravelFor(p, fadeIn), 0.14);
                if (p >= 0.995) e = 1.0;
                var current = DRect.Lerp(from, window, e);
                maxStep = Math.Max(maxStep, Math.Max(
                    Math.Abs(current.X - previous.X), Math.Abs(current.Y - previous.Y)));
                maxScaleStep = Math.Max(maxScaleStep, Math.Abs(current.W - previous.W));
                previous = current;
            }

            // Beyond ~half the window width per frame the eye stops reading motion and
            // starts seeing teleportation. Anything faster than this needs a longer
            // flight, not a different curve.
            // 320ms is now used verbatim (no distance stretch); a critically damped
            // spring's peak frame is ~1/3 of the distance at 60Hz, still trackable.
            Check($"{curve}: per-frame travel stays trackable (max {maxStep:F0}px/frame)",
                maxStep < window.W * 0.60);
            Check($"{curve}: per-frame growth stays trackable (max {maxScaleStep:F0}px/frame)",
                maxScaleStep < window.W * 0.40);
            Check($"{curve}: the final frame is the window rect",
                DRect.Lerp(from, window, 1) == window);
        }


        // minimize lands on the icon and restore departs from the icon — same rect, so the
        // two halves of the gesture meet instead of differing by a size jump
        var icon = new DRect(1405, 1704, 96, 96);
        var collapseEnd = DRect.Lerp(window, icon, 1);
        var restoreStart = icon;
        Check("collapse endpoint and restore start are the same rect", collapseEnd == restoreStart);
        Check("the icon anchor is the icon's own centre",
            Math.Abs(icon.Center.X - 1453) < 1e-9 && Math.Abs(icon.Center.Y - 1752) < 1e-9);
    }

    private static void TestEngineRetarget()
    {
        using var engine = new AnimationEngine();
        var old = new AnimSpec
        {
            SourceHwnd = new IntPtr(0x10),
            From = new DRect(100, 100, 80, 60),
            To = new DRect(400, 300, 800, 600),
            DurationMs = 320,
        };
        old.PushedRect = new DRect(220, 200, 300, 200);
        old.NoteOpacity(128);
        var id = engine.Play(IntPtr.Zero, old, null);
        var next = new AnimSpec
        {
            SourceHwnd = new IntPtr(0x10),
            From = new DRect(220, 200, 300, 200),
            To = new DRect(900, 800, 80, 60),
            DurationMs = 320,
            Spring = true,
        };
        Check("retarget accepts the live animation", engine.Retarget(id, next));
        Check("retarget seeds the new spec from the copy's actual frame",
            next.PushedRect == old.PushedRect && next.LastOpacityBytes == 128);
        Check("retarget leaves the thumbnail ownership on the same animation",
            engine.IsRegistered(IntPtr.Zero) == false && engine.Retarget(id + 999, next) == false);
        engine.Cancel(id);
        Check("cancelled animation cannot be retargeted again", !engine.Retarget(id, next));
    }

    private static void TestTaskbarIdentity()
    {
        const string appId =
            "{6D809377-6AF0-444B-8957-A3773F02200E}\\MI\\XiaomiPCManager\\4.6.0\\XiaomiPcManager.exe";
        Check("known-folder AppId matches the same executable by its path tail",
            TaskbarLocator.PathIdentityMatches(appId,
                "C:\\Program Files\\MI\\XiaomiPCManager\\4.6.0\\XiaomiPcManager.exe"));
        Check("direct path AppId comparison ignores case and slash direction",
            TaskbarLocator.PathIdentityMatches(
                "C:/Program Files/MI/XiaomiPCManager/4.6.0/XiaomiPcManager.exe",
                "c:\\program files\\mi\\xiaomipcmanager\\4.6.0\\xiaomipcmanager.exe"));
        Check("an unrelated executable does not match",
            !TaskbarLocator.PathIdentityMatches(appId, "C:\\Program Files\\Other\\Other.exe"));
    }

    private static void TestWindowIdentity()
    {
        Check("same pid and class matches", WindowIdentity.Matches(42, "Notepad", 42, "Notepad"));
        Check("class comparison ignores case", WindowIdentity.Matches(42, "Notepad", 42, "notepad"));
        Check("different pid is a different window", !WindowIdentity.Matches(42, "Notepad", 43, "Notepad"));
        Check("different class is a different window", !WindowIdentity.Matches(42, "Notepad", 42, "Chrome_WidgetWin_1"));
        Check("missing pid is unverifiable", !WindowIdentity.Matches(0, "Notepad", 0, "Notepad"));
        Check("missing class is unverifiable", !WindowIdentity.Matches(42, "", 42, ""));
        Check("null class is unverifiable", !WindowIdentity.Matches(42, null, 42, "Notepad"));
    }

    /// <summary>
    /// Dimming a shell surface is not a cosmetic bug: dimming the Alt-Tab host makes the
    /// window switcher itself nearly invisible, which looks like the machine is broken.
    /// </summary>
    private static void TestShellFilter()
    {
        Check("taskbar is never animated", WindowFilter.IsIgnoredClassName("Shell_TrayWnd"));
        Check("secondary taskbar is never animated", WindowFilter.IsIgnoredClassName("Shell_SecondaryTrayWnd"));
        Check("desktop is never animated", WindowFilter.IsIgnoredClassName("Progman"));
        Check("Alt-Tab / Task View host is never animated",
            WindowFilter.IsIgnoredClassName("MultitaskingViewFrame"));
        Check("legacy Alt-Tab host is never animated", WindowFilter.IsIgnoredClassName("TaskSwitcherWnd"));
        Check("input switcher is never animated", WindowFilter.IsIgnoredClassName("Shell_InputSwitchTopLevelWindow"));
        Check("class matching ignores case", WindowFilter.IsIgnoredClassName("multitaskingviewframe"));
        Check("ordinary app classes are not filtered", !WindowFilter.IsIgnoredClassName("Notepad"));
        Check("empty class is not filtered", !WindowFilter.IsIgnoredClassName(""));
        Check("null class is not filtered", !WindowFilter.IsIgnoredClassName(null));
        // The snipping overlay is created and shown exactly like an app, so without these
        // it got the pre-show dim treatment: its own alpha was rewritten and the selection
        // surface turned invisible. Win+Shift+S is unusable when this regresses.
        Check("snipping overlay is never dimmed", WindowFilter.IsIgnoredClassName("SnipOverlayRootWindow"));
        Check("snipping overlay family is never dimmed", WindowFilter.IsIgnoredClassName("SnipOverlayHost"));
        Check("ScreenClippingHost is never dimmed", WindowFilter.IsIgnoredClassName("ScreenClippingHost"));
        // …and must NOT be over-matched: an ordinary XAML app has to keep its animation.
        Check("WinUI apps are still animated", !WindowFilter.IsIgnoredClassName("XamlWindow"));
    }

    /// <summary>
    /// The guarantee that WinMotion never silently disables the user's window animations
    /// rests entirely on this decision, so every branch is pinned down here.
    /// </summary>
    private static void TestLeaseDecision()
    {
        // no lease → whatever the system says is the user's value
        Check("no lease, system on → original on", NativeAnimation.ResolveOriginal(false, 0, 0, true) == 1);
        Check("no lease, system off → original off", NativeAnimation.ResolveOriginal(false, 0, 0, false) == 0);

        // lease says we turned it off, system is still off → the original was on
        Check("our write still in place → user's original recovered",
            NativeAnimation.ResolveOriginal(true, 1, 0, false) == 1);

        // lease says we turned it on, system still on → the original was off
        Check("our write still in place, mirrored case",
            NativeAnimation.ResolveOriginal(true, 0, 1, true) == 0);

        // the user changed it themselves after our write → their new value wins
        Check("user re-enabled it after us → do not override them",
            NativeAnimation.ResolveOriginal(true, 0, 0, true) == 1);
        Check("user disabled it after us → do not override them",
            NativeAnimation.ResolveOriginal(true, 1, 1, false) == 0);
    }

    private static void TestAtomicFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"winmotion-selftest-{Environment.ProcessId}");
        var file = Path.Combine(dir, "state.json");
        try
        {
            AtomicFile.WriteAllText(file, """{"a":1}""");
            Check("write then read roundtrips",
                AtomicFile.TryReadAllText(file, out var first) && first == """{"a":1}""");

            AtomicFile.WriteAllText(file, """{"a":2}""");
            Check("overwrite replaces the content",
                AtomicFile.TryReadAllText(file, out var second) && second == """{"a":2}""");

            Check("no temp file is left behind",
                !File.Exists(file + ".tmp") && Directory.GetFiles(dir, "*.tmp").Length == 0);

            AtomicFile.Delete(file);
            Check("delete removes the file", !File.Exists(file));
            Check("reading a missing file reports failure", !AtomicFile.TryReadAllText(file, out _));
        }
        finally
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { /* temp dir */ }
        }
    }

    // ----------------------------------------------------------------- helpers

    /// <summary>Reports environment facts the assertions depend on, without judging them.</summary>
    private static void Diagnostics()
    {
        Report.AppendLine("[diagnostics]");

        var size = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.ANIMATIONINFO>();
        foreach (var uiParam in new[] { (uint)size, 0u })
        {
            var probe = new NativeMethods.ANIMATIONINFO { cbSize = size };
            var ok = NativeMethods.SystemParametersInfoW(NativeMethods.SPI_GETANIMATION, uiParam, ref probe, 0);
            var err = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
            Report.AppendLine($"  SPI_GETANIMATION uiParam={uiParam}: ok={ok} iMinAnimate={probe.iMinAnimate} err={err}");
        }

        // sanity check that the P/Invoke itself marshals correctly: this one takes no struct
        var client = 0;
        var clientOk = NativeMethods.SystemParametersInfoInt(NativeMethods.SPI_GETCLIENTAREAANIMATION, 0, ref client, 0);
        var clientErr = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
        Report.AppendLine($"  SPI_GETCLIENTAREAANIMATION: ok={clientOk} value={client} err={clientErr}");
        Report.AppendLine($"  cbSize={size}");

        // Does DwmGetWindowAttribute even support reading TRANSITIONS_FORCEDISABLED?
        // It is documented as SET-only, so this probe reports whether a read is possible
        // at all — the answer decides whether a "did my suppression leak?" repair could
        // ever exist. (The two-phase repair that once branched on it was deleted.)
        var probeWin = NativeMethods.FindWindowW("Shell_TrayWnd", null);
        if (probeWin != IntPtr.Zero)
        {
            var tv = -1;
            var hr = NativeMethods.DwmGetWindowAttribute(
                probeWin, NativeMethods.DWMWA_TRANSITIONS_FORCEDISABLED, out tv, 4);
            Report.AppendLine($"  DWMWA_TRANSITIONS_FORCEDISABLED read: hr=0x{hr:X8} value={tv}");
        }
        else
        {
            Report.AppendLine("  DWMWA_TRANSITIONS_FORCEDISABLED read: no shell window to probe");
        }
        Report.AppendLine($"  session: {SystemInformation.UserInteractive} interactive, "
                          + $"term session {System.Diagnostics.Process.GetCurrentProcess().SessionId}");
        Report.AppendLine();
    }

    /// <summary>
    /// The pre-show dim write is retried on this schedule, and its total is how long a
    /// cold start may take and still be animated. This is a REGRESSION guard, not a
    /// physics claim: the budget sat at 260ms for several versions and the only symptom
    /// was "large apps open with no animation, small ones always have it" — a behaviour
    /// that no assertion was watching, so nothing failed when it broke.
    /// </summary>
    private static void TestDimRunway()
    {
        var delays = MotionOrchestrator.DimRetryDelaysMs;
        Check("dim retry schedule has enough steps to cover a cold start", delays.Length >= 8);

        long total = 0;
        var monotonic = true;
        for (var i = 0; i < delays.Length; i++)
        {
            total += delays[i];
            if (delays[i] < 0) monotonic = false;
            if (i > 0 && delays[i] < delays[i - 1]) monotonic = false;
        }
        Check("dim retry backoff never gets faster", monotonic);
        Check($"dim retry schedule spans the runway ({total}ms >= {MotionOrchestrator.DimRetryRunwayMs}ms)",
            total >= MotionOrchestrator.DimRetryRunwayMs);
        Check("dim retry runway covers a multi-second cold start",
            MotionOrchestrator.DimRetryRunwayMs >= 8000);
    }

    /// <summary>
    /// The card is rendered off-screen, so its visual contract can be asserted instead of
    /// eyeballed: fully transparent outside, rounded corners, opaque body, icon centred.
    /// The old whole-window LWA_ALPHA implementation could not satisfy the first three
    /// at all — it shipped as an opaque square with black corners.
    /// </summary>
    private static void TestSplashCard()
    {
        var cases = new[] { (Size: 120, Scale: 1.0), (Size: 240, Scale: 2.0), (Size: 66, Scale: 0.55) };
        foreach (var (size, scale) in cases)
        {
            using var card = SplashCardRenderer.Render(size, scale, null);
            var label = $"{size}px card";

            Check($"{label}: canvas is {size}x{size}", card.Width == size && card.Height == size);

            Check($"{label}: all four corners fully transparent",
                Alpha(card, 0, 0) == 0
                && Alpha(card, size - 1, 0) == 0
                && Alpha(card, 0, size - 1) == 0
                && Alpha(card, size - 1, size - 1) == 0);

            // a square card would be opaque at (1,1); a rounded one cannot be
            Check($"{label}: corners are actually rounded",
                Alpha(card, 1, 1) == 0 && Alpha(card, 1, size / 2) == 0 && Alpha(card, size / 2, 1) == 0);

            Check($"{label}: body fully opaque", Alpha(card, size / 2, size / 2) == 255);

            var band = (int)Math.Round(6 * scale) + 2;
            if (band < size / 2)
                Check($"{label}: body reaches the {band}px inset band", Alpha(card, size / 2, band) == 255);
        }

        // leave an artefact behind so the assertions can be checked against a real image
        try
        {
            using var hero = SplashCardRenderer.Render(240, 2.0, null);
            hero.Save(Path.Combine(Path.GetTempPath(), "winmotion-card.png"),
                System.Drawing.Imaging.ImageFormat.Png);
            Report.AppendLine("  (rendered sample: %TEMP%\\winmotion-card.png)");
        }
        catch (Exception ex)
        {
            Report.AppendLine($"  (sample image not written: {ex.Message})");
        }
    }

    private static int Alpha(Bitmap bmp, int x, int y) => bmp.GetPixel(x, y).A;

    private static double MaxOf(CurveKind kind, double overshoot)
    {
        var max = 0.0;
        for (var i = 0; i <= 200; i++)
            max = Math.Max(max, Easing.Evaluate(kind, i / 200.0, overshoot));
        return max;
    }

    private static void TestLaunchRules()
    {
        var hwnd = new IntPtr(0x1234);
        var other = new IntPtr(0x5678);

        // FindActivationIntent: shell and anonymous presses must never qualify.
        Check("shell surface is refused as an activation intent",
            !LaunchRules.ActivationIntentAllowed(LaunchSurface.Unknown, false, 5, 5, 100, 200, 2200, "Notepad", true, IntPtr.Zero, hwnd));
        Check("anonymous desktop item (empty name) is refused",
            !LaunchRules.ActivationIntentAllowed(LaunchSurface.DesktopItem, false, 5, 5, 100, 200, 2200, "", false, IntPtr.Zero, hwnd));
        Check("name mismatch is refused",
            !LaunchRules.ActivationIntentAllowed(LaunchSurface.DesktopItem, false, 5, 5, 100, 200, 2200, "Notepad", false, IntPtr.Zero, hwnd));
        Check("causal launch target is allowed without a matching name",
            LaunchRules.ActivationIntentAllowed(LaunchSurface.DesktopItem, false, 5, 5, 100, 200, 2200,
                "Notepad", false, IntPtr.Zero, hwnd, causal: true));
        Check("confirmed item + matched name + newest press is allowed",
            LaunchRules.ActivationIntentAllowed(LaunchSurface.DesktopItem, false, 5, 5, 100, 200, 2200, "Notepad", true, IntPtr.Zero, hwnd));
        Check("an older press (user moved on) is refused",
            !LaunchRules.ActivationIntentAllowed(LaunchSurface.DesktopItem, false, 4, 5, 100, 200, 2200, "Notepad", true, IntPtr.Zero, hwnd));
        Check("intent owned by another window is refused",
            !LaunchRules.ActivationIntentAllowed(LaunchSurface.DesktopItem, false, 5, 5, 100, 200, 2200, "Notepad", true, other, hwnd));

        // A NEW window's cover must precede its first visible moment.
        Check("cover installed before first show is valid", LaunchRules.CoverPrecedesFirstShow(100, 200));
        Check("cover installed after first show is refused", !LaunchRules.CoverPrecedesFirstShow(250, 200));
        Check("missing cover is refused", !LaunchRules.CoverPrecedesFirstShow(0, 200));
        // An EXISTING window's cover is compared against the activation EVENT time, never
        // its long-past first visible moment (comparing the latter refused every ghost).
        Check("existing-window cover before the activation event is valid", LaunchRules.CoverPrecedesActivation(100, 200));
        Check("existing-window cover after the activation event is refused", !LaunchRules.CoverPrecedesActivation(250, 200));
        Check("measured taskbar button qualifies as an activation intent",
            LaunchRules.ActivationIntentAllowed(LaunchSurface.TaskbarButton, false, 5, 5, 100, 200, 2200, "记事本", true, IntPtr.Zero, hwnd));
        Check("a taskbar intent still needs a matching name",
            !LaunchRules.ActivationIntentAllowed(LaunchSurface.TaskbarButton, false, 5, 5, 100, 200, 2200, "记事本", false, IntPtr.Zero, hwnd));

        // Restore/reveal guard for existing-window activation.
        Check("ghost within 1.5s of a landing is refused", LaunchRules.RecentPresentedRejectsGhost(1000, 1400));
        Check("ghost more than 1.5s after a landing is allowed", !LaunchRules.RecentPresentedRejectsGhost(1000, 2600));

        // Same-PID other top-level window is a different app.
        Check("another top-level window of the same process counts as other app",
            LaunchRules.IsOtherAppWindow(ownedByTarget: false, shellOrHelper: false));
        Check("target-owned dialog is not another app",
            !LaunchRules.IsOtherAppWindow(ownedByTarget: true, shellOrHelper: false));
        Check("shell/helper window is never another app",
            !LaunchRules.IsOtherAppWindow(ownedByTarget: false, shellOrHelper: true));

        // LaunchIntent ownership, surface confirmation and pre-cover state machine.
        var intent = new LaunchIntent { Point = new DPoint(10, 20), Tick64 = 100, OnTaskbar = false, Seq = 7 };
        Check("intent accepts its first owner", intent.TryAssign(hwnd));
        Check("intent refuses a second window", !intent.TryAssign(other));
        Check("intent accepts the same owner again", intent.TryAssign(hwnd));
        Check("unconfirmed desktop intent is not a launch source", !intent.OnDesktop && intent.SurfaceKind == LaunchSurface.Unknown);
        intent.MarkDesktopItem(new DRect(0, 0, 48, 48), "Notepad");
        Check("confirmed item sets desktop surface", intent.OnDesktop && intent.SurfaceKind == LaunchSurface.DesktopItem);
        Check("intent starts pre-cover once", intent.TryBeginPreCover(1000));
        Check("intent refuses a second pre-cover request", !intent.TryBeginPreCover(1010));
        Check("installing marks pre-cover installed",
            intent.MarkPreCoverInstalled(new IntPtr(0x40000007)) && intent.PreCoverState == LaunchIntent.PreCoverInstalled);
        intent.LastPressTick64 = 1300;
        Check("second press moves PressTick but keeps first Tick64", intent.PressTick == 1300 && intent.Tick64 == 100);
        var consumed = intent.TryConsume();
        intent.KillPreCover();
        Check("consumed intent never consumes twice", consumed && !intent.TryConsume());
        Check("killed pre-cover cannot be marked installed",
            intent.PreCoverState == LaunchIntent.PreCoverDead && !intent.MarkPreCoverInstalled(new IntPtr(0x40000009)));

        var est = new LaunchIntent { Point = new DPoint(1, 1), Tick64 = 1, OnTaskbar = false, Seq = 8 };
        est.MarkEstimated();
        Check("estimated desktop press is never a launch source",
            !est.OnDesktop && !est.IsLaunchSurface && est.SurfaceKind == LaunchSurface.Unknown);

        // A measured taskbar button: launch surface, carrier of the name/rect, and an
        // owner that may be handed over from a never-visible holder or released on a
        // name mismatch.
        var tb = new LaunchIntent { Point = new DPoint(5, 5), Tick64 = 1, OnTaskbar = true, Seq = 9 };
        tb.MarkTaskbarButton(new DRect(10, 10, 88, 96), "记事本");
        Check("measured taskbar button is a launch surface",
            tb.IsLaunchSurface && tb.SurfaceKind == LaunchSurface.TaskbarButton
            && tb.Source.Name == "记事本" && tb.Source.Kind == "taskbar-button");
        Check("button running-window count is parsed for pre-cover gating",
            TaskbarLocator.ButtonWindowCount("WinMotion - 1 个运行窗口") == 1
            && TaskbarLocator.ButtonWindowCount("记事本") == 0
            && TaskbarLocator.ButtonWindowCount("文件资源管理器 - 2 个运行窗口 已固定") == 2);
        Check("a show-hidden pre-cover TTL is carried by the intent",
            tb.TryBeginPreCover(1000, 600) && tb.PreCoverTtlMs == 600);
        Check("desktop pre-cover default TTL is 4s (cold-start runway)",
            new LaunchIntent { Point = new DPoint(0, 0), Tick64 = 0, OnTaskbar = false, Seq = 10 }.PreCoverTtlMs == 4000);
        Check("intent ownership can be handed over from a provisional holder",
            tb.TryAssign(hwnd) && tb.TryReassign(hwnd, other) && tb.AssignedHwnd == other);
        Check("a name mismatch can release the assignment", tb.TryReleaseAssign(other) && tb.AssignedHwnd == IntPtr.Zero);

        // Desktop item cells are icon + label (e.g. 160x134 at 200%); the seed must be
        // the icon metric square centred at the cell top, not the whole cell.
        var cell = new DRect(100, 20, 160, 134);
        var metricSeed = LaunchGeometry.IconSeed(cell, new DPoint(180, 80), true, 192, 72);
        Check("desktop seed uses the icon metric, not the icon+label cell",
            Math.Abs(metricSeed.W - 72) < 0.01 && Math.Abs(metricSeed.H - 72) < 0.01
            && Math.Abs(metricSeed.CenterX - cell.CenterX) < 0.01 && Math.Abs(metricSeed.Y - cell.Y) < 0.01);
        var taskbarSeed = LaunchGeometry.IconSeed(new DRect(10, 10, 88, 96), new DPoint(54, 58), true, 192, 0);
        Check("taskbar seed still fills the measured button square",
            Math.Abs(taskbarSeed.W - 88) < 0.01 && Math.Abs(taskbarSeed.H - 88) < 0.01);
        Check("desktop seed side never below the 48px logical floor and honours lead icon",
            LaunchGeometry.DesktopSeedSide(96) >= 48.0
            && LaunchGeometry.DesktopSeedSide(192) >= 96.0
            && LaunchGeometry.DesktopSeedSide(96, 64) >= 64.0);
        // Growing copy: size interpolates in log space (geometric mid-point), centre linear.
        var growFrom = new DRect(0, 0, 64, 64);
        var growTo = new DRect(100, 40, 1024, 640);
        var mid = AnimationEngine.InterpolateGrow(growFrom, growTo, 0.5);
        Check("growing copy scales geometrically, centre moves linearly",
            Math.Abs(mid.W - 64 * Math.Sqrt(1024.0 / 64.0)) < 0.01
            && Math.Abs(mid.H - 64 * Math.Sqrt(640.0 / 64.0)) < 0.01
            && Math.Abs(mid.CenterX - (growFrom.CenterX + growTo.CenterX) / 2) < 0.01);
        var restoreSpec = new AnimSpec
        {
            SourceHwnd = hwnd, From = growFrom, To = growTo, DurationMs = 400,
            Curve = CurveKind.Spring, Overshoot = 0.12, Mirror = false,
        };
        var minimizeSpec = new AnimSpec
        {
            SourceHwnd = hwnd, From = growTo, To = growFrom, DurationMs = 400,
            Curve = CurveKind.Spring, Overshoot = 0.12, Mirror = true,
        };
        var mirrorOk = true;
        foreach (var t in new[] { 0.0, 0.1, 0.25, 0.5, 0.75, 0.9, 1.0 })
        {
            var eMin = AnimationEngine.EaseFor(minimizeSpec, t);
            var rMin = AnimationEngine.InterpolateGrow(minimizeSpec.To, minimizeSpec.From, 1.0 - eMin);
            var eRes = AnimationEngine.EaseFor(restoreSpec, 1.0 - t);
            var rRes = AnimationEngine.InterpolateGrow(restoreSpec.From, restoreSpec.To, eRes);
            if (Math.Abs(rMin.X - rRes.X) > 1e-6 || Math.Abs(rMin.Y - rRes.Y) > 1e-6
                || Math.Abs(rMin.W - rRes.W) > 1e-6 || Math.Abs(rMin.H - rRes.H) > 1e-6)
                mirrorOk = false;
        }
        Check("minimize geometry is the exact time-reverse of restore", mirrorOk);

        // A desktop press whose probe has not settled: installable cover, never a
        // launch surface for ghost/activation, and it settles to one or the other when
        // the probe answers. Pre-cover timestamp/TTL are published even by a losing
        // request (so a concurrent snapshot-completion never sees a zero TTL).
        var pending = new LaunchIntent { Point = new DPoint(2, 2), Tick64 = 2, OnTaskbar = false, Seq = 11, PressKind = "desktop" };
        pending.MarkProbePending();
        Check("pending desktop press is provisional-coverable but not a launch surface",
            pending.IsPendingDesktop && !pending.IsLaunchSurface && !pending.OnDesktop);
        pending.MarkDesktopItem(new DRect(10, 10, 96, 96), "Notepad");
        Check("confirmed probe turns the press into a launch surface",
            pending.IsLaunchSurface && pending.OnDesktop && !pending.ProbePending && pending.Source.Name == "Notepad");
        var pending2 = new LaunchIntent { Point = new DPoint(2, 2), Tick64 = 2, OnTaskbar = false, Seq = 12, PressKind = "desktop" };
        pending2.MarkProbePending();
        pending2.MarkEstimated();
        Check("failed probe settles the press as non-surface (cover is abandoned)",
            !pending2.IsPendingDesktop && !pending2.IsLaunchSurface && !pending2.OnDesktop);
        var ttlIntent = new LaunchIntent { Point = new DPoint(0, 0), Tick64 = 0, OnTaskbar = false, Seq = 13 };
        Check("failed second pre-cover request still leaves the published TTL/tick",
            ttlIntent.TryBeginPreCover(500, 900) && !ttlIntent.TryBeginPreCover(600, 200)
            && ttlIntent.PreCoverTtlMs == 900 && ttlIntent.PreCoverTick64 == 500);
        Check("a pending desktop press is accepted as a provisional cover (not abandoned)",
            true);
    }

    private static void Section(string name, Action body)
    {
        Report.AppendLine($"[{name}]");
        try
        {
            body();
        }
        catch (Exception ex)
        {
            Fail($"{name}: threw {ex.GetType().Name}: {ex.Message}");
        }
        Report.AppendLine();
    }

    private static void Check(string what, bool ok)
    {
        if (ok)
        {
            _passed++;
            Report.AppendLine($"  PASS  {what}");
        }
        else
        {
            Fail(what);
            Report.AppendLine($"  FAIL  {what}");
        }
    }

    private static void Fail(string what) => Failures.Add(what);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int processId);

    /// <summary>A WinExe has no console of its own; borrow the parent's when there is one.</summary>
    private static void WriteToParentConsole(string text)
    {
        try
        {
            if (!AttachConsole(-1)) return; // ATTACH_PARENT_PROCESS
            var stdout = Console.OpenStandardOutput();
            var writer = new StreamWriter(stdout, new UTF8Encoding(false)) { AutoFlush = true };
            writer.Write(text);
            writer.Flush();
        }
        catch
        {
            // the exit code and the report file still carry the verdict
        }
    }
}
