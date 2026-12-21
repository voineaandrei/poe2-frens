namespace Poe2Frens.Agent.Tests;

/// <summary>config.json is edited by hand too: a typo in it never costs the friend their settings.</summary>
public sealed class SettingsFileTests
{
    const string Typo = "{ \"ServerUrl\": \"http://my-server:5080\" \"ApiToken\": \"mine\" }";   // a comma is missing

    [Fact]
    public void AFileWithATypo_IsKept_BeforeTheAgentWritesItsOwn()
    {
        File.WriteAllText(AppPaths.ConfigFile, Typo);
        File.Delete(AppPaths.ConfigUnreadFile);
        var settings = Settings.Load();
        Assert.Equal("", settings.ServerUrl);
        Assert.Equal(Typo, File.ReadAllText(AppPaths.ConfigFile));   // reading it changes nothing

        settings.Save();   // as after the first sync
        Assert.Equal(Typo, File.ReadAllText(AppPaths.ConfigUnreadFile));
        Assert.Contains("\"ServerUrl\": \"\"", File.ReadAllText(AppPaths.ConfigFile));

        // A typo made while the agent runs is kept too; a file read well since isn't.
        File.WriteAllText(AppPaths.ConfigFile, Typo + " ");
        Assert.Null(Settings.TryReload());
        settings.Save();
        Assert.Equal(Typo + " ", File.ReadAllText(AppPaths.ConfigUnreadFile));
        settings.FriendName = "Ed";
        settings.Save();
        Assert.Equal(Typo + " ", File.ReadAllText(AppPaths.ConfigUnreadFile));
    }
}
