using MacroDeck.Sdk.Variables;

namespace ReaperControl.Reaper;

/// <summary>
/// Region play time for Macro Deck's Gauges widget (style "Ring"): the elapsed time in a region, with the
/// region's length as the variable's maximum - so the ring fills while the region plays.
/// </summary>
/// <remarks>
/// <para>
/// A browsable variable catalog ("REAPER regions" in Macro Deck's variable list): the user binds the
/// entries a gauge should show, and only bound ones are read.
/// </para>
/// <list type="bullet">
/// <item><b>Current region (newest)</b>: the region the cursor is in; with overlapping regions the one
/// that started last.</item>
/// <item><b>Current region (longest)</b>: with overlapping regions the longest one.</item>
/// <item><b>R3: Chorus</b> etc.: one fixed region. Outside of it the value is its whole length (ring full,
/// number = length).</item>
/// </list>
/// <para>
/// Each has "elapsed" (seconds, shown as mm:ss) and "name" (text, for the gauge's name:
/// <c>{{ vars.reaper_region_current_name }}</c>). The position is MarkerMonitor's: play position while
/// playing, edit cursor otherwise.
/// </para>
/// </remarks>
public sealed class RegionVariables(MarkerMonitor markers)
{
    // Ids persisted in profiles (bound variables) - never change their shape.
    private const string CurrentSegment = "current";
    private const string RegionSegment = "region";
    private const string Newest = "newest";
    private const string Longest = "longest";
    private const string ElapsedLeaf = "elapsed";
    private const string NameLeaf = "name";

    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMilliseconds(250);

    public const string CatalogName = "REAPER regions";

    /// <summary>Whether this local id is one of the catalog's (the eager variables have no "/").</summary>
    public static bool Owns(string localId) => Parse(localId) is not null;

    public int? CatalogEntryCount =>
        (2 + (markers.Get()?.Items.Count(m => m.IsRegion) ?? 0)) * 2;

    public VariableCatalogPage Discover(VariableCatalogQuery query)
    {
        if (query.ParentId is null)
        {
            List<VariableDefinition> roots =
            [
                Container(Current(Newest), "Current region (newest)",
                    "The region the cursor is in; with overlapping regions the one that started last."),
                Container(Current(Longest), "Current region (longest)",
                    "The region the cursor is in; with overlapping regions the longest one.")
            ];
            roots.AddRange(Regions().Select(r => Container(Fixed(r.Id), Label(r),
                "This region only. Outside of it: its whole length (ring full).")));
            return Page(roots, query);
        }

        if (Parse(query.ParentId) is not { Leaf: null } parent)
        {
            return VariableCatalogPage.Empty;
        }

        return Page([Elapsed(parent.Scope), Name(parent.Scope)], query);
    }

    public VariableDefinition? Resolve(string localId) => Parse(localId) switch
    {
        null => null,
        { Leaf: null } p => Container(p.Scope, ScopeLabel(p.Scope), null),
        { Leaf: ElapsedLeaf } p => Elapsed(p.Scope),
        { Leaf: NameLeaf } p => Name(p.Scope),
        _ => null
    };

    public VariableReading Read(string localId)
    {
        if (Parse(localId) is not { Leaf: { } leaf } parsed || markers.Get() is not { } snapshot)
        {
            return VariableReading.Unavailable;
        }

        var region = RegionFor(parsed.Scope, snapshot);
        if (region is null)
        {
            // Current region: none at the cursor. Fixed region: deleted or renumbered.
            return leaf == NameLeaf ? VariableReading.Of("") : VariableReading.Unavailable;
        }

        if (leaf == NameLeaf)
        {
            return VariableReading.Of(Label(region));
        }

        var length = LengthOf(region);
        var inside = Contains(region, snapshot.Position);
        var elapsed = inside ? Math.Clamp(snapshot.Position - region.Start, 0, length) : length;
        // Min/Max: the gauge's range, so the ring shows elapsed / length.
        return VariableReading.Of(Math.Round(elapsed, 1), 0, Math.Max(length, 0.1), 0.1);
    }

    // ----- Regions -----

    private IEnumerable<ReaperMarker> Regions() =>
        (markers.Get()?.Items ?? []).Where(m => m.IsRegion).OrderBy(m => m.Id);

    /// <summary>Whether <paramref name="position" /> lies in the region (end excluded).</summary>
    public static bool Contains(ReaperMarker region, double position) =>
        region.Start <= position + MarkerSnapshot.Tolerance
        && position < (region.End ?? region.Start) - MarkerSnapshot.Tolerance;

    /// <summary>Length of a region in seconds.</summary>
    public static double LengthOf(ReaperMarker region) => Math.Max(0, (region.End ?? region.Start) - region.Start);

