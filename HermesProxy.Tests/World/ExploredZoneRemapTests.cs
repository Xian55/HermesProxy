using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Frozen;
using System.IO;

using HermesProxy.World;
using HermesProxy.World.Client;

using Xunit;

namespace HermesProxy.Tests.World;

/// <summary>
/// Legacy AreaBits differ from each modern Classic client's for a handful of areas, and must be
/// remapped so map overlays and fog of war follow what the character actually visited.
/// </summary>
public sealed class ExploredZoneRemapTests
{
    private const int ExploredZonesField = 0x400;

    [Fact]
    public void ShippedTable_LoadsEverySupportedExpansionPair()
    {
        var mappings = LoadShipped();

        foreach (byte legacy in new byte[] { 1, 2, 3 })
            for (byte modern = legacy; modern <= 4; modern++)
                Assert.True(mappings.ContainsKey((legacy, modern)));

        Assert.False(mappings.ContainsKey((3, 1)));
    }

    [Fact]
    public void Classic_ReusedLegacyBits_SetBothModernBits()
    {
        ulong[] modern = Remap(1, 1, 0, 1066, 1067, 1075);

        Assert.Equal(32, modern.Length);
        Assert.Equal(8, CountBits(modern));
        foreach (int bit in new[] { 1157, 1158, 1159, 1160, 1161, 1162, 1163, 1164 })
            Assert.True(IsSet(modern, bit), $"bit {bit}");
        Assert.False(IsSet(modern, 0));
        Assert.False(IsSet(modern, 1066));
        Assert.False(IsSet(modern, 1067));
        Assert.False(IsSet(modern, 1075));
    }

    [Fact]
    public void Classic_CrossExpansion_DropsReusedMapArea()
    {
        // Modern 2.5+ reused classic ID 2817 (map 30) for Reuse Me 4 / Crystalsong, so old
        // shared bit 0 maps only to CityChannel's 1160.
        ulong[] modern = Remap(1, 3, 0);

        Assert.Equal(32, modern.Length);
        AssertOnlyBit(modern, 1160);
    }

    [Theory]
    [InlineData(0, 1160)]
    [InlineData(1066, 1163)]
    [InlineData(1067, 1164)]
    [InlineData(1072, 1585)]
    [InlineData(1075, 1159)]
    [InlineData(1157, 1066)]
    [InlineData(1158, 1067)]
    [InlineData(1159, 1075)]
    [InlineData(1160, 1579)]
    [InlineData(1161, 0)]
    [InlineData(1162, 1580)]
    [InlineData(1163, 1588)]
    [InlineData(1164, 1593)]
    [InlineData(1579, 1161)]
    [InlineData(1580, 1162)]
    [InlineData(1585, 1072)]
    [InlineData(1588, 1158)]
    [InlineData(1593, 1157)]
    public void Tbc_RenumberedBit_MapsOneToOne(int legacyBit, int modernBit)
    {
        ulong[] modern = Remap(2, 2, legacyBit);

        Assert.Equal(64, modern.Length);
        AssertOnlyBit(modern, modernBit);
    }

    [Theory]
    [InlineData(122)]  // Blasted Lands
    [InlineData(169)]  // The Dark Portal
    [InlineData(1108)] // Hellfire Peninsula
    [InlineData(1418)] // Valley of Bones
    [InlineData(1438)] // East Supply Caravan
    public void Tbc_UnchangedArea_KeepsLegacyBit(int legacyBit)
    {
        ulong[] modern = Remap(2, 2, legacyBit);

        AssertOnlyBit(modern, legacyBit);
    }

    [Fact]
    public void Tbc_HellfireSubzones_SetEachModernBit()
    {
        ulong[] modern = Remap(2, 2, 1160, 1162, 1163, 1418);

        Assert.Equal(4, CountBits(modern));
        Assert.True(IsSet(modern, 1579)); // Thrallmar
        Assert.True(IsSet(modern, 1580)); // Honor Hold
        Assert.True(IsSet(modern, 1588)); // The Stair of Destiny
        Assert.True(IsSet(modern, 1418)); // Valley of Bones, unchanged
    }

    [Fact]
    public void Wotlk_StairAndBoreanTundra_SetTheirModernBits()
    {
        ulong[] modern = Remap(3, 3, 1161, 1163);

        Assert.Equal(192, modern.Length);
        Assert.Equal(2, CountBits(modern));
        Assert.True(IsSet(modern, 12246)); // Borean Tundra
        Assert.True(IsSet(modern, 1588));  // The Stair of Destiny
        Assert.False(IsSet(modern, 0));
        Assert.False(IsSet(modern, 1161));
    }

    [Fact]
    public void Wotlk_ToCata_RemapsExtraCataAreasAndDropsRemovedOnes()
    {
        var mapping = LoadShipped()[(3, 4)];
        ulong[] modern = Remap(3, 4, 1163, 2846, 3007, 3080, 3394, 3401, 3408, 1159);

        Assert.Equal(192, modern.Length);
        Assert.True(IsSet(modern, 1588));
        Assert.True(IsSet(modern, 2847));
        Assert.True(IsSet(modern, 3008));
        Assert.True(IsSet(modern, 3081));
        Assert.True(IsSet(modern, 3396));
        Assert.True(IsSet(modern, 3403));
        Assert.True(IsSet(modern, 3410));
        Assert.False(IsSet(modern, 1159)); // Hellfire Citadel map 540 no longer exists
        Assert.Equal(7, CountBits(modern));
        Assert.NotEmpty(mapping.RemappedBits);
    }

