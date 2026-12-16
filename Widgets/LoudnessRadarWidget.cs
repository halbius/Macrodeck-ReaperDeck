using System.Globalization;
using System.Text;
using System.Text.Json;
using MacroDeck.Sdk.Ui;
using MacroDeck.Sdk.Widgets;
using MacroDeck.Ui.Components;
using MacroDeck.Ui.Config;
using MacroDeck.Ui.Config.Options;
using MacroDeck.Ui.Dsl;
using MacroDeck.Ui.Model.Events;
using MacroDeck.Ui.Model.Nodes;
using MacroDeck.Ui.Model.Patches;
using MacroDeck.Ui.Model.Surfaces;
using MacroDeck.Ui.Runtime;
using MacroDeck.Ui.Widgets;
using ReaperControl.Reaper;
using static ReaperControl.Widgets.LoudnessWidget;

namespace ReaperControl.Widgets;

/// <summary>
/// "REAPER loudness radar" (prototype): the short-term loudness of the last minutes drawn around a
/// circle with a rotating pointer, the momentary loudness as a ring outside, LUFS-I in the middle.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Values from <see cref="LoudnessMonitor" /> (per-second history, <see cref="LoudnessMonitor.CopySeconds" />).
/// One wedge per <see cref="Settings.WedgeSeconds" /> (1 s up to 4 min per turn, longer turns average several
/// seconds, at most <see cref="MaxWedges" /> wedges); the pointer goes round once per
/// <see cref="Settings.PeriodSeconds" />, the newest wedge is just behind it, the oldest just ahead of it.</item>
/// <item>Drawing: <c>ui.shape</c> paths in a 0..1 box (only absolute M/L/A/Z), layered with <c>ui.layer</c>.
/// A shape has one fill color, so the history is three paths (below / on / above the target). Rings and the
/// pointer are filled outlines as well (no strokes), so nothing depends on how a shape without fill is drawn.</item>
/// <item>The paths stretch with the tile: keep the widget square (e.g. 2×2). The momentary ring is a
/// <c>ui.gauge</c> (0° … 360°).</item>
/// <item>Prototype question: does the client redraw a <c>Path</c> bound to a <see cref="UiValue{T}" /> smoothly?
/// The history paths change once per second, the momentary ring with every poll (100 ms).</item>
/// </list>
/// </remarks>
public static class LoudnessRadarWidget
{
    // Widget type id and stored values: in every placed widget - never rename after release.
    public const string LocalId = "reaper-loudness-radar";
    private const string PeriodKey = "period";
    private const string BottomKey = "bottom";
    private const string TargetKey = "target";
    private const string ShowMomentaryKey = "showMomentary";
    private const string FlowsKey = "flows";

    private const string ScaleColor = "#4b5563";
    private const string PointerColor = "#f9fafb";
    private const string GaugeTrackColor = "#1f2937";

    // Geometry in the 0..1 box: center, hole in the middle (for LUFS-I), outer edge of the history
    // (room for the momentary ring outside it), half the width of a scale ring and of the pointer.
    private const double C = 0.5;
    private const double Inner = 0.15;
    private const double Outer = 0.41;
    private const double RingHalf = 0.0025;
    private const double PointerHalf = 0.004;
    private const double GaugeThickness = 0.045;

    // Momentary ring: lowest value at 6 o'clock, clockwise over 9 and 12 to the highest at 3 o'clock
    // (gauge angles: 0 = 12 o'clock, clockwise).
    private const double MomentaryStart = -180;
    private const double MomentaryEnd = 90;

    // Color bands of the radar, from the inside out, relative to the target (without one: -23):
    // below target-12 blue, up to target-6 dark green, up to the target light green, above it yellow.
    private static readonly IReadOnlyList<double> BandOffsets = [-12, -6, 0];
    private static readonly IReadOnlyList<string> BandColors = ["#2b8fb5", "#2f9e5a", "#5fd068", "#e8b923"];
    private const double DefaultTarget = -23;

    // Fading (a shape has one solid color, no opacity): the newest five sixths of a turn keep their color,
    // the oldest sixth (just ahead of the pointer) is mixed with the background. FadeFrom: where a step starts (share of a turn, by age);
    // FadeKeep: how much of the color it keeps.
    private static readonly IReadOnlyList<double> FadeFrom = [0, 5.0 / 6];
    private static readonly IReadOnlyList<double> FadeKeep = [1, 0.45];
    private static readonly int FadeSteps = FadeFrom.Count;