    /// <summary>
    /// The region at <paramref name="position" />; with overlapping regions the longest one, or the one
    /// that started last.
    /// </summary>
    public static ReaperMarker? CurrentRegion(IEnumerable<ReaperMarker> items, double position, bool longest)
    {
        var here = items.Where(m => m.IsRegion && Contains(m, position));
        return longest
            ? here.OrderByDescending(LengthOf).ThenByDescending(m => m.Start).FirstOrDefault()
            : here.OrderByDescending(m => m.Start).ThenBy(LengthOf).FirstOrDefault();
    }

    private static ReaperMarker? RegionFor(string scope, MarkerSnapshot snapshot)
    {
        if (scope.StartsWith(RegionSegment + "/", StringComparison.Ordinal))
        {
            var id = int.Parse(scope[(RegionSegment.Length + 1)..]);
            return snapshot.Items.FirstOrDefault(m => m.IsRegion && m.Id == id);
        }

        return CurrentRegion(snapshot.Items, snapshot.Position, scope == Current(Longest));
    }

    /// <summary>"R3: Chorus", or just "R3" for an unnamed region.</summary>
    public static string Label(ReaperMarker region) =>
        string.IsNullOrWhiteSpace(region.Name) ? MarkerMonitor.Key(region) : $"{MarkerMonitor.Key(region)}: {region.Name}";

    private string ScopeLabel(string scope)
    {
        if (scope == Current(Newest))
        {
            return "Current region (newest)";
        }

        if (scope == Current(Longest))
        {
            return "Current region (longest)";
        }

        var id = int.Parse(scope[(RegionSegment.Length + 1)..]);
        return Regions().FirstOrDefault(r => r.Id == id) is { } region ? Label(region) : "R" + id;
    }

    // ----- Ids and definitions -----

    private static string Current(string which) => $"{CurrentSegment}/{which}";

    private static string Fixed(int id) => $"{RegionSegment}/{id}";

    /// <summary>"current/newest", "region/3" (+ "/elapsed" or "/name"), or null for anything else.</summary>
    private static (string Scope, string? Leaf)? Parse(string id)
    {
        var parts = id.Split('/');
        if (parts.Length is not (2 or 3))
        {
            return null;
        }

        var valid = parts[0] switch
        {
            CurrentSegment => parts[1] is Newest or Longest,
            RegionSegment => int.TryParse(parts[1], out var n) && n >= 0 && parts[1] == n.ToString(),
            _ => false
        };
        if (!valid)
        {
            return null;
        }

        string? leaf = parts.Length == 3 ? parts[2] : null;
        if (leaf is not (null or ElapsedLeaf or NameLeaf))
        {
            return null;
        }

        return ($"{parts[0]}/{parts[1]}", leaf);
    }

    /// <summary>"reaper_region_current", "reaper_region_longest", "reaper_region_3".</summary>
    private static string NameBase(string scope) => scope switch
    {
        _ when scope == Current(Newest) => "reaper_region_current",
        _ when scope == Current(Longest) => "reaper_region_longest",
        _ => "reaper_region_" + scope[(RegionSegment.Length + 1)..]
    };

    private static VariableDefinition Container(string scope, string displayName, string? description) =>
        VariableDefinition.OnDemand(scope, VariableType.Text) with
        {
            Name = NameBase(scope),
            DisplayName = displayName,
            Description = description ?? "",
            IsContainer = true,
            IsBindable = false
        };

    private static VariableDefinition Elapsed(string scope) =>
        VariableDefinition.OnDemand($"{scope}/{ElapsedLeaf}", VariableType.Numeric) with
        {
            Name = NameBase(scope) + "_elapsed",
            DisplayName = "Elapsed (for a ring)",
            Description = "Seconds since the region started (mm:ss); the region's length is the maximum.",
            ParentId = scope,
            DecimalPlaces = 1,
            SemanticKind = VariableSemanticKinds.Duration,
            RefreshInterval = RefreshInterval
        };

    private static VariableDefinition Name(string scope) =>
        VariableDefinition.OnDemand($"{scope}/{NameLeaf}", VariableType.Text) with
        {
            Name = NameBase(scope) + "_name",
            DisplayName = "Name",
            Description = "\"R3: Chorus\" - for the gauge's name; empty while there is no region.",
            ParentId = scope,
            RefreshInterval = TimeSpan.FromSeconds(1)
        };

    private static VariableCatalogPage Page(IReadOnlyList<VariableDefinition> items, VariableCatalogQuery query)
    {
        var start = int.TryParse(query.ContinuationToken, out var s) ? s : 0;
        var size = Math.Max(query.PageSize, 1);
        var slice = items.Skip(start).Take(size).ToList();
        return new VariableCatalogPage
        {
            Items = slice,
            ContinuationToken = start + slice.Count < items.Count ? (start + slice.Count).ToString() : null
        };
    }
}
