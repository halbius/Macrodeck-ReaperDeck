using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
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
/// "REAPER region ring": a ring that fills while a region plays, in the region's color, with the
/// elapsed time (mm:ss) and the region's name inside.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Region: the current one (newest or longest of overlapping regions) or a fixed one, chosen in the
/// widget's configuration.</item>
/// <item>Fixed region with the cursor outside of it: empty ring, its whole length as the time.</item>
/// <item>Color: the region's own color, else the theme's region color (<see cref="MarkerMonitor.ColorOf" />).</item>
/// <item>Position from <see cref="TimecodeMonitor" /> (100 ms, without the timecode script), regions from
/// <see cref="MarkerMonitor" /> (300 ms).</item>
/// </list>
/// </remarks>
public static class RegionRingWidget
{
    // Widget type id and stored values: in every placed widget - never rename after release.
    public const string LocalId = "reaper-region-ring";
    private const string RegionKey = "region";
    private const string RingsKey = "rings";
    private const string IdKey = "id";
    private const int MaxRings = 8;
    private const string ShowNameKey = "showName";
    private const string StyleKey = "style";
    private const string StyleRing = "ring";
    private const string StyleArc = "arc";
    private const string FlowsKey = "flows";
    private const string CurrentNewest = "current-newest";
    private const string CurrentLongest = "current-longest";
    private const string FixedPrefix = "region:";

    private const string DefaultBackground = "#111827";
    private const string DefaultText = "#f9fafb";
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(100);
    private static readonly JsonElement EmptyFlows = JsonDocument.Parse("[]").RootElement.Clone();

    /// <summary>What the ring shows.</summary>
    private sealed record Face(double Level, string? Color, string Time, string Name);

    private const string DataSchema = """
        {
          "type": "object",
          "properties": {
            "region": { "type": "string" },
            "rings": { "type": "array" },
            "showName": { "type": "boolean" },
            "style": { "type": "string" },
            "border": { "type": "object" },
            "backgroundColor": { "type": "string" },
            "labelColor": { "type": "string" },
            "flows": { "anyOf": [ { "type": "string" }, { "type": "array" } ] }
          }
        }
        """;

    public static WidgetTypeDescriptor Descriptor { get; } = new(
        LocalId,
        "REAPER region ring",
        "Rings in the regions' colors that fill while the regions play, with the elapsed time.",
        DefaultData: """{"rings":[{"id":"ring1","region":"current-newest"}],"showName":true,"style":"ring"}""",
        DataSchema: DataSchema,
        HasConfiguration: true)
    {
        AppearanceProperties = [WidgetAppearanceProperty.BackgroundColor, WidgetAppearanceProperty.LabelColor],
        SupportsFlows = true
    };

    /// <summary>A session for one of this widget's surfaces, or null when the surface is not ours.</summary>
    public static async Task<IUiSession?> CreateSessionAsync(
        UiSurface surface, MarkerMonitor markers, TimecodeMonitor timecode, CancellationToken cancellationToken)
    {
        if (IsConfiguration(surface))
        {
            // The region list needs the markers: give a first request a moment to answer.
            var snapshot = await FirstSnapshotAsync(markers, cancellationToken);
            return new ViewSession(new UiView(surface, BuildConfig(UiWidgetSurface.Data(surface), snapshot)));
        }

        if (!IsWidget(surface))
        {
            return null;
        }

        var data = UiWidgetSurface.Data(surface);
        var appearance = UiWidgetAppearance.Read(data);
        var showName = ReadBool(data, ShowNameKey) ?? true;
        var arc = ReadString(data, StyleKey) == StyleArc;

        if (UiWidgetSurface.IsSampleRequested(surface))
        {
            var sample = new UiState<Face>(new Face(0.4, markers.DefaultRegionColor, "1:23", "R1: Chorus"));
            return new ViewSession(new UiView(surface, BuildView([sample], showName, arc, appearance)));
        }

        var choices = RingsOf(data).Select(ChoiceOf).ToList();
        return new RingSession(surface, choices, showName, arc, appearance, markers, timecode);
    }

    private static async Task<MarkerSnapshot?> FirstSnapshotAsync(MarkerMonitor markers, CancellationToken cancellationToken)
    {
        for (var i = 0; i < 10; i++)
        {
            if (markers.Get() is { } snapshot)
            {
                return snapshot;
            }

            await Task.Delay(100, cancellationToken);
        }

        return null;
    }