    // Spokes from the inner to the outer edge of the radar, for orientation.
    private const int SpokeCount = 12;
    private const double SpokeHalf = 0.0018;

    // Momentary ring scale: a gap in the ring every MomentaryTickStep LU, a longer bright mark at the target.
    private const int MomentaryTickStep = 6;
    private const double TickHalf = 0.004;
    private const double TickInner = 0.5 - GaugeThickness - 0.006;
    private const double TargetTickInner = TickInner - 0.02;

    // Radar scale around the target: center = target - RadarBelow, edge = target + RadarAbove. With 6 LU
    // per band all four bands are equally wide. Values outside are capped (nothing below the center).
    private const double RadarBelow = 18;
    private const double RadarAbove = 6;

    private const string EmptyPath = "M 0.5 0.5 Z";

    private static readonly IReadOnlyList<int> Periods = [60, 120, 240, 480, 900, 1800, 3600];

    // Wedges per turn at most: keeps the paths small (~240 points) however long a turn is.
    private const int MaxWedges = 360;

    private sealed record Settings(int PeriodSeconds, int Bottom, double? Target, bool ShowMomentary)
    {
        /// <summary>Seconds per wedge: the smallest divisor of the period giving at most <see cref="MaxWedges" />.</summary>
        public int WedgeSeconds
        {
            get
            {
                var wedge = (PeriodSeconds + MaxWedges - 1) / MaxWedges;
                while (PeriodSeconds % wedge != 0)
                {
                    wedge++;
                }

                return wedge;
            }
        }

        /// <summary>Position on the momentary ring (scale <see cref="Bottom" /> … 0 LUFS).</summary>
        public double Fraction(double lufs) => Math.Clamp((lufs - Bottom) / -Bottom, 0, 1);

        /// <summary>Radius in the radar (scale target − 18 … target + 6 LU).</summary>
        public double Radius(double lufs)
        {
            var center = (Target ?? DefaultTarget) - RadarBelow;
            var fraction = Math.Clamp((lufs - center) / (RadarBelow + RadarAbove), 0, 1);
            return Inner + fraction * (Outer - Inner);
        }

        /// <summary>LUFS values where the color bands meet (inner to outer).</summary>
        public IReadOnlyList<double> BandEdges => [.. BandOffsets.Select(o => (Target ?? DefaultTarget) + o)];

        /// <summary>Band of a value: 0 = innermost (blue) … 3 = above the target (yellow).</summary>
        public int Band(double lufs) => BandEdges.Count(edge => lufs > edge);
    }

    /// <summary>
    /// What the tile shows. Paths: the history's part in each color band (inner to outer) and age step
    /// (newest to oldest), index band * <see cref="FadeSteps" /> + step.
    /// </summary>
    private sealed record Face(
        IReadOnlyList<string> Paths, string Pointer, double Momentary, string MomentaryColor,
        string Value, string Caption)
    {
        public bool SameAs(Face other) =>
            Pointer == other.Pointer && Momentary.Equals(other.Momentary) && MomentaryColor == other.MomentaryColor
            && Value == other.Value && Caption == other.Caption && Paths.SequenceEqual(other.Paths);
    }

    private const string DataSchema = """
        {
          "type": "object",
          "properties": {
            "period": { "type": "string" },
            "bottom": { "type": "string" },
            "target": { "type": "string" },
            "showMomentary": { "type": "boolean" },
            "border": { "type": "object" },
            "backgroundColor": { "type": "string" },
            "labelColor": { "type": "string" },
            "flows": { "anyOf": [ { "type": "string" }, { "type": "array" } ] }
          }
        }
        """;

    public static WidgetTypeDescriptor Descriptor { get; } = new(
        LocalId,
        "REAPER loudness radar",
        "Loudness radar (test): short-term loudness of the last minutes around a circle, momentary ring, LUFS-I. " +
        "Keep the tile square.",
        DefaultData: """{"period":"240","bottom":"-48","target":"-23","showMomentary":true}""",
        DataSchema: DataSchema,
        HasConfiguration: true)
    {
        AppearanceProperties = [WidgetAppearanceProperty.BackgroundColor, WidgetAppearanceProperty.LabelColor],
        SupportsFlows = true
    };

