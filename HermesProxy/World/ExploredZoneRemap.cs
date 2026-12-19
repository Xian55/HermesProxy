using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;

using Framework.Logging;

using nietras.SeparatedValues;

namespace HermesProxy.World;

/// <summary>
/// Re-indexes the legacy explored-zone bitmask into the modern client's AreaBits.
/// </summary>
/// <remarks>
/// Each legacy <c>AreaTable</c> and its modern client's <c>AreaTable</c> assign different AreaBits
/// to a handful of the same areas. The server sets bits by its own table and Hermes copies the
/// bitmask unchanged, so the client never sees the bit its map looks for. The Stair of Destiny
/// (2.4.3 and 3.3.5a bit 1163, 2.5.x and 3.4.3 bit 1588) is the visible TBC case: its map overlay
/// lists only that area, so the overlay stays covered by fog of war. Honor Hold (1162 -> 1580) is
/// masked by sharing an overlay with Valley of Bones and East Supply Caravan, whose bits did not
/// move.
/// <para>
/// The map depends on both sides: a Vanilla 1.12.1 bit was sometimes shared by two areas (mapped
/// to both modern bits), WotLK Classic moved Borean Tundra to bit 12246, and Cataclysm removed or
/// reused a few areas (blank ModernBit drops the legacy bit). The rows live in
/// <c>CSV/ExploredZoneRemap.csv</c>, so correcting a bit needs a data change rather than code.
/// </para>
/// </remarks>
public static class ExploredZoneRemap
{
    private const string CsvFileName = "ExploredZoneRemap.csv";

    private static readonly Microsoft.Extensions.Logging.ILogger _melStorage = Log.CreateMelLogger(Log.CategoryStorage);
    private static readonly string _sourceFile = nameof(ExploredZoneRemap).PadRight(15);
    private const string _netDirNone = "";

    internal static FrozenDictionary<(byte Legacy, byte Modern), ExploredZoneMapping> Mappings { get; private set; }
        = FrozenDictionary<(byte, byte), ExploredZoneMapping>.Empty;

    /// <summary>Whether the connected legacy and modern builds have an AreaBit remap table.</summary>
    public static bool Applies =>
        TryGetMapping(LegacyVersion.ExpansionVersion, ModernVersion.ExpansionVersion, out _);

    public static void Load()
        => Mappings = Parse(Path.Combine("CSV", CsvFileName));

    internal static bool TryGetMapping(byte legacyExpansion, byte modernExpansion, out ExploredZoneMapping mapping)
        => Mappings.TryGetValue((legacyExpansion, modernExpansion), out mapping!);

    internal static ExploredZoneState? CreateState()
        => TryGetMapping(LegacyVersion.ExpansionVersion, ModernVersion.ExpansionVersion, out ExploredZoneMapping mapping)
            ? new ExploredZoneState(mapping)
            : null;

