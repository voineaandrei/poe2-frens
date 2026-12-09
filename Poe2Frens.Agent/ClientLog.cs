using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Poe2Frens.Agent;

/// <summary>
/// One thing from the game log that the server keeps. Type: "level" (Value = the level, Extra = the class),
/// "death" (Value = the area code, Extra = the area name), "zone" (Value = the area code, Extra = its name,
/// Number = the area level, Seed = the area's seed: the same map entered again has the same one), "passive"
/// (Value = the passive id, Extra = its name, Number = 1 allocated, 0 removed). At is UTC.
/// </summary>
sealed record LogEvent(string Character, string Type, string At, string Value, string? Extra, int Number, string? Seed = null);

/// <summary>
/// Follows the game's Client.txt and sends the server what matters: levels, deaths, zones entered and passive points.
/// The first time it reads the whole file (the history); after that, only the new lines. It remembers how far it got
/// (clientlog.json), and moves on only once the server has the events.
/// Only these parsed events leave the PC: never chat lines, other players' names or server addresses.
/// </summary>
sealed class ClientLog(Func<Settings> settings, Action<IReadOnlyList<string>> unknownCharacters, Action<string> pathFound)
{
    const int ChunkBytes = 4 * 1024 * 1024;
    const int BatchSize = 500;
    static readonly TimeSpan Idle = TimeSpan.FromSeconds(2);
    static readonly TimeSpan FindAgain = TimeSpan.FromMinutes(1);
    // No answer or 5xx: usually it's back soon. 30 s, then longer while it stays down (at most 5 min).
    static readonly TimeSpan RetrySoon = TimeSpan.FromSeconds(30);
    static readonly TimeSpan RetrySoonMax = TimeSpan.FromMinutes(5);
    static readonly TimeSpan RetryLater = TimeSpan.FromMinutes(10);     // 4xx: the server answers but won't take the events yet
    static string StateFile => Path.Combine(AppPaths.Root, "clientlog.json");

    readonly CancellationTokenSource _stop = new();
    Task? _loop;
    string? _path;
    DateTime _nextFindUtc;
    bool _announcedPath;
    string? _reported;      // the path last written into config.json (or read from it)
    string? _lastSet;       // the last non-empty ClientLogPath seen: once it's emptied, the search starts again
    string? _missing;       // a ClientLogPath that isn't there, logged once
    string? _sendProblem;   // the last problem logged, so a server that stays down isn't logged every 30 s
    int _failures;          // sends in a row the server didn't take, for the wait before the next one

    enum Sent { Yes, RetrySoon, RetryLater }

    public void Start() => _loop ??= Task.Run(() => LoopAsync(_stop.Token));

    /// <summary>The Client.txt found automatically (null until found); the settings window shows it.</summary>
    public string? FoundPath => _path;

    /// <summary>True while a Client.txt is being followed (on, and found): then it tells when the game starts.</summary>
    public bool Following => _inUse is not null;

    /// <summary>The character being played and the zone it's in, as far as the log has been read (null before that).
    /// For drops: they say where they happened.</summary>
    public GamePlace? Place => _place;
    volatile GamePlace? _place;

    /// <summary>The game just started: it wrote "***** LOG FILE OPENING *****" (a thread-pool thread).</summary>
    public event Action? GameStarted;

    const string LogOpening = "***** LOG FILE OPENING *****";
    static readonly TimeSpan Fresh = TimeSpan.FromMinutes(5);   // older lines are history, not news
    volatile string? _inUse;

    public void Stop()
    {
        _stop.Cancel();
        try { _loop?.Wait(TimeSpan.FromSeconds(3)); } catch { /* stopping */ }
    }