    /// <summary>A session for one of this widget's surfaces, or null when the surface is not ours.</summary>
    public static IUiSession? CreateSession(UiSurface surface, LoudnessMonitor monitor)
    {
        if (surface.Kind == UiSurfaceKinds.Config
            && ReadAttribute(surface, UiConfigSurfaceAttributes.EntryPoint) == UiConfigEntryPoints.WidgetConfig
            && ReadAttribute(surface, UiConfigSurfaceAttributes.WidgetType)?.EndsWith("::" + LocalId) == true)
        {
            return new ViewSession(new UiView(surface, BuildConfig(UiWidgetSurface.Data(surface))));
        }

        if (surface.Kind is not (UiSurfaceKinds.Widget or UiSurfaceKinds.Preview)
            || ReadAttribute(surface, UiWidgetSurfaceAttributes.WidgetType)?.EndsWith("::" + LocalId) != true)
        {
            return null;
        }

        var data = UiWidgetSurface.Data(surface);
        var settings = SettingsOf(data);
        var appearance = UiWidgetAppearance.Read(data);

        if (UiWidgetSurface.IsSampleRequested(surface))
        {
            return new ViewSession(new UiView(surface,
                BuildView(new UiState<Face>(SampleFace(settings)), settings, appearance)));
        }

        return new RadarSession(surface, settings, appearance, monitor);
    }

    // ----- What to show -----

    private static Face Render(Settings settings, LoudnessSnapshot snapshot, IReadOnlyList<string> paths, long seconds)
    {
        var pointer = PointerPath(settings, seconds);
        if (snapshot.Status != LoudnessStatus.Ok)
        {
            return new Face(paths, pointer, 0, GaugeTrackColor, "--", LoudnessVariables.StatusText(snapshot.Status));
        }

        var momentary = snapshot.Momentary is { } m ? Math.Round(settings.Fraction(m), 3) : 0;
        var momentaryColor = snapshot.Momentary is { } mm ? MomentaryColor(settings, mm) : GaugeTrackColor;
        return new Face(paths, pointer, momentary, momentaryColor,
            snapshot.Integrated is { } i ? Lufs(i) : "--", "LUFS-I");
    }

    /// <summary>
    /// The history, one path per color band and age step: the part of each second's wedge that lies in the
    /// band's ring. Each run of seconds reaching into a band (same age step) is one closed outline: out along
    /// the values (capped at the band's outer edge), back along the band's inner edge.
    /// </summary>
    private static IReadOnlyList<string> HistoryPaths(Settings settings, LoudnessSample[] seconds, long totalSeconds)
    {
        // Complete wedges only: the average short-term loudness of their seconds (a wedge without any value
        // stays empty). From here on "second" counts wedges.
        var wedge = settings.WedgeSeconds;
        var period = settings.PeriodSeconds / wedge;
        var total = totalSeconds / wedge;
        var firstSecond = totalSeconds - seconds.Length;
        var samples = new LoudnessSample[Math.Min(period, total)];
        for (var j = 0; j < samples.Length; j++)
        {
            var start = (total - samples.Length + j) * wedge;
            double sum = 0;
            var n = 0;
            for (var sec = start; sec < start + wedge; sec++)
            {
                var index = sec - firstSecond;
                if (index >= 0 && index < seconds.Length && seconds[index].ShortTerm is { } v)
                {
                    sum += v;
                    n++;
                }
            }

            samples[j] = new LoudnessSample(null, n > 0 ? sum / n : null);
        }

        var first = total - samples.Length; // absolute wedge of samples[0]
        var edges = settings.BandEdges.Select(settings.Radius).ToList();
        var paths = new StringBuilder[BandColors.Count * FadeSteps];
        for (var p = 0; p < paths.Length; p++)
        {
            paths[p] = new StringBuilder();
        }

        for (var band = 0; band < BandColors.Count; band++)
        {
            var low = band == 0 ? Inner : edges[band - 1];
            var high = band < edges.Count ? edges[band] : Outer;
            var runStart = -1L;
            var runStep = -1;
            var run = new List<(long Second, double Radius)>();

            void Flush()
            {
                if (run.Count > 0)
                {
                    AppendRun(paths[band * FadeSteps + runStep], run, low, period);
                }

                run.Clear();
                runStart = -1;
                runStep = -1;
            }

            for (var i = 0; i < samples.Length; i++)
            {
                var second = first + i;
                if (second < 0 || samples[i].ShortTerm is not { } s || settings.Radius(s) <= low)
                {
                    Flush();
                    continue;
                }

                var age = total - 1 - second; // 0 = newest
                var step = FadeFrom.Count(from => (double)age / period >= from) - 1;
                // A run never goes past half a turn, so its inner arc is unambiguous.
                if (step != runStep || second - runStart >= period / 2)
                {
                    Flush();
                    runStart = second;
                    runStep = step;
                }

                run.Add((second, Math.Min(settings.Radius(s), high)));
            }

            Flush();
        }

        return [.. paths.Select(b => b.Length > 0 ? b.ToString() : EmptyPath)];
    }

