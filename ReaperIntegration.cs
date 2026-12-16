using MacroDeck.Sdk;
using MacroDeck.Sdk.Actions;
using MacroDeck.Sdk.ConfigFlow;
using MacroDeck.Sdk.Ui;
using MacroDeck.Sdk.Variables;
using MacroDeck.Sdk.Widgets;
using MacroDeck.Ui.Model.Surfaces;
using Microsoft.Extensions.Logging;
using ReaperControl.Actions;
using ReaperControl.ConfigFlow;
using ReaperControl.Reaper;
using ReaperControl.Widgets;
using MacroDeck.Sdk.Events;

namespace ReaperControl;

/// <summary>
/// The plugin's integration: declares the actions and the setup flow, and connects
/// to REAPER from the stored configuration.
/// </summary>
/// <remarks>
/// InitializeAsync/ShutdownAsync can run several times per process (reconnects, config
/// changes), so both are idempotent.
/// </remarks>
public sealed class ReaperIntegration : IPluginIntegration, IConfigFlowProvider, IWidgetTypeProvider, IUiProvider, IVariableProvider, IEventProvider
{
    private readonly ReaperConnection _connection;
    private readonly ILogger<ReaperIntegration> _logger;
    private readonly TimecodeMonitor _timecode;
    private readonly MarkerFilterState _markerFilter;
    private readonly VolumeVariables _volume;
    private readonly RegionVariables _regions;
    private readonly MarkerMonitor _markers;
    private readonly LoudnessMonitor _loudnessMonitor;
    private readonly LoudnessVariables _loudness;

    public ReaperIntegration(
        ReaperConnection connection,
        CommandStateMonitor stateMonitor,
        MarkerMonitor markerMonitor,
        MarkerFilterState markerFilter,
        TimecodeMonitor timecode,
        LoudnessMonitor loudness,
        ILoggerFactory loggerFactory)
    {
        _connection = connection;
        _timecode = timecode;
        _markerFilter = markerFilter;
        _logger = loggerFactory.CreateLogger<ReaperIntegration>();
        _volume = new VolumeVariables(connection, stateMonitor, loggerFactory.CreateLogger<VolumeVariables>());
        _regions = new RegionVariables(markerMonitor);
        _markers = markerMonitor;
        _loudnessMonitor = loudness;
        _loudness = new LoudnessVariables(loudness);

        // Read by the host before InitializeAsync: build without I/O.
        var fixedLogger = loggerFactory.CreateLogger<FixedCommandAction>();
        var markerLogger = loggerFactory.CreateLogger<MarkerButtonAction>();
        Actions =
        [
	        new AutomationItemAction(connection, stateMonitor, loggerFactory.CreateLogger<AutomationItemAction>()),
	        new EnvelopeAction(connection, stateMonitor, loggerFactory.CreateLogger<EnvelopeAction>()),
	        new FxAction(connection, stateMonitor, loggerFactory.CreateLogger<FxAction>()),
	        new InsertAction(connection, stateMonitor, loggerFactory.CreateLogger<InsertAction>()),
            new ItemAction(connection, stateMonitor, loggerFactory.CreateLogger<ItemAction>()),
            new ItemEditorAction(connection, stateMonitor, loggerFactory.CreateLogger<ItemEditorAction>()),
            new LoadRenderPresetAction(connection, loggerFactory.CreateLogger<LoadRenderPresetAction>()),
            new LoudnessResetAction(connection, loudness, loggerFactory.CreateLogger<LoudnessResetAction>()),
            new MarkerButtonAction(connection, markerMonitor, markerFilter, markerLogger),
            new MarkerFilterAction(markerFilter, markerMonitor),
            new MarkerTypeAction(markerFilter, markerMonitor),
            new NextPreviousMarkerAction(connection, markerMonitor, markerFilter,
                loggerFactory.CreateLogger<NextPreviousMarkerAction>()),
            new TrackAction(connection, stateMonitor, loggerFactory.CreateLogger<TrackAction>()),
            new TransportAction(connection, stateMonitor, loggerFactory.CreateLogger<TransportAction>()),
            new ToolbarAction(connection, stateMonitor, loggerFactory.CreateLogger<ToolbarAction>()),
	        new ViewAction(connection, stateMonitor, loggerFactory.CreateLogger<ViewAction>()),
            new RunCommandAction(connection, stateMonitor, loggerFactory.CreateLogger<RunCommandAction>()),
            .. FixedCommands.All.Select(c => new FixedCommandAction(c, connection, stateMonitor, fixedLogger))
        ];}

    public IReadOnlyList<IActionDefinition> Actions { get; }

    // One REAPER per Macro Deck is enough for now.
    public bool AllowsMultipleConfigurations => false;

    public IConfigFlow CreateConfigFlow() => new ReaperConfigFlow();

    // ----- Variables -----

    // Id persisted in profiles - never rename.
    private const string NavFilteredVariableId = "marker-nav-filtered";