    async Task LoopAsync(CancellationToken stop)
    {
        var state = LoadState();
        var parser = new ClientLogParser(state.Parser);
        _place = GamePlace.Of(parser.State);
        var outbox = new List<LogEvent>();
        long readUpTo = state.Offset;     // where the parsed lines end; saved once the server has their events
        var wasEnabled = false;

        while (!stop.IsCancellationRequested)
        {
            var moreToRead = false;
            try
            {
                var s = settings();
                if (!s.ReadGameLog || string.IsNullOrWhiteSpace(s.ServerUrl))
                {
                    _inUse = null;
                    if (wasEnabled) Log.Info("Game log: off.");
                    wasEnabled = false;
                    await Task.Delay(Idle * 5, stop);
                    continue;
                }
                wasEnabled = true;

                // Whatever the server doesn't have yet goes first.
                if (outbox.Count > 0)
                {
                    var sent = await SendAsync(s, outbox, stop);
                    if (sent != Sent.Yes)
                    {
                        _failures++;
                        await Task.Delay(sent == Sent.RetryLater ? RetryLater : ServerApi.Backoff(_failures, RetrySoon, RetrySoonMax), stop);
                        continue;
                    }
                    _failures = 0;
                    outbox.Clear();
                    state.Offset = readUpTo;
                    state.Parser = parser.State.Clone();
                    SaveState(state);
                }

                var path = FindPath(s);
                _inUse = path;
                if (path is null) { await Task.Delay(Idle * 5, stop); continue; }
                if (!string.Equals(path, state.Path, StringComparison.OrdinalIgnoreCase))
                {
                    Log.Info($"Game log: reading {(state.Path is null ? "the whole history" : "a new file")}.");
                    state = new ClientLogState { Path = path, Parser = state.Parser };
                    readUpTo = 0;
                }

                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var head = FirstLine(file);
                if (file.Length < readUpTo || (state.FirstLine is not null && head != state.FirstLine))
                {
                    Log.Info("Game log: the file was cleared or replaced; reading it from the start.");
                    readUpTo = 0;   // events already sent are ignored by the server (same character, type, time, value)
                }
                state.FirstLine = head;

                if (file.Length > readUpTo)
                {
                    var (lines, end) = ReadLines(file, readUpTo);
                    moreToRead = end < file.Length && end > readUpTo;
                    var started = false;
                    foreach (var line in lines)
                    {
                        if (line.EndsWith(LogOpening, StringComparison.Ordinal) && IsFresh(line)) started = true;
                        var events = parser.Feed(line, CharacterSync.KnownNames);
                        outbox.AddRange(events);
                    }
                    readUpTo = end;
                    _place = GamePlace.Of(parser.State);
                    if (started) GameStarted?.Invoke();
                }
                if (!moreToRead) outbox.AddRange(parser.FlushQuiet(DateTime.UtcNow));

                if (outbox.Count == 0 && readUpTo != state.Offset)
                {
                    state.Offset = readUpTo;
                    state.Parser = parser.State.Clone();
                    SaveState(state);
                }
                // Sent at the next turn, straight away.
                if (outbox.Count > 0) continue;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn($"Game log: can't read it ({ex.Message}).");
                _path = null;
                await Task.Delay(FindAgain, stop).ContinueWith(_ => { });
                continue;
            }
            catch (Exception ex)
            {
                Log.Error("Game log failed", ex);
                await Task.Delay(FindAgain, stop).ContinueWith(_ => { });
                continue;
            }

            if (!moreToRead) await Task.Delay(Idle, stop).ContinueWith(_ => { });
        }
    }