    /// <summary>
    /// Momentary ring color, simpler than the radar: blue below the innermost band edge (target − 12 LU),
    /// light green up to the target, yellow above it.
    /// </summary>
    private static string MomentaryColor(Settings settings, double lufs) =>
        LevelColor(settings.Target ?? DefaultTarget, lufs);

    /// <summary><paramref name="color" /> mixed with the background for age step <paramref name="step" />.</summary>
    private static string Faded(string color, string background, int step)
    {
        var keep = FadeKeep[step];
        var (r, g, b) = Rgb(color);
        var (br, bg, bb) = Rgb(background);
        return $"#{Mix(r, br):x2}{Mix(g, bg):x2}{Mix(b, bb):x2}";

        int Mix(int c, int back) => (int)Math.Round(back + (c - back) * keep);
    }

    /// <summary>A "#rrggbb" color as numbers; anything else counts as the default background.</summary>
    private static (int R, int G, int B) Rgb(string color)
    {
        var hex = color is ['#', ..] && color.Length >= 7 ? color.Substring(1, 6) : DefaultBackground[1..];
        if (!int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value))
        {
            value = int.Parse(DefaultBackground[1..], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        }

        return ((value >> 16) & 0xff, (value >> 8) & 0xff, value & 0xff);
    }

    /// <summary>Thin bars from <paramref name="from" /> to <paramref name="to" /> at the given angles.</summary>
    private static string BarsPath(IEnumerable<double> angles, double from, double to, double half)
    {
        var path = new StringBuilder();
        foreach (var angle in angles)
        {
            var nx = Math.Cos(angle) * half;
            var ny = Math.Sin(angle) * half;
            var (x0, y0) = Polar(angle, from);
            var (x1, y1) = Polar(angle, to);
            path.Append(CultureInfo.InvariantCulture,
                $"M {N(x0 - nx)} {N(y0 - ny)} L {N(x1 - nx)} {N(y1 - ny)} L {N(x1 + nx)} {N(y1 + ny)} " +
                $"L {N(x0 + nx)} {N(y0 + ny)} Z ");
        }

        return path.Length > 0 ? path.ToString() : EmptyPath;
    }

    /// <summary>Angle (radians, from 12 o'clock clockwise) of a value on the momentary ring.</summary>
    private static double MomentaryAngle(Settings settings, double lufs) =>
        (MomentaryStart + (MomentaryEnd - MomentaryStart) * settings.Fraction(lufs)) * Math.PI / 180;

    private static void AppendRun(StringBuilder path, List<(long Second, double Radius)> points, double inner,
        int period)
    {
        var start = Angle(points[0].Second, period);
        var end = Angle(points[^1].Second + 1, period);
        Point(path, "M", start, inner);
        Point(path, "L", start, points[0].Radius);
        foreach (var (second, radius) in points)
        {
            Point(path, "L", Angle(second + 0.5, period), radius);
        }

        Point(path, "L", end, points[^1].Radius);
        Point(path, "L", end, inner);
        // Back along the inner edge, counter-clockwise (sweep 0), never the long way (runs < half a turn).
        var (x, y) = Polar(start, inner);
        path.Append(CultureInfo.InvariantCulture, $"A {N(inner)} {N(inner)} 0 0 0 {N(x)} {N(y)} Z ");
    }

    private static string PointerPath(Settings settings, long seconds)
    {
        // A thin bar from the inner to (just beyond) the outer circle.
        return BarsPath([Angle(seconds, settings.PeriodSeconds)], Inner, Outer + 0.02, PointerHalf);
    }

    /// <summary>Thin rings (filled outlines, outer circle clockwise, inner counter-clockwise = hole).</summary>
    private static string RingsPath(IEnumerable<double> radii)
    {
        var path = new StringBuilder();
        foreach (var r in radii)
        {
            Circle(path, r + RingHalf, clockwise: true);
            Circle(path, r - RingHalf, clockwise: false);
        }

        return path.Length > 0 ? path.ToString() : EmptyPath;
    }