    /// <summary>
    /// Reads <c>ExploredZoneRemap.csv</c> into per-connection-pair tables. Split from
    /// <see cref="Load"/> so tests can read the shipped file without loading the rest of GameData.
    /// </summary>
    internal static FrozenDictionary<(byte Legacy, byte Modern), ExploredZoneMapping> Parse(string path)
    {
        if (!File.Exists(path))
            return FrozenDictionary<(byte, byte), ExploredZoneMapping>.Empty;

        var rowsByPair = new Dictionary<(byte Legacy, byte Modern), List<(int LegacyBit, int ModernBit)>>();
        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        int rowNumber = 1;

        foreach (var row in reader)
        {
            rowNumber++;
            if (!byte.TryParse(row[0].Span, out byte legacyExpansion) ||
                !byte.TryParse(row[1].Span, out byte modernExpansion) ||
                !int.TryParse(row[2].Span, out int legacyBit))
            {
                GameDataLogMessages.MalformedCsvRow(_melStorage, _sourceFile, _netDirNone, rowNumber, path);
                continue;
            }

            int modernBit;
            if (row[3].Span.IsEmpty)
            {
                modernBit = -1; // area removed or reused by the modern client: drop the legacy bit
            }
            else if (!int.TryParse(row[3].Span, out modernBit) || modernBit < 0)
            {
                GameDataLogMessages.MalformedCsvRow(_melStorage, _sourceFile, _netDirNone, rowNumber, path);
                continue;
            }

            int legacyFieldCount = GetLegacyFieldCount(legacyExpansion);
            if (legacyFieldCount == 0 || modernExpansion < legacyExpansion || modernExpansion > 4 ||
                legacyBit < 0 || legacyBit >= legacyFieldCount * 32)
            {
                GameDataLogMessages.MalformedCsvRow(_melStorage, _sourceFile, _netDirNone, rowNumber, path);
                continue;
            }

            var pair = (legacyExpansion, modernExpansion);
            if (!rowsByPair.TryGetValue(pair, out var rows))
                rowsByPair[pair] = rows = [];
            rows.Add((legacyBit, modernBit));
        }

        var mappings = new Dictionary<(byte Legacy, byte Modern), ExploredZoneMapping>(rowsByPair.Count);
        foreach (var ((legacyExpansion, modernExpansion), rows) in rowsByPair)
        {
            int legacyFieldCount = GetLegacyFieldCount(legacyExpansion);
            var remappedBits = new Dictionary<int, List<int>>();
            foreach (var (legacyBit, modernBit) in rows)
            {
                if (!remappedBits.TryGetValue(legacyBit, out var modernBits))
                    remappedBits[legacyBit] = modernBits = [];
                if (modernBit >= 0 && !modernBits.Contains(modernBit))
                    modernBits.Add(modernBit);
            }

            int maxBit = legacyFieldCount * 32 - 1;
            var frozenRemapped = new Dictionary<int, int[]>(remappedBits.Count);
            foreach (var (legacyBit, modernBits) in remappedBits)
            {
                modernBits.Sort();
                int[] bits = [.. modernBits];
                frozenRemapped[legacyBit] = bits;
                foreach (int modernBit in bits)
                    maxBit = Math.Max(maxBit, modernBit);
            }

            mappings[(legacyExpansion, modernExpansion)] = new ExploredZoneMapping(
                legacyExpansion,
                modernExpansion,
                legacyFieldCount,
                maxBit / 64 + 1,
                frozenRemapped.ToFrozenDictionary());
        }

        return mappings.ToFrozenDictionary();
    }

    private static int GetLegacyFieldCount(byte expansionVersion) => expansionVersion switch
    {
        1 => 64,      // Vanilla 1.12.1 PLAYER_EXPLORED_ZONES_1
        2 or 3 => 128, // TBC 2.4.3 and WotLK 3.3.5a
        _ => 0,
    };
}

/// <summary>AreaBit mapping for one legacy/modern expansion pair.</summary>
internal sealed class ExploredZoneMapping
{
    public ExploredZoneMapping(
        byte legacyExpansion,
        byte modernExpansion,
        int legacyFieldCount,
        int modernWordCount,
        FrozenDictionary<int, int[]> remappedBits)
    {
        LegacyExpansion = legacyExpansion;
        ModernExpansion = modernExpansion;
        LegacyFieldCount = legacyFieldCount;
        ModernWordCount = modernWordCount;
        RemappedBits = remappedBits;
    }

    public byte LegacyExpansion { get; }
    public byte ModernExpansion { get; }
    public int LegacyFieldCount { get; }
    public int ModernWordCount { get; }

    /// <summary>
    /// Legacy AreaBit -> every modern bit for that area. Absent means identity; an empty array
    /// means the modern client removed or reused the area, so the bit is dropped.
    /// </summary>
    public FrozenDictionary<int, int[]> RemappedBits { get; }
}