    private static bool IsWidget(UiSurface surface) =>
        surface.Kind is UiSurfaceKinds.Widget or UiSurfaceKinds.Preview
        && ReadAttribute(surface, UiWidgetSurfaceAttributes.WidgetType)?.EndsWith("::" + LocalId) == true;

    private static bool IsConfiguration(UiSurface surface) =>
        surface.Kind == UiSurfaceKinds.Config
        && ReadAttribute(surface, UiConfigSurfaceAttributes.EntryPoint) == UiConfigEntryPoints.WidgetConfig
        && ReadAttribute(surface, UiConfigSurfaceAttributes.WidgetType)?.EndsWith("::" + LocalId) == true;

    // ----- What to show -----

    private static Face Render(string choice, MarkerSnapshot? markers, TimecodeSnapshot? position, MarkerMonitor monitor)
    {
        if (markers is null)
        {
            return new Face(0, null, "--", "REAPER offline");
        }

        // The timecode monitor answers every 100 ms; the marker poll is the fallback.
        var at = position?.Seconds ?? markers.Position;
        ReaperMarker? region;
        if (choice.StartsWith(FixedPrefix, StringComparison.Ordinal))
        {
            var id = int.TryParse(choice[FixedPrefix.Length..], out var n) ? n : -1;
            region = markers.Items.FirstOrDefault(m => m.IsRegion && m.Id == id);
            if (region is null)
            {
                return new Face(0, null, "--", $"R{id} not found");
            }
        }
        else
        {
            region = RegionVariables.CurrentRegion(markers.Items, at, choice == CurrentLongest);
            if (region is null)
            {
                return new Face(0, null, "--", "No region");
            }
        }

        var length = RegionVariables.LengthOf(region);
        var color = monitor.ColorOf(region);
        var name = RegionVariables.Label(region);
        if (!RegionVariables.Contains(region, at))
        {
            // Fixed region, cursor elsewhere: empty ring, whole length.
            return new Face(0, color, Clock(length), name);
        }

        var elapsed = Math.Clamp(at - region.Start, 0, length);
        var level = length > 0 ? Math.Round(elapsed / length, 3) : 0;
        return new Face(level, color, Clock(elapsed), name);
    }

