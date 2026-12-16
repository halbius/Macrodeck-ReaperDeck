using System.Globalization;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ReaperControl.Reaper;

/// <summary>What the loudness readings currently mean.</summary>
public enum LoudnessStatus
{
    /// <summary>REAPER does not answer.</summary>
    Offline,

    /// <summary>No values yet: ReaperDeck_Loudness.lua is not running (yet).</summary>
    NoScript,

    /// <summary>The script is not running because no loudness widget is open (it only runs for one).</summary>
    NoWidget,

    /// <summary>The script's counter stopped rising (script ended, REAPER busy).</summary>
    Stale,

    /// <summary>No "Loudness Meter" in the master or monitoring FX chain.</summary>
    NoMeter,

    /// <summary>A meter was found, but none of its output parameters.</summary>
    NoParams,

    Ok
}

/// <summary>
/// The master's loudness as published by ReaperDeck_Loudness.lua. Values are null when unknown;
/// LUFS values are at least -100 (silence).
/// </summary>
public sealed record LoudnessSnapshot(
    LoudnessStatus Status,
    double? Momentary = null,
    double? ShortTerm = null,
    double? Integrated = null,
    double? Range = null)
{
    public static readonly LoudnessSnapshot Offline = new(LoudnessStatus.Offline);
}

