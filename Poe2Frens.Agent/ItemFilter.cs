using System.Text;
using System.Text.RegularExpressions;

namespace Poe2Frens.Agent;

/// <summary>An item the group counts when it drops, e.g. "Divine Orb" of class "Stackable Currency".</summary>
sealed record FilterItem(string Name, string Class)
{
    /// <summary>The part of its sound file's name: "Divine Orb" → "divine_orb" (poe2frens_divine_orb.wav).</summary>
    public string Key { get; } = MakeKey(Name);

    /// <summary>The tier in a waystone's name ("Waystone (Tier 15)" → 15); 0 for any other item, as in the game.</summary>
    public int WaystoneTier { get; } = NumberIn(Name, @"^Waystone \(Tier (\d+)\)$");

    /// <summary>The level in an uncut gem's name ("Uncut Skill Gem (Level 19)" → 19); 0 for any other item. Filters
    /// tell uncut gems apart by it (<c>GemLevel 19</c>), as the base type they name has no level ("Uncut Skill Gem").</summary>
    public int GemLevel { get; } = NumberIn(Name, @"^Uncut \w+ Gem \(Level (\d+)\)$");

    /// <summary>A waystone drops Normal, Magic or Rare, with mods (corrupted too): unlike currency, only its base type,
    /// class, size and tier are known before the drop.</summary>
    public bool IsWaystone => Class.Equals("Waystones", StringComparison.OrdinalIgnoreCase);

    static int NumberIn(string name, string pattern) =>
        Regex.Match(name, pattern, RegexOptions.IgnoreCase) is { Success: true } m ? int.Parse(m.Groups[1].Value) : 0;

    static string MakeKey(string name)
    {
        var key = new StringBuilder();
        foreach (var c in name.ToLowerInvariant())
            key.Append(char.IsAsciiLetterOrDigit(c) ? c : '_');
        return key.ToString().Trim('_');
    }
}

/// <summary>The sound a block plays: a built-in one (PlayAlertSound 6), a file (CustomAlertSound "x.wav"), or none.</summary>
sealed record FilterSound(string? BuiltIn, string? File, string? Volume)
{
    public static readonly FilterSound None = new(null, null, null);
    public bool IsNone => BuiltIn is null && File is null;
}

/// <summary>A sound file the copy plays for an item, and what must be in it (a copy of <see cref="Source"/>).</summary>
sealed record FilterSoundFile(string FileName, FilterItem Item, FilterSound Source);

/// <summary>The agent's copy of a filter ("(Frens)_Endgame Mapping.filter"): its text, the sound files it plays, and
/// what couldn't be done.</summary>
sealed record FilterCopy(string Text, IReadOnlyList<FilterSoundFile> Sounds, IReadOnlyList<string> Problems);

/// <summary>
/// A PoE2 item filter, read into blocks, and what it does with one item. Used to make the agent's copy of the
/// player's filter: the game opens a CustomAlertSound file every time it plays it, so when each counted item plays a
/// file of its own (with the same sound in it), the agent can tell which item dropped.
/// <para>
/// For each counted item the copy gets, at the very top, one block with the look and the sound the original gives
/// that item, but the sound comes from the item's own file. When the original treats the item differently depending
/// on things known only at the drop (stack size, area level), one block can't say it all; then each block that may
/// catch the item gets a twin right above it: the same conditions and look, only for that item, with its own file.
/// Either way the player sees and hears exactly what the original filter does, with one exception: the game plays no
/// sound for a hidden item, so where the original hides a counted item, the copy shows it small and plain, with a
/// quiet sound (<see cref="PlainBlock"/>).
/// </para>
/// </summary>
sealed class ItemFilter
{
    public sealed record Rule(string Keyword, string Op, IReadOnlyList<string> Values, int Line);

    public sealed record Block(int Start, int End, string Visibility, IReadOnlyList<Rule> Conditions, IReadOnlyList<Rule> Actions, bool Continue);