    /// <summary>m:ss, or h:mm:ss from one hour.</summary>
    private static string Clock(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Floor(Math.Max(0, seconds)));
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
    }

    // ----- Views -----

    /// <param name="arc">Three quarters of a turn, open at the bottom (like Macro Deck's Gauges "Arc");
    /// otherwise a full ring from twelve o'clock.</param>
    private static UiElement BuildView(
        IReadOnlyList<UiState<Face>> faces, bool showName, bool arc, UiWidgetAppearanceValues appearance)
    {
        UiElement content;
        if (faces.Count == 0)
        {
            content = new UiTextRun
            {
                Key = "empty",
                Text = "Add a ring in the widget settings.",
                Size = 0.08,
                Color = appearance.LabelColor ?? DefaultText,
                Align = UiComponentAlignments.Center
            };
        }
        else
        {
            // Like Macro Deck's Gauges widget: the column count follows the tile's shape.
            var segments = Layout.For(faces.Count);
            var main = segments.FirstOrDefault(x => x.Contains(1)) ?? segments[0];
            content = new UiResponsive
            {
                Key = "layout",
                Fill = true,
                Default = Grid(main, faces, showName, arc, appearance),
                Variants = segments.Where(x => x != main).Select(x => new UiResponsiveVariant
                {
                    MinAspect = x.MinAspect,
                    MaxAspect = x.MaxAspect,
                    Content = Grid(x, faces, showName, arc, appearance)
                }).ToList()
            };
        }

        return new UiStack
        {
            Key = "root",
            Justify = UiComponentJustify.Center,
            Align = UiComponentAlignments.Center,
            Padding = 0.05,
            Background = appearance.BackgroundColor ?? DefaultBackground,
            Children = [content]
        };
    }

    private static UiGrid Grid(Segment segment, IReadOnlyList<UiState<Face>> faces, bool showName, bool arc,
        UiWidgetAppearanceValues appearance)
    {
        var prefix = $"c{segment.Columns}";
        var scale = segment.Scale;
        return new UiGrid
        {
            Key = $"{prefix}-grid",
            Columns = segment.Columns,
            Rows = segment.Rows,
            Gap = UiSize.FromBasis(0.08 * scale),
            Children = faces.Select((face, i) => Dial($"{prefix}-r{i}", face, scale, showName, arc, appearance)).ToList()
        };
    }

    private static UiElement Dial(string key, UiState<Face> face, double scale, bool showName, bool arc,
        UiWidgetAppearanceValues appearance)
    {
        var textColor = appearance.LabelColor ?? DefaultText;
        var centre = new List<UiElement>
        {
            new UiTextRun
            {
                Key = "time",
                Text = UiText.From(() => face.Value.Time),
                Digits = UiValue.From(() => face.Value.Time.Sum(c => char.IsDigit(c) ? 1.0 : 0.5)),
                Size = 0.2 * scale,
                MinSize = 0.04,
                Weight = UiComponentTextWeights.Bold,
                Color = textColor,
                Align = UiComponentAlignments.Center,
                MaxLines = 1
            }
        };
        if (showName)
        {
            centre.Add(new UiTextRun
            {
                Key = "name",
                Text = UiText.From(() => face.Value.Name),
                Size = 0.075 * scale,
                MinSize = 0.035,
                Role = UiComponentTextRoles.Secondary,
                Color = textColor,
                Align = UiComponentAlignments.Center,
                MaxLines = 2
            });
        }

        return new UiLayer
        {
            Key = key,
            Fill = true,
            Children =
            [
                new UiGauge
                {
                    Key = "ring",
                    Fill = true,
                    // Arc: the gauge's default sweep (-135 ... 135 degrees).
                    StartAngle = arc ? UiValue.None<double>() : UiValue.Of(0d),
                    EndAngle = arc ? UiValue.None<double>() : UiValue.Of(360d),
                    Thickness = UiSize.FromBasis(0.09 * scale),
                    Level = UiValue.From(() => face.Value.Level),
                    LevelColor = UiValue.Optional(() => face.Value.Color is { } color
                        ? UiValue.Of(color)
                        : UiValue.None<string>()),
                    Fallback = new UiRangeBar
                    {
                        Key = "ringFallback",
                        Thickness = UiSize.FromBasis(0.05 * scale),
                        Start = 0d,
                        End = UiValue.From(() => face.Value.Level)
                    }
                },
                new UiStack
                {
                    Key = "centre",
                    Fill = true,
                    Justify = UiComponentJustify.Center,
                    Align = UiComponentAlignments.Center,
                    Gap = 0.01 * scale,
                    Padding = 0.2 * scale,
                    Children = centre
                }
            ]
        };
    }

    private static UiElement BuildConfig(JsonElement data, MarkerSnapshot? snapshot)
    {
        var rings = new UiState<List<JsonObject>>(RingsOf(data));
        var selected = new UiState<string>(rings.Value.Count > 0 ? IdOf(rings.Value[0]) : "");
        var showName = new UiState<bool>(ReadBool(data, ShowNameKey) ?? true);
        var style = new UiState<string>(ReadString(data, StyleKey) == StyleArc ? StyleArc : StyleRing);
        var flows = new UiState<JsonElement>(ReadFlows(data));

        var regionOptions = new List<UiOption>
        {
            UiOption.Of(CurrentNewest, "Current region (newest of overlapping)"),
            UiOption.Of(CurrentLongest, "Current region (longest of overlapping)")
        };
        var regions = (snapshot?.Items ?? []).Where(m => m.IsRegion).OrderBy(m => m.Id).ToList();
        regionOptions.AddRange(regions.Select(r => UiOption.Of(FixedPrefix + r.Id, RegionVariables.Label(r))));
        // Keep choices whose region is gone (or REAPER is not reachable right now).
        foreach (var stored in rings.Value.Select(ChoiceOf).Distinct())
        {
            if (regionOptions.All(o => o.Value != stored))
            {
                regionOptions.Add(UiOption.Of(stored, $"R{stored[FixedPrefix.Length..]} (not found)"));
            }
        }

        string OptionLabel(string value) =>
            regionOptions.FirstOrDefault(o => o.Value == value) is { } option ? option.Label.ToString() ?? value : value;

        bool HasRoom() => rings.Value.Count < MaxRings;

        string Selected() =>
            rings.Value.Any(r => IdOf(r) == selected.Value) ? selected.Value
            : rings.Value.Count > 0 ? IdOf(rings.Value[0]) : "";

        void Append()
        {
            if (!HasRoom())
            {
                return;
            }

            var id = Guid.NewGuid().ToString("N")[..12];
            rings.Value = [.. rings.Value, new JsonObject { [IdKey] = id, [RegionKey] = CurrentNewest }];
            selected.Value = id;
        }

        void RemoveSelected()
        {
            var id = Selected();
            var index = rings.Value.FindIndex(r => IdOf(r) == id);
            if (index < 0)
            {
                return;
            }

            var remaining = rings.Value.Where((_, i) => i != index).ToList();
            rings.Value = remaining;
            selected.Value = remaining.Count > 0 ? IdOf(remaining[Math.Min(index, remaining.Count - 1)]) : "";
        }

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
                    new UiHeading { Key = "heading", Text = "REAPER region ring" },
                    new UiChoiceInput
                    {
                        Key = StyleKey,
                        Label = "Style",
                        Binding = Bind.To(style),
                        Options = UiValue.Of<IReadOnlyList<UiOption>>(
                            [UiOption.Of(StyleRing, "Ring"), UiOption.Of(StyleArc, "Arc")])
                    },
                    new UiBooleanInput
                    {
                        Key = ShowNameKey,
                        Label = "Show region name",
                        Binding = Bind.To(showName)
                    },
                    new UiHeading { Key = "rings-heading", Text = $"Rings (up to {MaxRings})" },
                    new UiConfigStack
                    {
                        Key = "ring-row",
                        Direction = "horizontal",
                        Wrap = false,
                        Children =
                        [
                            new UiWhen
                            {
                                Key = "selectedRing-when",
                                Condition = () => rings.Value.Count > 0,
                                Content = () => new UiChoiceInput
                                {
                                    Key = "selectedRing",
                                    Label = "Ring",
                                    HideLabel = true,
                                    RowWeight = 1,
                                    Transient = true,
                                    Binding = Bind.Custom(Selected, value => selected.Value = value),
                                    Options = UiValue.From(() => (IReadOnlyList<UiOption>)rings.Value
                                        .Select((r, i) => UiOption.Of(IdOf(r),
                                            $"{i + 1}: {OptionLabel(ChoiceOf(r))}"))
                                        .ToList())
                                }
                            },
                            new UiWhen
                            {
                                Key = "addRing-when",
                                Condition = HasRoom,
                                Content = () => new UiConfigButton
                                {
                                    Key = "addRing",
                                    Label = "Add ring",
                                    Icon = "plus",
                                    Events = [UiEventHandler.On(UiConfigEvents.Activate, Append)]
                                }
                            },
                            new UiWhen
                            {
                                Key = "deleteRing-when",
                                Condition = () => rings.Value.Count > 0,
                                Content = () => new UiConfigButton
                                {
                                    Key = "deleteRing",
                                    Label = "Delete",
                                    Icon = "trash",
                                    Events = [UiEventHandler.On(UiConfigEvents.Activate, RemoveSelected)]
                                }
                            }
                        ]
                    },
                    new UiArrayInput
                    {
                        Key = RingsKey,
                        Binding = Bind.Custom(() => Serialize(rings.Value), value => rings.Value = Deserialize(value)),
                        Children =
                        [
                            new UiRepeat<JsonObject>
                            {
                                Key = "ringItems",
                                Items = UiValue.From(() => (IReadOnlyList<JsonObject>)rings.Value),
                                KeySelector = IdOf,
                                Template = (ring, _) =>
                                {
                                    var id = IdOf(ring);
                                    return new UiObjectInput
                                    {
                                        Key = id,
                                        Children =
                                        [
                                            new UiWhen
                                            {
                                                Key = $"selected-when-{id}",
                                                Condition = () => Selected() == id,
                                                Content = () => new UiChoiceInput
                                                {
                                                    Key = RegionKey,
                                                    Label = "Region",
                                                    Description = snapshot is null
                                                        ? "REAPER is not reachable: only \"Current region\" can be chosen right now."
                                                        : "A fixed region shows its whole length (empty ring) while the cursor is elsewhere.",
                                                    Binding = Bind.Custom(
                                                        () => Find(rings.Value, id) is { } r ? ChoiceOf(r) : CurrentNewest,
                                                        value => Mutate(rings, id, r => r[RegionKey] = value)),
                                                    Options = UiValue.Of<IReadOnlyList<UiOption>>(regionOptions)
                                                }
                                            }
                                        ]
                                    };
                                }
                            }
                        ]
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

    // ----- Ring list (JSON) -----

    /// <summary>The configured rings; a widget from before the list had one "region" at the top level.</summary>
    private static List<JsonObject> RingsOf(JsonElement data)
    {
        var result = new List<JsonObject>();
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty(RingsKey, out var rings)
                                                   && rings.ValueKind == JsonValueKind.Array)
        {
            var seen = new HashSet<string>();
            foreach (var item in rings.EnumerateArray())
            {
                if (JsonNode.Parse(item.GetRawText()) is not JsonObject ring)
                {
                    continue;
                }

                var id = ring[IdKey] is JsonValue v && v.TryGetValue<string>(out var text) && text.Length > 0 ? text : "";
                if (id.Length == 0 || !seen.Add(id))
                {
                    id = "ring" + (result.Count + 1).ToString(CultureInfo.InvariantCulture);
                    while (!seen.Add(id))
                    {
                        id += "-";
                    }
                }

                ring[IdKey] = id;
                result.Add(ring);
                if (result.Count == MaxRings)
                {
                    break;
                }
            }

            return result;
        }

        // Before several rings: one region at the top level.
        result.Add(new JsonObject { [IdKey] = "ring1", [RegionKey] = ReadString(data, RegionKey) ?? CurrentNewest });
        return result;
    }

    private static string ChoiceOf(JsonObject ring) =>
        ring[RegionKey] is JsonValue v && v.TryGetValue<string>(out var text) && text.Length > 0 ? text : CurrentNewest;

    private static string IdOf(JsonObject ring) =>
        ring[IdKey] is JsonValue v && v.TryGetValue<string>(out var text) ? text : "";

    private static JsonObject? Find(IReadOnlyList<JsonObject> rings, string id) => rings.FirstOrDefault(r => IdOf(r) == id);

    private static void Mutate(UiState<List<JsonObject>> rings, string id, Action<JsonObject> mutate) =>
        rings.Value = rings.Value.Select(r =>
        {
            if (IdOf(r) != id)
            {
                return r;
            }

            var copy = (JsonObject)r.DeepClone();
            mutate(copy);
            return copy;
        }).ToList();

    private static JsonElement Serialize(IReadOnlyList<JsonObject> rings) =>
        JsonSerializer.Deserialize<JsonElement>(new JsonArray([.. rings.Select(r => r.DeepClone())]).ToJsonString());

    private static List<JsonObject> Deserialize(JsonElement value) =>
        value.ValueKind == JsonValueKind.Array
            ? RingsOf(JsonSerializer.Deserialize<JsonElement>(
                new JsonObject { [RingsKey] = JsonNode.Parse(value.GetRawText()) }.ToJsonString()))
            : [];

    // ----- Layout (as in Macro Deck's Gauges widget) -----

    /// <summary>A column count for a range of tile shapes (width / height).</summary>
    private sealed record Segment(int Columns, int Rows, double? MinAspect, double? MaxAspect)
    {
        public bool Contains(double aspect) =>
            (MinAspect is not { } min || aspect >= min) && (MaxAspect is not { } max || aspect < max);

        /// <summary>Ring size relative to the whole tile, for the most likely tile of this shape.</summary>
        public double Scale
        {
            get
            {
                var typical = Layout.TileAspects.Where(Contains).ToList();
                var aspect = typical.Count > 0
                    ? typical.MinBy(a => Math.Abs(Math.Log(a)))
                    : Math.Sqrt((MinAspect ?? 0.2) * (MaxAspect ?? 8));
                var width = Math.Max(aspect, 1);
                var height = Math.Max(1 / aspect, 1);
                return Math.Min(1, Math.Min(width / Columns, height / Rows));
            }
        }
    }

    private static class Layout
    {
        // Content boxes of 1x3, 1x2, 1x1, 2x1 and 3x1 tiles.
        public static readonly double[] TileAspects = [0.27, 0.42, 1, 2.35, 3.7];

        public static IReadOnlyList<Segment> For(int count)
        {
            if (count <= 1)
            {
                return [new Segment(1, 1, null, null)];
            }

            var segments = new List<Segment>();
            int? current = null;
            double? start = null;
            for (var step = 0; ; step++)
            {
                var aspect = Math.Round(0.2 + step * 0.01, 2);
                if (aspect > 8)
                {
                    break;
                }

                var columns = Best(count, aspect);
                if (columns == current)
                {
                    continue;
                }

                if (current is { } previous)
                {
                    segments.Add(new Segment(previous, Rows(count, previous), start, aspect));
                }

                current = columns;
                start = step == 0 ? null : aspect;
            }

            segments.Add(new Segment(current!.Value, Rows(count, current.Value), start, null));
            return segments;
        }

        private static int Rows(int count, int columns) => (count + columns - 1) / columns;

        private static int Best(int count, double aspect)
        {
            var best = 1;
            var bestScore = double.MinValue;
            for (var columns = 1; columns <= count; columns++)
            {
                var score = Math.Min(aspect / columns, 1.0 / Rows(count, columns));
                if (score > bestScore + 1e-9)
                {
                    best = columns;
                    bestScore = score;
                }
            }

            return best;
        }
    }

    // ----- Data helpers -----

    private static JsonElement ReadFlows(JsonElement data)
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

    private static string? ReadAttribute(UiSurface surface, string key) =>
        surface.Attributes.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string? ReadString(JsonElement data, string name) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static bool? ReadBool(JsonElement data, string name) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(name, out var v)
                                               && v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean()
            : null;

    // ----- Sessions -----

    /// <summary>One live ring: re-renders every <see cref="Tick" /> until the deck closes it.</summary>
    private sealed class RingSession : IUiSession
    {
        private readonly IReadOnlyList<string> _choices;
        private readonly MarkerMonitor _markers;
        private readonly TimecodeMonitor _timecode;
        private readonly IReadOnlyList<UiState<Face>> _faces;
        private readonly UiView _view;
        private readonly IDisposable _subscription;
        private readonly Timer _timer;
        private readonly Lock _sync = new();
        private bool _disposed;

        public RingSession(UiSurface surface, IReadOnlyList<string> choices, bool showName, bool arc,
            UiWidgetAppearanceValues appearance, MarkerMonitor markers, TimecodeMonitor timecode)
        {
            _choices = choices;
            _markers = markers;
            _timecode = timecode;
            var snapshot = markers.Get();
            _faces = choices.Select(c => new UiState<Face>(Render(c, snapshot, timecode.Current, markers))).ToList();
            _view = new UiView(surface, BuildView(_faces, showName, arc, appearance));
            _view.Changed += (_, _) => Changed?.Invoke(this, EventArgs.Empty);
            _view.HandlerFaulted += (_, fault)
                => Faulted?.Invoke(this, new UiSessionFaultedEventArgs(fault.Exception.Message, fault.Exception));

            // Position only: the timecode script is not needed.
            _subscription = timecode.Subscribe(needsScript: false);
            _timer = new Timer(_ => Update(), null, Tick, Tick);
        }

        public event EventHandler? Changed;

        public event EventHandler<UiSessionFaultedEventArgs>? Faulted;

        public UiTree BuildTree() => _view.Tree;

        public IReadOnlyList<UiPatch> DrainPatches() => _view.DrainPatches();

        public void Dispatch(UiEvent uiEvent) => _view.Dispatch(uiEvent);

        public async ValueTask DisposeAsync()
        {
            lock (_sync)
            {
                _disposed = true;
            }

            await _timer.DisposeAsync();
            _subscription.Dispose();
            _view.Dispose();
        }

        private void Update()
        {
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }

                try
                {
                    // markers.Get() also keeps the marker poll running while the ring is open.
                    var snapshot = _markers.Get();
                    var position = _timecode.Current;
                    var next = _choices.Select(c => Render(c, snapshot, position, _markers)).ToList();
                    if (next.Where((face, i) => face != _faces[i].Value).Any())
                    {
                        using (_view.Batch())
                        {
                            for (var i = 0; i < next.Count; i++)
                            {
                                _faces[i].Set(next[i]);
                            }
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
    private sealed class ViewSession : IUiSession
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