    [Fact]
    public void State_Create_WritesOnlyNonZeroChangedWords()
    {
        var state = new ExploredZoneState(LoadShipped()[(3, 3)]);

        state.Apply(MaskFor(34, 36), ExploredZonesField, Fields(
            (34, 1u << (1108 % 32)), // Hellfire Peninsula
            (36, 1u << (1163 % 32)))); // The Stair of Destiny

        Assert.Equal(new[] { 17, 24 }, state.ChangedWords.ToArray());
        Assert.True(IsSet(state.ModernWords.ToArray(), 1108));
        Assert.True(IsSet(state.ModernWords.ToArray(), 1588));
        Assert.Equal(2, CountBits(state.ModernWords.ToArray()));
    }

    [Fact]
    public void State_IncrementalDelta_PreservesOtherBitsAndEmitsOnlyChangedWord()
    {
        var state = new ExploredZoneState(LoadShipped()[(3, 3)]);
        state.Apply(MaskFor(34, 36), ExploredZonesField, Fields(
            (34, 1u << (1108 % 32)),
            (36, 1u << (1163 % 32))));

        state.Apply(MaskFor(36), ExploredZonesField, Fields(
            (36, (1u << (1163 % 32)) | (1u << (1160 % 32))))); // add Thrallmar

        Assert.Equal(new[] { 24 }, state.ChangedWords.ToArray());
        Assert.Equal(
            (1UL << (1579 % 64)) | (1UL << (1588 % 64)),
            state.ModernWords[24]);
        Assert.True(IsSet(state.ModernWords.ToArray(), 1108));
    }

    [Fact]
    public void State_DroppedLegacyBit_ProducesNoModernBit()
    {
        var state = new ExploredZoneState(LoadShipped()[(3, 4)]);
        SetLegacyBit(out int field, out uint word, 1159);

        state.Apply(MaskFor(field), ExploredZonesField, Fields((field, word)));

        Assert.Equal(0, state.ChangedWordCount);
        Assert.Equal(0, CountBits(state.ModernWords.ToArray()));
    }

    [Fact]
    public void State_Reset_ClearsLegacyAndModernShadows()
    {
        var state = new ExploredZoneState(LoadShipped()[(2, 2)]);
        SetLegacyBit(out int field, out uint word, 1163);
        state.Apply(MaskFor(field), ExploredZonesField, Fields((field, word)));

        state.Reset();
        state.Apply(MaskFor(), ExploredZonesField, Fields());

        Assert.Equal(0, state.ChangedWordCount);
        Assert.Equal(0, CountBits(state.ModernWords.ToArray()));
    }

    [Fact]
    public void Parse_MalformedRows_AreSkippedAndBlankModernBitDrops()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllLines(path,
            [
                "LegacyExpansion,ModernExpansion,LegacyBit,ModernBit,Comment",
                "2,2,1163,1588,kept",
                "2,2,1160,1579,kept",
                "2,2,1162,,dropped",
                "2,2,not,a,number",
                "9,2,1,2,bad expansion",
                "2,1,1163,1588,backwards expansion",
                "2,2,4096,0,bit outside fields",
            ]);

            var mappings = ExploredZoneRemap.Parse(path);

            var mapping = Assert.Single(mappings).Value;
            Assert.Equal(3, mapping.RemappedBits.Count);
            Assert.Equal([1588], mapping.RemappedBits[1163]);
            Assert.Equal([1579], mapping.RemappedBits[1160]);
            Assert.Empty(mapping.RemappedBits[1162]);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static FrozenDictionary<(byte Legacy, byte Modern), ExploredZoneMapping> LoadShipped()
        => ExploredZoneRemap.Parse(Path.Combine("CSV", "ExploredZoneRemap.csv"));

    private static ulong[] Remap(byte legacyExpansion, byte modernExpansion, params int[] legacyBits)
    {
        var state = new ExploredZoneState(LoadShipped()[(legacyExpansion, modernExpansion)]);
        var fields = new Dictionary<int, UpdateField>();
        foreach (int bit in legacyBits)
        {
            SetLegacyBit(out int field, out uint word, bit);
            uint current = fields.TryGetValue(ExploredZonesField + field, out UpdateField value) ? value.UInt32Value : 0u;
            fields[ExploredZonesField + field] = new UpdateField(current | word);
        }

        var mask = new BitArray(ExploredZonesField + 128);
        foreach (int key in fields.Keys)
            mask[key] = true;

        state.Apply(mask, ExploredZonesField, fields);
        return state.ModernWords.ToArray();
    }

    private static BitArray MaskFor(params int[] fields)
    {
        var mask = new BitArray(ExploredZonesField + 128);
        foreach (int field in fields)
            mask[ExploredZonesField + field] = true;
        return mask;
    }

    private static Dictionary<int, UpdateField> Fields(params (int Field, uint Value)[] fields)
    {
        var result = new Dictionary<int, UpdateField>(fields.Length);
        foreach (var (field, value) in fields)
            result[ExploredZonesField + field] = new UpdateField(value);
        return result;
    }

    private static void SetLegacyBit(out int field, out uint word, int bit)
    {
        field = bit / 32;
        word = 1u << (bit % 32);
    }

    private static bool IsSet(ulong[] words, int bit)
        => (words[bit / 64] & (1UL << (bit % 64))) != 0;

    private static int CountBits(ulong[] words)
    {
        int count = 0;
        foreach (ulong word in words)
            count += BitOperations.PopCount(word);
        return count;
    }

    private static void AssertOnlyBit(ulong[] words, int expectedBit)
    {
        Assert.Equal(1, CountBits(words));
        Assert.True(IsSet(words, expectedBit), $"bit {expectedBit}");
    }
}