    /// <summary>A line written in the last few minutes ("2026/12/03 21:16:51 ...", local time).</summary>
    internal static bool IsFresh(string line) =>
        line.Length >= 19 && DateTime.TryParseExact(line[..19], "yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeLocal, out var at) && DateTime.Now - at < Fresh;

    /// <summary>
    /// Sends the events in batches. Nothing is lost when it fails: the events stay in the outbox and the place in the
    /// file isn't saved, so they're sent again later (the server ignores the ones it already has).
    /// </summary>
    async Task<Sent> SendAsync(Settings s, List<LogEvent> events, CancellationToken stop)
    {
        var unknown = new HashSet<string>();
        var newest = "";
        for (var i = 0; i < events.Count; i += BatchSize)
        {
            var batch = events.GetRange(i, Math.Min(BatchSize, events.Count - i));
            var reply = await ServerApi.PostJsonAsync(s, "/api/log-events", new { events = batch }, ServerApi.Default, stop);
            switch (reply.Outcome)
            {
                case ServerOutcome.Rejected when reply.Status == 404:
                    // The server runs, but a version from before the game log: nothing changes until it's updated.
                    Problem("the server is too old for the game log (it needs the version from 2026-12-03 or newer); "
                        + $"trying again every {RetryLater.TotalMinutes:0} minutes, nothing is lost");
                    return Sent.RetryLater;
                case ServerOutcome.Rejected:
                    Problem($"the server refused the events ({reply.Error}); trying again every {RetryLater.TotalMinutes:0} minutes, nothing is lost");
                    return Sent.RetryLater;
                case ServerOutcome.Unreachable or ServerOutcome.ServerError:
                    Problem($"the server didn't take the events ({reply.Error}); trying again soon, nothing is lost");
                    return Sent.RetrySoon;
            }
            foreach (var name in reply.Body?["unknownCharacters"] as JsonArray ?? [])
                if (name is JsonValue v && v.TryGetValue<string>(out var n)) unknown.Add(n);
            var last = batch[^1].At;
            if (string.CompareOrdinal(last, newest) > 0) newest = last;
        }
        if (_sendProblem is not null)
        {
            Log.Info("Game log: the server takes the events again.");
            _sendProblem = null;
        }
        if (events.Count >= BatchSize) Log.Info($"Game log: sent {events.Count} events (up to {newest}).");

        // A character the server hasn't seen yet, played right now: a sync brings it (its league decides the firsts).
        if (unknown.Count > 0 && DateTimeOffset.TryParse(newest, out var at) && DateTimeOffset.UtcNow - at < TimeSpan.FromMinutes(10))
            unknownCharacters([.. unknown]);
        return Sent.Yes;
    }

    /// <summary>Logs a sending problem once, not at every retry.</summary>
    void Problem(string text)
    {
        if (text == _sendProblem) return;
        _sendProblem = text;
        Log.Warn($"Game log: {text}.");
    }

    /// <summary>Complete lines from the offset on (at most a chunk), and where they end.</summary>
    static (List<string> Lines, long End) ReadLines(FileStream file, long offset)
    {
        var length = (int)Math.Min(ChunkBytes, file.Length - offset);
        var buffer = new byte[length];
        file.Position = offset;
        var read = 0;
        while (read < length)
        {
            var n = file.Read(buffer, read, length - read);
            if (n == 0) break;
            read += n;
        }
        var lastNewline = Array.LastIndexOf(buffer, (byte)'\n', Math.Max(read - 1, 0));
        if (read == 0 || lastNewline < 0) return ([], offset);   // the line being written isn't complete yet

        var text = Encoding.UTF8.GetString(buffer, 0, lastNewline + 1);
        var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToList();
        return (lines, offset + lastNewline + 1);
    }

    static string FirstLine(FileStream file)
    {
        var buffer = new byte[200];
        file.Position = 0;
        var n = file.Read(buffer, 0, buffer.Length);
        var text = Encoding.UTF8.GetString(buffer, 0, n);
        var end = text.IndexOf('\n');
        return end < 0 ? text : text[..end].TrimEnd('\r');
    }

    // ---------- Finding Client.txt ----------

    /// <summary>
    /// The ClientLogPath setting when that file is there. Otherwise it looks for Client.txt (at most once a minute)
    /// and writes what it found into config.json, so the file says where it is. An emptied setting (the "Automatic"
    /// button, or by hand) means: look again now.
    /// </summary>
    string? FindPath(Settings s)
    {
        var set = s.ClientLogPath;
        if (set.Length > 0)
        {
            _lastSet = set;
            if (File.Exists(set)) { _path = set; _reported = set; return set; }
            if (_missing != set)
            {
                _missing = set;
                Log.Warn($"Game log: ClientLogPath in config.json ({set}) isn't there; looking for Client.txt.");
            }
        }
        else if (_lastSet is not null)
        {
            _lastSet = null;
            _path = null;
            _reported = null;
            _nextFindUtc = default;
        }

        if (_path is null || !File.Exists(_path))
        {
            if (DateTime.UtcNow < _nextFindUtc) return null;
            _nextFindUtc = DateTime.UtcNow + FindAgain;
            _path = Candidates().FirstOrDefault(File.Exists);
            if (_path is not null) Log.Info($"Game log found: {_path}");
            else if (!_announcedPath) Log.Info("Game log: Client.txt not found yet (it's found once the game runs).");
            _announcedPath = true;
            if (_path is null) return null;
        }
        if (!string.Equals(_path, _reported, StringComparison.OrdinalIgnoreCase))
        {
            _reported = _path;
            pathFound(_path);
        }
        return _path;
    }

    /// <summary>Next to the running game first, then the usual Steam, standalone and Epic folders.</summary>
    static IEnumerable<string> Candidates()
    {
        foreach (var dir in GameWatcher.Poe2Folders())
            yield return Path.Combine(dir, "logs", "Client.txt");
        foreach (var library in SteamLibraries())
            yield return Path.Combine(library, "steamapps", "common", "Path of Exile 2", "logs", "Client.txt");
        foreach (var root in new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles })
        {
            var programs = Environment.GetFolderPath(root);
            yield return Path.Combine(programs, "Grinding Gear Games", "Path of Exile 2", "logs", "Client.txt");
            yield return Path.Combine(programs, "Epic Games", "PathOfExile2", "logs", "Client.txt");
        }
    }

