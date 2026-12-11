namespace Poe2Frens.Agent.Tests;

/// <summary>The game loading the filter copy (every sound opened at once) leaves drops.json unsent; real drops,
/// packs of them included, don't.</summary>
public sealed class FilterLoadTests
{
    static readonly DateTime T0 = new(2026, 12, 10, 17, 18, 54, 538, DateTimeKind.Utc);
    static readonly DateTime Later = T0.AddMinutes(1);   // "now": everything has settled

    // The 23 counted items of 2026-12-10.
    static readonly string[] Items =
    [
        "Divine Orb", "Orb of Annulment", "Vaal Orb", "Perfect Exalted Orb", "Exalted Orb", "Chaos Orb", "Perfect Regal Orb",
        "Orb of Alchemy", "Orb of Chance", "Perfect Orb of Augmentation", "Perfect Orb of Transmutation", "Perfect Jeweller's Orb",
        "Greater Jeweller's Orb", "Gemcutter's Prism", "Glassblower's Bauble", "Waystone (Tier 15)", "Uncut Spirit Gem (Level 19)",
        "Uncut Skill Gem (Level 19)", "Lesser Jeweller's Orb", "Regal Orb", "Orb of Augmentation", "Orb of Transmutation", "Scroll of Wisdom",
    ];

    static PendingDrop Drop(string item, DateTime at) => DropQueue.New(item, at, null);

    /// <summary>The 33 opens of 2026-12-10 as the agent logged them: the copy's lines in the file's order, in 8 ms.</summary>
    static List<PendingDrop> TheRealLoad()
    {
        (int Ms, string Item)[] opens =
        [
            (0, "Divine Orb"), (0, "Orb of Annulment"), (0, "Vaal Orb"), (0, "Perfect Exalted Orb"), (0, "Exalted Orb"),
            (0, "Chaos Orb"), (0, "Perfect Regal Orb"), (0, "Orb of Alchemy"), (0, "Orb of Chance"), (0, "Perfect Orb of Augmentation"),
            (1, "Perfect Orb of Transmutation"), (1, "Perfect Jeweller's Orb"), (1, "Greater Jeweller's Orb"), (1, "Gemcutter's Prism"),
            (1, "Glassblower's Bauble"), (1, "Waystone (Tier 15)"),
            (6, "Uncut Spirit Gem (Level 19)"), (6, "Uncut Skill Gem (Level 19)"), (6, "Uncut Spirit Gem (Level 19)"),
            (6, "Uncut Skill Gem (Level 19)"), (6, "Uncut Skill Gem (Level 19)"), (6, "Uncut Spirit Gem (Level 19)"),
            (7, "Lesser Jeweller's Orb"), (7, "Regal Orb"), (7, "Orb of Augmentation"), (7, "Orb of Transmutation"),
            (7, "Scroll of Wisdom"), (7, "Scroll of Wisdom"),
            (8, "Regal Orb"), (8, "Orb of Transmutation"), (8, "Orb of Augmentation"), (8, "Lesser Jeweller's Orb"), (8, "Scroll of Wisdom"),
        ];
        return [.. opens.Select(o => Drop(o.Item, T0.AddMilliseconds(o.Ms)))];
    }

    [Fact]
    public void The_load_of_2026_12_10_is_found()
    {
        var sorting = FilterLoad.Sort(TheRealLoad(), Items.Length, Later);

        Assert.Equal(33, Assert.Single(sorting.Loads).Count);
        Assert.Empty(sorting.Young);
    }

    [Fact]
    public void The_real_drops_after_it_stay()
    {
        // As that day: after the load, single drops seconds apart.
        var waiting = TheRealLoad();
        var divine = Drop("Divine Orb", T0.AddSeconds(8.6));
        var vaal = Drop("Vaal Orb", T0.AddSeconds(158.7));
        waiting.AddRange([divine, vaal]);

        var sorting = FilterLoad.Sort(waiting, Items.Length, Later.AddMinutes(5));

        var load = Assert.Single(sorting.Loads);
        Assert.DoesNotContain(divine, load);
        Assert.DoesNotContain(vaal, load);
    }

    [Fact]
    public void All_items_but_one_is_a_load_two_fewer_is_not()
    {
        var allButOne = Items.Skip(1).Select((item, i) => Drop(item, T0.AddMilliseconds(i * 0.25))).ToList();
        Assert.Single(FilterLoad.Sort(allButOne, Items.Length, Later).Loads);

        var twoFewer = Items.Skip(2).Select((item, i) => Drop(item, T0.AddMilliseconds(i * 0.25))).ToList();
        Assert.Empty(FilterLoad.Sort(twoFewer, Items.Length, Later).Loads);
    }

    [Fact]
    public void A_big_pack_of_real_drops_stays_and_is_logged()
    {
        // 12 Scrolls, 5 Transmutations, 2 Augmentations and a Chaos Orb from one pack: 4 kinds of 23.
        var pack = new List<PendingDrop>();
        for (var i = 0; i < 12; i++) pack.Add(Drop("Scroll of Wisdom", T0.AddMilliseconds(i)));
        for (var i = 0; i < 5; i++) pack.Add(Drop("Orb of Transmutation", T0.AddMilliseconds(12 + i)));
        pack.Add(Drop("Orb of Augmentation", T0.AddMilliseconds(20)));
        pack.Add(Drop("Orb of Augmentation", T0.AddMilliseconds(21)));
        pack.Add(Drop("Chaos Orb", T0.AddMilliseconds(22)));

        var sorting = FilterLoad.Sort(pack, Items.Length, Later);

        Assert.Empty(sorting.Loads);
        Assert.Equal(20, Assert.Single(sorting.BigGroups).Count);
    }

    [Theory]
    [InlineData(5, 6, true)]    // the smallest copy the rule works on: 6 items, 5 at once
    [InlineData(4, 6, false)]
    [InlineData(5, 5, false)]   // under 6 items, nothing is a load
    [InlineData(2, 2, false)]   // Divine and Alchemy at once are real drops
    [InlineData(22, 23, true)]
    [InlineData(21, 23, false)]
    public void The_rule(int kinds, int itemsWithSound, bool load) => Assert.Equal(load, FilterLoad.IsLoad(kinds, itemsWithSound));

    [Fact]
    public void A_group_younger_than_2_s_waits_whole_for_the_next_round()
    {
        // The second half of a load may still be on its way: neither half is decided or sent yet.
        var firstHalf = TheRealLoad().Take(16).ToList();

        var sorting = FilterLoad.Sort(firstHalf, Items.Length, T0.AddSeconds(1.5));

        Assert.Empty(sorting.Loads);
        Assert.Equal(firstHalf.Select(d => d.Id).ToHashSet(), sorting.Young);
    }

    [Fact]
    public void A_drop_from_an_older_agent_is_never_part_of_a_group()
    {
        var old = new PendingDrop("old", "Divine Orb", "2026-12-10T17:18:54Z", null, null, null);   // no Opened
        var sorting = FilterLoad.Sort([old, .. TheRealLoad()], Items.Length, Later);

        Assert.DoesNotContain(old, Assert.Single(sorting.Loads));
        Assert.DoesNotContain("old", sorting.Young);
    }
}
