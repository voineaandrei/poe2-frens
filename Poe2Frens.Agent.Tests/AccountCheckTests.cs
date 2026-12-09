using System.Text.Json.Nodes;
using Poe2Frens.Agent;

namespace Poe2Frens.Agent.Tests;

/// <summary>The setup window checks a new PoE account with poe.ninja (through the server) before saving it.</summary>
public sealed class AccountCheckTests
{
    [Fact]
    public void ReadAccountCheck_ListsTheCharacters()
    {
        var check = CharacterSync.ReadAccountCheck(JsonNode.Parse("""
            { "account": "Ed#1234", "takenBy": null,
              "characters": [ { "name": "Witchy", "level": 92, "league": "Standard", "className": "Witch" },
                              { "name": "Fresh", "level": 0, "league": "" }, { "level": 3 } ] }
            """));
        Assert.Null(check.TakenBy);
        Assert.Equal(["Witchy (lvl 92, Standard)", "Fresh"], check.Characters);
    }

    [Fact]
    public void ReadAccountCheck_EmptyList_IsUnknownToPoeNinja_NullIsNoAnswer()
    {
        Assert.Empty(CharacterSync.ReadAccountCheck(JsonNode.Parse("""{ "characters": [] }"""))!.Characters!);
        Assert.Null(CharacterSync.ReadAccountCheck(JsonNode.Parse("""{ "characters": null }""")).Characters);
        Assert.Null(CharacterSync.ReadAccountCheck(null).Characters);
    }

    [Fact]
    public void ReadAccountCheck_SaysWhoseItIs()
    {
        var check = CharacterSync.ReadAccountCheck(JsonNode.Parse("""{ "takenBy": "Mircea", "characters": [] }"""));
        Assert.Equal("Mircea", check.TakenBy);
    }

    [Fact]
    public void FoundText_ShowsThreeThenCounts()
    {
        Assert.Equal("poe.ninja has 1 character for Ed#1234: A.", CharacterSync.FoundText("Ed#1234", ["A"]));
        Assert.Equal("poe.ninja has 5 characters for Ed#1234: A, B, C and 2 more.",
            CharacterSync.FoundText("Ed#1234", ["A", "B", "C", "D", "E"]));
    }

    [Fact]
    public void ProfileUrl_EscapesTheHash() =>
        Assert.Equal("https://www.pathofexile.com/account/view-profile/Name%231234", SetupForm.ProfileUrl("Name#1234"));
}
