using System.Text.Json.Nodes;
using Poe2Frens.Agent;

namespace Poe2Frens.Agent.Tests;

/// <summary>The agent's copy of an item filter: the counted items play a file of their own, and look and sound the same.</summary>
public sealed class ItemFilterTests
{
    static readonly FilterItem Divine = new("Divine Orb", "Stackable Currency");
    static readonly FilterItem Alchemy = new("Orb of Alchemy", "Stackable Currency");

    /// <summary>The text is in the copy, whatever the line ends (this file's may be \r\n; the copy keeps the filter's).</summary>
    static void Has(string expected, string text) => Assert.Contains(expected.Replace("\r\n", "\n"), text.Replace("\r\n", "\n"));

    static FilterCopy Copy(string filter, params FilterItem[] items) =>
        ItemFilter.Parse(filter.Replace("\r\n", "\n")).MakeCopy(items, ["# test header"]);

    /// <summary>What the copy does with the item, with each sound file replaced by the sound it was made from: it must
    /// be what the original does.</summary>
    static List<string> Heard(string filter, FilterItem item, IReadOnlyList<FilterSoundFile> sounds)
    {
        var outcomes = ItemFilter.Parse(filter).Outcomes(item)!;
        return [.. outcomes.Select(o => o.Visibility + " | " + string.Join(" | ", o.Actions.Select(a =>
        {
            var file = sounds.FirstOrDefault(s => a.Values.Count > 0 && s.FileName == a.Values[0]);
            return file is null ? Text(a) : file.Source switch
            {
                { BuiltIn: { } id } src => $"PlayAlertSound {id} {src.Volume}".Trim(),
                { File: { } name } src => $"CustomAlertSound {name} {src.Volume}".Trim(),
                _ => "silence",
            };
        })))];
    }

    static string Text(ItemFilter.Rule rule) => $"{rule.Keyword} {string.Join(" ", rule.Values)}".Trim();

    static List<string> Original(string filter, FilterItem item) =>
        [.. ItemFilter.Parse(filter).Outcomes(item)!.Select(o => o.Visibility + " | " + string.Join(" | ", o.Actions.Select(Text)))];

    const string Neversinkish = """
        Show # %D5 $type->currency $tier->s
        	BaseType == "Divine Orb" "Mirror of Kalandra"
        	Class == "Stackable Currency"
        	SetFontSize 45
        	SetTextColor 255 0 0 255
        	PlayAlertSound 6 300
        	MinimapIcon 0 Red Star

        Show # %D2 $type->currency $tier->d
        	Class == "Stackable Currency"
        	BaseType == "Orb of Alchemy" "Orb of Augmentation"
        	SetFontSize 35

        Show
        	Class == "Stackable Currency"
        	SetFontSize 30
        """;

    [Fact]
    public void Named_item_gets_a_top_block_with_its_look_and_a_copy_of_its_built_in_sound()
    {
        var copy = Copy(Neversinkish, Divine);

        Assert.Empty(copy.Problems);
        var sound = Assert.Single(copy.Sounds);
        Assert.Equal("poe2frens_divine_orb.wav", sound.FileName);
        Assert.Equal(new FilterSound("6", null, "300"), sound.Source);
        Has("""
            Show # PoE2 Frens: Divine Orb
            	BaseType == "Divine Orb"
            	SetFontSize 45
            	SetTextColor 255 0 0 255
            	CustomAlertSound "poe2frens_divine_orb.wav" 300
            	MinimapIcon 0 Red Star
            """, copy.Text);
        // The top block comes first, and the original follows whole.
        Assert.True(copy.Text.IndexOf("PoE2 Frens: Divine Orb") < copy.Text.IndexOf("%D5"));
        Has(Neversinkish, copy.Text);
    }

    [Fact]
    public void The_copy_looks_and_sounds_like_the_original()
    {
        var copy = Copy(Neversinkish, Divine, Alchemy);
        foreach (var item in new[] { Divine, Alchemy })
        {
            // Each sound file read as the sound it's a copy of; the silent file as no sound at all.
            var heard = Assert.Single(Heard(copy.Text, item, copy.Sounds)).Replace(" | silence", "");
            Assert.Equal(Original(Neversinkish, item), [heard]);
        }
    }

