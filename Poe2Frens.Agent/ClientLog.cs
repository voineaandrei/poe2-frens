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
    DateTime _nextSendUtc;  // after a failure: until then the log is read on (the zone, the game's start), nothing is sent
    const int OutboxLimit = 20_000;   // a long history with the server away: no more is read into memory until it's back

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
                if (outbox.Count > 0 && DateTime.UtcNow >= _nextSendUtc)
                {
                    var sent = await SendAsync(s, outbox, stop);
                    if (sent == Sent.Yes)
                    {
                        _failures = 0;
                        outbox.Clear();
                        state.Offset = readUpTo;
                        state.Parser = parser.State.Clone();
                        SaveState(state);
                    }
                    else _nextSendUtc = DateTime.UtcNow + (sent == Sent.RetryLater ? RetryLater : ServerApi.Backoff(++_failures, RetrySoon, RetrySoonMax));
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

                var full = outbox.Count >= OutboxLimit;
                if (file.Length > readUpTo && !full)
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
                if (!moreToRead && !full)
                {
                    outbox.AddRange(parser.FlushQuiet(DateTime.UtcNow));
                    outbox.AddRange(parser.ReleaseKnown(CharacterSync.KnownNames, CharacterSync.NamesVersion, DateTime.UtcNow));
                }

                if (outbox.Count == 0 && readUpTo != state.Offset)
                {
                    state.Offset = readUpTo;
                    state.Parser = parser.State.Clone();
                    SaveState(state);
                }
                // Sent at the next turn, straight away.
                if (outbox.Count > 0 && DateTime.UtcNow >= _nextSendUtc) continue;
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
            var (reply, refused) = await SendSplitAsync(batch, async part =>
            {
                var answer = await ServerApi.PostJsonAsync(s, "/api/log-events", new { events = part }, ServerApi.Default, stop);
                foreach (var name in answer.Ok ? answer.Body?["unknownCharacters"] as JsonArray ?? [] : [])
                    if (name is JsonValue v && v.TryGetValue<string>(out var n)) unknown.Add(n);
                return answer;
            });
            foreach (var (e, why) in refused)
                Log.Warn($"Game log: the server refuses one event ({e.Type} \"{e.Value}\" at {e.At}: {why}); it's left out.");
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

    const int MaxRefused = 10;

    /// <summary>
    /// Sends a batch; when the server refuses it as wrong (400), finds the events it doesn't take, by halves, so one of them
    /// doesn't hold back all the others for good. Those are left out only when the server took others of the same batch:
    /// a server that refuses everything has another problem, and then nothing is lost. The reply says how the batch went.
    /// </summary>
    internal static async Task<(ServerReply Reply, List<(LogEvent Event, string? Why)> Refused)> SendSplitAsync(
        List<LogEvent> batch, Func<List<LogEvent>, Task<ServerReply>> post)
    {
        var refused = new List<(LogEvent, string?)>();
        var parts = new Stack<List<LogEvent>>([batch]);
        ServerReply? taken = null, last = null;
        while (parts.TryPop(out var part))
        {
            last = await post(part);
            if (last.Ok) { taken = last; continue; }
            if (last.Status != 400) return (last, []);   // away, or not about the events: all of it again later
            if (part.Count > 1)
            {
                parts.Push(part[(part.Count / 2)..]);
                parts.Push(part[..(part.Count / 2)]);
                continue;
            }
            refused.Add((part[0], last.Error));
            if (refused.Count >= MaxRefused) return (last, []);
        }
        return taken is null ? (last!, []) : (taken, refused);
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

    // ---------- Reading again, when the server asks ----------

    int _rereading;   // 1 while a re-read runs: a request on the connection and one at a sync don't read twice

    /// <summary>
    /// The server asked (the admin's <c>resend-log</c>): reads Client.txt again from <paramref name="since"/> (UTC,
    /// "yyyy-MM-ddTHH:mm:ssZ") with the names the agent knows now, sends the events (the server skips the ones it has),
    /// then tells the server it's done. Never at startup: only on request. Only parsed events leave the PC.
    /// </summary>
    public void Reread(string since, string reason)
    {
        if (!DateTime.TryParse(since, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var sinceUtc))
        {
            Log.Warn($"Game log: the server asked for a re-read from a time I can't read ({since}).");
            return;
        }
        if (Interlocked.Exchange(ref _rereading, 1) == 1) { Log.Info($"Game log: already reading again ({reason})."); return; }
        _ = Task.Run(async () =>
        {
            try { await RereadAsync(sinceUtc, since, reason, _stop.Token); }
            catch (OperationCanceledException) { /* the agent is closing: the server asks again next time */ }
            catch (Exception ex) { Log.Error("Game log: reading again failed", ex); }
            finally { Volatile.Write(ref _rereading, 0); }
        });
    }

    async Task RereadAsync(DateTime sinceUtc, string since, string reason, CancellationToken stop)
    {
        var s = settings();
        var path = _path ?? (s.ClientLogPath.Length > 0 && File.Exists(s.ClientLogPath) ? s.ClientLogPath : null);
        string? problem = !s.ReadGameLog ? "the game log is off in the agent's settings"
            : path is null ? "Client.txt wasn't found" : null;
        var events = new List<LogEvent>();
        if (problem is null)
        {
            Log.Info($"Game log: reading again from {sinceUtc.ToLocalTime():yyyy-MM-dd HH:mm} ({reason}).");
            try { events = ReadSince(path!, sinceUtc, [.. CharacterSync.KnownNames()]); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { problem = $"can't read Client.txt ({ex.Message})"; }
        }

        for (var i = 0; i < events.Count; i += BatchSize)
        {
            var batch = events.GetRange(i, Math.Min(BatchSize, events.Count - i));
            var reply = await ServerApi.PostJsonAsync(s, "/api/log-events", new { events = batch, resend = true }, ServerApi.Default, stop);
            if (!reply.Ok)
            {
                // The server keeps the request: it asks again at the next sync.
                Log.Warn($"Game log: the server didn't take the events read again ({reply.Error}); it asks again later.");
                return;
            }
        }
        var done = await ServerApi.PostJsonAsync(s, "/api/log-events/resent", new { since, events = events.Count, problem }, ServerApi.Default, stop);
        Log.Info(problem is null
            ? $"Game log: read again from {sinceUtc.ToLocalTime():yyyy-MM-dd HH:mm}: {events.Count} events sent{(done.Ok ? "" : $" (the server didn't take the report: {done.Error})")}."
            : $"Game log: couldn't read again: {problem}.");
    }

    /// <summary>
    /// The events of the lines from <paramref name="sinceUtc"/> to the end of the file as it is now, parsed afresh with
    /// <paramref name="ownNames"/> as the account's characters. Finds the first line by its time (a binary search), so
    /// only the part from that time on is read, not a file of 100+ MB.
    /// </summary>
    internal static List<LogEvent> ReadSince(string path, DateTime sinceUtc, IReadOnlyCollection<string> ownNames)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var parser = new ClientLogParser(new ParserState { OwnNames = [.. ownNames.Distinct()] });
        var events = new List<LogEvent>();
        var offset = FindTime(file, sinceUtc);
        var end = file.Length;   // what comes after is the usual reading's
        while (offset < end)
        {
            var (lines, next) = ReadLines(file, offset);
            if (next <= offset) break;
            foreach (var line in lines) events.AddRange(parser.Feed(line, () => []));
            offset = next;
        }
        events.AddRange(parser.FlushQuiet(DateTime.UtcNow));
        return events;
    }

    /// <summary>Where the first line at or after <paramref name="sinceUtc"/> starts (the file's length if none): a binary
    /// search on the lines' times, then a short walk from the last line found before it.</summary>
    internal static long FindTime(Stream file, DateTime sinceUtc)
    {
        long lo = 0, hi = file.Length;   // lo: 0 or the start of a line older than sinceUtc
        while (hi - lo > 64 * 1024)
        {
            var mid = lo + (hi - lo) / 2;
            var (start, time) = TimedLineAt(file, mid);
            if (time is { } t && t < sinceUtc) lo = start;
            else hi = mid;
        }
        var at = lo;
        while (at < file.Length)
        {
            var (line, next) = ReadLineAt(file, at);
            if (ClientLogParser.LineTimeUtc(line) is { } t && t >= sinceUtc) return at;
            at = next;
        }
        return file.Length;
    }

    /// <summary>The first line with a time that starts at or after <paramref name="pos"/>: its start and time (null: none
    /// in the next lines).</summary>
    static (long Start, DateTime? Time) TimedLineAt(Stream file, long pos)
    {
        var start = NextLineStart(file, pos);
        for (var i = 0; i < 100 && start < file.Length; i++)
        {
            var (line, next) = ReadLineAt(file, start);
            if (ClientLogParser.LineTimeUtc(line) is { } time) return (start, time);
            start = next;
        }
        return (start, null);
    }

    /// <summary>The start of the first line at or after <paramref name="pos"/>.</summary>
    static long NextLineStart(Stream file, long pos)
    {
        if (pos <= 0) return 0;
        var buffer = new byte[4096];
        file.Position = pos - 1;
        while (true)
        {
            var at = file.Position;
            var n = file.Read(buffer, 0, buffer.Length);
            if (n == 0) return file.Length;
            var newline = Array.IndexOf(buffer, (byte)'\n', 0, n);
            if (newline >= 0) return at + newline + 1;
        }
    }

    /// <summary>The line starting at <paramref name="start"/> (without its line end, at most 64 KB of it) and where the next one starts.</summary>
    static (string Line, long Next) ReadLineAt(Stream file, long start)
    {
        const int MaxLine = 64 * 1024;
        var buffer = new byte[4096];
        var bytes = new MemoryStream();
        file.Position = start;
        var read = 0L;   // bytes of this line read so far
        while (true)
        {
            var n = file.Read(buffer, 0, buffer.Length);
            if (n == 0) return (Text(), file.Length);
            var newline = Array.IndexOf(buffer, (byte)'\n', 0, n);
            var take = newline >= 0 ? newline : n;
            if (bytes.Length < MaxLine) bytes.Write(buffer, 0, (int)Math.Min(take, MaxLine - bytes.Length));
            if (newline >= 0) return (Text(), start + read + newline + 1);
            read += n;
        }
        string Text() => Encoding.UTF8.GetString(bytes.GetBuffer(), 0, (int)bytes.Length).TrimEnd('\r');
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
    /// <summary>The character played before the last login: after a login the log names the character only at its next
    /// level-up or death (the game stopped writing "Character X has ... build" in Dec 2026), hours later at a high level,
    /// so the zones entered meanwhile are this one's (a first must not wait for them).</summary>
    public string? Last { get; set; }
    /// <summary>Own characters named by the log ("Character X has ... build"): their level-ups and deaths count.</summary>
    public List<string> OwnNames { get; set; } = [];
    /// <summary>The area being generated, not yet sent: its name and its character come a few lines later.</summary>
    public PendingZone? Zone { get; set; }
    /// <summary>The last area entered (for deaths).</summary>
    public string? AreaCode { get; set; }
    public string? AreaName { get; set; }
    /// <summary>Events seen while the character wasn't known yet (after logging in, in a hideout): they get the next one named.</summary>
    public List<LogEvent> Waiting { get; set; } = [];
    /// <summary>Level-ups and deaths of names the agent doesn't know (yet): a new character before poe.ninja lists it,
    /// or another player in the party. They leave the PC only once the account's characters name them; after a day,
    /// they're dropped.</summary>
    public List<LogEvent> Strangers { get; set; } = [];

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
    const int MaxStrangers = 2000;
    /// <summary>A stranger's level-up waits this long for the account's characters to name it (poe.ninja lists a new
    /// character an hour or two late), then it's dropped.</summary>
    internal static readonly TimeSpan StrangerWait = TimeSpan.FromDays(1);
    public ParserState State { get; } = state;
    HashSet<string>? _own;
    int _namesChecked = -1;   // the version of the known names the strangers were last checked against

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
            var e = new LogEvent(name, "level", at, m.Groups[3].Value, m.Groups[2].Value, int.Parse(m.Groups[3].Value));
            if (!IsOwn(name, knownNames)) { Stranger(e); return events; }
            Identify(name, events);
            events.Add(e);
        }
        else if ((m = Death().Match(body)).Success)
        {
            var name = m.Groups[1].Value;
            var e = new LogEvent(name, "death", at, State.AreaCode ?? "", State.AreaName, 0);
            if (!IsOwn(name, knownNames)) { Stranger(e); return events; }
            Identify(name, events);
            events.Add(e);
        }
        else if ((m = Passive().Match(body)).Success)
        {
            var id = m.Groups[2].Value;
            if (id.StartsWith("Atlas", StringComparison.Ordinal) || id.StartsWith("Brequel", StringComparison.Ordinal)) return events;
            Add(events, new LogEvent("", "passive", at, id, m.Groups[3].Value, m.Groups[1].Value == "allocated" ? 1 : 0));
        }
        else if (LoggedOut().IsMatch(body))
        {
            // Back at the login: the next character may be another one. Its zones are the last one's until the log
            // names it (CloseZone); the rest waits.
            CloseZone(events);
            State.Last = State.Current ?? State.Last;
            State.Current = null;
            State.Waiting.Clear();
        }
        return events;
    }

    /// <summary>When the game is quiet: the area entered a while ago is sent with the character playing, or the last one
    /// played (towns and hideouts never name it), so a first in a town shows up without waiting for the next area.</summary>
    public List<LogEvent> FlushQuiet(DateTime nowUtc)
    {
        var events = new List<LogEvent>();
        if (State.Zone is { } zone && (State.Current ?? State.Last) is not null
            && DateTime.TryParse(zone.At, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at)
            && nowUtc - at > TimeSpan.FromSeconds(20))
            CloseZone(events);
        return events;
    }

    /// <summary>
    /// The strangers' events whose names the account's characters now name (a new character poe.ninja listed late),
    /// oldest first; the ones older than <see cref="StrangerWait"/> are dropped. The names are read again only when
    /// <paramref name="namesVersion"/> changed (a sync saved new ones), so a party member's level-up costs nothing while
    /// it waits.
    /// </summary>
    public List<LogEvent> ReleaseKnown(Func<IEnumerable<string>> knownNames, int namesVersion, DateTime nowUtc)
    {
        var events = new List<LogEvent>();
        if (State.Strangers.Count == 0) return events;
        var oldest = (nowUtc - StrangerWait).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        var expired = State.Strangers.RemoveAll(e => string.CompareOrdinal(e.At, oldest) < 0);
        if (namesVersion == _namesChecked && expired == 0) return events;
        _namesChecked = namesVersion;
        _own = [.. State.OwnNames, .. knownNames()];
        foreach (var n in _own) if (!State.OwnNames.Contains(n)) State.OwnNames.Add(n);
        var known = State.Strangers.Where(e => _own.Contains(e.Character)).ToList();
        if (known.Count == 0) return events;
        State.Strangers.RemoveAll(known.Contains);
        // Their character played while the log named nobody: the events that waited are its (the newest one's).
        if (State.Current is null) Identify(known[^1].Character, events);
        events.AddRange(known);
        return events;
    }

    void Stranger(LogEvent e)
    {
        if (State.Strangers.Count < MaxStrangers) State.Strangers.Add(e);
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
        State.Last = name;
        if (State.Waiting.Count == 0) return;
        events.AddRange(State.Waiting.Select(e => e with { Character = name }));
        State.Waiting.Clear();
    }

    void Add(List<LogEvent> events, LogEvent e)
    {
        if (State.Current is { } current) events.Add(e with { Character = current });
        else if (State.Waiting.Count < MaxWaiting) State.Waiting.Add(e);
    }

    /// <summary>Sends the pending area with the character the log named for it, or else the one playing, or else the one
    /// played before the login (<see cref="ParserState.Last"/>): a zone never waits for a level-up, so its first is
    /// announced while it is news.</summary>
    void CloseZone(List<LogEvent> events)
    {
        if (State.Zone is not { } zone) return;
        State.Zone = null;
        var e = new LogEvent("", "zone", zone.At, zone.Code, zone.Name, zone.Level, zone.Seed);
        if ((zone.Character ?? State.Current ?? State.Last) is { } name) events.Add(e with { Character = name });
        else Add(events, e);
    }

    /// <summary>The line's local time ("2026/06/17 17:46:38 ..."), as UTC; null when the line doesn't start with one.</summary>
    internal static DateTime? LineTimeUtc(string line) =>
        line.Length >= 19 && DateTime.TryParseExact(line.AsSpan(0, 19), "yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var local)
            ? local.ToUniversalTime() : null;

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