    static IEnumerable<string> SteamLibraries()
    {
        var steam = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string;
        if (string.IsNullOrWhiteSpace(steam)) yield break;
        steam = steam.Replace('/', '\\');
        yield return steam;
        var vdf = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
        string text;
        try { text = File.Exists(vdf) ? File.ReadAllText(vdf) : ""; }
        catch (IOException) { yield break; }
        foreach (Match m in Regex.Matches(text, "\"path\"\\s+\"([^\"]+)\""))
            yield return m.Groups[1].Value.Replace(@"\\", @"\");
    }

    // ---------- Where it got ----------

    static ClientLogState LoadState()
    {
        try
        {
            if (File.Exists(StateFile))
                return JsonSerializer.Deserialize<ClientLogState>(File.ReadAllText(StateFile)) ?? new();
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            Log.Warn($"Game log: invalid clientlog.json, reading again from the start ({ex.Message}).");
        }
        return new();
    }

    static void SaveState(ClientLogState state) =>
        AtomicFile.WriteAllText(StateFile, JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }));
}

/// <summary>How far the game log was read: the file, the byte after the last line the server has, and the parser's memory.</summary>
sealed class ClientLogState
{
    public string? Path { get; set; }
    /// <summary>The file's first line: when it changes, the file was replaced (the game or the user cleared it).</summary>
    public string? FirstLine { get; set; }
    public long Offset { get; set; }
    public ParserState Parser { get; set; } = new();
}

/// <summary>Where the player is, from the game log: the character and the last zone entered (code and name).</summary>
sealed record GamePlace(string? Character, string? Area, string? AreaName)
{
    public static GamePlace Of(ParserState state) => new(state.Current, state.AreaCode, state.AreaName);
}

/// <summary>What the parser remembers between lines (and between runs of the agent).</summary>
sealed class ParserState
{
    /// <summary>The character being played, when the log has said it.</summary>
    public string? Current { get; set; }
    /// <summary>Own characters named by the log ("Character X has ... build"): their level-ups and deaths count.</summary>
    public List<string> OwnNames { get; set; } = [];
    /// <summary>The area being generated, not yet sent: its name and its character come a few lines later.</summary>
    public PendingZone? Zone { get; set; }
    /// <summary>The last area entered (for deaths).</summary>
    public string? AreaCode { get; set; }
    public string? AreaName { get; set; }
    /// <summary>Events seen while the character wasn't known yet (after logging in, in a hideout): they get the next one named.</summary>
    public List<LogEvent> Waiting { get; set; } = [];

    public ParserState Clone() => JsonSerializer.Deserialize<ParserState>(JsonSerializer.Serialize(this))!;
}

sealed class PendingZone
{
    public string Code { get; set; } = "";
    public int Level { get; set; }
    public string? Seed { get; set; }
    public string? Name { get; set; }
    public string At { get; set; } = "";
    public string? Character { get; set; }
}

/// <summary>
/// Turns Client.txt lines into <see cref="LogEvent"/>s. Lines look like
/// <c>2026/06/17 17:46:38 29423750 2caa233f [DEBUG Client 29312] Generating level 81 area "Abyss_Depths1" with seed 1</c>.
/// The character playing is named a few lines after an area is generated (not in towns and hideouts) and by its
/// level-ups; between logging in and the first of those, events wait.
/// </summary>
sealed partial class ClientLogParser(ParserState state)
{
    const int MaxWaiting = 2000;
    public ParserState State { get; } = state;
    HashSet<string>? _own;

    [GeneratedRegex(@"^: (\S+) \(([^)]+)\) is now level (\d+)$")] private static partial Regex LevelUp();
    [GeneratedRegex(@"^: (\S+) has been slain\.$")] private static partial Regex Death();
    [GeneratedRegex("^Generating level (\\d+) area \"([^\"]+)\"(?: with seed (\\d+))?")] private static partial Regex Generating();
    [GeneratedRegex(@"^\[SCENE\] Set Source \[(.+)\]$")] private static partial Regex Scene();
    [GeneratedRegex(@"^Character (\S+) has .*build of path")] private static partial Regex Playing();
    [GeneratedRegex(@"^Successfully (allocated|unallocated) passive skill id: ([^,]+), name: (.*)$")] private static partial Regex Passive();
    [GeneratedRegex(@"^(Async connecting to |Abnormal disconnect)")] private static partial Regex LoggedOut();