    [Fact]
    public void Item_without_a_sound_plays_a_silent_file()
    {
        var copy = Copy(Neversinkish, Alchemy);
        var sound = Assert.Single(copy.Sounds);
        Assert.True(sound.Source.IsNone);
        Has("""
            Show # PoE2 Frens: Orb of Alchemy
            	BaseType == "Orb of Alchemy"
            	SetFontSize 35
            	CustomAlertSound "poe2frens_orb_of_alchemy.wav"
            """, copy.Text);
    }

    [Fact]
    public void Item_caught_only_by_its_class_gets_the_class_block_look_and_custom_sound()
    {
        var copy = Copy("""
            Show
            	Class == "Stackable Currency"
            	SetBorderColor 0 0 0
            	CustomAlertSound "sounds/currency.wav" 150
            """, Alchemy);

        Assert.Equal(new FilterSound(null, "sounds/currency.wav", "150"), Assert.Single(copy.Sounds).Source);
        Assert.Contains("\tSetBorderColor 0 0 0\n\tCustomAlertSound \"poe2frens_orb_of_alchemy.wav\" 150", copy.Text);
    }

    [Fact]
    public void Continue_blocks_add_up_and_a_later_sound_replaces_an_earlier_one()
    {
        var copy = Copy("""
            Show
            	Class "Currency"
            	SetFontSize 40
            	PlayAlertSound 2 100
            	Continue

            Show
            	BaseType "Divine"
            	SetTextColor 1 2 3
            	PlayAlertSound 6 300
            """, Divine);

        Assert.Equal(new FilterSound("6", null, "300"), Assert.Single(copy.Sounds).Source);
        Has("""
            Show # PoE2 Frens: Divine Orb
            	BaseType == "Divine Orb"
            	SetFontSize 40
            	CustomAlertSound "poe2frens_divine_orb.wav" 300
            	SetTextColor 1 2 3
            """, copy.Text);
    }

    [Fact]
    public void Different_tiers_by_stack_size_get_twins_above_each_block()
    {
        var filter = """
            Show # big stacks
            	StackSize >= 3
            	BaseType == "Divine Orb" "Exalted Orb"
            	SetFontSize 45
            	PlayAlertSound 1 300

            Show # single
            	BaseType == "Divine Orb"
            	SetFontSize 40
            	PlayAlertSound 6 200
            """;
        var copy = Copy(filter, Divine);

        Assert.Empty(copy.Problems);
        Assert.Equal(["poe2frens_divine_orb.wav", "poe2frens_divine_orb.2.wav"], copy.Sounds.Select(s => s.FileName));
        Assert.Equal(new FilterSound("1", null, "300"), copy.Sounds[0].Source);
        Assert.Equal(new FilterSound("6", null, "200"), copy.Sounds[1].Source);
        Has("""
            Show # PoE2 Frens: Divine Orb (as the block below)
            	BaseType == "Divine Orb"
            	StackSize >= 3
            	SetFontSize 45
            	CustomAlertSound "poe2frens_divine_orb.wav" 300

            Show # big stacks
            """, copy.Text);
        Has("""
            Show # PoE2 Frens: Divine Orb (as the block below)
            	BaseType == "Divine Orb"
            	SetFontSize 40
            	CustomAlertSound "poe2frens_divine_orb.2.wav" 200

            Show # single
            """, copy.Text);
        // Both ways the copy can go play a file of the item's own.
        Assert.All(Heard(copy.Text, Divine, copy.Sounds), h => Assert.DoesNotContain("poe2frens", h, StringComparison.Ordinal) );
        Assert.Contains(Heard(copy.Text, Divine, copy.Sounds), h => h.Contains("PlayAlertSound 1 300"));
        Assert.Contains(Heard(copy.Text, Divine, copy.Sounds), h => h.Contains("PlayAlertSound 6 200"));
    }

    [Fact]
    public void Currency_has_no_quality_so_a_quality_block_never_catches_it()
    {
        var copy = Copy("""
            Show # exceptional bases (NeverSink): no BaseType, only quality
            	Corrupted False
            	Quality >= 27
            	Rarity Normal Magic Rare
            	PlayAlertSound 3 300

            Show
            	BaseType == "Divine Orb"
            	PlayAlertSound 6 300
            """, Divine);

        Assert.Equal(new FilterSound("6", null, "300"), Assert.Single(copy.Sounds).Source);
        Has("Show # PoE2 Frens: Divine Orb\n", copy.Text);
    }

