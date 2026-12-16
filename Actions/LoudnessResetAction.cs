using MacroDeck.Localization;
using MacroDeck.Sdk.Actions;
using Microsoft.Extensions.Logging;
using ReaperControl.Reaper;

namespace ReaperControl.Actions;

/// <summary>
/// "Loudness: Reset meter": presses "Reset now" in REAPER's Loudness Meter on the master (or monitoring)
/// FX - integrated loudness, LRA and the meter's history start over. Meant for the loudness widget's own
/// press actions (e.g. Long Press), works on any button.
/// </summary>
/// <remarks>
/// Goes through ReaperDeck_Loudness.lua (ExtState "ReaperControl"/"LoudnessReset", see
/// <see cref="LoudnessMonitor.RequestResetAsync" />); needs a meter with a "Reset" parameter (REAPER 7.82+).
/// REAPER does not report back whether the reset happened.
/// </remarks>
public sealed class LoudnessResetAction(ReaperConnection connection, LoudnessMonitor monitor,
    ILogger<LoudnessResetAction> logger) : IActionDefinition
{
    // Persisted in users' profiles - never rename after release.
    public const string ActionId = "loudness-reset";

    public string Id => ActionId;

    public LocalizedText Name => "Loudness: Reset meter";

    public LocalizedText Description =>
        "Presses \"Reset now\" in REAPER's Loudness Meter on the master: integrated loudness and LRA start over. " +
        "Tip: put it on the loudness widget's Short or Long Press.";

    public IReadOnlyList<ActionParameter> Parameters { get; } = [];

    public IActionExecutor CreateExecutor() => new Executor(connection, monitor, logger);

    private sealed class Executor(ReaperConnection connection, LoudnessMonitor monitor, ILogger logger)
        : IActionExecutor
    {
        public async Task<ActionResult> ExecuteAsync(ActionExecutionContext context)
        {
            if (connection.Client is not { } client)
            {
                return ActionResult.Failed(ActionErrorCodes.NotConfigured, "REAPER connection is not set up yet.");
            }

            try
            {
                await monitor.RequestResetAsync(client, context.CancellationToken);
                return ActionResult.Success();
            }
            catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (TaskCanceledException)
            {
                return ActionResult.Failed(ActionErrorCodes.Timeout, "REAPER did not answer in time.");
            }
            catch (HttpRequestException ex)
            {
                logger.LogWarning(ex, "Resetting the loudness meter failed");
                return ActionResult.Failed(ActionErrorCodes.NotConnected,
                    "REAPER is not reachable. Is it running with the web interface enabled?");
            }
        }
    }
}
