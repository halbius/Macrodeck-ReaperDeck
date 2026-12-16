using System.Globalization;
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

namespace ReaperControl.Widgets;

/// <summary>
/// "REAPER loudness": the master's loudness (LUFS-S or LUFS-M) as a scrolling graph with the current
/// value, optionally a target line and LUFS-I / LRA.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Values from <see cref="LoudnessMonitor" /> (ReaperDeck_Loudness.lua reads REAPER's own
/// "Loudness Meter Peak/RMS/LUFS" in the master or monitoring FX).</item>
/// <item>Graph: Macro Deck's ui.chart (as in the History Graph widget), points normalised to the scale
/// (<see cref="ScaleBottoms" /> ... 0 LUFS). At most <see cref="MaxPoints" /> points: longer windows
/// average several 100 ms samples per point, aligned to the sample counter so the graph does not jitter.</item>
/// <item>Graph color with a target (as the radar's momentary ring): blue more than
/// <see cref="LowBelowTarget" /> LU below it, green up to it, yellow above it.</item>
/// </list>
/// </remarks>
public static class LoudnessWidget
{
    // Widget type id and stored values: in every placed widget - never rename after release.
    public const string LocalId = "reaper-loudness";
    private const string MeasureKey = "measure";
    private const string WindowKey = "window";
    private const string BottomKey = "bottom";
    private const string TargetKey = "target";
    private const string ShowDetailsKey = "showDetails";
    private const string FlowsKey = "flows";
    private const string Integrated = "integrated";
    private const string ShortTerm = "short-term";
    private const string Momentary = "momentary";
    internal const string TargetOff = "off";

    internal const string DefaultBackground = "#111827";
    internal const string DefaultText = "#f9fafb";
    internal const string TargetLineColor = "#9ca3af";
    // Level colors, shared with the radar's momentary ring: low / up to the target / above the target.
    internal const string LowColor = "#2b8fb5";
    internal const string MidColor = "#5fd068";
    internal const string HighColor = "#e8b923";
    internal const double LowBelowTarget = 12;

    // The band the graph uses: the lower part of the tile, the numbers sit above it.
    private const double PlotTop = 0.38;
    private const int MaxPoints = 120;

    private static readonly IReadOnlyList<int> Windows = [10, 30, 60];
    internal static readonly IReadOnlyList<int> ScaleBottoms = [-60, -48, -36];

    internal static readonly IReadOnlyList<(string Value, string Label)> Targets =
    [
        (TargetOff, "Off"),
        ("-14", "-14 LUFS (streaming)"),
        ("-16", "-16 LUFS (podcast, streaming)"),
        ("-18", "-18 LUFS"),
        ("-23", "-23 LUFS (EBU R128)"),
        ("-24", "-24 LUFS (ATSC A/85)"),
    ];

    private static readonly JsonElement EmptyFlows = JsonDocument.Parse("[]").RootElement.Clone();

    /// <summary>How a placed widget is set up.</summary>
    /// <param name="Measure"><see cref="Integrated" />, <see cref="ShortTerm" /> or <see cref="Momentary" />.</param>
    private sealed record Settings(string Measure, int WindowSeconds, int Bottom, double? Target, bool ShowDetails)
    {
        public string MeasureLabel => Measure switch
        {
            Momentary => "LUFS-M",
            ShortTerm => "LUFS-S",
            _ => "LUFS-I"
        };

        /// <summary>The value this widget shows big and as the graph.</summary>
        public double? Pick(double? momentary, double? shortTerm, double? integrated) => Measure switch
        {
            Momentary => momentary,
            ShortTerm => shortTerm,
            _ => integrated
        };

        /// <summary>100 ms samples per graph point.</summary>
        public int Step => Math.Max(1, (int)Math.Ceiling(WindowSeconds * 10.0 / MaxPoints));

        public int PointCount => WindowSeconds * 10 / Step;