    [Fact]
    public void A_twin_of_a_block_without_a_sound_plays_a_silent_file()
    {
        var copy = Copy("""
            Show # big stacks
            	StackSize >= 10
            	BaseType "Alchemy"
            	PlayAlertSound 2 300

            Show # the rest, no sound
            	Class "Currency"
            	SetFontSize 30
            """, Alchemy);

        Assert.Equal(["poe2frens_orb_of_alchemy.wav", "poe2frens_orb_of_alchemy.2.wav"], copy.Sounds.Select(s => s.FileName));
        Assert.True(copy.Sounds[1].Source.IsNone);
        Has("""
            	SetFontSize 30
            	CustomAlertSound "poe2frens_orb_of_alchemy.2.wav"

            Show # the rest, no sound
            """, copy.Text);
    }

    [Fact]
    public void Hidden_item_is_shown_plainly_with_a_quiet_sound()
    {
        // The game plays nothing for a hidden item, so the copy shows it instead, to count it.
        var copy = Copy("""
            Hide
            	Class "Stackable Currency"
            	PlayAlertSound 3
            """, Alchemy);

        Assert.Empty(copy.Problems);
        Assert.Equal(new FilterSound("2", null, "1"), Assert.Single(copy.Sounds).Source);
        Has("""
            Show # PoE2 Frens: Orb of Alchemy (your filter hides it: shown plainly, so it can be counted)
            	BaseType == "Orb of Alchemy"
            	SetFontSize 25
            	SetTextColor 150 150 150 200
            	SetBorderColor 80 80 80 200
            	SetBackgroundColor 0 0 0 150
            	DisableDropSound True
            	CustomAlertSound "poe2frens_orb_of_alchemy.wav" 1
            """, copy.Text);
    }

    [Fact]
    public void Item_hidden_only_in_high_areas_is_shown_plainly_there()
    {
        // Early Mapping: Scroll of Wisdom shows up to area level 64 and is hidden above.
        var wisdom = new FilterItem("Scroll of Wisdom", "Stackable Currency");
        var copy = Copy("""
            Show # $tier->wisdom
            	Class == "Stackable Currency"
            	BaseType == "Scroll of Wisdom"
            	AreaLevel <= 64
            	SetFontSize 35

            Hide # $tier->supplieslow
            	Class == "Incubators" "Stackable Currency"
            	BaseType == "Scroll of Wisdom" "Transmutation Shard"
            	SetFontSize 35
            """, wisdom);

        Assert.Empty(copy.Problems);
        Assert.Equal([FilterSound.None, new FilterSound("2", null, "1")], copy.Sounds.Select(s => s.Source));
        // Low areas: as the original, with its silent file.
        Has("""
            Show # PoE2 Frens: Scroll of Wisdom (as the block below)
            	BaseType == "Scroll of Wisdom"
            	Class == "Stackable Currency"
            	AreaLevel <= 64
            	SetFontSize 35
            	CustomAlertSound "poe2frens_scroll_of_wisdom.wav"
            """, copy.Text);
        // High areas: shown plainly above the hiding block, its conditions kept, no Continue, a quiet sound.
        Has("""
            Show # PoE2 Frens: Scroll of Wisdom (your filter hides it: shown plainly, so it can be counted)
            	BaseType == "Scroll of Wisdom"
            	Class == "Incubators" "Stackable Currency"
            	SetFontSize 25
            	SetTextColor 150 150 150 200
            	SetBorderColor 80 80 80 200
            	SetBackgroundColor 0 0 0 150
            	DisableDropSound True
            	CustomAlertSound "poe2frens_scroll_of_wisdom.2.wav" 1

            Hide # $tier->supplieslow
            """, copy.Text);
        Assert.DoesNotContain("Hide # PoE2 Frens", copy.Text);
    }

    [Fact]
    public void A_hiding_continue_block_replaces_a_sound_set_above()
    {
        // The original plays nothing (hidden); the copy, which shows the item, plays only its quiet sound.
        var copy = Copy("""
            Show
            	Class "Stackable Currency"
            	PlayAlertSound 6
            	Continue

            Hide
            	BaseType "Alchemy"
            	StackSize < 5
            	Continue
            """, Alchemy);

        Has("""
            	StackSize < 5
            	SetFontSize 25
            """, copy.Text);
        var plain = copy.Text[copy.Text.IndexOf("shown plainly", StringComparison.Ordinal)..];
        Assert.Contains("CustomAlertSound", plain[..plain.IndexOf("Continue", StringComparison.Ordinal)]);
        Assert.Equal(new FilterSound("2", null, "1"), copy.Sounds.Single(s => plain.Contains(s.FileName)).Source);
    }