    /// <summary>The events one line completes (often none).</summary>
    public List<LogEvent> Feed(string line, Func<IEnumerable<string>> knownNames)
    {
        var events = new List<LogEvent>();
        if (line.Length < 20 || !TryTime(line, out var at)) return events;
        var close = line.IndexOf("] ", 20, StringComparison.Ordinal);
        if (close < 0) return events;
        var body = line[(close + 2)..];
        if (body.Length == 0 || body[0] is '@' or '#' or '$' or '&' or '%') return events;   // chat: never

        Match m;
        if ((m = Generating().Match(body)).Success)
        {
            CloseZone(events);
            State.Zone = new PendingZone
            {
                Code = m.Groups[2].Value, Level = int.Parse(m.Groups[1].Value), At = at,
                Seed = m.Groups[3].Success ? m.Groups[3].Value : null,
            };
            State.AreaCode = State.Zone.Code;
            State.AreaName = null;
        }
        else if ((m = Scene().Match(body)).Success)
        {
            var name = m.Groups[1].Value;
            if (name is "(null)" or "(unknown)") return events;
            State.AreaName = name;
            if (State.Zone is { Name: null } zone)
            {
                zone.Name = name;
                if (zone.Character is not null) CloseZone(events);
            }
        }
        else if ((m = Playing().Match(body)).Success)
        {
            var name = m.Groups[1].Value;
            if (!State.OwnNames.Contains(name)) { State.OwnNames.Add(name); _own?.Add(name); }
            Identify(name, events);
            if (State.Zone is { } zone)
            {
                zone.Character = name;
                if (zone.Name is not null) CloseZone(events);
            }
        }
        else if ((m = LevelUp().Match(body)).Success)
        {
            var name = m.Groups[1].Value;
            if (!IsOwn(name, knownNames)) return events;
            Identify(name, events);
            events.Add(new LogEvent(name, "level", at, m.Groups[3].Value, m.Groups[2].Value, int.Parse(m.Groups[3].Value)));
        }
        else if ((m = Death().Match(body)).Success)
        {
            var name = m.Groups[1].Value;
            if (!IsOwn(name, knownNames)) return events;
            Identify(name, events);
            events.Add(new LogEvent(name, "death", at, State.AreaCode ?? "", State.AreaName, 0));
        }
        else if ((m = Passive().Match(body)).Success)
        {
            var id = m.Groups[2].Value;
            if (id.StartsWith("Atlas", StringComparison.Ordinal) || id.StartsWith("Brequel", StringComparison.Ordinal)) return events;
            Add(events, new LogEvent("", "passive", at, id, m.Groups[3].Value, m.Groups[1].Value == "allocated" ? 1 : 0));
        }
        else if (LoggedOut().IsMatch(body))
        {
            // Back at the login: the next character may be another one.
            CloseZone(events);
            State.Current = null;
            State.Waiting.Clear();
        }
        return events;
    }

    /// <summary>When the game is quiet: the area entered a while ago is sent with the character playing (towns and
    /// hideouts never name it), so a first in a town shows up without waiting for the next area.</summary>
    public List<LogEvent> FlushQuiet(DateTime nowUtc)
    {
        var events = new List<LogEvent>();
        if (State.Zone is { } zone && State.Current is not null
            && DateTime.TryParse(zone.At, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at)
            && nowUtc - at > TimeSpan.FromSeconds(20))
            CloseZone(events);
        return events;
    }

    bool IsOwn(string name, Func<IEnumerable<string>> knownNames)
    {
        if (_own is null || !_own.Contains(name))
        {
            _own = [.. State.OwnNames, .. knownNames()];
            foreach (var n in _own) if (!State.OwnNames.Contains(n)) State.OwnNames.Add(n);
        }
        return _own.Contains(name);
    }

    /// <summary>The log named the character playing: the events that waited for it are its.</summary>
    void Identify(string name, List<LogEvent> events)
    {
        State.Current = name;
        if (State.Waiting.Count == 0) return;
        events.AddRange(State.Waiting.Select(e => e with { Character = name }));
        State.Waiting.Clear();
    }

    void Add(List<LogEvent> events, LogEvent e)
    {
        if (State.Current is { } current) events.Add(e with { Character = current });
        else if (State.Waiting.Count < MaxWaiting) State.Waiting.Add(e);
    }

    /// <summary>Sends the pending area with the character the log named for it, or else the one playing.</summary>
    void CloseZone(List<LogEvent> events)
    {
        if (State.Zone is not { } zone) return;
        State.Zone = null;
        var e = new LogEvent("", "zone", zone.At, zone.Code, zone.Name, zone.Level, zone.Seed);
        if (zone.Character is { } name) events.Add(e with { Character = name });
        else Add(events, e);
    }

    /// <summary>The line's local time ("2026/06/17 17:46:38"), as UTC.</summary>
    static bool TryTime(string line, out string at)
    {
        at = "";
        if (!DateTime.TryParseExact(line.AsSpan(0, 19), "yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var local))
            return false;
        at = local.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        return true;
    }
}
