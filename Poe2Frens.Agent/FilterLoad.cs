namespace Poe2Frens.Agent;

/// <summary>
/// Finds the game loading the filter copy among the drops waiting in drops.json. On some PCs the game opens every
/// sound file of the copy when the copy is selected: seen on two friends' PCs (9 and 10 Dec 2026), 33 opens in 8 ms,
/// one per <c>CustomAlertSound</c> line in the file's order, so every counted item "dropped". It never happened on
/// another PC with the same filter and steps, so the rule looks at the opens, not at their cause: opens closer than
/// <see cref="Window"/> to their group's first one are a group, and a group with all the copy's items but one (or all)
/// is a load. A pack of monsters dying at once drops a few kinds of items, never nearly every one, and 20 Scrolls are
/// one kind.
/// It runs just before an upload, which waits 3 s after a drop anyway, so it delays nothing. Windows hands the watcher
/// its events about once a second, so a load can arrive in two pieces: a group whose first open is younger than
/// <see cref="Settle"/> isn't decided or sent yet; it waits for the next upload.
/// </summary>
static class FilterLoad
{
    public static readonly TimeSpan Window = TimeSpan.FromMilliseconds(100);
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(2);
    /// <summary>With fewer items than this in the copy, nothing is a load: all of them but one would be too few to
    /// tell a load from a pack of real drops.</summary>
    public const int MinItems = 6;
    /// <summary>A group of real drops with this many different items or more is logged, to see how big packs get.</summary>
    public const int LogFrom = 4;

    /// <summary>What waits in drops.json, sorted out before an upload.</summary>
    /// <param name="Loads">Groups that are the game loading the filter: they leave drops.json, unsent.</param>
    /// <param name="Young">Ids too young to decide: they wait for the next upload.</param>
    /// <param name="BigGroups">Groups of real drops with at least <see cref="LogFrom"/> different items.</param>
    public sealed record Sorting(
        IReadOnlyList<IReadOnlyList<PendingDrop>> Loads, IReadOnlySet<string> Young, IReadOnlyList<IReadOnlyList<PendingDrop>> BigGroups);

    /// <param name="itemsWithSound">How many different items the copy has a sound file for.</param>
    public static Sorting Sort(IEnumerable<PendingDrop> waiting, int itemsWithSound, DateTime nowUtc)
    {
        var loads = new List<IReadOnlyList<PendingDrop>>();
        var young = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var big = new List<IReadOnlyList<PendingDrop>>();
        // A drop from an older agent has no Opened: it's never part of a group.
        foreach (var group in Groups(waiting.Where(d => d.Opened is not null).OrderBy(d => d.Opened)))
        {
            if (nowUtc - group[0].Opened!.Value < Settle) { young.UnionWith(group.Select(d => d.Id)); continue; }
            var kinds = Kinds(group);
            if (IsLoad(kinds, itemsWithSound)) loads.Add(group);
            else if (kinds >= LogFrom) big.Add(group);
        }
        return new Sorting(loads, young, big);
    }

    /// <summary>A group with <paramref name="kinds"/> different items is a load when it has all the copy's items but
    /// one (or more), and the copy has at least <see cref="MinItems"/>.</summary>
    internal static bool IsLoad(int kinds, int itemsWithSound) => itemsWithSound >= MinItems && kinds >= itemsWithSound - 1;

    public static int Kinds(IEnumerable<PendingDrop> group) =>
        group.Select(d => d.Item).Distinct(StringComparer.OrdinalIgnoreCase).Count();

    static IEnumerable<List<PendingDrop>> Groups(IEnumerable<PendingDrop> sorted)
    {
        List<PendingDrop>? group = null;
        foreach (var drop in sorted)
        {
            if (group is not null && drop.Opened!.Value - group[0].Opened!.Value < Window) { group.Add(drop); continue; }
            if (group is not null) yield return group;
            group = [drop];
        }
        if (group is not null) yield return group;
    }
}