    [Fact]
    public void Minimal_stays_minimal()
    {
        var copy = Copy("""
            Minimal
            	BaseType "Alchemy"
            """, Alchemy);
        Assert.Contains("Minimal # PoE2 Frens: Orb of Alchemy", copy.Text);
    }

    [Fact]
    public void A_built_in_sound_without_a_number_is_a_problem()
    {
        var copy = Copy("""
            Show
            	BaseType "Divine"
            	PlayAlertSound ShDivine 300
            """, Divine);
        Assert.Empty(copy.Sounds);
        Assert.Contains(copy.Problems, p => p.Contains("ShDivine"));
    }

    [Theory]
    [InlineData("BaseType \"Divine\"", true)]                  // no operator: part of the name
    [InlineData("BaseType == \"Divine\"", false)]              // == : the whole name
    [InlineData("BaseType == \"divine orb\"", true)]
    [InlineData("BaseType != \"Divine Orb\"", false)]
    [InlineData("Class \"Currency\"", true)]
    [InlineData("Class == \"Currency\"", false)]
    [InlineData("Rarity <= Magic", true)]
    [InlineData("Rarity Rare Unique", false)]
    [InlineData("Width >= 2", false)]
    [InlineData("StackSize >=3", null)]                        // known only at the drop; operator stuck to the number
    [InlineData("AreaLevel >= 65", null)]
    public void Conditions_on_a_stackable_item(string condition, bool? caught)
    {
        var outcomes = ItemFilter.Parse($"Show\n\t{condition}\n\tSetFontSize 44\n").Outcomes(Divine)!;
        var sizes = outcomes.Select(o => o.Actions.Any(a => a.Keyword == "SetFontSize")).ToList();
        if (caught is null) Assert.Equal([false, true], sizes.Order());
        else Assert.Equal([caught.Value], sizes);
    }

    [Fact]
    public void Comments_and_quotes_are_read_right()
    {
        var copy = Copy("""
            # Show
            Show # "a comment" BaseType == "Divine Orb"
            	BaseType == "Divine Orb" # Mirror
            	CustomAlertSound "my sounds/div#ine.wav" 300 # loud
            """, Divine);
        Assert.Equal(new FilterSound(null, "my sounds/div#ine.wav", "300"), Assert.Single(copy.Sounds).Source);
    }

    [Fact]
    public void No_filter_at_all_gives_plain_blocks_with_a_silent_file()
    {
        var copy = Copy("", Divine);
        Assert.True(Assert.Single(copy.Sounds).Source.IsNone);
        Assert.Contains("Show # PoE2 Frens: Divine Orb\n\tBaseType == \"Divine Orb\"\n\tCustomAlertSound \"poe2frens_divine_orb.wav\"\n", copy.Text);
    }

    [Fact]
    public void Windows_line_ends_stay_windows_line_ends()
    {
        var copy = ItemFilter.Parse("Show\r\n\tBaseType \"Divine\"\r\n").MakeCopy([Divine], ["# h"]);
        Assert.DoesNotContain("\n", copy.Text.Replace("\r\n", ""));
    }

    [Fact]
    public void Item_list_from_the_server()
    {
        var items = DropFilter.ParseItems(JsonNode.Parse("""
            { "items": [ { "name": "Divine Orb", "class": "Stackable Currency" }, { "name": " Orb of Alchemy " }, { "name": "" } ] }
            """));
        Assert.Equal([Divine, Alchemy], items);
        Assert.Equal("orb_of_alchemy", items![1].Key);
        Assert.Null(DropFilter.ParseItems(JsonNode.Parse("{}")));
    }

