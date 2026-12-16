namespace ReaperControl.Reaper;

/// <summary>
/// The Lua scripts that come with the plugin (embedded in the DLL from folder ReaperScripts) and where they go
/// in REAPER: &lt;resource path&gt;/Scripts/ReaperDeck.
/// </summary>
public static class ReaperScriptFiles
{
    /// <summary>Folder below REAPER's Scripts folder. Changing it changes the scripts' command ids.</summary>
    public const string InstallFolder = "ReaperDeck";

    /// <summary>The background scripts the plugin starts and stops on its own (see ScriptKeeper).</summary>
    public static readonly IReadOnlyList<BackgroundScript> Background =
    [
        new("ItemState", "ReaperDeck_ItemState.lua"),
        new("TrackState", "ReaperDeck_TrackState.lua"),
        new("Timecode", "ReaperDeck_Timecode.lua"),
        new("Context", "ReaperDeck_Context.lua"),
        new("Loudness", "ReaperDeck_Loudness.lua"),
    ];

    /// <summary>
    /// The background script that publishes ExtState "ReaperControl"/<paramref name="key" />, or null.
    /// </summary>
    public static BackgroundScript? ForKey(string key) => key switch
    {
        _ when key.StartsWith("Item", StringComparison.Ordinal) => Background[0],
        _ when key.StartsWith("Track", StringComparison.Ordinal) => Background[1],
        "Timecode" or "PlayRate" => Background[2],
        "Context" => Background[3],
        "Loudness" => Background[4],
        _ => null
    };

    /// <summary>
    /// Prefix of the embedded resources (LogicalName in ReaperDeck.csproj). The scripts live inside the
    /// DLL because the Macro Deck Store does not accept .lua files in a plugin package.
    /// </summary>
    private const string ResourcePrefix = "ReaperScripts/";

    public static string TargetFolder(string resourcePath) =>
        Path.Combine(resourcePath, "Scripts", InstallFolder);

    /// <summary>Writes all bundled scripts into REAPER's Scripts folder, overwriting older copies.</summary>
    /// <returns>The written file names.</returns>
    /// <exception cref="IOException">No scripts are embedded, or writing failed.</exception>
    public static IReadOnlyList<string> Install(string resourcePath)
    {
        var assembly = typeof(ReaperScriptFiles).Assembly;
        var resources = assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal)
                        && n.EndsWith(".lua", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (resources.Count == 0)
            throw new IOException("The plugin contains no REAPER scripts.");

        var target = TargetFolder(resourcePath);
        Directory.CreateDirectory(target);

        var written = new List<string>();
        foreach (var resource in resources)
        {
            var name = resource[ResourcePrefix.Length..];
            using var input = assembly.GetManifestResourceStream(resource)
                              ?? throw new IOException($"Embedded script {name} could not be read.");
            using var output = File.Create(Path.Combine(target, name));
            input.CopyTo(output);
            written.Add(name);
        }

        return written;
    }
}

/// <param name="Name">Used for the ExtState keys "&lt;Name&gt;Running" and "&lt;Name&gt;Heartbeat".</param>
/// <param name="FileName">File in ReaperScripts.</param>
public sealed record BackgroundScript(string Name, string FileName)
{
    public string RunningKey => Name + "Running";
    public string HeartbeatKey => Name + "Heartbeat";
}