    /// <summary>What the filter ends up doing with an item: shown or hidden, and the look and sound actions in effect.</summary>
    public sealed record Outcome(string Visibility, IReadOnlyList<Rule> Actions, string Key);

    enum Match { No, Maybe, Yes }

    // Everything else in a block is a condition.
    static readonly HashSet<string> ActionKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "SetFontSize", "SetTextColor", "SetBorderColor", "SetBackgroundColor", "PlayEffect", "MinimapIcon",
        "PlayAlertSound", "PlayAlertSoundPositional", "CustomAlertSound", "CustomAlertSoundOptional",
        "DisableDropSound", "EnableDropSound", "DisableDropSoundIfAlertSound", "EnableDropSoundIfAlertSound", "Continue",
    };

    static readonly string[] Visibilities = ["Show", "Hide", "Minimal"];

    /// <summary>More possible paths than this for one item: give up on the single top block and use twins.</summary>
    const int MaxPaths = 64;

    public string[] Lines { get; }
    public IReadOnlyList<Block> Blocks { get; }
    readonly string _newLine;

    ItemFilter(string[] lines, List<Block> blocks, string newLine)
    {
        Lines = lines;
        Blocks = blocks;
        _newLine = newLine;
    }

    public static ItemFilter Parse(string text)
    {
        var newLine = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var starts = new List<int>();
        for (var i = 0; i < lines.Length; i++)
            if (Tokenize(lines[i]) is { } t && Visibilities.Contains(t.Keyword, StringComparer.OrdinalIgnoreCase)) starts.Add(i);

        var blocks = new List<Block>();
        for (var b = 0; b < starts.Count; b++)
        {
            int start = starts[b], end = b + 1 < starts.Count ? starts[b + 1] : lines.Length;
            var visibility = Visibilities.First(v => v.Equals(Tokenize(lines[start])!.Keyword, StringComparison.OrdinalIgnoreCase));
            List<Rule> conditions = [], actions = [];
            var proceed = false;
            for (var i = start + 1; i < end; i++)
            {
                if (Tokenize(lines[i]) is not { } t) continue;
                var rule = new Rule(t.Keyword, t.Op, t.Values, i);
                if (t.Keyword.Equals("Continue", StringComparison.OrdinalIgnoreCase)) proceed = true;
                else if (ActionKeywords.Contains(t.Keyword)) actions.Add(rule);
                else conditions.Add(rule);
            }
            blocks.Add(new Block(start, end, visibility, conditions, actions, proceed));
        }
        return new ItemFilter(lines, blocks, newLine);
    }

    // ---------- What the filter does with an item ----------

    /// <summary>
    /// Every way the filter may end up treating the item, found by walking the blocks in order. A block whose
    /// conditions can't be known before the drop (stack size, area level...) is followed both ways. Null when there
    /// are too many paths to follow.
    /// </summary>
    public IReadOnlyList<Outcome>? Outcomes(FilterItem item)
    {
        var active = new List<Path> { new("Show", []) };   // no block at all: the game shows it, plainly
        var done = new Dictionary<string, Outcome>();
        foreach (var block in Blocks)
        {
            if (active.Count == 0) break;
            var match = Evaluate(block, item);
            if (match == Match.No) continue;
            var next = new Dictionary<string, Path>();
            foreach (var path in active)
            {
                if (match == Match.Maybe) next.TryAdd(path.Key(this), path);   // the block didn't apply
                var applied = path.Apply(block);
                if (block.Continue) next.TryAdd(applied.Key(this), applied);
                else done.TryAdd(applied.Key(this), applied.ToOutcome(this));
            }
            active = [.. next.Values];
            if (active.Count + done.Count > MaxPaths) return null;
        }
        foreach (var path in active) done.TryAdd(path.Key(this), path.ToOutcome(this));
        return [.. done.Values];
    }

    /// <summary>A way through the filter: the visibility and the actions so far, one per kind (the later one wins).</summary>
    sealed record Path(string Visibility, IReadOnlyList<(string Slot, Rule Rule)> Actions)
    {
        public Path Apply(Block block)
        {
            var actions = Actions.ToList();
            foreach (var rule in block.Actions)
            {
                var slot = SlotOf(rule.Keyword);
                var at = actions.FindIndex(a => a.Slot == slot);
                if (at >= 0) actions[at] = (slot, rule);
                else actions.Add((slot, rule));
            }
            return new Path(block.Visibility, actions);
        }

        public string Key(ItemFilter filter) =>
            Visibility + "|" + string.Join("|", Actions.Select(a => filter.RuleText(a.Rule)));

        public Outcome ToOutcome(ItemFilter filter) => new(Visibility, [.. Actions.Select(a => a.Rule)], Key(filter));
    }

    /// <summary>Actions that replace each other: every alert sound is one kind, the drop sound switches another.</summary>
    static string SlotOf(string keyword) => keyword.ToLowerInvariant() switch
    {
        "playalertsound" or "playalertsoundpositional" or "customalertsound" or "customalertsoundoptional" => "sound",
        "disabledropsound" or "enabledropsound" => "dropsound",
        "disabledropsoundifalertsound" or "enabledropsoundifalertsound" => "dropsoundifalert",
        var other => other,
    };

    static bool IsSound(Rule rule) => SlotOf(rule.Keyword) == "sound";

    static Match Evaluate(Block block, FilterItem item)
    {
        var result = Match.Yes;
        foreach (var condition in block.Conditions)
        {
            var match = Evaluate(condition, item);
            if (match == Match.No) return Match.No;
            if (match == Match.Maybe) result = Match.Maybe;
        }
        return result;
    }

    /// <summary>
    /// One condition for a stackable item: its base type and class are known, it is Normal and 1x1. Only its stack size
    /// and the levels (area, item, drop) are known just at the drop, so they may or may not hold. Everything else is the
    /// plain default of an item with no mods: every True/False property is False (Corrupted, Mirrored, TwiceCorrupted...)
    /// and every number is 0 (Quality, Sockets...), but WaystoneTier and GemLevel, which are in the name. Anything else
    /// may or may not hold. A waystone is the exception: its rarity, mods and the like are known only at the drop.
    /// </summary>
    static Match Evaluate(Rule condition, FilterItem item) => condition.Keyword.ToLowerInvariant() switch
    {
        "basetype" => Text(condition, item.Name),
        "class" => Text(condition, item.Class),
        "width" or "height" => Number(condition, 1, Integer),
        "waystonetier" => Number(condition, item.WaystoneTier, Integer),
        "gemlevel" => Number(condition, item.GemLevel, Integer),
        _ when item.IsWaystone => Match.Maybe,
        "rarity" => Number(condition, 0, RarityValue),
        "stacksize" or "arealevel" or "itemlevel" or "droplevel" => Match.Maybe,
        _ when condition.Values.Count > 0 && condition.Values.All(v => bool.TryParse(v, out _)) => Number(condition, 0, Boolean),
        _ when condition.Values.Count > 0 && condition.Values.All(v => int.TryParse(v, out _)) => Number(condition, 0, Integer),
        _ => Match.Maybe,
    };

    static int? Integer(string value) => int.TryParse(value, out var n) ? n : null;
    static int? Boolean(string value) => bool.TryParse(value, out var b) ? (b ? 1 : 0) : null;

    static Match Text(Rule condition, string actual)
    {
        bool Equal(string v) => actual.Equals(v, StringComparison.OrdinalIgnoreCase);
        bool Contains(string v) => actual.Contains(v, StringComparison.OrdinalIgnoreCase);
        var yes = condition.Op switch
        {
            "==" => condition.Values.Any(Equal),
            "!=" or "!==" => !condition.Values.Any(Equal),
            "!" => !condition.Values.Any(Contains),
            "" or "=" => condition.Values.Any(Contains),
            _ => (bool?)null,
        };
        return yes is null ? Match.Maybe : yes.Value ? Match.Yes : Match.No;
    }

    static Match Number(Rule condition, int actual, Func<string, int?> parse)
    {
        var values = condition.Values.Select(parse).ToList();
        if (values.Count == 0 || values.Any(v => v is null)) return Match.Maybe;
        var first = values[0]!.Value;
        bool? yes = condition.Op switch
        {
            "" or "=" or "==" => values.Contains(actual),
            "!=" or "!" or "!==" => !values.Contains(actual),
            "<" => actual < first,
            "<=" => actual <= first,
            ">" => actual > first,
            ">=" => actual >= first,
            _ => null,
        };
        return yes is null ? Match.Maybe : yes.Value ? Match.Yes : Match.No;
    }

    static int? RarityValue(string value) => value.ToLowerInvariant() switch
    {
        "normal" => 0,
        "magic" => 1,
        "rare" => 2,
        "unique" => 3,
        _ => null,
    };

    // ---------- The copy ----------

    /// <summary>
    /// The copy: <paramref name="header"/> (comment lines), a top block for each item the original treats
    /// one way, then the original with twins above the blocks of the items it treats several ways.
    /// </summary>
    public FilterCopy MakeCopy(IReadOnlyList<FilterItem> items, IEnumerable<string> header)
    {
        var sounds = new List<FilterSoundFile>();
        var problems = new List<string>();
        var top = new List<string>();
        var twins = new Dictionary<int, List<string>>();   // block start line → twins to put above it

        string FileFor(FilterItem item, FilterSound sound)
        {
            var own = sounds.Where(s => s.Item == item).ToList();
            if (own.FirstOrDefault(s => s.Source == sound) is { } known) return known.FileName;
            var name = own.Count == 0 ? $"poe2frens_{item.Key}.wav" : $"poe2frens_{item.Key}.{own.Count + 1}.wav";
            sounds.Add(new FilterSoundFile(name, item, sound));
            return name;
        }

        foreach (var item in items)
        {
            var outcomes = Outcomes(item);
            if (outcomes is { Count: 1 } && outcomes[0] is var only)
            {
                if (IsHide(only.Visibility))
                {
                    top.AddRange(PlainBlock(item, [], FileFor(item, QuietSound), proceed: false));
                    continue;
                }
                if (SoundOf(only.Actions.FirstOrDefault(IsSound)) is { } sound && UnsupportedSound(sound) is { } why)
                {
                    problems.Add($"{item.Name}: {why}");
                    continue;
                }
                top.AddRange(TopBlock(item, only, FileFor(item, SoundOf(only.Actions.FirstOrDefault(IsSound)))));
                continue;
            }

            // Several outcomes (or too many to follow): a twin above each block that may catch the item, up to the
            // first one that surely does.
            var catching = new List<Block>();
            foreach (var block in Blocks)
            {
                var match = Evaluate(block, item);
                if (match == Match.No) continue;
                catching.Add(block);
                if (match == Match.Yes && !block.Continue) break;
            }
            // A hiding block's own sound never plays (the copy shows the item plainly, with a quiet sound), so it doesn't matter.
            var unsupported = catching.Where(b => !IsHide(b.Visibility)).SelectMany(b => b.Actions.Where(IsSound))
                .Select(r => UnsupportedSound(SoundOf(r))).FirstOrDefault(w => w is not null);
            if (unsupported is not null)
            {
                problems.Add($"{item.Name}: {unsupported}");
                continue;
            }
            var soundBefore = false;   // a Continue block above may have set a sound already: then no silence
            foreach (var block in catching)
            {
                if (!twins.TryGetValue(block.Start, out var list)) twins[block.Start] = list = [];
                if (IsHide(block.Visibility))
                {
                    // Its quiet sound also replaces a sound a Continue block above may have set.
                    list.AddRange(PlainBlock(item, block.Conditions.Where(c => !c.Keyword.Equals("BaseType", StringComparison.OrdinalIgnoreCase)),
                        FileFor(item, QuietSound), block.Continue));
                    continue;
                }
                var hasSound = block.Actions.Any(IsSound);
                var silent = !hasSound && !soundBefore && !block.Continue
                    ? FileFor(item, FilterSound.None)
                    : null;
                list.AddRange(Twin(item, block, rule => FileFor(item, SoundOf(rule)), silent));
                soundBefore |= hasSound && block.Continue;   // a block that ends the way passes nothing on
            }
        }

        var text = new StringBuilder();
        void Line(string line) => text.Append(line).Append(_newLine);
        foreach (var line in header) Line(line);
        Line("");
        foreach (var line in top) Line(line);
        for (var i = 0; i < Lines.Length; i++)
        {
            if (twins.TryGetValue(i, out var list)) foreach (var line in list) Line(line);
            if (i < Lines.Length - 1 || Lines[i].Length > 0) Line(Lines[i]);
        }
        return new FilterCopy(text.ToString(), sounds, problems);
    }

    /// <summary>The item's block at the top of the copy: its look as the original gives it, its sound from its file.
    /// An item the original plays no sound for gets a silent file, so the game still opens a file at its drop.</summary>
    IEnumerable<string> TopBlock(FilterItem item, Outcome outcome, string file)
    {
        yield return $"{outcome.Visibility} # PoE2 Frens: {item.Name}";
        yield return $"\tBaseType == \"{item.Name}\"";
        var sound = outcome.Actions.FirstOrDefault(IsSound);
        foreach (var action in outcome.Actions)
            yield return "\t" + (action == sound ? SoundLine(file, SoundOf(action).Volume) : RuleText(action));
        if (sound is null) yield return "\t" + SoundLine(file, null);
        yield return "";
    }

    /// <summary>A copy of <paramref name="block"/> only for the item: its base type instead of the original's list,
    /// its own sound files instead of the original sounds; everything else as it was (Continue too). A block that ends
    /// the item's way with no sound at all plays <paramref name="silentFile"/>, so the game still opens a file.</summary>
    IEnumerable<string> Twin(FilterItem item, Block block, Func<Rule, string> file, string? silentFile)
    {
        yield return $"{block.Visibility} # PoE2 Frens: {item.Name} (as the block below)";
        yield return $"\tBaseType == \"{item.Name}\"";
        foreach (var rule in block.Conditions.Concat(block.Actions).OrderBy(r => r.Line))
        {
            if (rule.Keyword.Equals("BaseType", StringComparison.OrdinalIgnoreCase)) continue;
            yield return "\t" + (IsSound(rule) ? SoundLine(file(rule), SoundOf(rule).Volume) : RuleText(rule));
        }
        if (silentFile is not null) yield return "\t" + SoundLine(silentFile, null);
        if (block.Continue) yield return "\tContinue";
        yield return "";
    }

    /// <summary>
    /// What the copy does with a counted item where the original hides it. The game plays no sound at all for a hidden
    /// item (tested in the game), so a hidden drop can't be counted; the copy shows it instead, small and plain, with
    /// no drop sound and a <see cref="QuietSound"/> from its own file. <paramref name="conditions"/> are the hiding
    /// block's own (stack size, area level...), for a twin; none for a top block.
    /// </summary>
    IEnumerable<string> PlainBlock(FilterItem item, IEnumerable<Rule> conditions, string file, bool proceed)
    {
        yield return $"Show # PoE2 Frens: {item.Name} (your filter hides it: shown plainly, so it can be counted)";
        yield return $"\tBaseType == \"{item.Name}\"";
        foreach (var condition in conditions) yield return "\t" + RuleText(condition);
        foreach (var line in PlainLook) yield return "\t" + line;
        yield return "\t" + SoundLine(file, QuietSound.Volume);
        if (proceed) yield return "\tContinue";
        yield return "";
    }

    /// <summary>The sound of an item the original hides: built-in sound 2 at volume 1 (of 300): barely heard, it only has to be opened.</summary>
    static readonly FilterSound QuietSound = new("2", null, "1");

    /// <summary>The look of an item the original hides: small, grey, nothing to notice.</summary>
    static readonly string[] PlainLook =
    [
        "SetFontSize 25",
        "SetTextColor 150 150 150 200",
        "SetBorderColor 80 80 80 200",
        "SetBackgroundColor 0 0 0 150",
        "DisableDropSound True",
    ];

    static bool IsHide(string visibility) => visibility.Equals("Hide", StringComparison.OrdinalIgnoreCase);

    static string SoundLine(string file, string? volume) =>
        $"CustomAlertSound \"{file}\"" + (volume is { Length: > 0 } ? " " + volume : "");

    static FilterSound SoundOf(Rule? rule) => rule?.Keyword.ToLowerInvariant() switch
    {
        "playalertsound" or "playalertsoundpositional" => new FilterSound(rule.Values.ElementAtOrDefault(0), null, rule.Values.ElementAtOrDefault(1)),
        "customalertsound" or "customalertsoundoptional" => new FilterSound(null, rule.Values.ElementAtOrDefault(0), rule.Values.ElementAtOrDefault(1)),
        _ => FilterSound.None,
    };

    /// <summary>Why a sound can't be copied yet, or null. Only the numbered built-in sounds (1 to 16) are on the server.</summary>
    static string? UnsupportedSound(FilterSound sound) =>
        sound.BuiltIn is { } id && !(int.TryParse(id, out var n) && n is >= 1 and <= 16)
            ? $"your filter plays the built-in sound \"{id}\", which the agent can't copy yet."
            : null;

    /// <summary>The rule as written, without its comment.</summary>
    string RuleText(Rule rule) => StripComment(Lines[rule.Line]).Trim();

    // ---------- Reading lines ----------

    sealed record Tokens(string Keyword, string Op, List<string> Values);

    /// <summary>A line's keyword, operator and values; null for empty and comment lines. Values may be quoted.</summary>
    static Tokens? Tokenize(string line)
    {
        var tokens = new List<(string Text, bool Quoted)>();
        var i = 0;
        while (i < line.Length)
        {
            var c = line[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '#') break;
            if (c == '"')
            {
                var close = line.IndexOf('"', i + 1);
                if (close < 0) close = line.Length;
                tokens.Add((line[(i + 1)..close], true));
                i = close + 1;
                continue;
            }
            var end = i;
            while (end < line.Length && !char.IsWhiteSpace(line[end]) && line[end] != '"' && line[end] != '#') end++;
            tokens.Add((line[i..end], false));
            i = end;
        }
        if (tokens.Count == 0) return null;

        var op = "";
        var values = tokens.Skip(1).ToList();
        if (values.Count > 0 && !values[0].Quoted && IsOperator(values[0].Text, out var length))
        {
            op = values[0].Text[..length];
            if (values[0].Text.Length > length) values[0] = (values[0].Text[length..], false);   // ">=65"
            else values.RemoveAt(0);
        }
        return new Tokens(tokens[0].Text, op, [.. values.Select(v => v.Text)]);
    }

    static bool IsOperator(string token, out int length)
    {
        length = 0;
        while (length < token.Length && "<>=!".Contains(token[length])) length++;
        return length > 0;
    }

    static string StripComment(string line)
    {
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '"') quoted = !quoted;
            else if (line[i] == '#' && !quoted) return line[..i];
        }
        return line;
    }
}
