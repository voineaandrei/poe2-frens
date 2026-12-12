using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Poe2Frens.Agent;

/// <summary>
/// Keeps the copy of the player's item filter up to date ("(Frens)_Endgame Mapping.filter"; see
/// <see cref="ItemFilter"/> for what the copy is).
/// The filter in use comes from the game's settings (poe2_production_Config.ini); the items the group counts come from
/// the server (a list the admin can change at any time), with the last list kept on disk for when it can't be reached.
/// It runs again when the game's settings or the filter change, after a sync, and when the setting is turned on.
/// The copy and the sound files are only written when their content changes, so the game reloads nothing for nothing.
/// </summary>
sealed class DropFilter : IDisposable
{
    /// <summary>Where the game keeps its settings and item filters (Documents\My Games\Path of Exile 2).</summary>
    public static string GameFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "My Games", "Path of Exile 2");
    static string ConfigIni => Path.Combine(GameFolder, "poe2_production_Config.ini");
    static string OnlineFolder => Path.Combine(GameFolder, "OnlineFilters");
    static string ItemsCache => Path.Combine(AppPaths.Root, "drop-items.json");
    static string SoundsCache => Path.Combine(AppPaths.Root, "sounds");

    /// <summary>Copies start with this, so they sit together in the game's list: the copy of "Endgame Mapping" is
    /// "(Frens)_Endgame Mapping.filter". What makes a filter a copy is its <see cref="SourceTag"/> line, not its
    /// name.</summary>
    const string CopyPrefix = "(Frens)_";
    /// <summary>Copies used to be named "Endgame Mapping (Frens).filter"; such a copy is removed once the game stops
    /// using it.</summary>
    const string OldCopySuffix = " (Frens).filter";
    /// <summary>The copy's line that says which filter it was made from (a file name, or an online filter's id).</summary>
    const string SourceTag = "# poe2frens-source: ";
    const string NoFilter = "(none)";

    readonly Func<Settings> _settings;
    readonly List<FileWatcher> _watchers = [];
    IReadOnlyList<FilterItem>? _items;
    bool _busy, _again, _againFetch;
    readonly CopyReminder _reminder = new();    // what to tell the player after a rebuild
    readonly HashSet<int> _soundsFetched = [];  // built-in sounds already asked from the server, this run

    /// <summary>One line for the tray menu.</summary>
    public string Status { get; private set; } = "Drop filter: starting...";
    /// <summary>The copy was written and the game doesn't use it yet: the tray says so once.</summary>
    public event Action<string>? CopyNotSelected;
    /// <summary>The player picked another filter in the game, and it isn't a copy: a reminder to pick the copy (its
    /// name, no extension). Each change of filter reminds once.</summary>
    public event Action<string>? PickCopyReminder;
    public event Action? StatusChanged;

    /// <summary>The sound files the copy plays, by full path, and the item each one stands for (for the drop detector).</summary>
    public IReadOnlyDictionary<string, string> SoundFiles { get; private set; } = new Dictionary<string, string>();

    /// <summary>How many different items the copy has a sound file for (an item may have several files).</summary>
    public int ItemsWithSound => SoundFiles.Values.Distinct(StringComparer.OrdinalIgnoreCase).Count();

    public DropFilter(Func<Settings> settings) => _settings = settings;

    /// <summary>The item a sound file (its name, no folder) stands for, or null if it isn't one of the copy's.</summary>
    public string? ItemFor(string fileName) =>
        SoundFiles.FirstOrDefault(f => Path.GetFileName(f.Key).Equals(fileName, StringComparison.OrdinalIgnoreCase)).Value;

    public void Start()
    {
        if (Directory.Exists(GameFolder))
        {
            // The settings file (which filter is selected) and the local filters; online filters are files without an
            // extension in their own folder. 2 s: the game writes its settings in bursts.
            _watchers.Add(new FileWatcher(GameFolder, ["*.ini", "*.filter"], () => _ = RefreshAsync("the game's settings or a filter changed"), 2000));
            if (Directory.Exists(OnlineFolder))
                _watchers.Add(new FileWatcher(OnlineFolder, [], () => _ = RefreshAsync("an online filter changed"), 2000));
        }
        _ = RefreshAsync("startup");   // the last item list; the first sync asks the server for a fresh one
    }

    /// <summary>Rebuilds the copy if anything changed. <paramref name="fetchItems"/> asks the server for the item list
    /// again (it may have changed). Runs on the UI thread; a call while one runs makes it run once more.</summary>
    public async Task RefreshAsync(string reason, bool fetchItems = false)
    {
        if (_busy) { _again = true; _againFetch |= fetchItems; return; }
        _busy = true;
        try
        {
            do
            {
                _again = false;
                await RunAsync(reason, fetchItems);
                // A call that came meanwhile runs once more, asking the server again if any of them asked.
                fetchItems = _againFetch;
                _againFetch = false;
            } while (_again);
        }
        catch (Exception ex)
        {
            Log.Error("Drop filter failed", ex);
            SetStatus($"Drop filter: error ({ex.Message})");
        }
        finally { _busy = false; }
    }

    async Task RunAsync(string reason, bool fetchItems)
    {
        var settings = _settings();
        if (!settings.MakeDropFilter) { SetStatus("Drop filter: off"); return; }
        if (!File.Exists(ConfigIni)) { SetStatus("Drop filter: the game's settings weren't found"); return; }

        if (_items is null || fetchItems) _items = await FetchItemsAsync(settings) ?? _items ?? LoadCachedItems();
        if (_items is null) { SetStatus("Drop filter: waiting for the group server's item list"); return; }

        var selected = SelectedFilter();
        var source = SourceOf(selected);
        var (sourceText, sourceName) = ReadSource(source);
        if (sourceText is null) { SetStatus($"Drop filter: can't read the filter \"{source}\""); return; }

        var copyFile = Path.Combine(GameFolder, CopyName(sourceName));
        if (File.Exists(copyFile) && SourceIn(ReadShared(copyFile)) is null)
        {
            // Never write over a filter the agent didn't make.
            SetStatus($"Drop filter: \"{Path.GetFileName(copyFile)}\" is a filter of yours, not the agent's copy; rename it");
            return;
        }
        var names = string.Join(", ", _items.Select(i => i.Name));
        string[] header =
        [
            $"# PoE2 Frens: a copy of \"{sourceName}\", made by the PoE2 Frens agent. It's rebuilt when the original changes,",
            "# so edit the original, not this file. It looks and sounds the same; these items play a sound file of their own,",
            $"# so the agent can count their drops: {names}.",
            "# Where the original hides one of them, the copy shows it small and grey, with a quiet sound: a hidden item plays nothing.",
            SourceTag + source,
        ];
        var copy = ItemFilter.Parse(sourceText).MakeCopy(_items, header);

        // The sound files first: the copy must never play a file that isn't there yet.
        var problems = copy.Problems.ToList();
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sound in copy.Sounds)
        {
            var bytes = await SoundBytesAsync(settings, sound.Source, problems, sound.Item, askServer: fetchItems);
            if (bytes is null) { SetStatus("Drop filter: waiting for the group server (built-in sounds)"); return; }
            var path = Path.Combine(GameFolder, sound.FileName);
            WriteIfChanged(path, bytes);
            files[path] = sound.Item.Name;
        }
        var wrote = WriteIfChanged(copyFile, Encoding.UTF8.GetBytes(copy.Text));
        SoundFiles = files;
        if (wrote) Log.Info($"Drop filter: wrote \"{Path.GetFileName(copyFile)}\" from \"{sourceName}\" ({reason}); {copy.Sounds.Count} sound files.");
        RemoveOldCopies(selected);
        foreach (var problem in problems) Log.Warn($"Drop filter: {problem}");

        var inUse = string.Equals(selected, Path.GetFileName(copyFile), StringComparison.OrdinalIgnoreCase);
        var counted = _items.Count(i => !copy.Problems.Any(p => p.StartsWith(i.Name + ":", StringComparison.Ordinal)));
        var text = inUse
            ? $"Drop filter: on, {counted} of {_items.Count} items counted"
            : $"Drop filter: select \"{Path.GetFileNameWithoutExtension(copyFile)}\" in the game";
        if (problems.Count > 0) text += $" ({problems.Count} problem{(problems.Count == 1 ? "" : "s")}, see the log)";
        SetStatus(text);
        var copyName = Path.GetFileNameWithoutExtension(copyFile);
        switch (_reminder.After(selected, copyFile, inUse))
        {
            case CopyReminder.Say.Remind:
                Log.Info($"Drop filter: the game now uses \"{selected}\", not a copy; reminding to pick \"{copyName}\".");
                PickCopyReminder?.Invoke(copyName);
                break;
            case CopyReminder.Say.Announce:
                CopyNotSelected?.Invoke(copyName);
                break;
        }
    }

    void SetStatus(string text)
    {
        if (text == Status) return;
        Status = text;
        StatusChanged?.Invoke();
    }

    // ---------- The item list ----------

    /// <summary>The items the group counts, from the server; null if it can't be asked right now.</summary>
    static async Task<IReadOnlyList<FilterItem>?> FetchItemsAsync(Settings settings)
    {
        if (settings.ServerUrl.Length == 0) return null;
        var reply = await ServerApi.GetAsync(settings, "/api/drops/items", ServerApi.Default);
        if (!reply.Ok)
        {
            Log.Warn($"Drop filter: no item list from the server ({reply.Error}); using the last one.");
            return null;
        }
        var items = ParseItems(reply.Body);
        if (items is null) return null;
        try { AtomicFile.WriteAllText(ItemsCache, reply.Body!.ToJsonString()); }
        catch (IOException ex) { Log.Warn($"Drop filter: can't save the item list: {ex.Message}"); }
        return items;
    }

    static IReadOnlyList<FilterItem>? LoadCachedItems()
    {
        try { return File.Exists(ItemsCache) ? ParseItems(JsonNode.Parse(File.ReadAllText(ItemsCache))) : null; }
        catch (Exception ex) when (ex is IOException or JsonException) { return null; }
    }

    /// <summary>{ "items": [ { "name": "Divine Orb", "class": "Stackable Currency" } ] }</summary>
    internal static IReadOnlyList<FilterItem>? ParseItems(JsonNode? body)
    {
        if (body?["items"] is not JsonArray array) return null;
        var items = new List<FilterItem>();
        foreach (var entry in array)
        {
            var name = entry?["name"]?.GetValue<string>()?.Trim();
            var itemClass = entry?["class"]?.GetValue<string>()?.Trim();
            if (string.IsNullOrEmpty(name)) continue;
            items.Add(new FilterItem(name, string.IsNullOrEmpty(itemClass) ? "Stackable Currency" : itemClass));
        }
        return items;
    }

    // ---------- The filter in use ----------

    /// <summary>The filter the game uses: a local file name ("X.filter"), an online filter's id, or "" for none.</summary>
    static string SelectedFilter()
    {
        string? loaded = null, chosen = null;
        foreach (var line in ReadShared(ConfigIni).Split('\n'))
        {
            var at = line.IndexOf('=');
            if (at < 0) continue;
            var key = line[..at].Trim();
            var value = line[(at + 1)..].Trim();
            if (key == "item_filter_loaded_successfully") loaded = value;
            else if (key == "item_filter") chosen = value;
        }
        return loaded is { Length: > 0 } ? loaded : chosen ?? "";
    }

    /// <summary>The filter to copy: the selected one, or, when the selected one is a copy (it has our
    /// <see cref="SourceTag"/>, whatever its name), the filter it was made from. So a copy is never copied again.</summary>
    internal static string SourceOf(string selected)
    {
        if (selected.Length == 0) return NoFilter;
        var path = Path.Combine(GameFolder, selected);
        // An online filter (no extension) is never a copy; a missing file is reported by ReadSource.
        if (!selected.EndsWith(".filter", StringComparison.OrdinalIgnoreCase) || !File.Exists(path)) return selected;
        return SourceIn(ReadShared(path)) ?? selected;
    }

    /// <summary>The filter a copy was made from, from its <see cref="SourceTag"/> line; null if the text isn't a copy.</summary>
    internal static string? SourceIn(string filterText)
    {
        foreach (var line in filterText.Split('\n').Take(20))
            if (line.StartsWith(SourceTag, StringComparison.Ordinal)) return line[SourceTag.Length..].Trim();
        return null;
    }

    /// <summary>The copy's file name: "Endgame Mapping" → "(Frens)_Endgame Mapping.filter".</summary>
    internal static string CopyName(string sourceName) => CopyPrefix + SafeFileName(sourceName) + ".filter";

    /// <summary>Removes copies with the old name ("X (Frens).filter"), once the game doesn't use them: the new copy
    /// replaces them. Only files with our <see cref="SourceTag"/>; never a filter of the player's.</summary>
    static void RemoveOldCopies(string selected)
    {
        foreach (var path in Directory.EnumerateFiles(GameFolder, "*" + OldCopySuffix))
        {
            var name = Path.GetFileName(path);
            if (name.Equals(selected, StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                if (SourceIn(ReadShared(path)) is null) continue;
                File.Delete(path);
                Log.Info($"Drop filter: removed the old copy \"{name}\" (copies are now named {CopyPrefix}...).");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn($"Drop filter: can't remove the old copy \"{name}\": {ex.Message}");
            }
        }
    }

    /// <summary>The source filter's text and the name the player knows it by; a null text if it can't be read.</summary>
    static (string? Text, string Name) ReadSource(string source)
    {
        // No filter: the game shows every item plainly; the copy is then only the counted items' blocks.
        if (source == NoFilter) return ("", "No filter");
        var local = source.EndsWith(".filter", StringComparison.OrdinalIgnoreCase);
        var path = local ? Path.Combine(GameFolder, source) : Path.Combine(OnlineFolder, source);
        if (!File.Exists(path)) return (null, source);
        var text = ReadShared(path);
        if (local) return (text, Path.GetFileNameWithoutExtension(source));
        // Online filters start with "#name:Endgame Mapping".
        var name = text.Split('\n').Take(10).FirstOrDefault(l => l.StartsWith("#name:", StringComparison.Ordinal))?[6..].Trim();
        return (text, string.IsNullOrEmpty(name) ? source : name);
    }

    static string SafeFileName(string name)
    {
        var bad = Path.GetInvalidFileNameChars();
        return new string([.. name.Select(c => bad.Contains(c) ? '_' : c)]).Trim();
    }

    // ---------- Sounds ----------

    /// <summary>
    /// What goes in the item's file: the original's custom file, the built-in sound (from the server, kept on disk), or
    /// silence for an item the original plays nothing for. Null when a built-in sound can't be had yet.
    /// A built-in sound is asked for again once per run, at the first rebuild after a sync (<paramref name="askServer"/>),
    /// so a sound the server changes reaches the copy; the copy on disk is for when the server can't be reached.
    /// </summary>
    async Task<byte[]?> SoundBytesAsync(Settings settings, FilterSound sound, List<string> problems, FilterItem item, bool askServer)
    {
        if (sound.File is { } file)
        {
            var path = Path.IsPathRooted(file) ? file : Path.Combine(GameFolder, file);
            if (File.Exists(path)) return File.ReadAllBytes(path);
            problems.Add($"{item.Name}: your filter plays \"{file}\", which isn't there, so the copy plays silence too.");
            return Silence;
        }
        if (sound.BuiltIn is { } id && int.TryParse(id, out var n))
        {
            var cached = Path.Combine(SoundsCache, $"AlertSound_{n:00}.wav");
            var onDisk = File.Exists(cached);
            if ((askServer || !onDisk) && !_soundsFetched.Contains(n) && settings.ServerUrl.Length > 0)
            {
                var reply = await ServerApi.GetBytesAsync(settings, $"/api/drops/sounds/{n}", ServerApi.Default);
                if (reply.Ok && reply.Bytes is { Length: > 0 } bytes)
                {
                    Directory.CreateDirectory(SoundsCache);
                    if (WriteIfChanged(cached, bytes)) Log.Info($"Drop filter: built-in sound {n} received from the server.");
                    _soundsFetched.Add(n);
                    return bytes;
                }
                Log.Warn($"Drop filter: built-in sound {n} not received from the server ({reply.Error}).");
            }
            return onDisk ? File.ReadAllBytes(cached) : null;
        }
        return Silence;
    }

    /// <summary>One second of silence (16-bit mono PCM, 22050 Hz): the game still opens the file when it "plays" it.</summary>
    internal static readonly byte[] Silence = MakeSilence(22050);

    static byte[] MakeSilence(int samples)
    {
        var data = samples * 2;
        using var stream = new MemoryStream();
        using (var w = new BinaryWriter(stream))
        {
            w.Write("RIFF"u8); w.Write(36 + data); w.Write("WAVE"u8);
            w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(22050); w.Write(22050 * 2); w.Write((short)2); w.Write((short)16);
            w.Write("data"u8); w.Write(data); w.Write(new byte[data]);
        }
        return stream.ToArray();
    }

    // ---------- Files ----------

    /// <summary>Writes the file only if its content differs (via a temporary file, so the game never reads half of it).
    /// True if it was written.</summary>
    static bool WriteIfChanged(string path, byte[] bytes)
    {
        if (File.Exists(path))
        {
            try { if (File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes)) return false; }
            catch (IOException) { }
        }
        var temp = path + ".tmp";
        File.WriteAllBytes(temp, bytes);
        File.Move(temp, path, overwrite: true);
        return true;
    }

    /// <summary>Reads a file the game may have open.</summary>
    static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    public void Dispose()
    {
        foreach (var watcher in _watchers) watcher.Dispose();
        _watchers.Clear();
    }
}

