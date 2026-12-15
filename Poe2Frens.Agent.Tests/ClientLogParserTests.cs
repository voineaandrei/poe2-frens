using System.Globalization;
using Poe2Frens.Agent;

namespace Poe2Frens.Agent.Tests;

/// <summary>
/// The game log parser (ClientLog.cs): what it sends and, above all, what it must never send.
/// Lines are shaped like the real Client.txt; the names are made up.
/// </summary>
public class ClientLogParserTests
{
    const string Me = "Mira_Storm";
    const string Alt = "Mira_Alt";
    static readonly DateTime Start = new(2026, 6, 17, 17, 46, 0, DateTimeKind.Local);

    readonly ClientLogParser _parser = new(new ParserState());
    readonly List<LogEvent> _events = [];
    int _second;

    /// <summary>One line, one second after the previous one.</summary>
    void Feed(string body, string level = "INFO")
    {
        var time = Start.AddSeconds(_second++).ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture);
        _events.AddRange(_parser.Feed($"{time} 29423750 2caa233f [{level} Client 29312] {body}", () => [Me, Alt]));
    }

    static string Utc(int second) =>
        Start.AddSeconds(second).ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    void EnterZone(string code, int level, string? name, string? character)
    {
        Feed($"Generating level {level} area \"{code}\" with seed 12345", "DEBUG");
        Feed("[SCENE] Set Source [(null)]");
        if (name is not null) Feed($"[SCENE] Set Source [{name}]");
        if (character is not null) Feed($"Character {character} has unknown build of path: None");
    }

    [Fact]
    public void LevelUpOfOwnCharacter_IsSentWithClassAndUtcTime()
    {
        Feed($": {Me} (Sorceress) is now level 12");

        var e = Assert.Single(_events);
        Assert.Equal(new LogEvent(Me, "level", Utc(0), "12", "Sorceress", 12), e);
    }

    [Fact]
    public void ANewCharactersLevelUps_WaitUntilASyncNamesIt()
    {
        // A new league: poe.ninja lists the character an hour or two late, and the log never says it's ours.
        EnterZone("G1_1", 1, "The Riverbank", character: null);
        Feed(": Mira_New (Ranger) is now level 2");
        Feed(": Mira_New has been slain.");
        Feed(": Mira_New (Ranger) is now level 3");
        Assert.Empty(_events);
        Assert.Empty(_parser.ReleaseKnown(() => [Me, Alt], 1, Start.ToUniversalTime()));   // the sync doesn't name it yet

        var released = _parser.ReleaseKnown(() => [Me, Alt, "Mira_New"], 2, Start.ToUniversalTime());

        Assert.Equal(["level", "death", "level"], released.Select(e => e.Type));
        Assert.All(released, e => Assert.Equal("Mira_New", e.Character));
        Assert.Equal(new LogEvent("Mira_New", "level", Utc(3), "2", "Ranger", 2), released[0]);
        Assert.Equal("G1_1", released[1].Value);   // the death keeps its zone
        Assert.Empty(_parser.State.Strangers);
        // Now the log knows who plays: the zone it entered goes out with the character too.
        var zone = Assert.Single(_parser.FlushQuiet(Start.ToUniversalTime().AddMinutes(1)));
        Assert.Equal(("zone", "G1_1", "Mira_New"), (zone.Type, zone.Value, zone.Character));
    }

    [Fact]
    public void AStrangersLevelUps_NeverLeave_AndAreDroppedAfterADay()
    {
        Feed(": Stranger (Monk) is now level 50");
        var names = 0;
        IEnumerable<string> Known() { names++; return [Me, Alt]; }

        Assert.Empty(_parser.ReleaseKnown(Known, 1, Start.ToUniversalTime()));
        Assert.Empty(_parser.ReleaseKnown(Known, 1, Start.ToUniversalTime()));   // same names: not read again
        Assert.Equal(1, names);
        Assert.Single(_parser.State.Strangers);

        Assert.Empty(_parser.ReleaseKnown(Known, 1, Start.ToUniversalTime() + ClientLogParser.StrangerWait + TimeSpan.FromMinutes(1)));
        Assert.Empty(_parser.State.Strangers);
        Assert.Empty(_events);
    }

    [Fact]
    public void OtherPlayers_AreNeverSent()
    {
        Feed(": Stranger (Monk) is now level 50");
        Feed(": Stranger has been slain.");
        Feed("Stranger has joined the area.");

        Assert.Empty(_events);
    }

    [Theory]
    [InlineData("#Stranger: : Mira_Storm (Sorceress) is now level 99")]
    [InlineData("@From Stranger: Mira_Storm has been slain.")]
    [InlineData("$Stranger: Successfully allocated passive skill id: spells18, name: Spell Damage")]
    [InlineData("&Guildie: Character Mira_Storm has unknown build of path: None")]
    [InlineData("%Party: hi")]
    public void ChatLines_NeverProduceEvents(string chat)
    {
        Feed($"Character {Me} has unknown build of path: None");
        Feed(chat);

        Assert.Empty(_events);
        Assert.Equal(Me, _parser.State.Current);
    }

    [Fact]
    public void Zone_GetsItsNameLevelAndCharacter()
    {
        EnterZone("MapVaalCity", 80, "Vaal City", Me);

        var e = Assert.Single(_events);
        Assert.Equal(new LogEvent(Me, "zone", Utc(0), "MapVaalCity", "Vaal City", 80, "12345"), e);   // the seed tells maps apart
    }

    [Fact]
    public void Zone_WaitsForItsNameWhenTheCharacterComesFirst()
    {
        Feed("Generating level 81 area \"Abyss_Depths1\" with seed 1", "DEBUG");
        Feed($"Character {Me} has unknown build of path: None");
        Assert.Empty(_events);

        Feed("[SCENE] Set Source [Abyssal Depths]");
        Assert.Equal("Abyssal Depths", Assert.Single(_events).Extra);
    }

    [Fact]
    public void TownWithoutCharacterLine_IsSentAtTheNextAreaWithTheCurrentCharacter()
    {
        EnterZone("G1_4", 4, "The Grelwood", Me);
        _events.Clear();

        EnterZone("G1_town", 15, "Clearfell Encampment", null);
        Assert.Empty(_events);

        EnterZone("G1_5", 5, "The Red Vale", Me);
        Assert.Equal(["G1_town", "G1_5"], _events.Select(e => e.Value));
        Assert.All(_events, e => Assert.Equal(Me, e.Character));
    }

    [Fact]
    public void QuietTown_IsSentAfterTwentySeconds()
    {
        EnterZone("G1_4", 4, "The Grelwood", Me);
        _events.Clear();
        EnterZone("G1_town", 15, "Clearfell Encampment", null);
        var entered = Start.AddSeconds(_second - 3).ToUniversalTime();

        Assert.Empty(_parser.FlushQuiet(entered.AddSeconds(10)));
        var e = Assert.Single(_parser.FlushQuiet(entered.AddSeconds(25)));
        Assert.Equal(("G1_town", Me), (e.Value, e.Character));
    }

    [Fact]
    public void AfterLogin_ZonesAreTheLastCharactersAtOnce_OtherEventsWaitForTheCharacterToBeNamed()
    {
        EnterZone("G1_4", 4, "The Grelwood", Alt);
        Feed("Async connecting to login.example.com:6112");
        _events.Clear();

        // Logged in again: the log names nobody until a level-up or a death (hours, at a high level). The zones are the
        // last character's, so their firsts go out now; a passive waits (it would land on another character's tree).
        EnterZone("HideoutCanal", 65, "Canal Hideout", null);
        EnterZone("MapLostTowers", 79, "Lost Towers", null);
        Feed("Successfully allocated passive skill id: projectiles15, name: Projectile Damage");
        Assert.Equal([("HideoutCanal", Alt)], _events.Select(e => (e.Value, e.Character)));
        Assert.Equal(("MapLostTowers", Alt), (_parser.FlushQuiet(DateTime.UtcNow).Single() is var z ? (z.Value, z.Character) : default));

        // It was another character: from its level-up on, everything is its, the passive that waited too.
        _events.Clear();
        Feed($": {Me} (Sorceress) is now level 80");
        EnterZone("MapBurialBog", 80, "Burial Bog", null);
        Feed("Generating level 80 area \"MapWetlands\" with seed 1", "DEBUG");
        Assert.Equal([("projectiles15", Me), ("80", Me), ("MapBurialBog", Me)], _events.Select(e => (e.Value, e.Character)));
    }

    [Fact]
    public void BeforeAnyCharacterIsKnown_ZonesWait()
    {
        EnterZone("HideoutCanal", 65, "Canal Hideout", null);
        EnterZone("MapLostTowers", 79, "Lost Towers", null);
        Assert.Empty(_events);
        Assert.Empty(_parser.FlushQuiet(DateTime.UtcNow));

        Feed($": {Me} (Sorceress) is now level 80");
        Assert.Equal(["HideoutCanal", "80"], _events.Select(e => e.Value));
        Assert.All(_events, e => Assert.Equal(Me, e.Character));
    }

    [Fact]
    public void ADisconnect_DropsTheEventsThatWereWaiting()
    {
        Feed("Async connecting to login.example.com:6112");
        Feed("Successfully allocated passive skill id: spells18, name: Spell Damage");
        Feed("Abnormal disconnect: An unexpected disconnection occurred.");
        Feed($": {Me} (Sorceress) is now level 30");

        Assert.Equal("level", Assert.Single(_events).Type);
    }

    [Fact]
    public void Passives_AllocatedAndRemoved_AtlasSkipped()
    {
        Feed($"Character {Me} has unknown build of path: None");
        Feed("Successfully allocated passive skill id: spells18, name: Spell Damage");
        Feed("Successfully unallocated passive skill id: spells18, name: Spell Damage");
        Feed("Successfully allocated passive skill id: AtlasDeliriumNotable10, name: Dream Nightmares");
        Feed("Successfully allocated passive skill id: BrequelFruit3, name: Something");

        Assert.Equal([("spells18", 1), ("spells18", 0)], _events.Select(e => (e.Value, e.Number)));
    }

    [Fact]
    public void Death_CarriesTheZone()
    {
        EnterZone("G1_8", 8, "Mausoleum of the Praetor", Me);
        _events.Clear();
        Feed($": {Me} has been slain.");

        var e = Assert.Single(_events);
        Assert.Equal(("death", "G1_8", "Mausoleum of the Praetor"), (e.Type, e.Value, e.Extra));
    }

    [Fact]
    public void ACharacterNamedByTheLog_CountsAsOwnEvenIfNotSyncedYet()
    {
        Feed("Character Brand_New has unknown build of path: None");
        Feed(": Brand_New (Monk) is now level 2");

        Assert.Equal("Brand_New", Assert.Single(_events).Character);
        Assert.Contains("Brand_New", _parser.State.OwnNames);
    }

    [Fact]
    public void State_SurvivesARestartInTheMiddleOfAZone()
    {
        Feed("Generating level 81 area \"MapAugury\" with seed 1", "DEBUG");
        var saved = _parser.State.Clone();

        var restarted = new ClientLogParser(saved);
        var line = Start.AddSeconds(5).ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture);
        restarted.Feed($"{line} 1 a [INFO Client 1] [SCENE] Set Source [Augury]", () => []);
        var events = restarted.Feed($"{line} 1 a [INFO Client 1] Character {Me} has unknown build of path: None", () => []);

        Assert.Equal(("MapAugury", "Augury", Me), (events[0].Value, events[0].Extra, events[0].Character));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a log line at all")]
    [InlineData("2026/13/45 99:99:99 1 a [INFO Client 1] : Mira_Storm (Sorceress) is now level 3")]
    [InlineData("2026/06/17 17:46:38 no closing bracket")]
    public void BrokenLines_AreIgnored(string line)
    {
        Assert.Empty(_parser.Feed(line, () => [Me]));
    }

    [Fact]
    public void OnlyFreshLines_AreNews()
    {
        // The history (an old "game started" or level-up) must not start a sync; a line from just now does.
        string At(DateTime t) => $"{t:yyyy/MM/dd HH:mm:ss} 1 aa [INFO Client 1] ***** LOG FILE OPENING *****";
        Assert.True(ClientLog.IsFresh(At(DateTime.Now)));
        Assert.True(ClientLog.IsFresh(At(DateTime.Now.AddMinutes(-4))));
        Assert.False(ClientLog.IsFresh(At(DateTime.Now.AddMinutes(-10))));
        Assert.False(ClientLog.IsFresh(At(new DateTime(2024, 12, 24, 10, 0, 0))));
        Assert.False(ClientLog.IsFresh("***** LOG FILE OPENING *****"));
    }
}
