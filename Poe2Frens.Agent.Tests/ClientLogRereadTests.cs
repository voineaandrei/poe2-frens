using System.Globalization;
using System.Text;
using Poe2Frens.Agent;

namespace Poe2Frens.Agent.Tests;

/// <summary>Reading Client.txt again from a time, when the server asks (the admin's resend-log).</summary>
public sealed class ClientLogRereadTests : IDisposable
{
    const string Me = "Mira_Storm";
    static readonly DateTime Start = new(2026, 12, 11, 12, 0, 0, DateTimeKind.Local);
    readonly string _file = Path.Combine(Path.GetTempPath(), $"poe2frens-reread-{Guid.NewGuid():N}.txt");

    public void Dispose() => File.Delete(_file);

    static string Line(DateTime at, string body) =>
        $"{at.ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture)} 29423750 2caa233f [INFO Client 29312] {body}";

    /// <summary>A day of filler lines, one a minute (about 100 KB a day, so the search really jumps), with a level-up
    /// at the given minutes.</summary>
    void Write(int days, params (int Minute, int Level)[] levels)
    {
        var text = new StringBuilder();
        text.Append("2026/12/11 11:59:00 ***** LOG FILE OPENING *****\r\n");
        var ups = levels.ToDictionary(l => l.Minute, l => l.Level);
        for (var minute = 0; minute < days * 24 * 60; minute++)
        {
            var at = Start.AddMinutes(minute);
            text.Append(Line(at, "[SHADER] Delay: OFF, some filler so the file has a realistic size")).Append("\r\n");
            if (ups.TryGetValue(minute, out var level)) text.Append(Line(at, $": {Me} (Ranger) is now level {level}")).Append("\r\n");
        }
        File.WriteAllText(_file, text.ToString());
    }

    [Fact]
    public void FindTime_FindsTheFirstLineAtOrAfterTheTime()
    {
        Write(days: 3);
        using var file = File.OpenRead(_file);
        Assert.True(file.Length > 300_000);

        foreach (var minute in new[] { 0, 1, 777, 2000, 3 * 24 * 60 - 1 })
        {
            var at = ClientLog.FindTime(file, Start.AddMinutes(minute).ToUniversalTime());
            var line = ReadLine(at);
            Assert.StartsWith(Start.AddMinutes(minute).ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture), line);
        }
        Assert.Equal(0, ClientLog.FindTime(file, Start.AddDays(-5).ToUniversalTime()));
        Assert.Equal(file.Length, ClientLog.FindTime(file, Start.AddDays(5).ToUniversalTime()));
    }

    [Fact]
    public void ReadSince_SendsOnlyWhatCameAfter_WithTheNamesKnownNow()
    {
        Write(days: 2, (100, 2), (900, 3), (1500, 4));

        var events = ClientLog.ReadSince(_file, Start.AddMinutes(900).ToUniversalTime(), [Me]);

        Assert.Equal([3, 4], events.Where(e => e.Type == "level").Select(e => e.Number));
        Assert.All(events, e => Assert.Equal(Me, e.Character));
    }

    [Fact]
    public void ReadSince_WithoutTheName_SendsNoLevelUps()
    {
        Write(days: 1, (100, 2));

        Assert.Empty(ClientLog.ReadSince(_file, Start.ToUniversalTime(), []));
    }

    string ReadLine(long at)
    {
        var bytes = File.ReadAllBytes(_file);
        var end = Array.IndexOf(bytes, (byte)'\n', (int)at);
        return Encoding.UTF8.GetString(bytes, (int)at, (end < 0 ? bytes.Length : end) - (int)at).TrimEnd('\r');
    }
}