/// <summary>
/// Polls the loudness values while a loudness widget is open (100 ms) or a loudness variable is read
/// (250 ms) and records a rolling history for the widget's graph.
/// </summary>
/// <remarks>
/// <para>
/// ReaperDeck_Loudness.lua is kept running only while a widget is open (and briefly for a reset): it ends
/// a few seconds after the last widget closes or the plugin stops. The variables only pass on what the
/// script publishes for the widget.
/// </para>
/// <para>
/// History: one sample per 100 ms poll while a widget is open, <see cref="HistoryCapacity" /> samples
/// (60 s). A sample is null when there was no valid value (no meter, script not running, offline), so
/// the graph keeps scrolling at a steady pace.
/// </para>
/// </remarks>
public sealed class LoudnessMonitor(ReaperConnection connection, ScriptKeeper scripts, ILogger<LoudnessMonitor> logger)
    : BackgroundService
{
    public const string ExtStateSection = "ReaperControl";
    public const string ExtStateKey = "Loudness";
    private const string ResetKey = "LoudnessReset";

    /// <summary>Time between two history samples.</summary>
    public static readonly TimeSpan SampleInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>History length in samples (60 s).</summary>
    public const int HistoryCapacity = 600;

    /// <summary>Length of the per-second history (radar) in seconds: 60 min.</summary>
    public const int SecondsCapacity = 3600;

    private static readonly TimeSpan VariableInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan IdleInterval = TimeSpan.FromMilliseconds(500);

    // Variables are read every 250 ms; keep polling a little beyond that.
    private static readonly TimeSpan VariableKeepAlive = TimeSpan.FromSeconds(3);

    // A widget asks every 100 ms: the script needs to stay only a little beyond that.
    private static readonly TimeSpan WidgetScriptKeepAlive = TimeSpan.FromSeconds(3);

    // A reset starts the script if no widget runs it; long enough for the start and the reset.
    private static readonly TimeSpan ResetScriptKeepAlive = TimeSpan.FromSeconds(15);

    // The script writes about every 100 ms: a counter that does not move for this long is stale.
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(1.5);

    private readonly ExtStateValue _source = new(ExtStateSection, ExtStateKey);
    private readonly Lock _historyLock = new();
    private readonly LoudnessSample[] _history = new LoudnessSample[HistoryCapacity];
    private long _sampleCount;
    private readonly LoudnessSample[] _seconds = new LoudnessSample[SecondsCapacity];
    private long _secondCount;
    private double _secM, _secS;
    private int _secMN, _secSN, _secSamples;

    private int _subscribers;
    private long _variablesWanted;
    private bool _reachable = true;
    private string? _lastSeq;
    private long _lastSeqChange;
    private LoudnessSnapshot _current = LoudnessSnapshot.Offline;

    /// <summary>The last known values. Does not keep polling (see <see cref="Read" />).</summary>
    public LoudnessSnapshot Current => Volatile.Read(ref _current);

    /// <summary>Raised on a background thread after each poll while a widget is subscribed.</summary>
    public event EventHandler? Updated;

    /// <summary>The last known values, for the variables: keeps polling (and the script) for a few seconds.</summary>
    public LoudnessSnapshot Read()
    {
        Interlocked.Exchange(ref _variablesWanted, Environment.TickCount64);
        return Current;
    }

    /// <summary>Keeps the monitor polling every 100 ms and recording history while the handle is not disposed.</summary>
    public IDisposable Subscribe()
    {
        Interlocked.Increment(ref _subscribers);
        return new Subscription(this);
    }

    /// <summary>
    /// Presses "Reset now" in REAPER's Loudness Meter (integrated loudness, LRA, ...): hands the request to
    /// ReaperDeck_Loudness.lua and starts the script if no widget keeps it running.
    /// </summary>
    public async Task RequestResetAsync(ReaperWebClient client, CancellationToken cancellationToken)
    {
        scripts.NeedKey(ExtStateKey, ResetScriptKeepAlive);
        var at = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        await client.SendEncodedAsync([ReaperWebClient.EncodeSetExtState(ExtStateSection, ResetKey, at)],
            cancellationToken);
    }

    /// <summary>The newest <paramref name="count" /> samples, oldest first, and the total sample count.</summary>
    /// <remarks>Fewer than requested at the start: the array is padded at the front with empty samples.</remarks>
    public (LoudnessSample[] Samples, long Total) CopyHistory(int count)
    {
        lock (_historyLock)
        {
            return (CopyNewest(_history, _sampleCount, count), _sampleCount);
        }
    }

    /// <summary>Completed seconds so far (cheap check before <see cref="CopySeconds" />).</summary>
    public long SecondCount => Interlocked.Read(ref _secondCount);

    /// <summary>
    /// Like <see cref="CopyHistory" />, one sample per second (the average of ten 100 ms samples; a value
    /// counts when at least one of them had it), and the total number of completed seconds.
    /// </summary>
    public (LoudnessSample[] Samples, long Total) CopySeconds(int count)
    {
        lock (_historyLock)
        {
            return (CopyNewest(_seconds, _secondCount, count), _secondCount);
        }
    }

    private static LoudnessSample[] CopyNewest(LoudnessSample[] ring, long total, int count)
    {
        count = Math.Clamp(count, 1, ring.Length);
        var result = new LoudnessSample[count];
        var available = (int)Math.Min(total, count);
        for (var i = 0; i < available; i++)
        {
            result[count - available + i] = ring[(total - available + i) % ring.Length];
        }

        return result;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var widgets = Volatile.Read(ref _subscribers) > 0;
            var variables = Environment.TickCount64 - Interlocked.Read(ref _variablesWanted)
                            < VariableKeepAlive.TotalMilliseconds;
            var interval = widgets ? SampleInterval : variables ? VariableInterval : IdleInterval;
            var started = Environment.TickCount64;
            try
            {
                if (widgets || variables)
                {
                    await PollOnceAsync(widgets, stoppingToken);
                }

                if (widgets)
                {
                    Record(Current);
                    Updated?.Invoke(this, EventArgs.Empty);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Polling the REAPER loudness failed");
            }

            // Steady pace (history samples 100 ms apart): the request time counts into the interval.
            var rest = interval.TotalMilliseconds - (Environment.TickCount64 - started);
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(10, rest)), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task PollOnceAsync(bool widgets, CancellationToken cancellationToken)
    {
        if (connection.Client is not { } client)
        {
            Volatile.Write(ref _current, LoudnessSnapshot.Offline);
            return;
        }

        if (widgets)
        {
            scripts.NeedKey(ExtStateKey, WidgetScriptKeepAlive);
        }

        string raw;
        try
        {
            var reply = await client.SendAsync([_source.Request], cancellationToken);
            raw = ReaperResponseParser.ParseStates(reply, [_source]).GetValueOrDefault(_source.Key, "");
            _reachable = true;
        }
        catch (Exception ex) when ((ex is HttpRequestException or TaskCanceledException)
                                   && !cancellationToken.IsCancellationRequested)
        {
            if (_reachable)
            {
                logger.LogWarning("REAPER does not answer the loudness request ({Message})", ex.Message);
                _reachable = false;
            }

            Volatile.Write(ref _current, LoudnessSnapshot.Offline);
            return;
        }

        Volatile.Write(ref _current, Parse(raw, widgets));
    }

    /// <summary>"seq|status|m|s|i|lra" (ReaperDeck_Loudness.lua) → snapshot; stale when seq stops rising.</summary>
    private LoudnessSnapshot Parse(string raw, bool widgets)
    {
        var parts = raw.Split('|');
        if (raw.Length == 0 || parts.Length < 2)
        {
            _lastSeq = null;
            return new LoudnessSnapshot(widgets ? LoudnessStatus.NoScript : LoudnessStatus.NoWidget);
        }

        var now = Environment.TickCount64;
        if (parts[0] != _lastSeq)
        {
            _lastSeq = parts[0];
            _lastSeqChange = now;
        }
        else if (now - _lastSeqChange > StaleAfter.TotalMilliseconds)
        {
            return new LoudnessSnapshot(LoudnessStatus.Stale);
        }

        var status = parts[1].Trim() switch
        {
            "ok" => LoudnessStatus.Ok,
            "no_meter" => LoudnessStatus.NoMeter,
            "no_params" => LoudnessStatus.NoParams,
            _ => LoudnessStatus.NoScript
        };
        if (status != LoudnessStatus.Ok)
        {
            return new LoudnessSnapshot(status);
        }

        return new LoudnessSnapshot(status, Number(parts, 2), Number(parts, 3), Number(parts, 4), Number(parts, 5));
    }

    private static double? Number(string[] parts, int index) =>
        index < parts.Length
        && double.TryParse(parts[index], NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
        && double.IsFinite(v)
            ? v
            : null;

    private void Record(LoudnessSnapshot snapshot)
    {
        var sample = snapshot.Status == LoudnessStatus.Ok
            ? new LoudnessSample(snapshot.Momentary, snapshot.ShortTerm, snapshot.Integrated)
            : default;
        lock (_historyLock)
        {
            _history[_sampleCount % HistoryCapacity] = sample;
            _sampleCount++;

            if (sample.Momentary is { } m)
            {
                _secM += m;
                _secMN++;
            }

            if (sample.ShortTerm is { } s)
            {
                _secS += s;
                _secSN++;
            }

            if (++_secSamples == 10)
            {
                _seconds[_secondCount % SecondsCapacity] = new LoudnessSample(
                    _secMN > 0 ? _secM / _secMN : null, _secSN > 0 ? _secS / _secSN : null);
                _secondCount++;
                _secM = _secS = 0;
                _secMN = _secSN = _secSamples = 0;
            }
        }
    }

    private sealed class Subscription(LoudnessMonitor monitor) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                Interlocked.Decrement(ref monitor._subscribers);
            }
        }
    }
}

/// <summary>One history sample; null = no valid value at that moment.</summary>
/// <remarks>Integrated is only in the 100 ms history (graph widget), not in the per-second one (radar).</remarks>
public readonly record struct LoudnessSample(double? Momentary, double? ShortTerm, double? Integrated = null);