    [Fact]
    public void Silence_is_a_valid_wav()
    {
        var wav = DropFilter.Silence;
        Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(wav, 0, 4));
        Assert.Equal(wav.Length - 8, BitConverter.ToInt32(wav, 4));
        Assert.Equal("data", System.Text.Encoding.ASCII.GetString(wav, 36, 4));
    }

    [Fact]
    public void A_copy_is_named_with_the_prefix_and_known_by_its_source_line()
    {
        Assert.Equal("(Frens)_Endgame Mapping.filter", DropFilter.CopyName("Endgame Mapping"));
        Assert.Equal("(Frens)_a_b.filter", DropFilter.CopyName("a/b"));
        Assert.Equal("AbCdEfGh", DropFilter.SourceIn(
            "# PoE2 Frens: a copy of \"Endgame Mapping\"\r\n# poe2frens-source: AbCdEfGh\r\nShow\n"));
        // A player's own filter is never taken for a copy, whatever its name says.
        Assert.Null(DropFilter.SourceIn("# poe2frens_ in a comment\nShow\n\tBaseType == \"Divine Orb\"\n"));
    }

    static readonly FilterItem Waystone15 = new("Waystone (Tier 15)", "Waystones");

    /// <summary>Waystones the way NeverSink-like filters treat them: by tier, low tiers hidden, rares louder.</summary>
    const string WaystonesByTier = """
        Show # $type->maps $tier->rare_high
        	WaystoneTier >= 15
        	Rarity Rare
        	Class == "Waystones"
        	SetFontSize 45
        	SetTextColor 255 0 255 255
        	PlayAlertSound 4 300
        	MinimapIcon 0 Purple Square

        Show # $type->maps $tier->high
        	WaystoneTier >= 15
        	Class == "Waystones"
        	SetFontSize 40
        	SetTextColor 255 255 255 255
        	SetBackgroundColor 20 20 20 255
        	PlayAlertSound 4 200
        	MinimapIcon 1 Purple Square

        Hide # $type->maps $tier->low
        	WaystoneTier < 10
        	Class == "Waystones"
        """;

    [Fact]
    public void A_waystone_is_known_by_the_tier_in_its_name_and_its_rarity_is_only_known_at_the_drop()
    {
        Assert.Equal(15, Waystone15.WaystoneTier);
        Assert.Equal(0, Divine.WaystoneTier);

        var copy = Copy(WaystonesByTier, Waystone15);

        Assert.Empty(copy.Problems);
        Assert.DoesNotContain("shown plainly", copy.Text);
        // Rare or not: a twin above each tier-15 block, with the block's look.
        Has("""
            Show # PoE2 Frens: Waystone (Tier 15) (as the block below)
            	BaseType == "Waystone (Tier 15)"
            	WaystoneTier >= 15
            	Rarity Rare
            """, copy.Text);
        Has("""
            	SetFontSize 40
            	SetTextColor 255 255 255 255
            	SetBackgroundColor 20 20 20 255
            """, copy.Text);
        // Seen and heard as the original: rare (purple, louder) or not (white). The walk also follows the original rare
        // block below its twin, a way the game never takes (the twin already caught every rare), hence Distinct.
        var heard = Heard(copy.Text, Waystone15, copy.Sounds).Distinct().Order();
        Assert.Equal(Original(WaystonesByTier, Waystone15).Order(), heard);
        Assert.Equal(2, Original(WaystonesByTier, Waystone15).Count);
    }

    static readonly FilterItem UncutSkill19 = new("Uncut Skill Gem (Level 19)", "Uncut Skill Gems");

    /// <summary>Uncut gems the way NeverSink's filter treats them: the base type without the level, then GemLevel.</summary>
    const string UncutGemsByLevel = """
        Show # $type->gems->uncut $tier->skill20
        	GemLevel >= 20
        	BaseType "Uncut Skill Gem"
        	SetFontSize 45
        	PlayAlertSound 6 300

        Show # $type->gems->uncut $tier->skill19
        	GemLevel 19
        	BaseType "Uncut Skill Gem"
        	SetFontSize 42
        	SetTextColor 20 240 240
        	PlayAlertSound 2 300
        	MinimapIcon 1 Cyan Triangle

        Hide # $type->gems->uncut $tier->exhide
        	BaseType "Uncut Skill Gem" "Uncut Spirit Gem" "Uncut Support Gem"
        """;

    [Fact]
    public void An_uncut_gem_is_known_by_the_level_in_its_name()
    {
        Assert.Equal(19, UncutSkill19.GemLevel);
        Assert.Equal(0, Waystone15.GemLevel);
        Assert.Equal(0, Divine.GemLevel);

        var copy = Copy(UncutGemsByLevel, UncutSkill19);

        Assert.Empty(copy.Problems);
        Has("""
            Show # PoE2 Frens: Uncut Skill Gem (Level 19)
            	BaseType == "Uncut Skill Gem (Level 19)"
            	SetFontSize 42
            	SetTextColor 20 240 240
            	CustomAlertSound "poe2frens_uncut_skill_gem__level_19.wav" 300
            	MinimapIcon 1 Cyan Triangle
            """, copy.Text);
        Assert.Equal(new FilterSound("2", null, "300"), Assert.Single(copy.Sounds).Source);
    }
}