    private static void Circle(StringBuilder path, double r, bool clockwise)
    {
        var sweep = clockwise ? 1 : 0;
        path.Append(CultureInfo.InvariantCulture,
            $"M {N(C)} {N(C - r)} A {N(r)} {N(r)} 0 1 {sweep} {N(C)} {N(C + r)} " +
            $"A {N(r)} {N(r)} 0 1 {sweep} {N(C)} {N(C - r)} Z ");
    }

    /// <summary>Clockwise from 12 o'clock, one turn per period.</summary>
    private static double Angle(double second, int period) =>
        2 * Math.PI * (((second % period) + period) % period) / period;

    private static (double X, double Y) Polar(double angle, double radius) =>
        (C + radius * Math.Sin(angle), C - radius * Math.Cos(angle));

    private static void Point(StringBuilder path, string command, double angle, double radius)
    {
        var (x, y) = Polar(angle, radius);
        path.Append(CultureInfo.InvariantCulture, $"{command} {N(x)} {N(y)} ");
    }

    private static string N(double value) => value.ToString("0.####", CultureInfo.InvariantCulture);

    private static Face SampleFace(Settings settings)
    {
        var period = settings.PeriodSeconds;
        var target = settings.Target ?? -23;
        var total = (long)(period * 0.8);
        var samples = Enumerable.Range(0, (int)total)
            .Select(i => new LoudnessSample(null, target - 2 + 4 * Math.Sin(i / 11.0) + 2 * Math.Sin(i / 3.1)))
            .ToArray();
        var paths = HistoryPaths(settings, samples, total);
        var momentary = target + 1.5;
        return new Face(paths, PointerPath(settings, total), Math.Round(settings.Fraction(momentary), 3),
            MomentaryColor(settings, momentary), Lufs(target - 0.4), "LUFS-I");
    }

    // ----- Views -----

    private static UiElement BuildView(UiState<Face> face, Settings settings, UiWidgetAppearanceValues appearance)
    {
        var textColor = appearance.LabelColor ?? DefaultText;
        var background = appearance.BackgroundColor ?? DefaultBackground;
        var layers = new List<UiElement>();

        for (var band = 0; band < BandColors.Count; band++)
        {
            for (var step = 0; step < FadeSteps; step++)
            {
                var index = band * FadeSteps + step;
                layers.Add(Shape($"history-{band}-{step}", UiValue.From(() => face.Value.Paths[index]),
                    Faded(BandColors[band], background, step)));
            }
        }

        layers.Add(Shape("spokes", UiValue.Of(BarsPath(
            Enumerable.Range(0, SpokeCount).Select(k => 2 * Math.PI * k / SpokeCount), Inner, Outer, SpokeHalf)),
            ScaleColor));

        // Scale: inner and outer edge and the band edges; the target on top, brighter.
        var scale = new List<double> { Inner, Outer };
        scale.AddRange(settings.BandEdges
            .Where(edge => settings.Target is not { } t || Math.Abs(t - edge) > 0.01)
            .Select(settings.Radius));
        layers.Add(Shape("scale", UiValue.Of(RingsPath(scale)), ScaleColor));
        if (settings.Target is { } target)
        {
            layers.Add(Shape("target", UiValue.Of(RingsPath([settings.Radius(target)])), TargetLineColor));
        }

        layers.Add(Shape("pointer", UiValue.From(() => face.Value.Pointer), PointerColor));

        if (settings.ShowMomentary)
        {
            layers.Add(new UiGauge
            {
                Key = "momentary",
                Fill = true,
                Level = UiValue.From(() => face.Value.Momentary),
                StartAngle = MomentaryStart,
                EndAngle = MomentaryEnd,
                LevelColor = UiValue.From(() => face.Value.MomentaryColor),
                TrackColor = GaugeTrackColor,
                Thickness = GaugeThickness
            });

            // Scale: gaps in the ring (background color) every MomentaryTickStep LU from 0 down, and a
            // longer bright mark at the target.
            var ticks = new List<double>();
            for (var lufs = 0; lufs > settings.Bottom; lufs -= MomentaryTickStep)
            {
                ticks.Add(MomentaryAngle(settings, lufs));
            }

            layers.Add(Shape("momentary-ticks", UiValue.Of(BarsPath(ticks, TickInner, 0.5, TickHalf)),
                Faded(background, background, 0)));
            if (settings.Target is { } mark)
            {
                layers.Add(Shape("momentary-target", UiValue.Of(BarsPath([MomentaryAngle(settings, mark)],
                    TargetTickInner, 0.5, TickHalf)), PointerColor));
            }
        }

        layers.Add(new UiStack
        {
            Key = "center",
            Fill = true,
            Justify = UiComponentJustify.Center,
            Align = UiComponentAlignments.Center,
            Gap = 0.003,
            Children =
            [
                new UiTextRun
                {
                    Key = "value",
                    Text = UiText.From(() => face.Value.Value),
                    Digits = 4.5,
                    Size = 0.1,
                    MinSize = 0.04,
                    Weight = UiComponentTextWeights.Bold,
                    Color = textColor,
                    Align = UiComponentAlignments.Center,
                    MaxLines = 1
                },
                new UiTextRun
                {
                    Key = "caption",
                    Text = UiText.From(() => face.Value.Caption),
                    Size = 0.04,
                    MinSize = 0.03,
                    Role = UiComponentTextRoles.Secondary,
                    Color = textColor,
                    Align = UiComponentAlignments.Center,
                    MaxLines = 1
                }
            ]
        });

        return new UiStack
        {
            Key = "root",
            Justify = UiComponentJustify.Center,
            Align = UiComponentAlignments.Center,
            Background = appearance.BackgroundColor ?? DefaultBackground,
            Children = [new UiLayer { Key = "layers", Fill = true, Children = layers }]
        };
    }