        public double Fraction(double lufs) => Math.Clamp((lufs - Bottom) / -Bottom, 0, 1);
    }

    /// <summary>What the tile shows.</summary>
    private sealed record Face(IReadOnlyList<double> Points, string? Color, string Value, string Caption, string Details)
    {
        public bool SameAs(Face other) =>
            Color == other.Color && Value == other.Value && Caption == other.Caption && Details == other.Details
            && Points.SequenceEqual(other.Points);
    }

    private const string DataSchema = """
        {
          "type": "object",
          "properties": {
            "measure": { "type": "string" },
            "window": { "type": "string" },
            "bottom": { "type": "string" },
            "target": { "type": "string" },
            "showDetails": { "type": "boolean" },
            "border": { "type": "object" },
            "backgroundColor": { "type": "string" },
            "labelColor": { "type": "string" },
            "flows": { "anyOf": [ { "type": "string" }, { "type": "array" } ] }
          }
        }
        """;

    public static WidgetTypeDescriptor Descriptor { get; } = new(
        LocalId,
        "REAPER loudness",
        "The master's loudness (LUFS) as a scrolling graph, from REAPER's Loudness Meter.",
        DefaultData: """{"measure":"integrated","window":"30","bottom":"-48","target":"-23","showDetails":true}""",
        DataSchema: DataSchema,
        HasConfiguration: true)
    {
        AppearanceProperties = [WidgetAppearanceProperty.BackgroundColor, WidgetAppearanceProperty.LabelColor],
        SupportsFlows = true
    };

    /// <summary>A session for one of this widget's surfaces, or null when the surface is not ours.</summary>
    public static IUiSession? CreateSession(UiSurface surface, LoudnessMonitor monitor)
    {
        if (IsConfiguration(surface))
        {
            return new ViewSession(new UiView(surface, BuildConfig(UiWidgetSurface.Data(surface))));
        }

        if (!IsWidget(surface))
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

        return new LoudnessSession(surface, settings, appearance, monitor);
    }

    private static bool IsWidget(UiSurface surface) =>
        surface.Kind is UiSurfaceKinds.Widget or UiSurfaceKinds.Preview
        && ReadAttribute(surface, UiWidgetSurfaceAttributes.WidgetType)?.EndsWith("::" + LocalId) == true;

    private static bool IsConfiguration(UiSurface surface) =>
        surface.Kind == UiSurfaceKinds.Config
        && ReadAttribute(surface, UiConfigSurfaceAttributes.EntryPoint) == UiConfigEntryPoints.WidgetConfig
        && ReadAttribute(surface, UiConfigSurfaceAttributes.WidgetType)?.EndsWith("::" + LocalId) == true;

    // ----- What to show -----

    private static Face Render(Settings settings, LoudnessSnapshot snapshot, LoudnessMonitor monitor)
    {
        var points = Points(settings, monitor);
        if (snapshot.Status != LoudnessStatus.Ok)
        {
            return new Face(points, null, "--", LoudnessVariables.StatusText(snapshot.Status), "");
        }

        var value = settings.Pick(snapshot.Momentary, snapshot.ShortTerm, snapshot.Integrated);
        var details = settings.ShowDetails
            ? Details(settings, snapshot.Momentary, snapshot.ShortTerm, snapshot.Integrated, snapshot.Range)
            : "";
        return new Face(points, ColorFor(settings, value), value is { } v ? Lufs(v) : "--", settings.MeasureLabel, details);
    }

    /// <summary>The values not shown big, small below it: "M -20.1 · S -21.3 · LRA 6.2".</summary>
    private static string Details(Settings settings, double? momentary, double? shortTerm, double? integrated,
        double? range) =>
        string.Join("  ·  ", new[]
        {
            settings.Measure != Momentary && momentary is { } m ? $"M {Lufs(m)}" : null,
            settings.Measure != ShortTerm && shortTerm is { } s ? $"S {Lufs(s)}" : null,
            settings.Measure != Integrated && integrated is { } i ? $"I {Lufs(i)}" : null,
            range is { } lra ? $"LRA {lra.ToString("0.0", CultureInfo.InvariantCulture)}" : null
        }.Where(p => p is not null));