/// <summary>
/// What to tell the player after each rebuild of the copy, from the filter the game uses. A change of filter to one
/// that isn't the copy gets a short reminder (over the game, where it was just changed). The longer tray message
/// (<see cref="DropFilter.CopyNotSelected"/>) is for a copy the player wasn't told about yet without a change: the first
/// rebuild of a run. Never both for one copy. A rebuild for any other reason (a sync, the item list, another of the
/// game's settings) leaves the filter as it was, so it says nothing.
/// </summary>
sealed class CopyReminder
{
    public enum Say { Nothing, Remind, Announce }

    string? _lastSelected;   // the filter the game used at the last rebuild; null before the first
    readonly HashSet<string> _announced = new(StringComparer.OrdinalIgnoreCase);   // copies already told about, this run

    /// <param name="selected">The filter the game uses now (a file name, an online filter's id, or "").</param>
    /// <param name="copyFile">The copy made from it.</param>
    /// <param name="inUse">The game uses the copy.</param>
    public Say After(string selected, string copyFile, bool inUse)
    {
        var changed = _lastSelected is not null && !string.Equals(_lastSelected, selected, StringComparison.OrdinalIgnoreCase);
        _lastSelected = selected;
        if (inUse) return Say.Nothing;
        var told = !_announced.Add(copyFile);
        return changed ? Say.Remind : told ? Say.Nothing : Say.Announce;
    }
}