    private static UiShape Shape(string key, UiValue<string> path, string color) => new()
    {
        Key = key,
        Fill = true,
        Shape = UiComponentShapes.Path,
        Path = path,
        Color = color
    };

    private static UiElement BuildConfig(JsonElement data)
    {
        var settings = SettingsOf(data);
        var period = new UiState<string>(settings.PeriodSeconds.ToString(CultureInfo.InvariantCulture));
        var bottom = new UiState<string>(settings.Bottom.ToString(CultureInfo.InvariantCulture));
        var target = new UiState<string>(settings.Target is { } t
            ? t.ToString(CultureInfo.InvariantCulture)
            : TargetOff);
        var showMomentary = new UiState<bool>(settings.ShowMomentary);
        var flows = new UiState<JsonElement>(ReadFlows(data));

        return new UiWidgetConfiguration
        {
            Editor = new UiWidgetEditor
            {
                Key = "editor",
                Children = [new UiActionsListEditor { Key = FlowsKey, Binding = Bind.To(flows), CanRun = true }]
            },
            Key = "root",
            Properties = new UiWidgetProperties
            {
                Key = "properties",
                Children =
                [
                    new UiHeading { Key = "heading", Text = "REAPER loudness radar (test)" },
                    new UiChoiceInput
                    {
                        Key = PeriodKey,
                        Label = "One turn",
                        Description = "Time the pointer needs for one turn: the short-term loudness of this long is shown. " +
                                      "Keep the tile square (e.g. 2×2), otherwise the radar is stretched.",
                        Binding = Bind.To(period),
                        Options = UiValue.Of<IReadOnlyList<UiOption>>(
                            [.. Periods.Select(p => UiOption.Of(p.ToString(CultureInfo.InvariantCulture),
                                p >= 3600 ? $"{p / 3600} h" : $"{p / 60} min"))])
                    },
                    new UiChoiceInput
                    {
                        Key = BottomKey,
                        Label = "Momentary ring scale",
                        Description = "Scale of the outer ring (lowest value at 6 o'clock). The radar itself always " +
                                      "shows target −18 … +6 LU, 6 LU per color band.",
                        Binding = Bind.To(bottom),
                        Options = UiValue.Of<IReadOnlyList<UiOption>>(
                            [.. ScaleBottoms.Select(b => UiOption.Of(b.ToString(CultureInfo.InvariantCulture), $"{b} … 0 LUFS"))])
                    },
                    new UiChoiceInput
                    {
                        Key = TargetKey,
                        Label = "Target",
                        Description = "Color bands from the inside out: blue below target −12 LU, dark green up to " +
                                      "−6 LU, light green up to the target, yellow above it. Off: bands around −23 LUFS, " +
                                      "no target ring.",
                        Binding = Bind.To(target),
                        Options = UiValue.Of<IReadOnlyList<UiOption>>([.. Targets.Select(o => UiOption.Of(o.Value, o.Label))])
                    },
                    new UiBooleanInput
                    {
                        Key = ShowMomentaryKey,
                        Label = "Show momentary ring (LUFS-M)",
                        Binding = Bind.To(showMomentary)
                    },
                    UiWidgetAppearance.Section(data,
                        UiWidgetAppearanceFields.Border
                        | UiWidgetAppearanceFields.BackgroundColor
                        | UiWidgetAppearanceFields.TransparentBackground
                        | UiWidgetAppearanceFields.LabelColor)
                ]
            }
        };
    }