    /// <summary>The graph: one point per <see cref="Settings.Step" /> samples, oldest first, 0 = no value.</summary>
    private static IReadOnlyList<double> Points(Settings settings, LoudnessMonitor monitor)
    {
        var step = settings.Step;
        var count = settings.PointCount;
        var (samples, total) = monitor.CopyHistory(count * step + step);
        // Last complete point ends at a multiple of step: points stay put between redraws.
        var end = total - total % step;
        var first = total - samples.Length; // absolute index of samples[0]
        var points = new double[count];
        for (var p = 0; p < count; p++)
        {
            var bucketEnd = end - (long)(count - 1 - p) * step;
            double sum = 0;
            var n = 0;
            for (var abs = bucketEnd - step; abs < bucketEnd; abs++)
            {
                var index = abs - first;
                if (index < 0 || index >= samples.Length)
                {
                    continue;
                }

                var s = samples[index];
                if (settings.Pick(s.Momentary, s.ShortTerm, s.Integrated) is { } v)
                {
                    sum += v;
                    n++;
                }
            }

            points[p] = n > 0 ? Math.Round(settings.Fraction(sum / n), 3) : 0;
        }

        return points;
    }

    private static string? ColorFor(Settings settings, double? value)
    {
        if (settings.Target is not { } target || value is not { } v)
        {
            return null; // the reader's accent color
        }

        return LevelColor(target, v);
    }

    /// <summary>Yellow above the target, green up to it, blue more than <see cref="LowBelowTarget" /> LU below.</summary>
    internal static string LevelColor(double target, double lufs) =>
        lufs > target ? HighColor : lufs < target - LowBelowTarget ? LowColor : MidColor;

    internal static string Lufs(double value) =>
        value <= LoudnessVariables.LufsFloor ? "-inf" : value.ToString("0.0", CultureInfo.InvariantCulture);

    private static Face SampleFace(Settings settings)
    {
        var count = settings.PointCount;
        var target = settings.Target ?? -23;
        var points = Enumerable.Range(0, count)
            .Select(i => Math.Round(settings.Fraction(target - 3 + 4 * Math.Sin(i / 9.0) + 1.5 * Math.Sin(i / 2.3)), 3))
            .ToList();
        var value = target + 0.4;
        return new Face(points, ColorFor(settings, value), Lufs(value), settings.MeasureLabel,
            settings.ShowDetails ? Details(settings, target + 2.1, target + 0.4, target - 0.6, 6.2) : "");
    }

    // ----- Views -----