    public IReadOnlyList<VariableDefinition> Variables { get; } =
    [
        VariableDefinition.Eager("reaper_marker_nav_filtered", VariableType.Boolean,
                refreshInterval: TimeSpan.FromSeconds(1))
            with
            {
                Id = NavFilteredVariableId,
                DisplayName = "REAPER: next/previous marker filtered",
                Description = "True while \"Go to next / previous marker\" buttons follow the marker filter."
            },
        // Fader (Slider widget) targets: track / item / context volume.
        .. VolumeVariables.Definitions,
        // Master loudness (LUFS-M/S/I, LRA, status) from REAPER's Loudness Meter.
        .. LoudnessVariables.Definitions
    ];

public ValueTask<VariableReading> ReadAsync(string localId, CancellationToken cancellationToken = default) =>
    ValueTask.FromResult(localId switch
    {
        NavFilteredVariableId => VariableReading.Of(_markerFilter.NavigationFollowsFilter),
        _ when VolumeVariables.Owns(localId) => _volume.Read(localId),
        _ when RegionVariables.Owns(localId) => _regions.Read(localId),
        _ when LoudnessVariables.Owns(localId) => _loudness.Read(localId),
        _ => VariableReading.Unavailable
    });

// Region play time for the Gauges widget: a browsable catalog ("REAPER regions"), see RegionVariables.
public bool SupportsCatalog => true;

public string CatalogName => RegionVariables.CatalogName;

public int? CatalogEntryCount => _regions.CatalogEntryCount;

public ValueTask<VariableCatalogPage> DiscoverAsync(
    VariableCatalogQuery query, CancellationToken cancellationToken = default) =>
    ValueTask.FromResult(_regions.Discover(query));

public ValueTask<VariableDefinition?> ResolveAsync(string localId, CancellationToken cancellationToken = default) =>
    ValueTask.FromResult(
        Variables.FirstOrDefault(v => string.Equals(v.ResolvedId, localId, StringComparison.Ordinal))
        ?? _regions.Resolve(localId));

// Only called for variables that declare Write (the volume faders).
public ValueTask<VariableWriteResult> SetValueAsync(
    string localId, object? value, CancellationToken cancellationToken = default) =>
    VolumeVariables.Owns(localId)
        ? _volume.WriteAsync(localId, value, cancellationToken)
        : ValueTask.FromResult(VariableWriteResult.NotWritable());

// ----- Events (triggers) -----

    public IReadOnlyList<EventDefinition> EventDefinitions { get; } = [ContextMonitor.Definition];

    // ----- Widget types ("REAPER timecode", "REAPER region ring", "REAPER loudness", "... radar") -----

    public string ProviderName => "ReaperDeck";

    public async Task InitializeAsync(IWidgetTypeProviderContext context, CancellationToken cancellationToken = default)
    {
        await context.RegisterWidgetTypeAsync(TimecodeWidget.Descriptor, cancellationToken);
        await context.RegisterWidgetTypeAsync(RegionRingWidget.Descriptor, cancellationToken);
        await context.RegisterWidgetTypeAsync(LoudnessWidget.Descriptor, cancellationToken);
        await context.RegisterWidgetTypeAsync(LoudnessRadarWidget.Descriptor, cancellationToken);
    }

    public IReadOnlyList<WidgetTypeDescriptor> GetWidgetTypes() => 
        [TimecodeWidget.Descriptor, RegionRingWidget.Descriptor, LoudnessWidget.Descriptor,
            LoudnessRadarWidget.Descriptor];

    public IReadOnlyList<UiSurfaceDeclaration> Surfaces => TimecodeWidget.Surfaces;

    public async Task<IUiSession?> CreateSessionAsync(UiSessionRequest request, CancellationToken cancellationToken) =>
        TimecodeWidget.CreateSession(request.Surface, _timecode)
        ?? LoudnessWidget.CreateSession(request.Surface, _loudnessMonitor)
        ?? LoudnessRadarWidget.CreateSession(request.Surface, _loudnessMonitor)
        ?? await RegionRingWidget.CreateSessionAsync(request.Surface, _markers, _timecode, cancellationToken);

    public async Task InitializeAsync(IIntegrationContext context)
    {
        var settings = await LoadSettingsAsync(context.Config);
        _connection.Configure(settings, context.Http, context);
        _logger.LogInformation("REAPER target: {Uri}", settings.BaseUri);
        _logger.LogInformation("Button icons: {Icons}", IconLibrary.Describe());
    }

    public Task ShutdownAsync()
    {
        _connection.Reset();
        return Task.CompletedTask;
    }

    private static async Task<ReaperSettings> LoadSettingsAsync(IIntegrationConfig config)
    {
        var entries = await config.GetEntriesAsync();
        if (entries.Count == 0)
        {
            return ReaperSettings.Default;
        }

        var id = entries[0].Id;
        var host = Values.NullIfBlank(await config.GetStringAsync(id, ReaperConfigFlow.HostField))
                   ?? ReaperSettings.DefaultHost;
        var port = int.TryParse(await config.GetStringAsync(id, ReaperConfigFlow.PortField), out var p)
            ? p
            : ReaperSettings.DefaultPort;

        return new ReaperSettings(
            host,
            port,
            Values.NullIfBlank(await config.GetStringAsync(id, ReaperConfigFlow.UsernameField)),
            await config.GetSecretAsync(id, ReaperConfigFlow.PasswordField),
            Values.NullIfBlank(await config.GetStringAsync(id, ReaperConfigFlow.ResourcePathField)));
    }
}