    private static Settings SettingsOf(JsonElement data)
    {
        var period = int.TryParse(ReadString(data, PeriodKey), NumberStyles.Integer, CultureInfo.InvariantCulture, out var p)
                     && Periods.Contains(p) ? p : 240;
        var bottom = int.TryParse(ReadString(data, BottomKey), NumberStyles.Integer, CultureInfo.InvariantCulture, out var b)
                     && ScaleBottoms.Contains(b) ? b : -48;
        var targetText = ReadString(data, TargetKey) ?? "-23";
        double? target = targetText != TargetOff
                         && double.TryParse(targetText, NumberStyles.Float, CultureInfo.InvariantCulture, out var t)
                         && t < 0 && t > bottom
            ? t
            : null;
        return new Settings(period, bottom, target, ReadBool(data, ShowMomentaryKey) ?? true);
    }

    // ----- Session -----

    /// <summary>
    /// One live tile: after every poll (100 ms) the momentary ring and LUFS-I; the history paths and the
    /// pointer only when a new second is complete. Redraws only on changes.
    /// </summary>
    private sealed class RadarSession : IUiSession
    {
        private readonly Settings _settings;
        private readonly LoudnessMonitor _monitor;
        private readonly UiState<Face> _face;
        private readonly UiView _view;
        private readonly IDisposable _subscription;
        private readonly Lock _sync = new();
        private IReadOnlyList<string> _paths = [EmptyPath, EmptyPath, EmptyPath];
        private long _seconds = -1;
        private bool _disposed;

        public RadarSession(UiSurface surface, Settings settings, UiWidgetAppearanceValues appearance,
            LoudnessMonitor monitor)
        {
            _settings = settings;
            _monitor = monitor;
            _face = new UiState<Face>(Next());
            _view = new UiView(surface, BuildView(_face, settings, appearance));
            _view.Changed += (_, _) => Changed?.Invoke(this, EventArgs.Empty);
            _view.HandlerFaulted += (_, fault)
                => Faulted?.Invoke(this, new UiSessionFaultedEventArgs(fault.Exception.Message, fault.Exception));

            _monitor.Updated += OnUpdated;
            _subscription = _monitor.Subscribe();
        }

        public event EventHandler? Changed;

        public event EventHandler<UiSessionFaultedEventArgs>? Faulted;

        public UiTree BuildTree() => _view.Tree;

        public IReadOnlyList<UiPatch> DrainPatches() => _view.DrainPatches();

        public void Dispatch(UiEvent uiEvent) => _view.Dispatch(uiEvent);

        public ValueTask DisposeAsync()
        {
            lock (_sync)
            {
                _disposed = true;
            }

            _monitor.Updated -= OnUpdated;
            _subscription.Dispose();
            _view.Dispose();
            return ValueTask.CompletedTask;
        }

        private Face Next()
        {
            // New paths only when a wedge is complete (every 1 … 10 s); the pointer moves every second.
            var total = _monitor.SecondCount;
            if (total != _seconds)
            {
                var wedge = _settings.WedgeSeconds;
                if (_seconds < 0 || total / wedge != _seconds / wedge)
                {
                    var (samples, copied) = _monitor.CopySeconds(_settings.PeriodSeconds);
                    total = copied;
                    _paths = HistoryPaths(_settings, samples, copied);
                }

                _seconds = total;
            }

            return Render(_settings, _monitor.Current, _paths, _seconds);
        }

        private void OnUpdated(object? sender, EventArgs e)
        {
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }

                try
                {
                    var next = Next();
                    if (!next.SameAs(_face.Value))
                    {
                        using (_view.Batch())
                        {
                            _face.Set(next);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Faulted?.Invoke(this, new UiSessionFaultedEventArgs(ex.Message, ex));
                }
            }
        }
    }
}