    private static UiElement BuildView(UiState<Face> face, Settings settings, UiWidgetAppearanceValues appearance)
    {
        var textColor = appearance.LabelColor ?? DefaultText;
        var layers = new List<UiElement>();
        if (settings.Target is { } target)
        {
            // A flat series is a line across the whole width (with a faint fill below it).
            layers.Add(new UiChart
            {
                Key = "target",
                Fill = true,
                Points = UiValue.Of<IReadOnlyList<double>>([settings.Fraction(target)]),
                Color = TargetLineColor,
                PlotTop = PlotTop,
                Thickness = UiSize.Capped(1d / UiLength.Cell, 1)
            });
        }

        layers.Add(new UiChart
        {
            Key = "graph",
            Fill = true,
            Points = UiValue.From(() => face.Value.Points),
            Color = UiValue.Optional(() => face.Value.Color is { } color ? UiValue.Of(color) : UiValue.None<string>()),
            PlotTop = PlotTop,
            Thickness = UiSize.Capped(2d / UiLength.Cell, 2)
        });

        var readout = new List<UiElement>
        {
            new UiTextRun
            {
                Key = "value",
                Text = UiText.From(() => face.Value.Value),
                // Fixed digit reservation, so the number does not jiggle.
                Digits = 4.5,
                Size = 0.17,
                MinSize = 0.05,
                Weight = UiComponentTextWeights.Bold,
                Color = textColor,
                Align = UiComponentAlignments.Center,
                MaxLines = 1
            },
            new UiTextRun
            {
                Key = "caption",
                Text = UiText.From(() => face.Value.Caption),
                Size = 0.065,
                MinSize = 0.035,
                Role = UiComponentTextRoles.Secondary,
                Color = textColor,
                Align = UiComponentAlignments.Center,
                MaxLines = 1
            }
        };
        if (settings.ShowDetails)
        {
            readout.Add(new UiTextRun
            {
                Key = "details",
                Text = UiText.From(() => face.Value.Details),
                Size = 0.06,
                MinSize = 0.035,
                Role = UiComponentTextRoles.Secondary,
                Color = textColor,
                Align = UiComponentAlignments.Center,
                MaxLines = 1
            });
        }

        layers.Add(new UiStack
        {
            Key = "readout",
            Fill = true,
            Justify = UiComponentJustify.Start,
            Align = UiComponentAlignments.Center,
            Gap = 0.005,
            Padding = 0.04,
            Children = readout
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

    private static UiElement BuildConfig(JsonElement data)
    {
        var settings = SettingsOf(data);
        var measure = new UiState<string>(settings.Measure);
        var window = new UiState<string>(settings.WindowSeconds.ToString(CultureInfo.InvariantCulture));
        var bottom = new UiState<string>(settings.Bottom.ToString(CultureInfo.InvariantCulture));
        var target = new UiState<string>(settings.Target is { } t
            ? t.ToString(CultureInfo.InvariantCulture)
            : TargetOff);
        var showDetails = new UiState<bool>(settings.ShowDetails);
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
                    new UiHeading { Key = "heading", Text = "REAPER loudness" },
                    new UiChoiceInput
                    {
                        Key = MeasureKey,
                        Label = "Measure",
                        Description = "Needs REAPER's \"Loudness Meter Peak/RMS/LUFS\" in the master or monitoring FX " +
                                      "and the ReaperDeck scripts installed (the plugin starts ReaperDeck_Loudness.lua). " +
                                      "To reset the meter by pressing this widget, add the action " +
                                      "\"Loudness: Reset meter\" to its press actions.",
                        Binding = Bind.To(measure),
                        Options = UiValue.Of<IReadOnlyList<UiOption>>(
                        [
                            UiOption.Of(Integrated, "Integrated (LUFS-I, since reset)"),
                            UiOption.Of(ShortTerm, "Short-term (LUFS-S, 3 s)"),
                            UiOption.Of(Momentary, "Momentary (LUFS-M, 400 ms)")
                        ])
                    },
                    new UiChoiceInput
                    {
                        Key = WindowKey,
                        Label = "Time shown",
                        Binding = Bind.To(window),
                        Options = UiValue.Of<IReadOnlyList<UiOption>>(
                            [.. Windows.Select(w => UiOption.Of(w.ToString(CultureInfo.InvariantCulture), $"{w} s"))])
                    },
                    new UiChoiceInput
                    {
                        Key = BottomKey,
                        Label = "Scale",
                        Binding = Bind.To(bottom),
                        Options = UiValue.Of<IReadOnlyList<UiOption>>(
                            [.. ScaleBottoms.Select(b => UiOption.Of(b.ToString(CultureInfo.InvariantCulture), $"{b} … 0 LUFS"))])
                    },
                    new UiChoiceInput
                    {
                        Key = TargetKey,
                        Label = "Target",
                        Description = $"Draws a line at the target; the graph is yellow above it, green up to it and " +
                                      $"blue more than {LowBelowTarget:0} LU below it (as the radar's outer ring).",
                        Binding = Bind.To(target),
                        Options = UiValue.Of<IReadOnlyList<UiOption>>([.. Targets.Select(t => UiOption.Of(t.Value, t.Label))])
                    },
                    new UiBooleanInput
                    {
                        Key = ShowDetailsKey,
                        Label = "Show the other values small (M / S / I, LRA)",
                        Binding = Bind.To(showDetails)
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

    // ----- Data helpers -----

    private static Settings SettingsOf(JsonElement data)
    {
        var window = int.TryParse(ReadString(data, WindowKey), NumberStyles.Integer, CultureInfo.InvariantCulture, out var w)
                     && Windows.Contains(w) ? w : 30;
        var bottom = int.TryParse(ReadString(data, BottomKey), NumberStyles.Integer, CultureInfo.InvariantCulture, out var b)
                     && ScaleBottoms.Contains(b) ? b : -48;
        var targetText = ReadString(data, TargetKey) ?? "-23";
        double? target = targetText != TargetOff
                         && double.TryParse(targetText, NumberStyles.Float, CultureInfo.InvariantCulture, out var t)
                         && t < 0 && t > bottom
            ? t
            : null;
        var stored = ReadString(data, MeasureKey);
        var measure = stored is Momentary or ShortTerm ? stored : Integrated;
        return new Settings(measure, window, bottom, target, ReadBool(data, ShowDetailsKey) ?? true);
    }

    internal static JsonElement ReadFlows(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(FlowsKey, out var flows))
        {
            return EmptyFlows;
        }

        if (flows.ValueKind == JsonValueKind.Array)
        {
            return flows.Clone();
        }

        if (flows.ValueKind == JsonValueKind.String && flows.GetString() is { Length: > 0 } raw)
        {
            try
            {
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    return doc.RootElement.Clone();
                }
            }
            catch (JsonException)
            {
                // unreadable flows start empty
            }
        }

        return EmptyFlows;
    }

    internal static string? ReadAttribute(UiSurface surface, string key) =>
        surface.Attributes.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    internal static string? ReadString(JsonElement data, string name) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    internal static bool? ReadBool(JsonElement data, string name) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(name, out var v)
                                               && v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean()
            : null;

    // ----- Sessions -----

    /// <summary>One live tile: redraws after every poll of the monitor (100 ms), only on changes.</summary>
    private sealed class LoudnessSession : IUiSession
    {
        private readonly Settings _settings;
        private readonly LoudnessMonitor _monitor;
        private readonly UiState<Face> _face;
        private readonly UiView _view;
        private readonly IDisposable _subscription;
        private readonly Lock _sync = new();
        private bool _disposed;

        public LoudnessSession(UiSurface surface, Settings settings, UiWidgetAppearanceValues appearance,
            LoudnessMonitor monitor)
        {
            _settings = settings;
            _monitor = monitor;
            _face = new UiState<Face>(Render(settings, monitor.Current, monitor));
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
                    var next = Render(_settings, _monitor.Current, _monitor);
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

    /// <summary>Adapter between a UiView and IUiSession (static views: preview, configuration).</summary>
    internal sealed class ViewSession : IUiSession
    {
        private readonly UiView _view;

        public ViewSession(UiView view)
        {
            _view = view;
            _view.Changed += (_, _) => Changed?.Invoke(this, EventArgs.Empty);
            _view.HandlerFaulted += (_, fault)
                => Faulted?.Invoke(this, new UiSessionFaultedEventArgs(fault.Exception.Message, fault.Exception));
        }

        public event EventHandler? Changed;

        public event EventHandler<UiSessionFaultedEventArgs>? Faulted;

        public UiTree BuildTree() => _view.Tree;

        public IReadOnlyList<UiPatch> DrainPatches() => _view.DrainPatches();

        public void Dispatch(UiEvent uiEvent) => _view.Dispatch(uiEvent);

        public ValueTask DisposeAsync()
        {
            _view.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
