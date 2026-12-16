using MacroDeck.Sdk.Variables;

namespace ReaperControl.Reaper;

/// <summary>
/// The master's loudness as variables (from <see cref="LoudnessMonitor" />): LUFS-M, LUFS-S, LUFS-I, LRA
/// and a status text - for labels, Macro Deck's Gauges or History Graph widget.
/// </summary>
/// <remarks>Only while a loudness widget is open: the script runs only for the widget.</remarks>
/// <remarks>
/// LUFS values are clamped to <see cref="LufsFloor" /> ... 0 (the gauge range; below -60 is silence for
/// practical purposes), LRA to 0 ... <see cref="LraMax" />. Without a valid reading the numbers are
/// unavailable and the status says why.
/// </remarks>
public sealed class LoudnessVariables(LoudnessMonitor monitor)
{
    // Ids persisted in profiles - never rename.
    private const string MomentaryId = "loudness-m";
    private const string ShortTermId = "loudness-s";
    private const string IntegratedId = "loudness-i";
    private const string RangeId = "loudness-lra";
    private const string StatusId = "loudness-status";

    public const double LufsFloor = -60;
    private const double LraMax = 30;

    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMilliseconds(250);

    public static IReadOnlyList<VariableDefinition> Definitions { get; } =
    [
        Define("reaper_lufs_m", MomentaryId, "REAPER: Loudness momentary (LUFS-M)",
            "Momentary loudness of the master (400 ms), from REAPER's Loudness Meter in the master or monitoring FX."),
        Define("reaper_lufs_s", ShortTermId, "REAPER: Loudness short-term (LUFS-S)",
            "Short-term loudness of the master (3 s), from REAPER's Loudness Meter."),
        Define("reaper_lufs_i", IntegratedId, "REAPER: Loudness integrated (LUFS-I)",
            "Integrated loudness of the master since the meter was reset, from REAPER's Loudness Meter."),
        Define("reaper_lra", RangeId, "REAPER: Loudness range (LRA)",
            "Loudness range of the master in LU, from REAPER's Loudness Meter.", "LU"),
        VariableDefinition.Eager("reaper_loudness_status", VariableType.Text, refreshInterval: RefreshInterval)
            with
            {
                Id = StatusId,
                DisplayName = "REAPER: Loudness status",
                Description = "\"OK\", or why there are no loudness values (no meter on the master, script not running, ...)."
            }
    ];

    private static VariableDefinition Define(string name, string id, string displayName, string description,
        string unit = "LUFS") =>
        VariableDefinition.Eager(name, VariableType.Numeric, decimalPlaces: 1, refreshInterval: RefreshInterval)
            with
            {
                Id = id,
                DisplayName = displayName,
                Description = description,
                Unit = unit
            };

    public static bool Owns(string localId) =>
        localId is MomentaryId or ShortTermId or IntegratedId or RangeId or StatusId;

    public VariableReading Read(string localId)
    {
        var snapshot = monitor.Read();
        return localId switch
        {
            StatusId => VariableReading.Of(StatusText(snapshot.Status)),
            MomentaryId => Lufs(snapshot.Momentary),
            ShortTermId => Lufs(snapshot.ShortTerm),
            IntegratedId => Lufs(snapshot.Integrated),
            RangeId when snapshot.Range is { } lra =>
                VariableReading.Of(Math.Round(Math.Clamp(lra, 0, LraMax), 1), 0, LraMax, 0.1),
            _ => VariableReading.Unavailable
        };
    }

    private static VariableReading Lufs(double? value) =>
        value is { } v
            ? VariableReading.Of(Math.Round(Math.Clamp(v, LufsFloor, 0), 1), LufsFloor, 0, 0.1)
            : VariableReading.Unavailable;

    /// <summary>Short status text, also used by the loudness widget.</summary>
    public static string StatusText(LoudnessStatus status) => status switch
    {
        LoudnessStatus.Ok => "OK",
        LoudnessStatus.Offline => "REAPER offline",
        LoudnessStatus.NoScript => "Loudness script not running",
        LoudnessStatus.NoWidget => "No loudness widget open",
        LoudnessStatus.Stale => "No current values",
        LoudnessStatus.NoMeter => "No Loudness Meter on master",
        LoudnessStatus.NoParams => "Meter has no LUFS outputs",
        _ => ""
    };
}
