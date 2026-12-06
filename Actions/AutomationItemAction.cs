using MacroDeck.Localization;
using Microsoft.Extensions.Logging;
using ReaperControl.Reaper;

namespace ReaperControl.Actions;

/// <summary>
/// "View": shows/hides one of REAPER's windows from the View menu (Routing Matrix, Track Manager,
/// ...), chosen in the button's settings. Plain toggle without on/off feedback; the button shows the
/// window's name.
/// </summary>
public sealed class AutomationItemAction(
    ReaperConnection connection,
    CommandStateMonitor stateMonitor,
    ILogger<AutomationItemAction> logger)
    : CommandListAction(connection, stateMonitor, logger)
{
    // Persisted in users' profiles - never rename after release.
    public const string ActionId = "automation-item";

    public override string Id => ActionId;

    public override LocalizedText Name => "Automation Item";

    public override LocalizedText Description => "Functions to modify Automation Items in Reaper.";

    protected override bool ShowsState => false;

 

    // Collection of Actions to modify Automation Items in Reaper.
    protected override IReadOnlyList<ListCommand> Commands { get; } =
    [
        new("insert-automation-item", "Insert Automation Item", "42082"),
        new("mute-automation-item", "Mute Automation Item", "42211"),
        new("set-loop-to-automation-item", "Set Looppoints to Automation Item", "42198"),
        new("set-timeselection-to-automation-item", "Set Time Selection to Automation Item", "42197"),
        new("split-automation-item", "Split Automation Item", "42087"),
        new("toggle-automation-item-loop", "Toggle Automation Item Loop", "42196"),
        new("glue-automation-item", "Glue Automation Item", "42089"),
        new("duplicate-automation-item", "Duplicate Automation Item", "42083"),
        new("duplicate-and-pool-automation-item", "Duplicate and Pool Automation Item", "42085"),
        new("delete-automation-item", "Delete Automation Item", "42086"),
        new("delete-automation-item-preserve-points", "Delete Automation Item (Preserve Points)", "42088"),
        new("properties-automation-item", "Automation Item Properties", "42090"),
        new("load-automation-item", "Load Automation Item", "42093"),
        new("save-automation-item", "Save Automation Item", "42092"),

        

    ];
}
