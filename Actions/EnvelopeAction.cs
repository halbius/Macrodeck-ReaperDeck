using MacroDeck.Localization;
using Microsoft.Extensions.Logging;
using ReaperControl.Reaper;

namespace ReaperControl.Actions;

/// <summary>
/// "View": shows/hides one of REAPER's windows from the View menu (Routing Matrix, Track Manager,
/// ...), chosen in the button's settings. Plain toggle without on/off feedback; the button shows the
/// window's name.
/// </summary>
public sealed class EnvelopeAction(
    ReaperConnection connection,
    CommandStateMonitor stateMonitor,
    ILogger<EnvelopeAction> logger)
    : CommandListAction(connection, stateMonitor, logger)
{
    // Persisted in users' profiles - never rename after release.
    public const string ActionId = "envelope";

    public override string Id => ActionId;

    public override LocalizedText Name => "Envelope";

    public override LocalizedText Description => "Shows or hides a REAPER window from the View menu.";

    protected override bool ShowsState => false;

 

    // Collection of Actions to modify Envelopes in Repaer To add a window: one line (key, label, command id).
    protected override IReadOnlyList<ListCommand> Commands { get; } =
    [
        new("show-all-envelope-sel-tracks", "Show All Envelopes Selected Tracks", "41151"),
        new("show-all-envelope-all-tracks", "Show All Envelopes All Tracks", "41152"),
        new("show-active-envelope-sel-tracks", "Show Active Envelopes Selected Tracks", "40890"),
        new("show-active-envelope-all-tracks", "Show Active Envelopes All Tracks", "40926"),
        new("clear-remove-envelope", "Clear/Remove Envelope", "40065"),
        new("delete-points-time-selection", "Delete Points in Time Selection", "40089"),
        new("delete-selected-points", "Delete Selected Points", "40333"),
        

    ];
}
