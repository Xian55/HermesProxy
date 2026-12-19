using Framework.IO;
using Framework.Logging;
using HermesProxy.Enums;

using HermesProxy.World.Enums;
using HermesProxy.World.Objects;

using nietras.SeparatedValues;

using System;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace HermesProxy.World;

public static partial class GameData
{
    private static readonly Microsoft.Extensions.Logging.ILogger _melStorage = Log.CreateMelLogger(Log.CategoryStorage);
    private static readonly Microsoft.Extensions.Logging.ILogger _melServer = Log.CreateMelLogger(Log.CategoryServer);
    private static readonly string _sourceFile = nameof(GameData).PadRight(15);
    private const string _netDirNone = "";

    // From CSV
    public static Dictionary<uint/*Build*/, Dictionary<string /*Platform*/, byte[] /*seed*/>> BuildAuthSeeds = [];
    // Replaced by LoadBroadcastTexts. Empty until then, so a greeting still gets its derived id.
    private static BroadcastTextRegistry _broadcastTextRegistry = new([]);
    public static FrozenDictionary<uint, uint> ItemDisplayIdStore = FrozenDictionary<uint, uint>.Empty;
    public static FrozenDictionary<uint, uint> ItemDisplayIdToFileDataIdStore = FrozenDictionary<uint, uint>.Empty;
    // (itemId, slot) -> the ItemEffect.RecordID AddItemEffectRecord gives it, built by
    // BuildItemEffectRecordIds; empty before 3.4.3. For an item and slot the running client's own
    // table has, it is that row's id, so the client's pre-built ItemEffect-by-ParentItemID index
    // points at our row. Every id in it is the same on every proxy run.
    public static FrozenDictionary<(uint itemId, byte slot), uint> ItemEffectRecordIdByItemSlot
        = FrozenDictionary<(uint itemId, byte slot), uint>.Empty;
    // Added to a 3.4.3 record id that a later client's own table uses for another row. The ids
    // this gives are above every id of the client tables and below HotfixItemBegin, where
    // AddItemEffectRecord starts the free ids for items neither table has.
    internal const uint ItemEffectMovedRecordIdOffset = 1_000_000;
    public static FrozenDictionary<uint, ItemSpellsData> ItemSpellsDataStore = FrozenDictionary<uint, ItemSpellsData>.Empty;

    // The item record stores below are loaded from the CSVs, and the Generate*UpdateIfNeeded
    // family changes and adds rows when an item query answers differently, on whichever
    // session's legacy thread got the answer (issue #355). The four that sessions read on their
    // own paths, some on every update batch, are concurrent: a lookup costs what a Dictionary's
    // does, where a lock around it cost 3-9 ns more (GameDataAccessBenchmarks).
    public static ConcurrentDictionary<uint, ItemRecord> ItemRecordsStore = [];
    public static ConcurrentDictionary<uint, ItemSparseRecord> ItemSparseRecordsStore = [];
    public static ConcurrentDictionary<uint, ItemModifiedAppearance> ItemModifiedAppearanceStore = [];
    // Item -> its first ItemModifiedAppearance row. Looked up for every item the player carries.
    public static ConcurrentDictionary<uint, ItemModifiedAppearance> ItemModifiedAppearanceByItemStore = [];
    // These two are walked whole, by display and by item and slot, and read almost only by the
    // generators. A walk over a ConcurrentDictionary took the generators from 83 to 137 us an
    // item, and is not in the order the rows were added, so they stay Dictionaries and every
    // access holds ItemRecordLock.
    public static Dictionary<uint, ItemAppearance> ItemAppearanceStore = [];
    public static Dictionary<uint, ItemEffect> ItemEffectStore = [];

    /// <summary>
    /// Held by the Generate*UpdateIfNeeded family for the whole of one generator, and for every
    /// access to <see cref="ItemAppearanceStore"/> and <see cref="ItemEffectStore"/>.
    /// </summary>
    /// <remarks>
    /// A generator checks a store, takes the first free record id and adds the record. Two
    /// sessions in between each other's steps were handed the same id for different records, and
    /// the second add threw (issue #355). The loaders run before any session and take no lock.
    /// </remarks>
    public static readonly System.Threading.Lock ItemRecordLock = new();

    /// <summary>
    /// Per item, the records the Generate*UpdateIfNeeded family made for it, as a client is sent
    /// them. The session whose query made them sends them at once; any other session's client is
    /// sent the same when the item reaches it, since its own query, if it makes one, finds the
    /// stores up to date (issue #535). Written under <see cref="ItemRecordLock"/>.
    /// </summary>
    public static ConcurrentDictionary<uint, ItemRecordDelivery> ItemRecordDeliveries = [];

    /// <summary>One hotfix message of an item's records, and whether a DB reply goes with it.</summary>
    public readonly record struct ItemRecordMessage(HotfixRecord[] Records, bool WithDbReply);

    /// <summary>
    /// What a client is sent for one item. Replaced, never changed, when a later answer about the
    /// item changes a record, so a session can tell by reference whether it has had this one.
    /// </summary>
    public sealed class ItemRecordDelivery(ItemRecordMessage[] messages)
    {
        public ItemRecordMessage[] Messages { get; } = messages;
    }

    public static FrozenDictionary<uint, Battleground> Battlegrounds = FrozenDictionary<uint, Battleground>.Empty;
    // Dungeon and raid map -> its lowest difficulty and that difficulty's MaxPlayers, from
    // CSV/MapDifficulty{expansion}.csv. Maps not listed are continents, battlegrounds and arenas,
    // which a native server reports as difficulty 0 with a group size of 0.
    public static FrozenDictionary<uint, (uint DifficultyId, uint MaxPlayers)> DefaultInstanceDifficulty
        = FrozenDictionary<uint, (uint DifficultyId, uint MaxPlayers)>.Empty;
    // Every (map, difficulty) row of the same file with its MaxPlayers, to tell whether an instance
    // has the heroic or 25-player difficulty the legacy server put the player in.
    public static FrozenDictionary<(uint MapId, uint DifficultyId), uint> InstanceDifficultySizes
        = FrozenDictionary<(uint MapId, uint DifficultyId), uint>.Empty;
    // The client's own reset period of each (map, difficulty) row, in seconds, for the calendar's
    // raid resets. Rows that never reset are left out.
    public static FrozenDictionary<(uint MapId, uint DifficultyId), uint> InstanceResetPeriods
        = FrozenDictionary<(uint MapId, uint DifficultyId), uint>.Empty;

    /// <summary>
    /// A 3.3.5a instance difficulty, 0-1 in a dungeon (normal, heroic) and 0-3 in a raid (10, 25,
    /// 10 heroic, 25 heroic), as the modern client numbers it on that map, with its group size.
    /// 0 keeps the map's first difficulty; a map that is no instance is (0, 0).
    /// </summary>
    public static (uint DifficultyId, uint GroupSize) ModernInstanceDifficulty(uint mapId, uint legacyDifficulty)
    {
        (uint difficultyId, uint groupSize) = DefaultInstanceDifficulty.GetValueOrDefault(mapId);
        if (legacyDifficulty != 0 && difficultyId != 0)
        {
            uint modern = difficultyId is (uint)DifficultyModern.Normal or (uint)DifficultyModern.Heroic
                ? (uint)DifficultyModern.Heroic
                : (uint)RaidDifficulties.ToLegacyId((byte)legacyDifficulty);
            // An instance without that difficulty in the client's data keeps its first one.
            if (InstanceDifficultySizes.TryGetValue((mapId, modern), out uint size))
                return (modern, size);
        }
        return (difficultyId, groupSize);
    }

    /// Every currency the modern client can display on this build, keyed by currency id.
    public static FrozenDictionary<uint, CurrencyTypeRecord> CurrencyTypeStore
        = FrozenDictionary<uint, CurrencyTypeRecord>.Empty;

    /// The subset legacy carries as items in the currency-token slots, keyed by the legacy item
    /// id. 3.4.3's CurrencyTypes.db2 dropped the ItemID column that 3.3.5a's DBC had, so the
    /// pairing cannot be derived at runtime and ships as CSV/CurrencyTypes{expansion}.csv.
    public static FrozenDictionary<uint, CurrencyTypeRecord> CurrencyTypeByItemId
        = FrozenDictionary<uint, CurrencyTypeRecord>.Empty;
    // Modern AreaTrigger id -> the 3.3.5a-era id the legacy server's areatrigger_teleport
    // (and BattlegroundWS::HandleAreaTrigger) is keyed on. Cataclysm renumbered most static
    // triggers; the Classic clients ship the post-Cataclysm DB2 while legacy cores kept the
    // WotLK ids. Data-driven via CSV/AreaTriggerRemap*.csv — adding a remap needs no code.
    public static FrozenDictionary<uint, uint> AreaTriggerModernToLegacy = FrozenDictionary<uint, uint>.Empty;
    // Legacy area triggers the modern client cannot send at all, keyed by map. Cataclysm did not
    // only renumber Eye of the Storm's tower triggers, it moved them ~18 yd and dropped the WotLK
    // rows, so no id translation can work: the legacy server re-checks the player against its own
    // AreaTrigger.dbc position and rejects anything sent from the modern spot. The proxy watches
    // the player's movement instead and fires the legacy id when they actually stand on it.
    // Data-driven via CSV/AreaTriggerProximity*.csv — adding a trigger needs no code.
    public static FrozenDictionary<uint, ProximityAreaTrigger[]> AreaTriggerProximityByMap
        = FrozenDictionary<uint, ProximityAreaTrigger[]>.Empty;
    public static FrozenDictionary<uint, ChatChannel> ChatChannels = FrozenDictionary<uint, ChatChannel>.Empty;
    // Item -> its on-use spells and their slots, from the item queries. An inner map is never
    // changed once it is in the store (SaveItemEffectSlot replaces it), so a session can walk one
    // while another session adds a slot.
    public static ConcurrentDictionary<uint, Dictionary<uint, byte>> ItemEffects = [];
    // Maps a legacy (1.12) spell id to its modern client spell id, populated when an item-effect
    // divergence is detected (SoM 1.14.1+ renumbered some on-use spells like Diamond Flask).
    // Used to translate aura spell ids on the way out so the modern client recognizes the buff icon.
    // Written by any session, so concurrent like the template stores (issue #355).
    public static ConcurrentDictionary<uint, uint> LegacyToModernSpellId = [];
    public static FrozenDictionary<uint, uint> ItemEnchantVisuals = FrozenDictionary<uint, uint>.Empty;
    public static FrozenDictionary<uint, uint> SpellVisuals = FrozenDictionary<uint, uint>.Empty;
    public static FrozenDictionary<uint, uint> SpellXSpellVisualToSpellVisual = FrozenDictionary<uint, uint>.Empty;
    public static FrozenSet<uint> MissileSpellVisuals = FrozenSet<uint>.Empty;
    public static FrozenDictionary<uint, uint> LearnSpells = FrozenDictionary<uint, uint>.Empty;
    public static FrozenDictionary<uint, uint> TotemSpells = FrozenDictionary<uint, uint>.Empty;
    public static FrozenDictionary<uint, uint> Gems = FrozenDictionary<uint, uint>.Empty;
    // BarberShopStyle.dbc, keyed by PackBarberShopStyleKey(type, race, sex, data). The legacy
    // barber validates the row ids the client sends against its own DBC, so the proxy has to
    // turn the modern choice values back into row ids. See CSV/BarberShopStyle*.csv.
    public static FrozenDictionary<uint, uint> BarberShopStyles = FrozenDictionary<uint, uint>.Empty;
    public static FrozenDictionary<ushort, uint> GlyphSpellById = FrozenDictionary<ushort, uint>.Empty;
    public static FrozenSet<int> Heirlooms = FrozenSet<int>.Empty;
    public static FrozenSet<uint> Toys = FrozenSet<uint>.Empty;
    public static FrozenDictionary<uint, BattlePetSpeciesInfo> BattlePetSpeciesBySummonSpell
        = FrozenDictionary<uint, BattlePetSpeciesInfo>.Empty;
    public static FrozenSet<uint> MountSpells = FrozenSet<uint>.Empty;
    public static FrozenDictionary<uint, CreatureDisplayInfo> CreatureDisplayInfos = FrozenDictionary<uint, CreatureDisplayInfo>.Empty;
    public static FrozenDictionary<uint, CreatureModelCollisionHeight> CreatureModelCollisionHeights = FrozenDictionary<uint, CreatureModelCollisionHeight>.Empty;
    public static FrozenDictionary<uint, uint> TransportPeriods = FrozenDictionary<uint, uint>.Empty;
    public static FrozenSet<uint> WmoGameObjectDisplays = FrozenSet<uint>.Empty;
    public static FrozenDictionary<uint, string> AreaNames = FrozenDictionary<uint, string>.Empty;
    public static FrozenDictionary<uint, uint> RaceFaction = FrozenDictionary<uint, uint>.Empty;
    public static FrozenSet<uint> DispellSpells = FrozenSet<uint>.Empty;
    public static Dictionary<uint, ImmutableArray<float>> SpellEffectPoints = [];
    public static FrozenSet<uint> StackableAuras = FrozenSet<uint>.Empty;
    public static FrozenSet<uint> MountAuras = FrozenSet<uint>.Empty;
    public static FrozenSet<uint> NextMeleeSpells = FrozenSet<uint>.Empty;
    public static FrozenSet<uint> AutoRepeatSpells = FrozenSet<uint>.Empty;
    public static FrozenSet<uint> CooldownOnEventSpells = FrozenSet<uint>.Empty;
    public static FrozenSet<uint> AuraSpells = FrozenSet<uint>.Empty;
    public static FrozenSet<uint> PassiveSpells = FrozenSet<uint>.Empty;
    public static FrozenDictionary<uint, int> AuraDurations = FrozenDictionary<uint, int>.Empty;
    public static FrozenDictionary<uint, TaxiPath> TaxiPaths = FrozenDictionary<uint, TaxiPath>.Empty;
    // Adjacency matrix indexed by taxi node id, so it must span the highest id in
    // TaxiNodes{N}.csv -- 87 on vanilla, 220 on TBC, 440 on WotLK. Sized from the
    // data by LoadTaxiPathNodesGraph rather than a literal; the old fixed 250 was
    // short of WotLK and turned correct data into a startup crash.
    public static int[,] TaxiNodesGraph = new int[1, 1];
    public static FrozenDictionary<uint /*questId*/, uint /*questBit*/> QuestBits = FrozenDictionary<uint, uint>.Empty;
    public static FrozenDictionary<int /*worldMapAreaId (legacy 3.3.5a)*/, int /*uiMapId (modern build)*/> WorldMapAreaIDToUiMapID = FrozenDictionary<int, int>.Empty;

    // From Server. Written by whichever session's legacy thread gets the answer and read by every
    // session, which a session's executor does not serialise: two clients loading the same area
    // corrupted a plain Dictionary here (issue #355).
    public static ConcurrentDictionary<uint, ItemTemplate> ItemTemplates = [];
    public static ConcurrentDictionary<uint, CreatureTemplate> CreatureTemplates = [];
    public static ConcurrentDictionary<uint, QuestTemplate> QuestTemplates = [];
    public static ConcurrentDictionary<uint, string> ItemNames = [];

    #region GettersAndSetters
    public static void StoreItemName(uint entry, string name)
    {
        ItemNames[entry] = name;
    }

    public static string GetItemName(uint entry)
    {
        if (ItemNames.TryGetValue(entry, out var data))
            return data;

        ItemTemplate? template = GetItemTemplate(entry);
        if (template != null)
            return template.Name[0];

        return "";
    }

    public static void StoreItemTemplate(uint entry, ItemTemplate template)
    {
        ItemTemplates[entry] = template;
    }

    public static ItemTemplate? GetItemTemplate(uint entry)
    {
        if (ItemTemplates.TryGetValue(entry, out var data))
            return data;

        return null;
    }

    /// <summary>
    /// An item's base level and where it is worn: as the server described it when it did, else
    /// from the client's own item data.
    /// </summary>
    public static bool TryGetItemLevel(uint entry, out InventoryType inventoryType, out uint itemLevel)
    {
        if (ItemTemplates.TryGetValue(entry, out var template))
        {
            inventoryType = (InventoryType)template.InventoryType;
            itemLevel = template.ItemLevel;
            return true;
        }
        if (ItemSparseRecordsStore.TryGetValue(entry, out var row))
        {
            inventoryType = (InventoryType)row.InventoryType;
            itemLevel = row.ItemLevel;
            return true;
        }
        inventoryType = InventoryType.NonEquip;
        itemLevel = 0;
        return false;
    }

    /// <summary>
    /// A weapon's attack delay in milliseconds, 0 for an item without one: as the server
    /// described it when it did, else from the client's own item data.
    /// </summary>
    public static bool TryGetItemDelay(uint entry, out uint delay)
    {
        if (ItemTemplates.TryGetValue(entry, out var template))
        {
            delay = template.Delay;
            return true;
        }
        if (ItemSparseRecordsStore.TryGetValue(entry, out var row))
        {
            delay = row.Delay;
            return true;
        }
        delay = 0;
        return false;
    }

    public static void StoreQuestTemplate(uint entry, QuestTemplate template)
    {
        QuestTemplates[entry] = template;
    }

    public static QuestTemplate? GetQuestTemplate(uint entry)
    {
        QuestTemplate? data;
        if (QuestTemplates.TryGetValue(entry, out data))
            return data;
        return null;
    }

    public static uint? GetUniqueQuestBit(uint questId)
    {
        if (!QuestBits.TryGetValue(questId, out var result))
            return null;

        return result;
    }
    public static void StoreCreatureTemplate(uint entry, CreatureTemplate template)
    {
        CreatureTemplates[entry] = template;
    }

    public static CreatureTemplate? GetCreatureTemplate(uint entry)
    {
        if (CreatureTemplates.TryGetValue(entry, out var data))
            return data;

        return null;
    }

    public static uint GetItemDisplayId(uint entry)
    {
        if (ItemDisplayIdStore.TryGetValue(entry, out var displayId))
            return displayId;
        return 0;
    }

    public static uint GetItemIdWithDisplayId(uint displayId)
    {
        foreach (var item in ItemDisplayIdStore)
        {
            if (item.Value == displayId)
                return item.Key;
        }
        return 0;
    }

    public static ItemAppearance? GetItemAppearanceByDisplayId(uint displayId)
    {
        lock (ItemRecordLock)
        {
            foreach (var item in ItemAppearanceStore)
            {
                if (item.Value.ItemDisplayInfoID == (int)displayId)
                    return item.Value;
            }
        }
        return null;
    }

    public static uint GetItemIconFileDataIdByDisplayId(uint displayId)
    {
        uint fileDataId;
        if (ItemDisplayIdToFileDataIdStore.TryGetValue(displayId, out fileDataId))
            return fileDataId;
        return 0;
    }

    public static ItemModifiedAppearance? GetItemModifiedAppearance(uint id)
        => ItemModifiedAppearanceStore.TryGetValue(id, out var appearance) ? appearance : null;

    public static ItemModifiedAppearance? GetItemModifiedAppearanceByItemId(uint itemId)
        => ItemModifiedAppearanceByItemStore.TryGetValue(itemId, out var appearance) ? appearance : null;

    public static ItemEffect? GetItemEffectByItemId(uint itemId, byte slot)
    {
        lock (ItemRecordLock)
        {
            foreach (var item in ItemEffectStore)
            {
                if (item.Value.ParentItemID == itemId && item.Value.LegacySlotIndex == slot)
                    return item.Value;
            }
        }
        return null;
    }

    // ITEM_SPELLTRIGGER_ON_USE = 0. Used when CMSG_USE_TOY has no bag copy on this
    // character and the spell is already in the 3.3.5a spellbook (native Use Toy).
    public static bool TryGetItemOnUseSpellId(uint itemId, out uint spellId)
    {
        spellId = 0;
        ItemEffect? best = null;
        lock (ItemRecordLock)
        {
            foreach (var item in ItemEffectStore)
            {
                var effect = item.Value;
                if (effect.ParentItemID != (int)itemId || effect.TriggerType != 0 || effect.SpellID <= 0)
                    continue;
                if (best == null || effect.LegacySlotIndex < best.LegacySlotIndex)
                    best = effect;
            }
        }
        if (best == null)
            return false;
        spellId = (uint)best.SpellID;
        return true;
    }

    // Caller-provided cursor turns the linear ContainsKey scan from O(N) per call
    // into amortized O(1). Append-only callers (hotfix RecordIDs) would otherwise
    // re-scan from `after+1` every time, doing O(N²) work over a session. The
    // cursor is just a hint — correctness is preserved by walking past any
    // occupied slots from there. Pass `ref` to a static field per store.
    private static uint _hotfixesCursor;
    private static uint _itemEffectCursor;
    private static uint _itemAppearanceCursor;
    private static uint _itemModifiedAppearanceCursor;

    public static uint GetFirstFreeId<T>(IDictionary<uint, T> dict, ref uint cursor, uint after = 0)
    {
        uint candidate = after + 1;
        if (cursor > candidate)
            candidate = cursor;
        while (dict.ContainsKey(candidate))
            candidate++;
        cursor = candidate + 1;
        return candidate;
    }

    public static void SaveItemEffectSlot(uint itemId, uint spellId, byte slot)
    {
        // A slot goes into a copy of the item's map, never into the map in the store. The same
        // answer again, which is what every later session's query gets, keeps the map as it is.
        ItemEffects.AddOrUpdate(itemId,
            static (_, added) => new Dictionary<uint, byte> { [added.SpellId] = added.Slot },
            static (_, map, added) =>
            {
                if (map.TryGetValue(added.SpellId, out byte known) && known == added.Slot)
                    return map;
                return new Dictionary<uint, byte>(map) { [added.SpellId] = added.Slot };
            },
            (SpellId: spellId, Slot: slot));
    }

    public static byte GetItemEffectSlot(uint itemId, uint spellId)
    {
        if (ItemEffects.TryGetValue(itemId, out var slots) && slots.TryGetValue(spellId, out byte slot))
            return slot;
        return 0;
    }

    public static Dictionary<uint, byte>? GetItemEffectSlotMap(uint itemId)
    {
        ItemEffects.TryGetValue(itemId, out var inner);
        return inner;
    }

    /// <summary>
    /// Returns the modern (post-SoM-1.14.1 renumber) spell id for a legacy spell id, or the
    /// input unchanged if no remap is known. Populated by <see cref="GenerateItemEffectUpdateIfNeeded"/>
    /// at item-query time.
    /// </summary>
    public static uint GetModernSpellId(uint legacySpellId)
    {
        if (LegacyToModernSpellId.TryGetValue(legacySpellId, out var modern))
            return modern;
        return legacySpellId;
    }

    public static uint GetItemEnchantVisual(uint enchantId)
    {
        uint visualId;
        if (ItemEnchantVisuals.TryGetValue(enchantId, out visualId))
            return visualId;
        return 0;
    }

    // PLAYER_VISIBLE_ITEM_X_ENCHANTMENT (3.x and 4.x servers) holds the permanent enchant in its low
    // half and the temporary one in its high half (Player::SetVisibleItemSlot). The temporary one
    // shows, as on the older layout's two fields.
    public static uint GetVisibleItemEnchantVisual(uint packedEnchants)
    {
        uint visualId = GetItemEnchantVisual(packedEnchants >> 16);
        return visualId != 0 ? visualId : GetItemEnchantVisual(packedEnchants & 0xFFFF);
    }

    public static uint GetSpellVisual(uint spellId)
    {
        uint visual;
        if (SpellVisuals.TryGetValue(spellId, out visual))
            return visual;
        return 0;
    }

    public static bool IsMissileSpellVisual(uint spellXSpellVisualId)
    {
        if (spellXSpellVisualId == 0)
            return false;
        if (!SpellXSpellVisualToSpellVisual.TryGetValue(spellXSpellVisualId, out var visualId))
            return false;
        return MissileSpellVisuals.Contains(visualId);
    }

    /// <summary>
    /// Gets the base duration for an aura spell in milliseconds.
    /// Used as a fallback when the server doesn't provide duration info (e.g., enemy debuffs in Vanilla).
    /// Durations are loaded from AuraDurations{expansion}.csv, sourced from LibClassicDurations.
    /// </summary>
    public static int GetAuraSpellDuration(uint spellId)
    {
        if (AuraDurations.TryGetValue(spellId, out int duration))
            return duration;

        return 0;
    }

    public static int GetTotemSlotForSpell(uint spellId)
    {
        uint slot;
        if (TotemSpells.TryGetValue(spellId, out slot))
            return (int)slot;
        return -1;
    }

    public static uint GetRealSpell(uint learnSpellId)
    {
        uint realSpellId;
        if (LearnSpells.TryGetValue(learnSpellId, out realSpellId))
            return realSpellId;
        return learnSpellId;
    }

    public static uint GetGemFromEnchantId(uint enchantId)
    {
        uint itemId;
        if (Gems.TryGetValue(enchantId, out itemId))
            return itemId;
        return 0;
    }

    /// <summary>
    /// Packs a BarberShopStyle lookup key. The four parts are all byte-ranged in 3.3.5a.
    /// </summary>
    private static uint PackBarberShopStyleKey(byte type, byte race, byte sex, byte data)
        => (uint)type << 24 | (uint)race << 16 | (uint)sex << 8 | data;

    /// <summary>
    /// Reverse BarberShopStyle lookup: turns a legacy appearance byte back into the DBC row id
    /// the legacy server expects in CMSG_ALTER_APPEARANCE. Types are 0 hair style, 2 facial hair,
    /// 3 skin colour. Returns 0 when the combination has no row, which the legacy server accepts
    /// for skin colour and rejects for the other two.
    /// </summary>
    public static uint GetBarberShopStyleId(byte type, Race race, Gender sex, byte data)
    {
        if (BarberShopStyles.TryGetValue(PackBarberShopStyleKey(type, (byte)race, (byte)sex, data), out uint id))
            return id;
        return 0;
    }

    public static float GetUnitCompleteDisplayScale(uint displayId)
    {
        var displayData = GetDisplayInfo(displayId);
        if (displayData.ModelId == 0)
            return 1.0f;

        var modelData = GetModelData(displayId);
        return displayData.DisplayScale * modelData.ModelScale;
    }


    public static CreatureDisplayInfo GetDisplayInfo(uint displayId)
    {
        if (CreatureDisplayInfos.TryGetValue(displayId, out var info))
            return info;
        return new CreatureDisplayInfo(0, 1.0f);
    }

    public static CreatureModelCollisionHeight GetModelData(uint modelId)
    {
        if (CreatureModelCollisionHeights.TryGetValue(modelId, out var info))
            return info;
        return new CreatureModelCollisionHeight(1.0f, 0, 0);
    }

    public static uint GetTransportPeriod(uint entry)
    {
        uint period;
        if (TransportPeriods.TryGetValue(entry, out period))
            return period;
        return 0;
    }

    /// <summary>
    /// True when the GameObject display is a WMO map object rather than an M2 doodad.
    /// Derived from GameObjectDisplayInfo.ModelName's file extension; see
    /// CSV/WmoGameObjectDisplays.csv.
    /// </summary>
    public static bool IsWmoGameObjectDisplay(int displayId)
        => displayId > 0 && WmoGameObjectDisplays.Contains((uint)displayId);

    public static string GetAreaName(uint id)
    {
        string? name;
        if (AreaNames.TryGetValue(id, out name))
            return name;
        return "";
    }

    public static uint GetFactionForRace(uint race)
    {
        uint faction;
        if (RaceFaction.TryGetValue(race, out faction))
            return faction;
        return 1;
    }

    public static uint GetBattlegroundIdFromMapId(uint mapId)
    {
        foreach (var bg in Battlegrounds)
        {
            if (bg.Value.MapIds.Contains(mapId))
                return bg.Key;
        }
        return 0;
    }

    public static uint GetMapIdFromBattlegroundId(uint bgId)
    {
        Battleground? bg;
        if (Battlegrounds.TryGetValue(bgId, out bg))
            return bg.MapIds[0];
        return 0;
    }

    public static uint GetChatChannelIdFromName(string name)
    {
        foreach (var channel in ChatChannels)
        {
            if (name.Contains(channel.Value.Name))
                return channel.Key;
        }
        return 0;
    }

    public static List<ChatChannel> GetChatChannelsWithFlags(ChannelFlags flags)
    {
        List<ChatChannel> channels = new List<ChatChannel>();
        foreach (var channel in ChatChannels)
        {
            if ((channel.Value.Flags & flags) == flags)
                channels.Add(channel.Value);
        }
        return channels;
    }

    public static bool IsAllianceRace(Race raceId)
    {
        switch (raceId)
        {
            case Race.Human:
            case Race.Dwarf:
            case Race.NightElf:
            case Race.Gnome:
            case Race.Draenei:
            case Race.Worgen:
                return true;
        }
        return false;
    }

    public static bool IsHordeRace(Race raceId)
    {
        switch (raceId)
        {
            case Race.Orc:
            case Race.Undead:
            case Race.Tauren:
            case Race.Troll:
            case Race.BloodElf:
            case Race.Goblin:
                return true;
        }
        return false;
    }

    public static BroadcastText? GetBroadcastText(uint entry)
        => _broadcastTextRegistry.Get(entry);

    /// <summary>
    /// True for an id the proxy derived from a greeting's text. Only the text can produce it, so a
    /// proxy that has not seen that text since it started has no row for the id.
    /// </summary>
    public static bool IsDerivedBroadcastTextId(uint entry)
        => entry >= BroadcastTextRegistry.DerivedIdBase;

    public static uint GetBroadcastTextId(string maleText, string femaleText, uint language, ushort[] emoteDelays, ushort[] emotes)
        => _broadcastTextRegistry.Resolve(maleText, femaleText, language, emoteDelays, emotes);
    #endregion
    #region Loading
    private static int EstimateBytesPerField(Type type)
    {
        if (type == typeof(byte) || type == typeof(sbyte) || type == typeof(bool))
            return 4;
        if (type == typeof(short) || type == typeof(ushort))
            return 6;
        if (type == typeof(int) || type == typeof(uint))
            return 10;
        if (type == typeof(long) || type == typeof(ulong))
            return 18;
        if (type == typeof(float))
            return 12;
        if (type == typeof(double))
            return 20;
        if (type == typeof(string))
            return 30;
        if (type.IsArray)
            return EstimateBytesPerField(type.GetElementType()!) * 4; // assume ~4 elements avg
        return 10;
    }

    // Tells the trimmer to keep the public fields/properties the row-size estimate reflects over.
    private const DynamicallyAccessedMemberTypes RowMembers =
        DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties;

    private static int EstimateAvgBytesPerRow<[DynamicallyAccessedMembers(RowMembers)] T>()
    {
        int bytes = 0;
        foreach (var field in typeof(T).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
        {
            bytes += EstimateBytesPerField(field.FieldType) + 1; // +1 for separator
        }
        foreach (var prop in typeof(T).GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
        {
            bytes += EstimateBytesPerField(prop.PropertyType) + 1;
        }
        return Math.Max(bytes, 8) + 2; // +2 for newline, min 8 bytes
    }

    private static int EstimateRowCount(string path, int avgBytesPerRow)
    {
        var fileSize = new FileInfo(path).Length;
        return (int)(fileSize / avgBytesPerRow);
    }

    private static int EstimateRowCount<[DynamicallyAccessedMembers(RowMembers)] T>(string path) => EstimateRowCount(path, EstimateAvgBytesPerRow<T>());

    // A concurrent item record store sized for its CSV. Grown row by row instead, it leaves about
    // three times its final size behind as garbage (GameDataStoreBuildBenchmarks).
    private static ConcurrentDictionary<uint, T> NewItemRecordStore<[DynamicallyAccessedMembers(RowMembers)] T>(string path)
        => new(Environment.ProcessorCount, EstimateRowCount<T>(path));

    public static void LoadEverything()
    {
        long startTime = Stopwatch.GetTimestamp();
        GameDataLogMessages.LoadingDataFiles(_melStorage, _sourceFile, _netDirNone);

        Parallel.Invoke(
            LoadBuildAuthSeeds,
            LoadBroadcastTexts,
            LoadItemDisplayIds,
            LoadItemRecords,
            LoadItemSparseRecords,
            LoadItemAppearance,
            LoadItemModifiedAppearance,
            LoadItemEffect,
            LoadItemSpellsData,
            LoadItemDisplayIdToFileDataId,
            LoadAreaTriggerRemap,
            LoadAreaTriggerProximity,
            AuraSpellRemap.Load,
            ExploredZoneRemap.Load,
            LoadBattlegrounds,
            LoadMapDifficulties,
            LoadCurrencyTypes,
            LoadChatChannels,
            LoadItemEnchantVisuals,
            LoadLearnSpells,
            LoadTotemSpells,
            LoadGems,
            LoadBarberShopStyles,
            LoadGlyphProperties,
            LoadHeirlooms,
            LoadToys,
            LoadBattlePetSpecies,
            LoadMountSpells,
            LoadCreatureDisplayInfo,
            LoadCreatureModelCollisionHeights,
            LoadTransports,
            LoadWmoGameObjectDisplays,
            LoadAreaNames,
            LoadRaceFaction,
            LoadDispellSpells,
            LoadSpellEffectPoints,
            LoadStackableAuras,
            LoadMountAuras,
            LoadMeleeSpells,
            LoadAutoRepeatSpells,
            LoadCooldownOnEventSpells,
            LoadAuraSpells,
            LoadPassiveSpells,
            LoadAuraDurations,
            LoadTaxiPaths,
            LoadTaxiPathNodesGraph,
            LoadQuestBits,
            LoadWorldMapAreaIDToUiMapID,
            LoadFactionReputation,
            LoadHotfixes
        );

        GameDataLogMessages.FinishedLoadingData(_melStorage, _sourceFile, _netDirNone, Stopwatch.GetElapsedTime(startTime).TotalMilliseconds);
    }

    public static void LoadBuildAuthSeeds()
    {
        var path = Path.Combine("CSV", $"BuildAuthSeeds.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this build: either the client's own DB2 already carries these
            // rows, or the table has no overrides for this expansion. Nothing to load.
            // See scripts/compare-hotfix-csv.py.
            return;
        }


        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);

        foreach (var row in reader)
        {
            uint build = uint.Parse(row[0].Span);
            string platform = row[1].ToString(); // Need string for dictionary key
            byte[] seed = row[2].ToString().ParseAsByteArray(); // Need string for this extension method

            if (!BuildAuthSeeds.TryGetValue(build, out var seeds))
            {
                seeds = new Dictionary<string, byte[]>();
                BuildAuthSeeds.Add(build, seeds);
            }
            seeds.Add(platform, seed);
        }
    }

    public static void LoadBroadcastTexts()
    {
        var path = Path.Combine("CSV", $"BroadcastTexts{LegacyVersion.ExpansionVersion}.csv");

        // The client ships no BroadcastText rows of its own. Without the file every greeting
        // still gets a stable id, derived from its text; with it, a stock greeting keeps the id
        // the original data gave it. See scripts/build-broadcast-texts-csv.py.
        _broadcastTextRegistry = new BroadcastTextRegistry(File.Exists(path) ? ReadBroadcastTexts(path) : []);
    }

    internal static List<BroadcastText> ReadBroadcastTexts(string path)
    {
        List<BroadcastText> texts = [];
        using var reader = Sep.Reader(o => o with { HasHeader = true, Unescape = true }).FromFile(path);

        foreach (var row in reader)
        {
            BroadcastText broadcastText = new BroadcastText();
            broadcastText.Entry = UInt32.Parse(row[0].Span);
            broadcastText.MaleText = row[1].Span.ToString(); // Need string for text processing
            broadcastText.FemaleText = row[2].Span.ToString(); // Need string for text processing
            broadcastText.Language = UInt32.Parse(row[3].Span);
            broadcastText.Emotes[0] = UInt16.Parse(row[4].Span);
            broadcastText.Emotes[1] = UInt16.Parse(row[5].Span);
            broadcastText.Emotes[2] = UInt16.Parse(row[6].Span);
            broadcastText.EmoteDelays[0] = UInt16.Parse(row[7].Span);
            broadcastText.EmoteDelays[1] = UInt16.Parse(row[8].Span);
            broadcastText.EmoteDelays[2] = UInt16.Parse(row[9].Span);
            texts.Add(broadcastText);
        }

        return texts;
    }

    public static void LoadCurrencyTypes()
    {
        var path = Path.Combine("CSV", $"CurrencyTypes{ModernVersion.ExpansionVersion}.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this build: the expansion has no item-backed currencies to bridge.
            return;
        }

        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        int estimate = EstimateRowCount(path, 48);
        var byId = new Dictionary<uint, CurrencyTypeRecord>(estimate);
        var byItemId = new Dictionary<uint, CurrencyTypeRecord>(estimate);
        foreach (var row in reader)
        {
            uint currencyId = uint.Parse(row[0].Span);
            uint itemId = uint.Parse(row[1].Span);
            uint maxQuantity = uint.Parse(row[2].Span);

            var record = new CurrencyTypeRecord(currencyId, itemId, maxQuantity);
            byId[currencyId] = record;

            // Honor and arena points carry item id 0: legacy keeps them in player fields rather
            // than the currency-token slots, so they must not be picked up by the token sweep.
            if (itemId != 0)
                byItemId[itemId] = record;
        }

        CurrencyTypeStore = byId.ToFrozenDictionary();
        CurrencyTypeByItemId = byItemId.ToFrozenDictionary();
    }

    public static void LoadItemDisplayIds()
    {
        var path = Path.Combine("CSV", $"ItemIdToDisplayId{ModernVersion.ExpansionVersion}.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this build: either the client's own DB2 already carries these
            // rows, or the table has no overrides for this expansion. Nothing to load.
            // See scripts/compare-hotfix-csv.py.
            return;
        }

        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        var dict = new Dictionary<uint, uint>(EstimateRowCount(path, 20));
        foreach (var row in reader)
        {
            uint entry = uint.Parse(row[0].Span);
            uint displayId = uint.Parse(row[1].Span);
            dict.Add(entry, displayId);
        }

        ItemDisplayIdStore = dict.ToFrozenDictionary();
    }

    public static void LoadItemRecords()
    {
        var path = Path.Combine("CSV", $"Item{ModernVersion.ExpansionVersion}.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this build: either the client's own DB2 already carries these
            // rows, or the table has no overrides for this expansion. Nothing to load.
            // See scripts/compare-hotfix-csv.py.
            return;
        }

        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        ItemRecordsStore = NewItemRecordStore<ItemRecord>(path);

        foreach (var row in reader)
        {
            ItemRecord item = new();
            item.Id = int.Parse(row[0].Span);
            item.ClassId = byte.Parse(row[1].Span);
            item.SubclassId = byte.Parse(row[2].Span);
            item.Material = byte.Parse(row[3].Span);
            item.InventoryType = sbyte.Parse(row[4].Span);
            item.RequiredLevel = int.Parse(row[5].Span);
            item.SheatheType = byte.Parse(row[6].Span);
            item.RandomProperty = ushort.Parse(row[7].Span);
            item.ItemRandomSuffixGroupId = ushort.Parse(row[8].Span);
            item.SoundOverrideSubclassId = sbyte.Parse(row[9].Span);
            item.ScalingStatDistributionId = ushort.Parse(row[10].Span);
            item.IconFileDataId = int.Parse(row[11].Span);
            item.ItemGroupSoundsId = byte.Parse(row[12].Span);
            item.ContentTuningId = int.Parse(row[13].Span);
            item.MaxDurability = uint.Parse(row[14].Span);
            item.AmmoType = byte.Parse(row[15].Span);
            item.DamageType[0] = byte.Parse(row[16].Span);
            item.DamageType[1] = byte.Parse(row[17].Span);
            item.DamageType[2] = byte.Parse(row[18].Span);
            item.DamageType[3] = byte.Parse(row[19].Span);
            item.DamageType[4] = byte.Parse(row[20].Span);
            item.Resistances[0] = short.Parse(row[21].Span);
            item.Resistances[1] = short.Parse(row[22].Span);
            item.Resistances[2] = short.Parse(row[23].Span);
            item.Resistances[3] = short.Parse(row[24].Span);
            item.Resistances[4] = short.Parse(row[25].Span);
            item.Resistances[5] = short.Parse(row[26].Span);
            item.Resistances[6] = short.Parse(row[27].Span);
            item.MinDamage[0] = ushort.Parse(row[28].Span);
            item.MinDamage[1] = ushort.Parse(row[29].Span);
            item.MinDamage[2] = ushort.Parse(row[30].Span);
            item.MinDamage[3] = ushort.Parse(row[31].Span);
            item.MinDamage[4] = ushort.Parse(row[32].Span);
            item.MaxDamage[0] = ushort.Parse(row[33].Span);
            item.MaxDamage[1] = ushort.Parse(row[34].Span);
            item.MaxDamage[2] = ushort.Parse(row[35].Span);
            item.MaxDamage[3] = ushort.Parse(row[36].Span);
            item.MaxDamage[4] = ushort.Parse(row[37].Span);

            ItemRecordsStore.TryAdd((uint)item.Id, item);
        }
    }

    public static void LoadItemSparseRecords()
    {
        var path = Path.Combine("CSV", $"ItemSparse{ModernVersion.ExpansionVersion}.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this build: either the client's own DB2 already carries these
            // rows, or the table has no overrides for this expansion. Nothing to load.
            // See scripts/compare-hotfix-csv.py.
            return;
        }

        using var reader = Sep.Reader(o => o with { HasHeader = true, Unescape = true }).FromFile(path);
        ItemSparseRecordsStore = NewItemRecordStore<ItemSparseRecord>(path);
        foreach (var row in reader)
        {

            ItemSparseRecord item = new();
            item.Id = int.Parse(row[0].Span);
            item.AllowableRace = long.Parse(row[1].Span);
            item.Description = row[2].ToString();
            item.Name4 = row[3].ToString();
            item.Name3 = row[4].ToString();
            item.Name2 = row[5].ToString();
            item.Name1 = row[6].ToString();
            item.DmgVariance = float.Parse(row[7].Span);
            item.DurationInInventory = uint.Parse(row[8].Span);
            item.QualityModifier = float.Parse(row[9].Span);
            item.BagFamily = uint.Parse(row[10].Span);
            item.RangeMod = float.Parse(row[11].Span);
            item.StatPercentageOfSocket[0] = float.Parse(row[12].Span);
            item.StatPercentageOfSocket[1] = float.Parse(row[13].Span);
            item.StatPercentageOfSocket[2] = float.Parse(row[14].Span);
            item.StatPercentageOfSocket[3] = float.Parse(row[15].Span);
            item.StatPercentageOfSocket[4] = float.Parse(row[16].Span);
            item.StatPercentageOfSocket[5] = float.Parse(row[17].Span);
            item.StatPercentageOfSocket[6] = float.Parse(row[18].Span);
            item.StatPercentageOfSocket[7] = float.Parse(row[19].Span);
            item.StatPercentageOfSocket[8] = float.Parse(row[20].Span);
            item.StatPercentageOfSocket[9] = float.Parse(row[21].Span);
            item.StatPercentEditor[0] = int.Parse(row[22].Span);
            item.StatPercentEditor[1] = int.Parse(row[23].Span);
            item.StatPercentEditor[2] = int.Parse(row[24].Span);
            item.StatPercentEditor[3] = int.Parse(row[25].Span);
            item.StatPercentEditor[4] = int.Parse(row[26].Span);
            item.StatPercentEditor[5] = int.Parse(row[27].Span);
            item.StatPercentEditor[6] = int.Parse(row[28].Span);
            item.StatPercentEditor[7] = int.Parse(row[29].Span);
            item.StatPercentEditor[8] = int.Parse(row[30].Span);
            item.StatPercentEditor[9] = int.Parse(row[31].Span);
            item.Stackable = int.Parse(row[32].Span);
            item.MaxCount = int.Parse(row[33].Span);
            item.RequiredAbility = uint.Parse(row[34].Span);
            item.SellPrice = uint.Parse(row[35].Span);
            item.BuyPrice = uint.Parse(row[36].Span);
            item.VendorStackCount = uint.Parse(row[37].Span);
            item.PriceVariance = float.Parse(row[38].Span);
            item.PriceRandomValue = float.Parse(row[39].Span);
            item.Flags[0] = uint.Parse(row[40].Span);
            item.Flags[1] = uint.Parse(row[41].Span);
            item.Flags[2] = uint.Parse(row[42].Span);
            item.Flags[3] = uint.Parse(row[43].Span);
            item.OppositeFactionItemId = int.Parse(row[44].Span);
            item.MaxDurability = uint.Parse(row[45].Span);
            item.ItemNameDescriptionId = ushort.Parse(row[46].Span);
            item.RequiredTransmogHoliday = ushort.Parse(row[47].Span);
            item.RequiredHoliday = ushort.Parse(row[48].Span);
            item.LimitCategory = ushort.Parse(row[49].Span);
            item.GemProperties = ushort.Parse(row[50].Span);
            item.SocketMatchEnchantmentId = ushort.Parse(row[51].Span);
            item.TotemCategoryId = ushort.Parse(row[52].Span);
            item.InstanceBound = ushort.Parse(row[53].Span);
            item.ZoneBound[0] = ushort.Parse(row[54].Span);
            item.ZoneBound[1] = ushort.Parse(row[55].Span);
            item.ItemSet = ushort.Parse(row[56].Span);
            item.LockId = ushort.Parse(row[57].Span);
            item.StartQuestId = ushort.Parse(row[58].Span);
            item.PageText = ushort.Parse(row[59].Span);
            item.Delay = ushort.Parse(row[60].Span);
            item.RequiredReputationId = ushort.Parse(row[61].Span);
            item.RequiredSkillRank = ushort.Parse(row[62].Span);
            item.RequiredSkill = ushort.Parse(row[63].Span);
            item.ItemLevel = ushort.Parse(row[64].Span);
            item.AllowableClass = short.Parse(row[65].Span);
            item.ItemRandomSuffixGroupId = ushort.Parse(row[66].Span);
            item.RandomProperty = ushort.Parse(row[67].Span);
            item.MinDamage[0] = ushort.Parse(row[68].Span);
            item.MinDamage[1] = ushort.Parse(row[69].Span);
            item.MinDamage[2] = ushort.Parse(row[70].Span);
            item.MinDamage[3] = ushort.Parse(row[71].Span);
            item.MinDamage[4] = ushort.Parse(row[72].Span);
            item.MaxDamage[0] = ushort.Parse(row[73].Span);
            item.MaxDamage[1] = ushort.Parse(row[74].Span);
            item.MaxDamage[2] = ushort.Parse(row[75].Span);
            item.MaxDamage[3] = ushort.Parse(row[76].Span);
            item.MaxDamage[4] = ushort.Parse(row[77].Span);
            item.Resistances[0] = short.Parse(row[78].Span);
            item.Resistances[1] = short.Parse(row[79].Span);
            item.Resistances[2] = short.Parse(row[80].Span);
            item.Resistances[3] = short.Parse(row[81].Span);
            item.Resistances[4] = short.Parse(row[82].Span);
            item.Resistances[5] = short.Parse(row[83].Span);
            item.Resistances[6] = short.Parse(row[84].Span);
            item.ScalingStatDistributionId = ushort.Parse(row[85].Span);
            item.ExpansionId = byte.Parse(row[86].Span);
            item.ArtifactId = byte.Parse(row[87].Span);
            item.SpellWeight = byte.Parse(row[88].Span);
            item.SpellWeightCategory = byte.Parse(row[89].Span);
            item.SocketType[0] = byte.Parse(row[90].Span);
            item.SocketType[1] = byte.Parse(row[91].Span);
            item.SocketType[2] = byte.Parse(row[92].Span);
            item.SheatheType = byte.Parse(row[93].Span);
            item.Material = byte.Parse(row[94].Span);
            item.PageMaterial = byte.Parse(row[95].Span);
            item.PageLanguage = byte.Parse(row[96].Span);
            item.Bonding = byte.Parse(row[97].Span);
            item.DamageType = byte.Parse(row[98].Span);
            item.StatType[0] = sbyte.Parse(row[99].Span);
            item.StatType[1] = sbyte.Parse(row[100].Span);
            item.StatType[2] = sbyte.Parse(row[101].Span);
            item.StatType[3] = sbyte.Parse(row[102].Span);
            item.StatType[4] = sbyte.Parse(row[103].Span);
            item.StatType[5] = sbyte.Parse(row[104].Span);
            item.StatType[6] = sbyte.Parse(row[105].Span);
            item.StatType[7] = sbyte.Parse(row[106].Span);
            item.StatType[8] = sbyte.Parse(row[107].Span);
            item.StatType[9] = sbyte.Parse(row[108].Span);
            item.ContainerSlots = byte.Parse(row[109].Span);
            item.RequiredReputationRank = byte.Parse(row[110].Span);
            item.RequiredCityRank = byte.Parse(row[111].Span);
            item.RequiredHonorRank = byte.Parse(row[112].Span);
            item.InventoryType = byte.Parse(row[113].Span);
            item.OverallQualityId = byte.Parse(row[114].Span);
            item.AmmoType = byte.Parse(row[115].Span);
            item.StatValue[0] = short.Parse(row[116].Span);
            item.StatValue[1] = short.Parse(row[117].Span);
            item.StatValue[2] = short.Parse(row[118].Span);
            item.StatValue[3] = short.Parse(row[119].Span);
            item.StatValue[4] = short.Parse(row[120].Span);
            item.StatValue[5] = short.Parse(row[121].Span);
            item.StatValue[6] = short.Parse(row[122].Span);
            item.StatValue[7] = short.Parse(row[123].Span);
            item.StatValue[8] = short.Parse(row[124].Span);
            item.StatValue[9] = short.Parse(row[125].Span);
            item.RequiredLevel = sbyte.Parse(row[126].Span);
            ItemSparseRecordsStore.TryAdd((uint)item.Id, item);
        }
    }

    public static void LoadItemAppearance()
    {
        var path = Path.Combine("CSV", $"ItemAppearance{ModernVersion.ExpansionVersion}.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this build: either the client's own DB2 already carries these
            // rows, or the table has no overrides for this expansion. Nothing to load.
            // See scripts/compare-hotfix-csv.py.
            return;
        }

        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        ItemAppearanceStore = new Dictionary<uint, ItemAppearance>(EstimateRowCount<ItemAppearance>(path));
        foreach (var row in reader)
        {
            ItemAppearance appearance = new ItemAppearance();
            appearance.Id = int.Parse(row[0].Span);
            appearance.DisplayType = byte.Parse(row[1].Span);
            appearance.ItemDisplayInfoID = int.Parse(row[2].Span);
            appearance.DefaultIconFileDataID = int.Parse(row[3].Span);
            appearance.UiOrder = int.Parse(row[4].Span);
            ItemAppearanceStore.Add((uint)appearance.Id, appearance);
        }
    }

    public static void LoadItemModifiedAppearance()
    {
        var path = Path.Combine("CSV", $"ItemModifiedAppearance{ModernVersion.ExpansionVersion}.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this build: either the client's own DB2 already carries these
            // rows, or the table has no overrides for this expansion. Nothing to load.
            // See scripts/compare-hotfix-csv.py.
            return;
        }

        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        ItemModifiedAppearanceStore = NewItemRecordStore<ItemModifiedAppearance>(path);
        ItemModifiedAppearanceByItemStore = NewItemRecordStore<ItemModifiedAppearance>(path);
        foreach (var row in reader)
        {
            ItemModifiedAppearance modifiedAppearance = new ItemModifiedAppearance();
            modifiedAppearance.Id = int.Parse(row[0].Span);
            modifiedAppearance.ItemID = int.Parse(row[1].Span);
            modifiedAppearance.ItemAppearanceModifierID = int.Parse(row[2].Span);
            modifiedAppearance.ItemAppearanceID = int.Parse(row[3].Span);
            modifiedAppearance.OrderIndex = int.Parse(row[4].Span);
            modifiedAppearance.TransmogSourceTypeEnum = int.Parse(row[5].Span);
            ItemModifiedAppearanceStore.TryAdd((uint)modifiedAppearance.Id, modifiedAppearance);
            ItemModifiedAppearanceByItemStore.TryAdd((uint)modifiedAppearance.ItemID, modifiedAppearance);
        }
    }

    public static void LoadItemEffect()
    {
        var path = Path.Combine("CSV", $"ItemEffect{ModernVersion.ExpansionVersion}.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this build: either the client's own DB2 already carries these
            // rows, or the table has no overrides for this expansion. Nothing to load.
            // See scripts/compare-hotfix-csv.py.
            return;
        }

        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        foreach (var row in reader)
        {
            ItemEffect effect = new ItemEffect();
            effect.Id = int.Parse(row[0].Span);
            effect.LegacySlotIndex = byte.Parse(row[1].Span);
            effect.TriggerType = sbyte.Parse(row[2].Span);
            effect.Charges = short.Parse(row[3].Span);
            effect.CoolDownMSec = int.Parse(row[4].Span);
            effect.CategoryCoolDownMSec = int.Parse(row[5].Span);
            effect.SpellCategoryID = ushort.Parse(row[6].Span);
            effect.SpellID = int.Parse(row[7].Span);
            effect.ChrSpecializationID = ushort.Parse(row[8].Span);
            effect.ParentItemID = int.Parse(row[9].Span);
            ItemEffectStore.Add((uint)effect.Id, effect);
        }
    }

    public static void LoadItemSpellsData()
    {
        var path = Path.Combine("CSV", $"ItemSpellsData{ModernVersion.ExpansionVersion}.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this build: either the client's own DB2 already carries these
            // rows, or the table has no overrides for this expansion. Nothing to load.
            // See scripts/compare-hotfix-csv.py.
            return;
        }

        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        var dict = new Dictionary<uint, ItemSpellsData>(EstimateRowCount<ItemSpellsData>(path));
        foreach (var row in reader)
        {
            ItemSpellsData data = new ItemSpellsData();
            data.Id = int.Parse(row[0].Span);
            data.Category = int.Parse(row[1].Span);
            data.RecoveryTime = int.Parse(row[2].Span);
            data.CategoryRecoveryTime = int.Parse(row[3].Span);
            dict.Add((uint)data.Id, data);
        }
        ItemSpellsDataStore = dict.ToFrozenDictionary();
    }

    public static void LoadItemDisplayIdToFileDataId()
    {
        var path = Path.Combine("CSV", $"ItemDisplayIdToFileDataId{ModernVersion.ExpansionVersion}.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this build: either the client's own DB2 already carries these
            // rows, or the table has no overrides for this expansion. Nothing to load.
            // See scripts/compare-hotfix-csv.py.
            return;
        }

        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        var dict = new Dictionary<uint, uint>(EstimateRowCount(path, 20));
        foreach (var row in reader)
        {
            uint displayId = uint.Parse(row[0].Span);
            uint fileDataId = uint.Parse(row[1].Span);
            dict.Add(displayId, fileDataId);
        }

        ItemDisplayIdToFileDataIdStore = dict.ToFrozenDictionary();
    }

    // Builds the (itemId, slot) -> ItemEffect.RecordID lookup AddItemEffectRecord uses. It keeps
    // our hotfix RecordID aligned with the slot the client's pre-built ItemEffect-by-ParentItemID
    // index already points at — INSERT at a fresh ID (whether 1 or HotfixItemBegin+) does not
    // extend that index, so the tooltip "Use:" line stays blank even when the hotfix bytes are
    // byte-perfect (observed on 3.4.3 for items 38607 and 41751).
    public static void LoadItemEffectRecordIds()
    {
        ItemEffectRecordIdByItemSlot = BuildItemEffectRecordIds(ModernVersion.ExpansionVersion);
        Log.Print(LogType.Server,
            $"LoadItemEffectRecordIds: loaded {ItemEffectRecordIdByItemSlot.Count} (itemId, slot) -> RecordID entries.");
    }

    /// <summary>
    /// The record id <see cref="AddItemEffectRecord"/> gives an item and slot on a client of
    /// <paramref name="expansion"/>. A client keeps the records it is sent in its hotfix cache, so
    /// every id here is the same on every proxy run, whatever order the items come in:
    /// <list type="number">
    /// <item>the client's own row for the item and slot;</item>
    /// <item>otherwise 3.4.3's id for it, when the client's table has no row with that id;</item>
    /// <item>otherwise 3.4.3's id plus <see cref="ItemEffectMovedRecordIdOffset"/>, since the
    /// client has that id for another row (on 4.4.2, often another slot of the same item).</item>
    /// </list>
    /// An item and slot that neither table has is left out, and gets a free id.
    /// </summary>
    internal static FrozenDictionary<(uint itemId, byte slot), uint> BuildItemEffectRecordIds(byte expansion)
    {
        const byte wotlkClassic = 3;

        var own = ParseItemEffectRecordIds(expansion);
        if (expansion <= wotlkClassic)
            return own;

        var ownRecordIds = own.Values.ToHashSet();
        var ids = new Dictionary<(uint, byte), uint>(own);
        foreach (var (itemSlot, wotlkRecordId) in ParseItemEffectRecordIds(wotlkClassic))
        {
            if (ids.ContainsKey(itemSlot))
                continue;
            ids[itemSlot] = ownRecordIds.Contains(wotlkRecordId)
                ? ItemEffectMovedRecordIdOffset + wotlkRecordId
                : wotlkRecordId;
        }
        return ids.ToFrozenDictionary();
    }

    /// <summary>
    /// The (itemId, slot) -> record id lookup of one expansion's client, from the same
    /// <c>CSV/ItemEffect{expansion}.csv</c> that <see cref="LoadItemEffect"/> loads. Record ids
    /// are build-specific: the 4.4.2 client uses many of 3.4.3's ids for another slot of the same
    /// item, so a lookup from another build's table would overwrite that row (#187).
    /// </summary>
    internal static FrozenDictionary<(uint itemId, byte slot), uint> ParseItemEffectRecordIds(byte expansion)
    {
        var path = Path.Combine("CSV", $"ItemEffect{expansion}.csv");
        if (!File.Exists(path))
            return FrozenDictionary<(uint itemId, byte slot), uint>.Empty;

        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        var dict = new Dictionary<(uint, byte), uint>(EstimateRowCount(path, 50));
        foreach (var row in reader)
        {
            uint recordId = uint.Parse(row[0].Span);   // ID
            byte slot     = byte.Parse(row[1].Span);   // LegacySlotIndex
            uint itemId   = uint.Parse(row[9].Span);   // ParentItemID
            dict[(itemId, slot)] = recordId;
        }
        return dict.ToFrozenDictionary();
    }

    public static void LoadAreaTriggerRemap()
    {
        var path = Path.Combine("CSV", $"AreaTriggerRemap{ModernVersion.ExpansionVersion}.csv");
        if (!File.Exists(path))
        {
            AreaTriggerModernToLegacy = FrozenDictionary<uint, uint>.Empty;
            return;
        }

        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        var dict = new Dictionary<uint, uint>();

        foreach (var row in reader)
        {
            if (!uint.TryParse(row[0].Span, out uint modernId) ||
                !uint.TryParse(row[1].Span, out uint legacyId) ||
                modernId == 0 || legacyId == 0)
            {
                Log.Print(LogType.Error,
                    $"LoadAreaTriggerRemap: malformed row in {path}, skipping.");
                continue;
            }
            dict[modernId] = legacyId;
        }
        AreaTriggerModernToLegacy = dict.ToFrozenDictionary();
    }

    public static void LoadAreaTriggerProximity()
    {
        AreaTriggerProximityByMap = ParseAreaTriggerProximity(
            Path.Combine("CSV", $"AreaTriggerProximity{ModernVersion.ExpansionVersion}.csv"));
    }

    /// <summary>
    /// Reads one AreaTriggerProximity CSV. Split from <see cref="LoadAreaTriggerProximity"/> so a
    /// test can read the expansion-3 file without the process being built for that expansion.
    /// </summary>
    public static FrozenDictionary<uint, ProximityAreaTrigger[]> ParseAreaTriggerProximity(string path)
    {
        if (!File.Exists(path))
            return FrozenDictionary<uint, ProximityAreaTrigger[]>.Empty;

        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        var byMap = new Dictionary<uint, List<ProximityAreaTrigger>>();

        foreach (var row in reader)
        {
            if (!uint.TryParse(row[0].Span, out uint legacyId) ||
                !uint.TryParse(row[1].Span, out uint mapId) ||
                !float.TryParse(row[2].Span, NumberStyles.Float, CultureInfo.InvariantCulture, out float x) ||
                !float.TryParse(row[3].Span, NumberStyles.Float, CultureInfo.InvariantCulture, out float y) ||
                !float.TryParse(row[4].Span, NumberStyles.Float, CultureInfo.InvariantCulture, out float z) ||
                !float.TryParse(row[5].Span, NumberStyles.Float, CultureInfo.InvariantCulture, out float radius) ||
                legacyId == 0 || radius <= 0)
            {
                Log.Print(LogType.Error,
                    $"LoadAreaTriggerProximity: malformed row in {path}, skipping.");
                continue;
            }

            if (!byMap.TryGetValue(mapId, out var list))
                byMap[mapId] = list = [];
            list.Add(new ProximityAreaTrigger(legacyId, mapId, x, y, z, radius * radius));
        }

        // The per-map array is indexed by a 32-bit "currently inside" mask on the session.
        var result = new Dictionary<uint, ProximityAreaTrigger[]>(byMap.Count);
        foreach (var (mapId, list) in byMap)
        {
            if (list.Count > 32)
            {
                Log.Print(LogType.Error,
                    $"LoadAreaTriggerProximity: map {mapId} has {list.Count} triggers, only the first 32 are used.");
                list.RemoveRange(32, list.Count - 32);
            }
            result[mapId] = [.. list];
        }
        return result.ToFrozenDictionary();
    }

    public static void LoadBattlegrounds()
    {
        var path = Path.Combine("CSV", "Battlegrounds.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this build: either the client's own DB2 already carries these
            // rows, or the table has no overrides for this expansion. Nothing to load.
            // See scripts/compare-hotfix-csv.py.
            return;
        }

        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        var dict = new Dictionary<uint, Battleground>(EstimateRowCount<Battleground>(path));

        foreach (var row in reader)
        {
            Battleground bg = new Battleground();
            uint bgId = uint.Parse(row[0].Span);
            bg.IsArena = byte.Parse(row[1].Span) != 0;
            for (int i = 0; i < 6; i++)
            {
                uint mapId = uint.Parse(row[2 + i].Span);
                if (mapId != 0)
                    bg.MapIds.Add(mapId);
            }
            // Was a Trace.Assert. A malformed CSV row is a data problem, not a reason to
            // abort the process during startup — skip the row and say which one it was.
            if (bg.MapIds.Count == 0)
            {
                Log.Print(LogType.Error,
                    $"LoadBattlegrounds: battleground {bgId} has no map IDs in {path}, skipping row.");
                continue;
            }
            dict.Add(bgId, bg);
        }
        Battlegrounds = dict.ToFrozenDictionary();
    }

    public static void LoadMapDifficulties()
    {
        var path = Path.Combine("CSV", $"MapDifficulty{ModernVersion.ExpansionVersion}.csv");
        if (File.Exists(path))
        {
            DefaultInstanceDifficulty = ParseMapDifficulties(path);
            InstanceDifficultySizes = ParseMapDifficultySizes(path);
            InstanceResetPeriods = ParseMapResetPeriods(path);
        }
    }

    /// <summary>
    /// MapDifficulty's ResetInterval as seconds: a day, a week, three days (the 20-player raids)
    /// and five days (the 40-player Onyxia).
    /// </summary>
    public static FrozenDictionary<(uint MapId, uint DifficultyId), uint> ParseMapResetPeriods(string path)
    {
        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        var dict = new Dictionary<(uint MapId, uint DifficultyId), uint>();

        foreach (var row in reader)
        {
            uint seconds = row[3].Parse<uint>() switch
            {
                1 => 86400,
                2 => 7 * 86400,
                3 => 3 * 86400,
                4 => 5 * 86400,
                _ => 0,
            };
            if (seconds != 0)
                dict[(uint.Parse(row[0].Span), uint.Parse(row[1].Span))] = seconds;
        }
        return dict.ToFrozenDictionary();
    }

    public static FrozenDictionary<(uint MapId, uint DifficultyId), uint> ParseMapDifficultySizes(string path)
    {
        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        var dict = new Dictionary<(uint MapId, uint DifficultyId), uint>(EstimateRowCount(path, 10));

        foreach (var row in reader)
            dict[(uint.Parse(row[0].Span), uint.Parse(row[1].Span))] = uint.Parse(row[2].Span);
        return dict.ToFrozenDictionary();
    }

    public static FrozenDictionary<uint, (uint DifficultyId, uint MaxPlayers)> ParseMapDifficulties(string path)
    {
        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        var dict = new Dictionary<uint, (uint DifficultyId, uint MaxPlayers)>(EstimateRowCount(path, 10));

        foreach (var row in reader)
        {
            uint mapId = uint.Parse(row[0].Span);
            uint difficultyId = uint.Parse(row[1].Span);
            uint maxPlayers = uint.Parse(row[2].Span);
            // An instance starts out reported at its first difficulty: normal, or 10-player for a
            // raid. SMSG_INSTANCE_DIFFICULTY then corrects it for heroic and 25-player instances.
            if (!dict.TryGetValue(mapId, out var known) || difficultyId < known.DifficultyId)
                dict[mapId] = (difficultyId, maxPlayers);
        }
        return dict.ToFrozenDictionary();
    }

    public static void LoadChatChannels()
    {
        var path = Path.Combine("CSV", "ChatChannels.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this build: either the client's own DB2 already carries these
            // rows, or the table has no overrides for this expansion. Nothing to load.
            // See scripts/compare-hotfix-csv.py.
            return;
        }

        using var reader = Sep.Reader(o => o with { HasHeader = true, Unescape = true }).FromFile(path);
        var dict = new Dictionary<uint, ChatChannel>(EstimateRowCount<ChatChannel>(path));

        foreach (var row in reader)
        {
            ChatChannel channel = new ChatChannel();
            channel.Id = uint.Parse(row[0].Span);
            channel.Flags = (ChannelFlags)uint.Parse(row[1].Span);
            channel.Name = row[2].ToString();
            dict.Add(channel.Id, channel);
        }
        ChatChannels = dict.ToFrozenDictionary();
    }

    public static void LoadItemEnchantVisuals()
    {
        var path = Path.Combine("CSV", $"ItemEnchantVisuals{ModernVersion.ExpansionVersion}.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this build: either the client's own DB2 already carries these
            // rows, or the table has no overrides for this expansion. Nothing to load.
            // See scripts/compare-hotfix-csv.py.
            return;
        }

        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        var dict = new Dictionary<uint, uint>(EstimateRowCount(path, 20));

        foreach (var row in reader)
        {
            uint enchantId = uint.Parse(row[0].Span);
            uint visualId = uint.Parse(row[1].Span);
            dict.Add(enchantId, visualId);
        }
        ItemEnchantVisuals = dict.ToFrozenDictionary();
    }

    /// <summary>
    /// Reads one SpellVisuals CSV: spell → SpellXSpellVisual. Returns it rather than storing it,
    /// because <see cref="LoadSpellVisuals"/> is the only writer of <see cref="SpellVisuals"/>.
    /// </summary>
    internal static FrozenDictionary<uint, uint> ParseSpellVisuals(string path)
    {
        if (!File.Exists(path))
        {
            // Not shipped for this build: either the client's own DB2 already carries these
            // rows, or the table has no overrides for this expansion. Nothing to load.
            // See scripts/compare-hotfix-csv.py.
            return FrozenDictionary<uint, uint>.Empty;
        }

        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        var dict = new Dictionary<uint, uint>(EstimateRowCount(path, 20));

        foreach (var row in reader)
        {
            uint spellId = uint.Parse(row[0].Span);
            uint visualId = uint.Parse(row[1].Span);
            dict.Add(spellId, visualId);
        }
        return dict.ToFrozenDictionary();
    }

    public static void LoadLearnSpells()
    {
        var path = Path.Combine("CSV", "LearnSpells.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this build: either the client's own DB2 already carries these
            // rows, or the table has no overrides for this expansion. Nothing to load.
            // See scripts/compare-hotfix-csv.py.
            return;
        }

        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        var dict = new Dictionary<uint, uint>(EstimateRowCount(path, 20));

        foreach (var row in reader)
        {
            uint learnSpellId = uint.Parse(row[0].Span);
            uint realSpellId = uint.Parse(row[1].Span);
            if (!dict.ContainsKey(learnSpellId))
                dict.Add(learnSpellId, realSpellId);
        }
        LearnSpells = dict.ToFrozenDictionary();
    }

    public static void LoadTotemSpells()
    {
        if (LegacyVersion.ExpansionVersion > 1)
            return;

        var path = Path.Combine("CSV", $"TotemSpells.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this build: either the client's own DB2 already carries these
            // rows, or the table has no overrides for this expansion. Nothing to load.
            // See scripts/compare-hotfix-csv.py.
            return;
        }

        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        var dict = new Dictionary<uint, uint>(EstimateRowCount(path, 20));

        foreach (var row in reader)
        {
            uint spellId = uint.Parse(row[0].Span);
            uint totemSlot = uint.Parse(row[1].Span);
            dict.Add(spellId, totemSlot);
        }
        TotemSpells = dict.ToFrozenDictionary();
    }

    // BarberShopStyle.dbc of the legacy server (3.3.5a, 4.3.4), extracted from the client data
    // the backend itself loads, so the row ids match what the server validates against. Barber
    // shops exist from 3.0.2 on, and on the modern clients from 3.4.3. Keyed by the modern build
    // alone, a 4.4.2 client had no table and every change was refused before it left the proxy.
    public static void LoadBarberShopStyles()
    {
        if (ModernVersion.ExpansionVersion < 3 || LegacyVersion.ExpansionVersion < 3)
            return;

        var path = Path.Combine("CSV", $"BarberShopStyle{LegacyVersion.ExpansionVersion}.csv");

        if (!File.Exists(path))
            return;

        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        var dict = new Dictionary<uint, uint>(EstimateRowCount(path, 16));

        foreach (var row in reader)
        {
            uint id = uint.Parse(row[0].Span);
            byte type = byte.Parse(row[1].Span);
            byte race = byte.Parse(row[2].Span);
            byte sex = byte.Parse(row[3].Span);
            byte data = byte.Parse(row[4].Span);
            dict[PackBarberShopStyleKey(type, race, sex, data)] = id;
        }
        BarberShopStyles = dict.ToFrozenDictionary();
    }

    public static void LoadGems()
    {
        if (ModernVersion.ExpansionVersion <= 1)
            return;

        var path = Path.Combine("CSV", $"Gems{ModernVersion.ExpansionVersion}.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this build: either the client's own DB2 already carries these
            // rows, or the table has no overrides for this expansion. Nothing to load.
            // See scripts/compare-hotfix-csv.py.
            return;
        }

        Gems = ReadGems(path).ToFrozenDictionary();
    }

    /// <summary>Parses a Gems*.csv: gem enchantment id → gem item id.</summary>
    internal static Dictionary<uint, uint> ReadGems(string path)
    {
        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        var dict = new Dictionary<uint, uint>(EstimateRowCount(path, 20));

        foreach (var row in reader)
        {
            uint enchantId = uint.Parse(row[0].Span);
            uint itemId = uint.Parse(row[1].Span);
            dict.Add(enchantId, itemId);
        }
        return dict;
    }

    // GlyphProperties.dbc — maps GlyphID (row ID, what 3.3.5a sends in PLAYER_FIELD_GLYPHS_*
    // and SMSG_UPDATE_TALENT_DATA's glyph block) to the SpellID of the passive that the
    // glyph applies. The V3_4_3 client's SMSG_ACTIVE_GLYPHS expects (SpellID, GlyphID) pairs;
    // legacy 3.3.5a only has the GlyphID, so we look up the SpellID here. Sourced from
    // wago.tools at ?build=3.4.3.54261. CSV columns: ID, SpellID, ..., SpellIconFileDataID, GlyphSlotFlags.
    public static void LoadGlyphProperties()
    {
        if (ModernVersion.ExpansionVersion < 3)
            return;

        var path = Path.Combine("CSV", "Hotfix", $"GlyphProperties{ModernVersion.ExpansionVersion}.csv");
        if (!File.Exists(path))
            return;

        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        var dict = new Dictionary<ushort, uint>(EstimateRowCount(path, 40));

        foreach (var row in reader)
        {
            ushort glyphId = ushort.Parse(row[0].Span);
            uint spellId = uint.Parse(row[1].Span);
            dict[glyphId] = spellId;
        }
        GlyphSpellById = dict.ToFrozenDictionary();
    }

    // V3_4_3 client expects SMSG_ACCOUNT_HEIRLOOM_UPDATE to ship the full modern
    // heirloom set so the Collections panel renders. Legacy 3.3.5a has no equivalent;
    // we ship a hardcoded list (Flags=0, no upgrade levels). Sourced from wago.tools
    // Heirloom.db2 ?build=3.4.3.54261.
    public static void LoadHeirlooms()
    {
        if (ModernVersion.ExpansionVersion < 3)
            return;

        var path = Path.Combine("CSV", "Hotfix", $"Heirloom{ModernVersion.ExpansionVersion}.csv");
        if (!File.Exists(path))
            return;

        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        var ids = new HashSet<int>();
        foreach (var row in reader)
            ids.Add(int.Parse(row[1].Span));

        Heirlooms = ids.ToFrozenSet();
    }

    // Toy.db2 for V3_4_3.54261. 3.3.5a has no toy box; bag items still fire via CMSG_USE_ITEM.
    public static void LoadToys()
    {
        if (ModernVersion.ExpansionVersion < 3)
            return;

        var path = Path.Combine("CSV", "Hotfix", $"Toy{ModernVersion.ExpansionVersion}.csv");
        if (!File.Exists(path))
            return;

        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        var ids = new HashSet<uint>();
        foreach (var row in reader)
            ids.Add(uint.Parse(row[1].Span));

        Toys = ids.ToFrozenSet();
    }

    public static bool IsToyItem(uint itemId) => Toys.Contains(itemId);

    // BattlePetSpecies.db2 for V3_4_3.54261, keyed by SummonSpellID so a learned
    // 3.3.5a companion spell can fill SMSG_BATTLE_PET_JOURNAL. WotLK-range spells
    // only (SummonSpellID <= 80864). Sourced from wago.tools ?build=3.4.3.54261.
    public static void LoadBattlePetSpecies()
    {
        if (ModernVersion.ExpansionVersion < 3)
            return;

        var path = Path.Combine("CSV", "Hotfix", $"BattlePetSpecies{ModernVersion.ExpansionVersion}.csv");
        if (!File.Exists(path))
            return;

        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        var dict = new Dictionary<uint, BattlePetSpeciesInfo>(EstimateRowCount(path, 24));
        foreach (var row in reader)
        {
            uint speciesId = uint.Parse(row[0].Span);
            uint summonSpellId = uint.Parse(row[1].Span);
            uint creatureId = uint.Parse(row[2].Span);
            uint flags = uint.Parse(row[3].Span);
            dict[summonSpellId] = new BattlePetSpeciesInfo(speciesId, creatureId, flags);
        }
        BattlePetSpeciesBySummonSpell = dict.ToFrozenDictionary();
    }

    public static bool TryGetBattlePetSpecies(uint summonSpellId, out BattlePetSpeciesInfo species)
        => BattlePetSpeciesBySummonSpell.TryGetValue(summonSpellId, out species);

    public static bool TryGetSpeciesByCreatureId(uint creatureId, out BattlePetSpeciesInfo species)
    {
        foreach (var kv in BattlePetSpeciesBySummonSpell)
        {
            if (kv.Value.CreatureId == creatureId)
            {
                species = kv.Value;
                return true;
            }
        }
        species = default;
        return false;
    }

    public static bool TryGetSummonSpellForSpecies(uint speciesId, out uint summonSpellId)
    {
        foreach (var kv in BattlePetSpeciesBySummonSpell)
        {
            if (kv.Value.SpeciesId == speciesId)
            {
                summonSpellId = kv.Key;
                return true;
            }
        }
        summonSpellId = 0;
        return false;
    }

    // Mount.db2 SourceSpellID for V3_4_3.54261, WotLK-range spells only.
    public static void LoadMountSpells()
    {
        if (ModernVersion.ExpansionVersion < 3)
            return;

        var path = Path.Combine("CSV", "Hotfix", $"Mount{ModernVersion.ExpansionVersion}.csv");
        if (!File.Exists(path))
            return;

        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        var set = new HashSet<uint>(EstimateRowCount(path, 12));
        foreach (var row in reader)
            set.Add(uint.Parse(row[0].Span));
        MountSpells = set.ToFrozenSet();
    }

    public static void LoadCreatureDisplayInfo()
    {
        var path = Path.Combine("CSV", "CreatureDisplayInfo.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this build: either the client's own DB2 already carries these
            // rows, or the table has no overrides for this expansion. Nothing to load.
            // See scripts/compare-hotfix-csv.py.
            return;
        }

        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        var dict = new Dictionary<uint, CreatureDisplayInfo>(EstimateRowCount<CreatureDisplayInfo>(path));

        foreach (var row in reader)
        {
            uint displayId = uint.Parse(row[0].Span);
            uint modelId = uint.Parse(row[1].Span);
            float scale = float.Parse(row[2].Span);
            dict.Add(displayId, new CreatureDisplayInfo(modelId, scale));
        }
        CreatureDisplayInfos = dict.ToFrozenDictionary();
    }

    public static void LoadCreatureModelCollisionHeights()
    {
        var path = Path.Combine("CSV", $"CreatureModelCollisionHeightsModern{LegacyVersion.ExpansionVersion}.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this build: either the client's own DB2 already carries these
            // rows, or the table has no overrides for this expansion. Nothing to load.
            // See scripts/compare-hotfix-csv.py.
            return;
        }

        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        var dict = new Dictionary<uint, CreatureModelCollisionHeight>(EstimateRowCount<CreatureModelCollisionHeight>(path));

        foreach (var row in reader)
        {
            uint modelId = uint.Parse(row[0].Span);
            float modelScale = float.Parse(row[1].Span);
            float collisionHeight = float.Parse(row[2].Span);
            float collisionHeightMounted = float.Parse(row[3].Span);
            dict.Add(modelId, new CreatureModelCollisionHeight(modelScale, collisionHeight, collisionHeightMounted));
        }
        CreatureModelCollisionHeights = dict.ToFrozenDictionary();
    }

    public static void LoadTransports()
    {
        var path = Path.Combine("CSV", $"Transports{LegacyVersion.ExpansionVersion}.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this build: either the client's own DB2 already carries these
            // rows, or the table has no overrides for this expansion. Nothing to load.
            // See scripts/compare-hotfix-csv.py.
            return;
        }

        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        var dict = new Dictionary<uint, uint>(EstimateRowCount(path, 20));

        foreach (var row in reader)
        {
            uint entry = uint.Parse(row[0].Span);
            uint period = uint.Parse(row[1].Span);
            dict.Add(entry, period);
        }
        TransportPeriods = dict.ToFrozenDictionary();
    }

    public static void LoadWmoGameObjectDisplays()
    {
        var path = Path.Combine("CSV", "WmoGameObjectDisplays.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this build: either the client's own DB2 already carries these
            // rows, or the table has no overrides for this expansion. Nothing to load.
            // See scripts/compare-hotfix-csv.py.
            return;
        }

        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        var set = new HashSet<uint>(EstimateRowCount(path, 6));

        foreach (var row in reader)
            set.Add(uint.Parse(row[0].Span));

        WmoGameObjectDisplays = set.ToFrozenSet();
    }

    public static void LoadAreaNames()
    {
        var path = Path.Combine("CSV", $"AreaNames.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this build: either the client's own DB2 already carries these
            // rows, or the table has no overrides for this expansion. Nothing to load.
            // See scripts/compare-hotfix-csv.py.
            return;
        }

        using var reader = Sep.Reader(o => o with { HasHeader = true, Unescape = true }).FromFile(path);
        var dict = new Dictionary<uint, string>(EstimateRowCount(path, 40));

        foreach (var row in reader)
        {
            uint id = uint.Parse(row[0].Span);
            string name = row[1].ToString();
            dict.Add(id, name);
        }
        AreaNames = dict.ToFrozenDictionary();
    }

    public static void LoadRaceFaction()
    {
        var path = Path.Combine("CSV", $"RaceFaction.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this build: either the client's own DB2 already carries these
            // rows, or the table has no overrides for this expansion. Nothing to load.
            // See scripts/compare-hotfix-csv.py.
            return;
        }

        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        var dict = new Dictionary<uint, uint>(EstimateRowCount(path, 20));

        foreach (var row in reader)
        {
            uint id = uint.Parse(row[0].Span);
            uint faction = uint.Parse(row[1].Span);
            dict.Add(id, faction);
        }
        RaceFaction = dict.ToFrozenDictionary();
    }

    public static void LoadDispellSpells()
    {
        if (LegacyVersion.ExpansionVersion > 1)
            return;

        var path = Path.Combine("CSV", "DispellSpells.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this build: either the client's own DB2 already carries these
            // rows, or the table has no overrides for this expansion. Nothing to load.
            // See scripts/compare-hotfix-csv.py.
            return;
        }

        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        var set = new HashSet<uint>(EstimateRowCount(path, 8));
        foreach (var row in reader)
        {
            uint spellId = uint.Parse(row[0].Span);
            set.Add(spellId);
        }
        DispellSpells = set.ToFrozenSet();
    }

    public static void LoadSpellEffectPoints()
    {
        var path = Path.Combine("CSV", $"SpellEffectPoints{LegacyVersion.ExpansionVersion}.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this build: either the client's own DB2 already carries these
            // rows, or the table has no overrides for this expansion. Nothing to load.
            // See scripts/compare-hotfix-csv.py.
            return;
        }


        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);

        foreach (var row in reader)
        {
            uint spellId = uint.Parse(row[0].Span);

            // Those basePoints are usually incremented by 1, only few test spell have another value there (baseDice)
            int basePointsEff1 = int.Parse(row[2].Span);
            if (basePointsEff1 != 0)
                basePointsEff1 += 1;

            int basePointsEff2 = int.Parse(row[3].Span);
            if (basePointsEff2 != 0)
                basePointsEff2 += 1;

            int basePointsEff3 = int.Parse(row[4].Span);
            if (basePointsEff3 != 0)
                basePointsEff3 += 1;

            SpellEffectPoints.Add(spellId, ImmutableArray.Create<float>(basePointsEff1, basePointsEff2, basePointsEff3));
        }
    }

    public static void LoadStackableAuras()
    {
        if (LegacyVersion.ExpansionVersion > 2)
            return;

        var path = Path.Combine("CSV", $"StackableAuras{LegacyVersion.ExpansionVersion}.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this build: either the client's own DB2 already carries these
            // rows, or the table has no overrides for this expansion. Nothing to load.
            // See scripts/compare-hotfix-csv.py.
            return;
        }

        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        var set = new HashSet<uint>(EstimateRowCount(path, 8));
        foreach (var row in reader)
        {
            uint spellId = uint.Parse(row[0].Span);
            set.Add(spellId);
        }
        StackableAuras = set.ToFrozenSet();
    }

    public static void LoadMountAuras()
    {
        if (LegacyVersion.ExpansionVersion > 1)
            return;

        var path = Path.Combine("CSV", $"MountAuras.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this build: either the client's own DB2 already carries these
            // rows, or the table has no overrides for this expansion. Nothing to load.
            // See scripts/compare-hotfix-csv.py.
            return;
        }

        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        var set = new HashSet<uint>(EstimateRowCount(path, 8));
        foreach (var row in reader)
        {
            uint spellId = uint.Parse(row[0].Span);
            set.Add(spellId);
        }
        MountAuras = set.ToFrozenSet();
    }

    public static void LoadMeleeSpells()
    {
        var path = Path.Combine("CSV", $"MeleeSpells{ModernVersion.ExpansionVersion}.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this build: either the client's own DB2 already carries these
            // rows, or the table has no overrides for this expansion. Nothing to load.
            // See scripts/compare-hotfix-csv.py.
            return;
        }

        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        var set = new HashSet<uint>(EstimateRowCount(path, 8));
        foreach (var row in reader)
        {
            uint spellId = uint.Parse(row[0].Span);
            set.Add(spellId);
        }
        NextMeleeSpells = set.ToFrozenSet();
    }

    public static void LoadAutoRepeatSpells()
    {
        var path = Path.Combine("CSV", $"AutoRepeatSpells{ModernVersion.ExpansionVersion}.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this build: either the client's own DB2 already carries these
            // rows, or the table has no overrides for this expansion. Nothing to load.
            // See scripts/compare-hotfix-csv.py.
            return;
        }

        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        var set = new HashSet<uint>(EstimateRowCount(path, 8));
        foreach (var row in reader)
        {
            uint spellId = uint.Parse(row[0].Span);
            set.Add(spellId);
        }
        AutoRepeatSpells = set.ToFrozenSet();
    }

    public static void LoadCooldownOnEventSpells()
    {
        var path = Path.Combine("CSV", $"CooldownOnEventSpells{ModernVersion.ExpansionVersion}.csv");

        if (!File.Exists(path))
            return;

        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        var set = new HashSet<uint>(EstimateRowCount(path, 8));
        foreach (var row in reader)
            set.Add(uint.Parse(row[0].Span));
        CooldownOnEventSpells = set.ToFrozenSet();
    }

    public static void LoadAuraSpells()
    {
        var path = Path.Combine("CSV", $"AuraSpells{LegacyVersion.ExpansionVersion}.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this build: either the client's own DB2 already carries these
            // rows, or the table has no overrides for this expansion. Nothing to load.
            // See scripts/compare-hotfix-csv.py.
            return;
        }

        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        var set = new HashSet<uint>(EstimateRowCount(path, 8));
        foreach (var row in reader)
        {
            uint spellId = uint.Parse(row[0].Span);
            set.Add(spellId);
        }
        AuraSpells = set.ToFrozenSet();
    }
    public static void LoadPassiveSpells()
    {
        var path = Path.Combine("CSV", $"PassiveSpells{LegacyVersion.ExpansionVersion}.csv");
        if (!File.Exists(path))
            return;
        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        var set = new HashSet<uint>(EstimateRowCount(path, 8));
        foreach (var row in reader)
            set.Add(uint.Parse(row[0].Span));
        PassiveSpells = set.ToFrozenSet();
    }

    public static void LoadAuraDurations()
    {
        var path = Path.Combine("CSV", $"AuraDurations{LegacyVersion.ExpansionVersion}.csv");
        if (!File.Exists(path))
            return;

        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        var dict = new Dictionary<uint, int>(EstimateRowCount(path, 16));

        foreach (var row in reader)
        {
            uint spellId = uint.Parse(row[0].Span);
            int duration = int.Parse(row[1].Span);
            dict[spellId] = duration;
        }

        AuraDurations = dict.ToFrozenDictionary();
    }

    public static void LoadTaxiPaths()
    {
        var path = Path.Combine("CSV", $"TaxiPath{ModernVersion.ExpansionVersion}.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this build: either the client's own DB2 already carries these
            // rows, or the table has no overrides for this expansion. Nothing to load.
            // See scripts/compare-hotfix-csv.py.
            return;
        }

        using var reader = Sep.Reader(o => o with { HasHeader = true, Unescape = true }).FromFile(path);
        var dict = new Dictionary<uint, TaxiPath>(EstimateRowCount<TaxiPath>(path));

        uint counter = 0;

        foreach (var row in reader)
        {
            TaxiPath taxiPath = new()
            {
                Id = uint.Parse(row[0].Span),
                From = uint.Parse(row[1].Span),
                To = uint.Parse(row[2].Span),
                Cost = int.Parse(row[3].Span)
            };
            dict.Add(counter, taxiPath);
            counter++;
        }
        TaxiPaths = dict.ToFrozenDictionary();
    }
    public static void LoadTaxiPathNodesGraph()
    {
        // Load TaxiNodes (used in calculating first and last parts of path)
        var pathNodes = Path.Combine("CSV", $"TaxiNodes{ModernVersion.ExpansionVersion}.csv");
        var TaxiNodes = new Dictionary<uint, TaxiNode>(File.Exists(pathNodes) ? EstimateRowCount<TaxiNode>(pathNodes) : 0);
        if (File.Exists(pathNodes))
        {
            using var taxiNodesReader = Sep.Reader(o => o with { HasHeader = true }).FromFile(pathNodes);

            foreach (var row in taxiNodesReader)
            {
                TaxiNode taxiNode = new TaxiNode
                {
                    Id = uint.Parse(row[0].Span),
                    mapId = uint.Parse(row[1].Span),
                    x = float.Parse(row[2].Span),
                    y = float.Parse(row[3].Span),
                    z = float.Parse(row[4].Span)
                };
                TaxiNodes.Add(taxiNode.Id, taxiNode);
            }
        }
        // Load TaxiPathNode (used in calculating rest of path)
        var pathPathNodes = Path.Combine("CSV", $"TaxiPathNode{ModernVersion.ExpansionVersion}.csv");
        var TaxiPathNodes = new Dictionary<uint, TaxiPathNode>(File.Exists(pathPathNodes) ? EstimateRowCount<TaxiPathNode>(pathPathNodes) : 0);
        if (File.Exists(pathPathNodes))
        {
            using var taxiPathNodesReader = Sep.Reader(o => o with { HasHeader = true, Unescape = true }).FromFile(pathPathNodes);

            foreach (var row in taxiPathNodesReader)
            {
                TaxiPathNode taxiPathNode = new()
                {
                    Id = uint.Parse(row[0].Span),
                    pathId = uint.Parse(row[1].Span),
                    nodeIndex = uint.Parse(row[2].Span),
                    mapId = uint.Parse(row[3].Span),
                    x = float.Parse(row[4].Span),
                    y = float.Parse(row[5].Span),
                    z = float.Parse(row[6].Span),
                    flags = uint.Parse(row[7].Span),
                    delay = uint.Parse(row[8].Span)
                };
                TaxiPathNodes.Add(taxiPathNode.Id, taxiPathNode);
            }
        }
        // Span every node id the data actually uses. Node ids are sparse and reach
        // 440 on WotLK, so the matrix is sized here instead of at the declaration.
        uint highestNodeId = 0;
        foreach (var node in TaxiNodes.Keys)
        {
            if (node > highestNodeId)
                highestNodeId = node;
        }
        TaxiNodesGraph = new int[highestNodeId + 1, highestNodeId + 1];

        // calculate distances between nodes
        for (uint i = 0; i < TaxiPaths.Count; i++)
        {
            if (!TaxiPaths.TryGetValue(i, out TaxiPath? taxiPath))
            {
                continue;
            }

            float dist = 0.0f;
            // A path whose endpoint is missing from TaxiNodes is unroutable, and
            // TaxiPath.db2 does ship such rows. Degrade instead of taking the host
            // down: this runs inside Parallel.Invoke, so a KeyNotFoundException here
            // surfaces as an AggregateException and the proxy never finishes startup.
            if (!TaxiNodes.TryGetValue(taxiPath.From, out TaxiNode? nodeFrom) ||
                !TaxiNodes.TryGetValue(taxiPath.To, out TaxiNode? nodeTo) ||
                nodeFrom == null || nodeTo == null)
            {
                continue;
            }

            if (nodeFrom.x == 0 && nodeFrom.x == 0 && nodeFrom.z == 0)
                continue;
            if (nodeTo.x == 0 && nodeTo.x == 0 && nodeTo.z == 0)
                continue;

            // save all node ids of this path
            HashSet<uint> pathNodeList = [];
            foreach (var itr in TaxiPathNodes)
            {
                TaxiPathNode pNode = itr.Value;
                if (pNode.pathId != taxiPath.Id)
                    continue;
                pathNodeList.Add(pNode.Id);
            }
            // sort ids by node index
            IEnumerable<uint> query = pathNodeList.OrderBy(node => TaxiPathNodes[node].nodeIndex);
            uint curNode = 0;
            foreach (var itr in query)
            {
                TaxiPathNode pNode = TaxiPathNodes[itr];
                // calculate distance from start node
                if (pNode.nodeIndex == 0)
                {
                    float dx = nodeFrom.x - pNode.x;
                    float dy = nodeFrom.y - pNode.y;
                    dist += MathF.Sqrt(dx * dx + dy * dy);
                    continue;
                }
                // set previous node
                if (curNode == 0)
                {
                    curNode = pNode.Id;
                    continue;
                }
                // calculate distance to previous node
                if (curNode != 0)
                {
                    TaxiPathNode prevNode = TaxiPathNodes[curNode];
                    curNode = pNode.Id;
                    if (prevNode.mapId != pNode.mapId)
                        continue;

                    float dx = prevNode.x - pNode.x;
                    float dy = prevNode.y - pNode.y;
                    dist += MathF.Sqrt(dx * dx + dy * dy);
                }
            }
            // calculate distance to last node
            if (curNode != 0) // should not happen
            {
                TaxiPathNode lastNode = TaxiPathNodes[curNode];
                float dx = nodeTo.x - lastNode.x;
                float dy = nodeTo.y - lastNode.y;
                dist += MathF.Sqrt(dx * dx + dy * dy);
            }
            TaxiNodesGraph[taxiPath.From, taxiPath.To] = dist > 0 ? (int)dist : 0;
        }
    }

    public static void LoadQuestBits()
    {
        var path = Path.Combine("CSV", $"QuestV2_{ModernVersion.ExpansionVersion}.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this build: either the client's own DB2 already carries these
            // rows, or the table has no overrides for this expansion. Nothing to load.
            // See scripts/compare-hotfix-csv.py.
            return;
        }

        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);

        Dictionary<uint, uint> dict = [];
        foreach (var row in reader)
        {
            uint questId = uint.Parse(row[0].Span);
            if (row[1].Span[0] == '-')
                continue; // Some bits have a negative index, is this an error from WDBX?
            uint uniqueBitFlag = uint.Parse(row[1].Span);
            dict.Add(questId, uniqueBitFlag);
        }
        QuestBits = dict.ToFrozenDictionary();
    }

    /// <summary>
    /// Legacy 3.3.5a WorldMapArea id to the UiMap id the connected modern client expects.
    /// The id sets differ per client generation, so the table is version-suffixed like the
    /// other per-expansion CSVs; a build with no table falls back to the raw id.
    /// <para>
    /// The V3_4_3 table was derived by joining a legacy <c>quest_poi</c> against a native
    /// 3.4.3 one on (QuestID, BlobIndex), so every row is backed by the quests that agree on
    /// it. Each id was then confirmed to exist in <c>UiMap.db2</c> for build 3.4.3.54261.
    /// Classic zones live in the 1400 range — Teldrassil is 1438, not retail 57.
    /// </para>
    /// </summary>
    public static void LoadWorldMapAreaIDToUiMapID()
    {
        var path = Path.Combine("CSV", $"WorldMapAreaIDToUiMapID{ModernVersion.ExpansionVersion}.csv");
        if (!File.Exists(path))
            return;

        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);

        Dictionary<int, int> dict = [];
        foreach (var row in reader)
        {
            int worldMapAreaId = int.Parse(row[0].Span);
            int uiMapId = int.Parse(row[1].Span);
            dict[worldMapAreaId] = uiMapId;
        }
        WorldMapAreaIDToUiMapID = dict.ToFrozenDictionary();
    }

    /// <summary>
    /// Returns the modern UiMap id for a legacy WorldMapArea, or the id unchanged when this
    /// build has no mapping for it. Passing the raw id through is what shipped before the
    /// table existed, so an unmapped zone is no worse off than it was.
    /// </summary>
    public static int GetUiMapId(int worldMapAreaId) =>
        WorldMapAreaIDToUiMapID.TryGetValue(worldMapAreaId, out int uiMapId) ? uiMapId : worldMapAreaId;

    /// <summary>
    /// Faction id by reputation list index, from the client's Faction table. Legacy servers name a
    /// reputation by its list index; from 4.4.2 the client names it by faction id. Empty for
    /// builds without the file, which do not need it.
    /// </summary>
    public static int[] FactionIdByReputationIndex = [];

    public static void LoadFactionReputation()
    {
        var path = Path.Combine("CSV", $"FactionReputation{ModernVersion.ExpansionVersion}.csv");
        if (!File.Exists(path))
            return;

        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);

        Dictionary<int, int> byIndex = [];
        foreach (var row in reader)
            byIndex[int.Parse(row[1].Span)] = int.Parse(row[0].Span);

        int[] table = new int[byIndex.Count == 0 ? 0 : byIndex.Keys.Max() + 1];
        foreach (var (index, factionId) in byIndex)
            table[index] = factionId;
        FactionIdByReputationIndex = table;
    }

    /// <summary>The faction id for a reputation list index, or 0 when the client has none.</summary>
    public static int GetFactionIdForReputationIndex(int index) =>
        (uint)index < (uint)FactionIdByReputationIndex.Length ? FactionIdByReputationIndex[index] : 0;

    #endregion
    #region HotFixes
    // Stores
    // Base values are spaced 100k apart to fit WotLK 3.4.3.54261 row counts
    // (max table CreatureDisplayInfoOption ~75k rows). The previous 10k spacing
    // was sized for TBC stub data and collides under real WotLK row counts.
    public const uint HotfixAreaTriggerBegin = 1_000_000;
    public const uint HotfixSkillLineBegin = 1_100_000;
    public const uint HotfixSkillRaceClassInfoBegin = 1_200_000;
    public const uint HotfixSkillLineAbilityBegin = 1_300_000;
    public const uint HotfixSpellBegin = 1_400_000;
    public const uint HotfixSpellNameBegin = 1_500_000;
    public const uint HotfixSpellLevelsBegin = 1_600_000;
    public const uint HotfixSpellAuraOptionsBegin = 1_700_000;
    public const uint HotfixSpellMiscBegin = 1_800_000;
    public const uint HotfixSpellEffectBegin = 1_900_000;
    public const uint HotfixSpellXSpellVisualBegin = 2_000_000;
    public const uint HotfixItemBegin = 2_100_000;
    public const uint HotfixItemSparseBegin = 2_200_000;
    public const uint HotfixItemAppearanceBegin = 2_300_000;
    public const uint HotfixItemModifiedAppearanceBegin = 2_400_000;
    public const uint HotfixItemEffectBegin = 2_500_000;
    public const uint HotfixItemDisplayInfoBegin = 2_600_000;
    public const uint HotfixCreatureDisplayInfoBegin = 2_700_000;
    public const uint HotfixCreatureDisplayInfoExtraBegin = 2_800_000;
    public const uint HotfixCreatureDisplayInfoOptionBegin = 2_900_000;
    public const uint HotfixChrCustomizationChoiceBegin = 3_000_000;
    public const uint HotfixChrCustomizationOptionBegin = 3_100_000;
    public const uint HotfixItemExtendedCostBegin = 3_200_000;
    public const uint HotfixCurrencyTypesBegin = 3_300_000;
    public const uint HotfixGlobalStringsBegin = 3_400_000;

    // Each table's push ids lie in a window of this size from its Hotfix*Begin.
    internal const uint HotfixIdRangeSize = 100_000;

    /// <summary>
    /// The push id of a table's record, from the record's own id. A client keeps the hotfixes it
    /// was sent under their push ids and asks again only for ids it lacks or whose unique id has
    /// changed, so a record keeps its push id whatever rows the CSV around it has or which server
    /// the client plays on. A row's position in the CSV gave the same push id to another record
    /// whenever the shipped rows changed, or a 4.4.2 client moved between a 3.3.5a and a 4.3.4
    /// server, which ship different ItemExtendedCost rows.
    /// </summary>
    internal static uint HotfixIdForRecord(uint begin, uint recordId, DB2Hash table)
    {
        if (recordId >= HotfixIdRangeSize)
            throw new InvalidDataException(
                $"{table} record {recordId} does not fit the {HotfixIdRangeSize} push ids from {begin}.");
        return begin + recordId;
    }

    /// <summary>
    /// Gives every record loaded from CSV a unique id made from its content, the value the
    /// client checks its cached copy against. It used to be the push id, so a push id that came
    /// to name other content left the client on its cached copy without asking. Run once the
    /// loaders are done; records made at runtime keep their push id.
    /// </summary>
    internal static void AssignContentUniqueIds(
        ConcurrentDictionary<uint, HotfixRecord> hotfixes,
        ConcurrentDictionary<uint, FrozenDictionary<string, HotfixRecord>> localized)
    {
        foreach (var (hotfixId, record) in hotfixes)
        {
            if (localized.TryGetValue(hotfixId, out var byLocale))
            {
                // One value for every locale's text: SMSG_AVAILABLE_HOTFIXES carries the enUS
                // record's, and the client of any locale must find it equal to what it was sent.
                uint uniqueId = ContentUniqueId(byLocale);
                foreach (var (_, text) in byLocale)
                    text.UniqueId = uniqueId;
                record.UniqueId = uniqueId;
            }
            else
            {
                record.UniqueId = ContentUniqueId(record);
            }
        }
    }

    // 32-bit FNV-1a: the same value in every process, unlike string.GetHashCode or HashCode.
    private const uint FnvOffsetBasis = 2_166_136_261;
    private const uint FnvPrime = 16_777_619;

    /// <summary>A unique id from a record's table, record id, status and content.</summary>
    internal static uint ContentUniqueId(HotfixRecord record)
        => NonZero(HashRecord(FnvOffsetBasis, record));

    /// <summary>A unique id from every locale's version of a record, in locale order.</summary>
    internal static uint ContentUniqueId(FrozenDictionary<string, HotfixRecord> byLocale)
    {
        uint hash = FnvOffsetBasis;
        foreach (string locale in byLocale.Keys.Order(StringComparer.Ordinal))
        {
            foreach (char c in locale)
                hash = Fnv(hash, (byte)c);
            hash = HashRecord(hash, byLocale[locale]);
        }
        return NonZero(hash);
    }

    private static uint HashRecord(uint hash, HotfixRecord record)
    {
        hash = Fnv(hash, (uint)record.TableHash);
        hash = Fnv(hash, record.RecordId);
        hash = Fnv(hash, (byte)record.Status);
        ReadOnlySpan<byte> content = record.HotfixContent.GetDataSpan();
        hash = Fnv(hash, (uint)content.Length);
        foreach (byte b in content)
            hash = Fnv(hash, b);
        return hash;
    }

    private static uint Fnv(uint hash, byte value) => (hash ^ value) * FnvPrime;

    private static uint Fnv(uint hash, uint value)
    {
        for (int shift = 0; shift < 32; shift += 8)
            hash = Fnv(hash, (byte)(value >> shift));
        return hash;
    }

    private static uint NonZero(uint hash) => hash == 0 ? 1 : hash;

    // Hotfixes of the client's own text, by locale; Hotfixes holds the enUS one of each.
    public static ConcurrentDictionary<uint, FrozenDictionary<string, HotfixRecord>> LocalizedHotfixes = [];

    /// <summary>The record to send a client of this locale: its own text where there is one.</summary>
    internal static HotfixRecord HotfixForLocale(HotfixRecord record, string? locale)
        => locale != null && LocalizedHotfixes.TryGetValue(record.HotfixId, out var byLocale)
            && byLocale.TryGetValue(locale, out var localized) ? localized : record;
    // ConcurrentDictionary so LoadHotfixes can run its sub-loaders in parallel — each
    // sub-loader writes to a disjoint HotfixId key range (per the HotfixXxxBegin constants
    // above), so there's no actual contention on writes; we just need a thread-safe Add.
    // V3_4_3 sequential load was ~2 sec vs ~400 ms for V1_14/V2_5 (the modern hotfix CSVs
    // are 5-10× larger), and the inner pipeline was the bottleneck.
    public static ConcurrentDictionary<uint, HotfixRecord> Hotfixes = [];
    public static void LoadHotfixes()
    {
        // ChrCustomizationChoice / ChrCustomizationOption / ItemEffectRecordIds CSVs
        // only exist for V3_4_3 (WotLK Classic, expansion=3). The DB2 tables don't exist
        // in TBC / Vanilla hotfix data, and the V3_4_3 client is the only modern build
        // that consults them for character-enum rendering. Skip those for older
        // expansions to avoid FileNotFoundException at startup.
        var jobs = new List<Action>(24)
        {
            LoadAreaTriggerHotfixes,
            LoadSkillLineHotfixes,
            LoadSkillRaceClassInfoHotfixes,
            LoadSkillLineAbilityHotfixes,
            LoadSpellHotfixes,
            LoadSpellNameHotfixes,
            LoadSpellLevelsHotfixes,
            LoadSpellAuraOptionsHotfixes,
            LoadSpellMiscHotfixes,
            LoadSpellEffectHotfixes,
            LoadSpellVisuals,
            LoadSpellVisualMissileFlags,
            LoadItemSparseHotfixes,
            LoadItemHotfixes,
            LoadItemExtendedCostHotfixes,
            LoadCurrencyTypesHotfixes,
            LoadGlobalStringsHotfixes,
            LoadItemDisplayInfoHotfixes,
            LoadCreatureDisplayInfoHotfixes,
            LoadCreatureDisplayInfoExtraHotfixes,
            LoadCreatureDisplayInfoOptionHotfixes,
        };
        if (ModernVersion.ExpansionVersion >= 3)
        {
            jobs.Add(LoadChrCustomizationChoiceHotfixes);
            jobs.Add(LoadChrCustomizationOptionHotfixes);
            jobs.Add(LoadItemEffectRecordIds);
        }
        Parallel.Invoke(jobs.ToArray());
        AssignContentUniqueIds(Hotfixes, LocalizedHotfixes);
    }

    public static void LoadAreaTriggerHotfixes()
    {
        var path = Path.Combine("CSV", "Hotfix", $"AreaTrigger{ModernVersion.ExpansionVersion}.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this build: either the client's own DB2 already carries these
            // rows, or the table has no overrides for this expansion. Nothing to load.
            // See scripts/compare-hotfix-csv.py.
            return;
        }


        using var reader = Sep.Reader(o => o with { HasHeader = true, Unescape = true }).FromFile(path);

        uint counter = 0;
        foreach (var row in reader)
        {
            counter++;

            AreaTrigger at = new()
            {
                Message = row[0].ToString(),
                PositionX = float.Parse(row[1].Span),
                PositionY = float.Parse(row[2].Span),
                PositionZ = float.Parse(row[3].Span),
                Id = uint.Parse(row[4].Span),
                MapId = ushort.Parse(row[5].Span),
                PhaseUseFlags = byte.Parse(row[6].Span),
                PhaseId = ushort.Parse(row[7].Span),
                PhaseGroupId = ushort.Parse(row[8].Span),
                Radius = float.Parse(row[9].Span),
                BoxLength = float.Parse(row[10].Span),
                BoxWidth = float.Parse(row[11].Span),
                BoxHeight = float.Parse(row[12].Span),
                BoxYaw = float.Parse(row[13].Span),
                ShapeType = byte.Parse(row[14].Span),
                ShapeId = ushort.Parse(row[15].Span),
                ActionSetId = ushort.Parse(row[16].Span),
                Flags = byte.Parse(row[17].Span)
            };

            HotfixRecord record = new()
            {
                TableHash = DB2Hash.AreaTrigger,
                // Push ids must be STABLE across sessions: the client caches applied
                // hotfixes in Cache/ADB/<locale>/DBCache.bin keyed by push id, and
                // SMSG_AVAILABLE_HOTFIXES is only a list of ids -- the client diffs that
                // against its cache and re-requests just the ones it is missing. Keying off
                // the row's position in the CSV made a record's id depend on how many rows
                // preceded it, so shipping a different subset silently re-keyed every
                // record and defeated the diff. The AreaTrigger id space (max ~10546) fits
                // inside this table's 100k window.
                HotfixId = HotfixAreaTriggerBegin + at.Id + (AreaTriggerHasWideFields ? AreaTriggerWideFieldsIdShift : 0)
            };
            record.UniqueId = record.HotfixId;
            record.RecordId = at.Id;
            record.Status = HotfixStatus.Valid;
            WriteAreaTriggerRecord(record.HotfixContent, at, AreaTriggerHasWideFields);
            Hotfixes[record.HotfixId] = record;
        }
    }

    /// <summary>
    /// The client's AreaTrigger record changed shape: layout B4ACA6C2, which Cataclysm Classic
    /// has from its first build and the Wrath line took at 3.4.4, holds PhaseUseFlags and
    /// AreaTriggerActionSetID as 32 bits where 3.4.3 and the older clients have 8 and 16.
    /// </summary>
    /// <remarks>
    /// A row in the other shape is not refused. The 4.4.2 client stored the 3.4.3 one as valid and
    /// read its radius and box from the wrong place, so none of the added triggers ever fired: no
    /// way into the Dark Portal from the Blasted Lands, and no flag capture in Warsong Gulch.
    /// </remarks>
    public static bool AreaTriggerHasWideFields => ModernVersion.AddedInVersion(3, 4, 4);

    // A client that was sent these rows in the wrong shape keeps them under their push ids and
    // would not ask again. The rows in the right shape go out under ids it has not seen.
    private const uint AreaTriggerWideFieldsIdShift = 20_000;

    public static void WriteAreaTriggerRecord(ByteBuffer content, AreaTrigger at, bool wideFields)
    {
        content.WriteCString(at.Message);
        content.WriteFloat(at.PositionX);
        content.WriteFloat(at.PositionY);
        content.WriteFloat(at.PositionZ);
        content.WriteUInt32(at.Id);
        content.WriteUInt16(at.MapId);
        if (wideFields)
            content.WriteUInt32(at.PhaseUseFlags);
        else
            content.WriteUInt8(at.PhaseUseFlags);
        content.WriteUInt16(at.PhaseId);
        content.WriteUInt16(at.PhaseGroupId);
        content.WriteFloat(at.Radius);
        content.WriteFloat(at.BoxLength);
        content.WriteFloat(at.BoxWidth);
        content.WriteFloat(at.BoxHeight);
        content.WriteFloat(at.BoxYaw);
        content.WriteUInt8(at.ShapeType);
        content.WriteUInt16(at.ShapeId);
        if (wideFields)
            content.WriteUInt32(at.ActionSetId);
        else
            content.WriteUInt16(at.ActionSetId);
        content.WriteUInt8(at.Flags);
    }
    public static void LoadSkillLineHotfixes()
    {
        var path = Path.Combine("CSV", "Hotfix", $"SkillLine{ModernVersion.ExpansionVersion}.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this expansion: the client's own DB2 already carries these
            // rows verbatim, so there is nothing to override. See scripts/compare-hotfix-csv.py.
            return;
        }


        using var reader = Sep.Reader(o => o with { HasHeader = true, Unescape = true }).FromFile(path);

        uint counter = 0;
        foreach (var row in reader)
        {
            counter++;

            string displayName = row[0].ToString();
            string alternateVerb = row[1].ToString();
            string description = row[2].ToString();
            string hordeDisplayName = row[3].ToString();
            string neutralDisplayName = row[4].ToString();
            uint id = uint.Parse(row[5].Span);
            byte categoryID = byte.Parse(row[6].Span);
            uint spellIconFileID = uint.Parse(row[7].Span);
            byte canLink = byte.Parse(row[8].Span);
            uint parentSkillLineID = uint.Parse(row[9].Span);
            uint parentTierIndex = uint.Parse(row[10].Span);
            ushort flags = ushort.Parse(row[11].Span);
            uint spellBookSpellID = uint.Parse(row[12].Span);

            HotfixRecord record = new()
            {
                TableHash = DB2Hash.SkillLine,
                HotfixId = HotfixSkillLineBegin + counter
            };
            record.UniqueId = record.HotfixId;
            record.RecordId = id;
            record.Status = HotfixStatus.Valid;
            record.HotfixContent.WriteCString(displayName);
            record.HotfixContent.WriteCString(alternateVerb);
            record.HotfixContent.WriteCString(description);
            record.HotfixContent.WriteCString(hordeDisplayName);
            record.HotfixContent.WriteCString(neutralDisplayName);
            record.HotfixContent.WriteUInt32(id);
            record.HotfixContent.WriteUInt8(categoryID);
            record.HotfixContent.WriteUInt32(spellIconFileID);
            record.HotfixContent.WriteUInt8(canLink);
            record.HotfixContent.WriteUInt32(parentSkillLineID);
            record.HotfixContent.WriteUInt32(parentTierIndex);
            record.HotfixContent.WriteUInt16(flags);
            record.HotfixContent.WriteUInt32(spellBookSpellID);
            Hotfixes[record.HotfixId] = record;
        }
    }
    public static void LoadSkillRaceClassInfoHotfixes()
    {
        var path = Path.Combine("CSV", "Hotfix", $"SkillRaceClassInfo{ModernVersion.ExpansionVersion}.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this expansion: the client's own DB2 already carries these
            // rows verbatim, so there is nothing to override. See scripts/compare-hotfix-csv.py.
            return;
        }


        using var reader = Sep.Reader(o => o with { HasHeader = true, Unescape = false }).FromFile(path);

        uint counter = 0;
        foreach (var row in reader)
        {
            counter++;

            uint id = uint.Parse(row[0].Span);
            ulong raceMask = ulong.Parse(row[1].Span);
            ushort skillId = ushort.Parse(row[2].Span);
            uint classMask = uint.Parse(row[3].Span);
            ushort flags = ushort.Parse(row[4].Span);
            byte availability = byte.Parse(row[5].Span);
            byte minLevel = byte.Parse(row[6].Span);
            ushort skillTierId = ushort.Parse(row[7].Span);

            HotfixRecord record = new HotfixRecord();
            record.TableHash = DB2Hash.SkillRaceClassInfo;
            record.HotfixId = HotfixSkillRaceClassInfoBegin + counter;
            record.UniqueId = record.HotfixId;
            record.RecordId = id;
            record.Status = HotfixStatus.Valid;
            record.HotfixContent.WriteUInt64(raceMask);
            record.HotfixContent.WriteUInt16(skillId);
            record.HotfixContent.WriteUInt32(classMask);
            record.HotfixContent.WriteUInt16(flags);
            record.HotfixContent.WriteUInt8(availability);
            record.HotfixContent.WriteUInt8(minLevel);
            record.HotfixContent.WriteUInt16(skillTierId);
            Hotfixes[record.HotfixId] = record;
        }
    }
    public static void LoadSkillLineAbilityHotfixes()
    {
        var path = Path.Combine("CSV", "Hotfix", $"SkillLineAbility{ModernVersion.ExpansionVersion}.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this expansion: the client's own DB2 already carries these
            // rows verbatim, so there is nothing to override. See scripts/compare-hotfix-csv.py.
            return;
        }


        using var reader = Sep.Reader(o => o with { HasHeader = true, Unescape = false }).FromFile(path);

        uint counter = 0;
        foreach (var row in reader)
        {
            counter++;

            ulong raceMask = ulong.Parse(row[0].Span);
            uint id = uint.Parse(row[1].Span);
            ushort skillId = ushort.Parse(row[2].Span);
            uint spellId = uint.Parse(row[3].Span);
            ushort minSkillLineRank = ushort.Parse(row[4].Span);
            uint classMask = uint.Parse(row[5].Span);
            uint supercedesSpellId = uint.Parse(row[6].Span);
            byte acquireMethod = byte.Parse(row[7].Span);
            ushort trivialSkillLineRankHigh = ushort.Parse(row[8].Span);
            ushort trivialSkillLineRankLow = ushort.Parse(row[9].Span);
            byte flags = byte.Parse(row[10].Span);
            byte numSkillUps = byte.Parse(row[11].Span);
            ushort uniqueBit = ushort.Parse(row[12].Span);
            ushort tradeSkillCategoryId = ushort.Parse(row[13].Span);
            ushort skillUpSkillLineId = ushort.Parse(row[14].Span);
            uint characterPoints1 = uint.Parse(row[15].Span);
            uint characterPoints2 = uint.Parse(row[16].Span);


            HotfixRecord record = new HotfixRecord();
            record.TableHash = DB2Hash.SkillLineAbility;
            record.HotfixId = HotfixSkillLineAbilityBegin + counter;
            record.UniqueId = record.HotfixId;
            record.RecordId = id;
            record.Status = HotfixStatus.Valid;
            record.HotfixContent.WriteUInt64(raceMask);
            record.HotfixContent.WriteUInt32(id);
            record.HotfixContent.WriteUInt16(skillId);
            record.HotfixContent.WriteUInt32(spellId);
            record.HotfixContent.WriteUInt16(minSkillLineRank);
            record.HotfixContent.WriteUInt32(classMask);
            record.HotfixContent.WriteUInt32(supercedesSpellId);
            record.HotfixContent.WriteUInt8(acquireMethod);
            record.HotfixContent.WriteUInt16(trivialSkillLineRankHigh);
            record.HotfixContent.WriteUInt16(trivialSkillLineRankLow);
            record.HotfixContent.WriteUInt8(flags);
            record.HotfixContent.WriteUInt8(numSkillUps);
            record.HotfixContent.WriteUInt16(uniqueBit);
            record.HotfixContent.WriteUInt16(tradeSkillCategoryId);
            record.HotfixContent.WriteUInt16(skillUpSkillLineId);
            record.HotfixContent.WriteUInt32(characterPoints1);
            record.HotfixContent.WriteUInt32(characterPoints2);
            Hotfixes[record.HotfixId] = record;
        }
    }
    public static void LoadSpellHotfixes()
    {
        var path = Path.Combine("CSV", "Hotfix", $"Spell{ModernVersion.ExpansionVersion}.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this expansion: the client's own DB2 already carries these
            // rows verbatim, so there is nothing to override. See scripts/compare-hotfix-csv.py.
            return;
        }

        using var reader = Sep.Reader(o => o with { HasHeader = true, Unescape = true }).FromFile(path);

        uint counter = 0;
        foreach (var row in reader)
        {
            counter++;

            uint id = uint.Parse(row[0].Span);
            string nameSubText = row[1].ToString();
            string description = row[2].ToString();
            string auraDescription = row[3].ToString();

            HotfixRecord record = new HotfixRecord();
            record.TableHash = DB2Hash.Spell;
            record.HotfixId = HotfixSpellBegin + counter;
            record.UniqueId = record.HotfixId;
            record.RecordId = id;
            record.Status = HotfixStatus.Valid;
            record.HotfixContent.WriteCString(nameSubText);
            record.HotfixContent.WriteCString(description);
            record.HotfixContent.WriteCString(auraDescription);
            Hotfixes[record.HotfixId] = record;
        }
    }
    public static void LoadSpellNameHotfixes()
    {
        var path = Path.Combine("CSV", "Hotfix", $"SpellName{ModernVersion.ExpansionVersion}.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this expansion: the client's own DB2 already carries these
            // rows verbatim, so there is nothing to override. See scripts/compare-hotfix-csv.py.
            return;
        }

        using var reader = Sep.Reader(o => o with { HasHeader = true, Unescape = true }).FromFile(path);

        uint counter = 0;
        foreach (var row in reader)
        {
            counter++;

            uint id = uint.Parse(row[0].Span);
            string name = row[1].ToString();

            HotfixRecord record = new HotfixRecord();
            record.TableHash = DB2Hash.SpellName;
            record.HotfixId = HotfixSpellNameBegin + counter;
            record.UniqueId = record.HotfixId;
            record.RecordId = id;
            record.Status = HotfixStatus.Valid;
            record.HotfixContent.WriteCString(name);
            Hotfixes[record.HotfixId] = record;
        }
    }
    public static void LoadSpellLevelsHotfixes()
    {
        var path = Path.Combine("CSV", "Hotfix", $"SpellLevels{ModernVersion.ExpansionVersion}.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this expansion: the client's own DB2 already carries these
            // rows verbatim, so there is nothing to override. See scripts/compare-hotfix-csv.py.
            return;
        }

        using var reader = Sep.Reader(o => o with { HasHeader = true, Unescape = false }).FromFile(path);

        uint counter = 0;
        foreach (var row in reader)
        {
            counter++;

            uint id = uint.Parse(row[0].Span);
            byte difficultyId = byte.Parse(row[1].Span);
            ushort baseLevel = ushort.Parse(row[2].Span);
            ushort maxLevel = ushort.Parse(row[3].Span);
            ushort spellLevel = ushort.Parse(row[4].Span);
            byte maxPassiveAuraLevel = byte.Parse(row[5].Span);
            uint spellId = uint.Parse(row[6].Span);

            HotfixRecord record = new HotfixRecord();
            record.TableHash = DB2Hash.SpellLevels;
            record.HotfixId = HotfixSpellLevelsBegin + counter;
            record.UniqueId = record.HotfixId;
            record.RecordId = id;
            record.Status = HotfixStatus.Valid;
            record.HotfixContent.WriteUInt8(difficultyId);
            record.HotfixContent.WriteUInt16(baseLevel);
            record.HotfixContent.WriteUInt16(maxLevel);
            record.HotfixContent.WriteUInt16(spellLevel);
            record.HotfixContent.WriteUInt8(maxPassiveAuraLevel);
            record.HotfixContent.WriteUInt32(spellId);
            Hotfixes[record.HotfixId] = record;
        }
    }
    public static void LoadSpellAuraOptionsHotfixes()
    {
        var path = Path.Combine("CSV", "Hotfix", $"SpellAuraOptions{ModernVersion.ExpansionVersion}.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this expansion: the client's own DB2 already carries these
            // rows verbatim, so there is nothing to override. See scripts/compare-hotfix-csv.py.
            return;
        }

        using var reader = Sep.Reader(o => o with { HasHeader = true, Unescape = false }).FromFile(path);

        uint counter = 0;
        foreach (var row in reader)
        {
            counter++;

            uint id = uint.Parse(row[0].Span);
            byte difficultyId = byte.Parse(row[1].Span);
            uint cumulatievAura = uint.Parse(row[2].Span);
            uint procCategoryRecovery = uint.Parse(row[3].Span);
            byte procChance = byte.Parse(row[4].Span);
            uint procCharges = uint.Parse(row[5].Span);
            ushort spellProcsPerMinuteId = ushort.Parse(row[6].Span);
            uint procTypeMask0 = uint.Parse(row[7].Span);
            uint procTypeMask1 = uint.Parse(row[8].Span);
            uint spellId = uint.Parse(row[9].Span);

            HotfixRecord record = new HotfixRecord();
            record.TableHash = DB2Hash.SpellAuraOptions;
            record.HotfixId = HotfixSpellAuraOptionsBegin + counter;
            record.UniqueId = record.HotfixId;
            record.RecordId = id;
            record.Status = HotfixStatus.Valid;
            record.HotfixContent.WriteUInt8(difficultyId);
            record.HotfixContent.WriteUInt32(cumulatievAura);
            record.HotfixContent.WriteUInt32(procCategoryRecovery);
            record.HotfixContent.WriteUInt8(procChance);
            record.HotfixContent.WriteUInt32(procCharges);
            record.HotfixContent.WriteUInt16(spellProcsPerMinuteId);
            record.HotfixContent.WriteUInt32(procTypeMask0);
            record.HotfixContent.WriteUInt32(procTypeMask1);
            record.HotfixContent.WriteUInt32(spellId);
            Hotfixes[record.HotfixId] = record;
        }
    }
    public static void LoadSpellMiscHotfixes()
    {
        var path = Path.Combine("CSV", "Hotfix", $"SpellMisc{ModernVersion.ExpansionVersion}.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this expansion: the client's own DB2 already carries these
            // rows verbatim, so there is nothing to override. See scripts/compare-hotfix-csv.py.
            return;
        }

        using var reader = Sep.Reader(o => o with { HasHeader = true, Unescape = false }).FromFile(path);

        uint counter = 0;
        foreach (var row in reader)
        {
            counter++;

            uint id = uint.Parse(row[0].Span);
            byte difficultyId = byte.Parse(row[1].Span);
            ushort castingTimeIndex = ushort.Parse(row[2].Span);
            ushort durationIndex = ushort.Parse(row[3].Span);
            ushort rangeIndex = ushort.Parse(row[4].Span);
            byte schoolMask = byte.Parse(row[5].Span);
            float speed = float.Parse(row[6].Span);
            float launchDelay = float.Parse(row[7].Span);
            float minDuration = float.Parse(row[8].Span);
            uint spellIconFileDataId = uint.Parse(row[9].Span);
            uint activeIconFileDataId = uint.Parse(row[10].Span);
            uint attributes1 = uint.Parse(row[11].Span);
            uint attributes2 = uint.Parse(row[12].Span);
            uint attributes3 = uint.Parse(row[13].Span);
            uint attributes4 = uint.Parse(row[14].Span);
            uint attributes5 = uint.Parse(row[15].Span);
            uint attributes6 = uint.Parse(row[16].Span);
            uint attributes7 = uint.Parse(row[17].Span);
            uint attributes8 = uint.Parse(row[18].Span);
            uint attributes9 = uint.Parse(row[19].Span);
            uint attributes10 = uint.Parse(row[20].Span);
            uint attributes11 = uint.Parse(row[21].Span);
            uint attributes12 = uint.Parse(row[22].Span);
            uint attributes13 = uint.Parse(row[23].Span);
            uint attributes14 = uint.Parse(row[24].Span);
            uint spellId = uint.Parse(row[25].Span);

            HotfixRecord record = new HotfixRecord();
            record.TableHash = DB2Hash.SpellMisc;
            record.HotfixId = HotfixSpellMiscBegin + counter;
            record.UniqueId = record.HotfixId;
            record.RecordId = id;
            record.Status = HotfixStatus.Valid;
            record.HotfixContent.WriteUInt8(difficultyId);
            record.HotfixContent.WriteUInt16(castingTimeIndex);
            record.HotfixContent.WriteUInt16(durationIndex);
            record.HotfixContent.WriteUInt16(rangeIndex);
            record.HotfixContent.WriteUInt8(schoolMask);
            record.HotfixContent.WriteFloat(speed);
            record.HotfixContent.WriteFloat(launchDelay);
            record.HotfixContent.WriteFloat(minDuration);
            record.HotfixContent.WriteUInt32(spellIconFileDataId);
            record.HotfixContent.WriteUInt32(activeIconFileDataId);
            record.HotfixContent.WriteUInt32(attributes1);
            record.HotfixContent.WriteUInt32(attributes2);
            record.HotfixContent.WriteUInt32(attributes3);
            record.HotfixContent.WriteUInt32(attributes4);
            record.HotfixContent.WriteUInt32(attributes5);
            record.HotfixContent.WriteUInt32(attributes6);
            record.HotfixContent.WriteUInt32(attributes7);
            record.HotfixContent.WriteUInt32(attributes8);
            record.HotfixContent.WriteUInt32(attributes9);
            record.HotfixContent.WriteUInt32(attributes10);
            record.HotfixContent.WriteUInt32(attributes11);
            record.HotfixContent.WriteUInt32(attributes12);
            record.HotfixContent.WriteUInt32(attributes13);
            record.HotfixContent.WriteUInt32(attributes14);
            record.HotfixContent.WriteUInt32(spellId);
            Hotfixes[record.HotfixId] = record;
        }
    }
    public static void LoadSpellEffectHotfixes()
    {
        var path = Path.Combine("CSV", "Hotfix", $"SpellEffect{ModernVersion.ExpansionVersion}.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this expansion: the client's own DB2 already carries these
            // rows verbatim, so there is nothing to override. See scripts/compare-hotfix-csv.py.
            return;
        }

        using var reader = Sep.Reader(o => o with { HasHeader = true, Unescape = false }).FromFile(path);

        uint counter = 0;
        foreach (var row in reader)
        {
            counter++;

            uint id = uint.Parse(row[0].Span);
            uint difficultyId = uint.Parse(row[1].Span);
            uint effectIndex = uint.Parse(row[2].Span);
            uint effect = uint.Parse(row[3].Span);
            float effectAmplitude = float.Parse(row[4].Span);
            uint effectAttributes = uint.Parse(row[5].Span);
            short effectAura = short.Parse(row[6].Span);
            int effectAuraPeriod = int.Parse(row[7].Span);
            int effectBasePoints = int.Parse(row[8].Span);
            float effectBonusCoefficient = float.Parse(row[9].Span);
            float effectChainAmplitude = float.Parse(row[10].Span);
            int effectChainTargets = int.Parse(row[11].Span);
            int effectDieSides = int.Parse(row[12].Span);
            int effectItemType = int.Parse(row[13].Span);
            int effectMechanic = int.Parse(row[14].Span);
            float effectPointsPerResource = float.Parse(row[15].Span);
            float effectPosFacing = float.Parse(row[16].Span);
            float effectRealPointsPerLevel = float.Parse(row[17].Span);
            int EffectTriggerSpell = int.Parse(row[18].Span);
            float bonusCoefficientFromAP = float.Parse(row[19].Span);
            float pvpMultiplier = float.Parse(row[20].Span);
            float coefficient = float.Parse(row[21].Span);
            float variance = float.Parse(row[22].Span);
            float resourceCoefficient = float.Parse(row[23].Span);
            float groupSizeBasePointsCoefficient = float.Parse(row[24].Span);
            int effectMiscValue1 = int.Parse(row[25].Span);
            int effectMiscValue2 = int.Parse(row[26].Span);
            uint effectRadiusIndex1 = uint.Parse(row[27].Span);
            uint effectRadiusIndex2 = uint.Parse(row[28].Span);
            int effectSpellClassMask1 = int.Parse(row[29].Span);
            int effectSpellClassMask2 = int.Parse(row[30].Span);
            int effectSpellClassMask3 = int.Parse(row[31].Span);
            int effectSpellClassMask4 = int.Parse(row[32].Span);
            short implicitTarget1 = short.Parse(row[33].Span);
            short implicitTarget2 = short.Parse(row[34].Span);
            uint spellId = uint.Parse(row[35].Span);

            HotfixRecord record = new HotfixRecord();
            record.TableHash = DB2Hash.SpellEffect;
            record.HotfixId = HotfixSpellEffectBegin + counter;
            record.UniqueId = record.HotfixId;
            record.RecordId = id;
            record.Status = HotfixStatus.Valid;
            record.HotfixContent.WriteUInt32(difficultyId);
            record.HotfixContent.WriteUInt32(effectIndex);
            record.HotfixContent.WriteUInt32(effect);
            record.HotfixContent.WriteFloat(effectAmplitude);
            record.HotfixContent.WriteUInt32(effectAttributes);
            record.HotfixContent.WriteInt16(effectAura);
            record.HotfixContent.WriteInt32(effectAuraPeriod);
            record.HotfixContent.WriteInt32(effectBasePoints);
            record.HotfixContent.WriteFloat(effectBonusCoefficient);
            record.HotfixContent.WriteFloat(effectChainAmplitude);
            record.HotfixContent.WriteInt32(effectChainTargets);
            record.HotfixContent.WriteInt32(effectDieSides);
            record.HotfixContent.WriteInt32(effectItemType);
            record.HotfixContent.WriteInt32(effectMechanic);
            record.HotfixContent.WriteFloat(effectPointsPerResource);
            record.HotfixContent.WriteFloat(effectPosFacing);
            record.HotfixContent.WriteFloat(effectRealPointsPerLevel);
            record.HotfixContent.WriteInt32(EffectTriggerSpell);
            record.HotfixContent.WriteFloat(bonusCoefficientFromAP);
            record.HotfixContent.WriteFloat(pvpMultiplier);
            record.HotfixContent.WriteFloat(coefficient);
            record.HotfixContent.WriteFloat(variance);
            record.HotfixContent.WriteFloat(resourceCoefficient);
            record.HotfixContent.WriteFloat(groupSizeBasePointsCoefficient);
            record.HotfixContent.WriteInt32(effectMiscValue1);
            record.HotfixContent.WriteInt32(effectMiscValue2);
            record.HotfixContent.WriteUInt32(effectRadiusIndex1);
            record.HotfixContent.WriteUInt32(effectRadiusIndex2);
            record.HotfixContent.WriteInt32(effectSpellClassMask1);
            record.HotfixContent.WriteInt32(effectSpellClassMask2);
            record.HotfixContent.WriteInt32(effectSpellClassMask3);
            record.HotfixContent.WriteInt32(effectSpellClassMask4);
            record.HotfixContent.WriteInt16(implicitTarget1);
            record.HotfixContent.WriteInt16(implicitTarget2);
            record.HotfixContent.WriteUInt32(spellId);
            Hotfixes[record.HotfixId] = record;
        }
    }
    /// <summary>
    /// Loads the spell visual stores from both of their files, and the SpellXSpellVisual hotfix
    /// records where the client is told about them.
    /// </summary>
    /// <remarks>
    /// The only writer of <see cref="SpellVisuals"/>. The SpellVisuals CSV used to be a job of its
    /// own in <see cref="LoadEverything"/>, running beside this one, and both assigned the field:
    /// whichever finished last won. Where the two files differ (1.14) that lost either the hotfix
    /// rows or every row of the base file. A job here, not there, because it writes
    /// <see cref="Hotfixes"/>.
    /// </remarks>
    public static void LoadSpellVisuals()
    {
        // 3.4.3 and later never advertise SpellXSpellVisual, so its records are unreachable there:
        // the only readers are the advertised index and CMSG_HOTFIX_REQUEST, which asks for
        // advertised ids. The two lookups are still needed on every build (#187).
        var table = ReadSpellVisuals(
            Path.Combine("CSV", $"SpellVisuals{ModernVersion.ExpansionVersion}.csv"),
            Path.Combine("CSV", "Hotfix", $"SpellXSpellVisual{ModernVersion.ExpansionVersion}.csv"),
            buildHotfixRecords: AdvertisedHotfixTables.IsAdvertised(DB2Hash.SpellXSpellVisual, ModernVersion.Build));

        foreach (var record in table.HotfixRecords)
            Hotfixes[record.HotfixId] = record;

        SpellVisuals = table.SpellVisuals;
        SpellXSpellVisualToSpellVisual = table.SpellXSpellVisualToSpellVisual;
    }

    /// <summary>
    /// The SpellVisuals CSV with the SpellXSpellVisual hotfix CSV laid over it, in that order.
    /// Either file may be missing.
    /// </summary>
    internal static SpellXSpellVisualTable ReadSpellVisuals(string spellVisualsPath, string hotfixPath, bool buildHotfixRecords)
    {
        var spellVisuals = ParseSpellVisuals(spellVisualsPath);

        if (!File.Exists(hotfixPath))
        {
            // Not shipped for this build: either the client's own DB2 already carries these
            // rows, or the table has no overrides for this expansion. Nothing to load.
            // See scripts/compare-hotfix-csv.py.
            return new SpellXSpellVisualTable(spellVisuals, FrozenDictionary<uint, uint>.Empty, []);
        }

        return ParseSpellXSpellVisual(hotfixPath, spellVisuals, buildHotfixRecords);
    }

    /// <summary>What the spell visual files load into; see <see cref="ReadSpellVisuals"/>.</summary>
    internal sealed record SpellXSpellVisualTable(
        FrozenDictionary<uint, uint> SpellVisuals,
        FrozenDictionary<uint, uint> SpellXSpellVisualToSpellVisual,
        List<HotfixRecord> HotfixRecords);

    /// <summary>
    /// Reads one SpellXSpellVisual CSV. Split from <see cref="LoadSpellVisuals"/> so a
    /// test can read any expansion's file without the process being built for it, and without
    /// touching the global stores.
    /// </summary>
    /// <param name="spellVisuals">The spell → SpellXSpellVisual map loaded so far; rows here override it.</param>
    /// <param name="buildHotfixRecords">
    /// When false only the two lookups are built: the record columns are not parsed and no
    /// <see cref="HotfixRecord"/> is allocated. Hotfix ids are numbered by row either way.
    /// </param>
    internal static SpellXSpellVisualTable ParseSpellXSpellVisual(
        string path, FrozenDictionary<uint, uint> spellVisuals, bool buildHotfixRecords)
    {
        using var reader = Sep.Reader(o => o with { HasHeader = true, Unescape = false }).FromFile(path);
        int estimatedRows = EstimateRowCount(path, 20);
        var dict = new Dictionary<uint, uint>(spellVisuals);
        var sxsvToVisual = new Dictionary<uint, uint>(estimatedRows);
        var records = buildHotfixRecords ? new List<HotfixRecord>(estimatedRows) : [];

        uint counter = 0;
        foreach (var row in reader)
        {
            counter++;

            uint id = uint.Parse(row[0].Span);
            uint spellVisualId = uint.Parse(row[2].Span);
            uint spellId = uint.Parse(row[12].Span);
            sxsvToVisual[id] = spellVisualId;
            dict[spellId] = id;

            if (!buildHotfixRecords)
                continue;

            byte difficultyId = byte.Parse(row[1].Span);
            float probability = float.Parse(row[3].Span);
            byte flags = byte.Parse(row[4].Span);
            byte priority = byte.Parse(row[5].Span);
            int spellIconFileId = int.Parse(row[6].Span);
            int activeIconFileId = int.Parse(row[7].Span);
            ushort viewerUnitConditionId = ushort.Parse(row[8].Span);
            uint viewerPlayerConditionId = uint.Parse(row[9].Span);
            ushort casterUnitConditionId = ushort.Parse(row[10].Span);
            uint casterPlayerConditionId = uint.Parse(row[11].Span);

            HotfixRecord record = new HotfixRecord();
            record.TableHash = DB2Hash.SpellXSpellVisual;
            record.HotfixId = HotfixSpellXSpellVisualBegin + counter;
            record.UniqueId = record.HotfixId;
            record.RecordId = id;
            record.Status = HotfixStatus.Valid;
            record.HotfixContent.WriteUInt32(id);
            record.HotfixContent.WriteUInt8(difficultyId);
            record.HotfixContent.WriteUInt32(spellVisualId);
            record.HotfixContent.WriteFloat(probability);
            record.HotfixContent.WriteUInt8(flags);
            record.HotfixContent.WriteUInt8(priority);
            record.HotfixContent.WriteInt32(spellIconFileId);
            record.HotfixContent.WriteInt32(activeIconFileId);
            record.HotfixContent.WriteUInt16(viewerUnitConditionId);
            record.HotfixContent.WriteUInt32(viewerPlayerConditionId);
            record.HotfixContent.WriteUInt16(casterUnitConditionId);
            record.HotfixContent.WriteUInt32(casterPlayerConditionId);
            record.HotfixContent.WriteUInt32(spellId);
            records.Add(record);
        }

        return new SpellXSpellVisualTable(dict.ToFrozenDictionary(), sxsvToVisual.ToFrozenDictionary(), records);
    }

    public static void LoadSpellVisualMissileFlags()
    {
        var path = Path.Combine("CSV", "Hotfix", $"SpellVisualMissile{ModernVersion.ExpansionVersion}.csv");
        if (!File.Exists(path))
        {
            MissileSpellVisuals = FrozenSet<uint>.Empty;
            return;
        }

        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        var set = new HashSet<uint>(EstimateRowCount(path, 8));
        foreach (var row in reader)
            set.Add(uint.Parse(row[0].Span));
        MissileSpellVisuals = set.ToFrozenSet();
    }

    public static void LoadItemSparseHotfixes()
    {
        var path = Path.Combine("CSV", "Hotfix", $"ItemSparse{ModernVersion.ExpansionVersion}.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this expansion: the client's own DB2 already carries these
            // rows verbatim, so there is nothing to override. See scripts/compare-hotfix-csv.py.
            return;
        }


        using var reader = Sep.Reader(o => o with { HasHeader = true, Unescape = true }).FromFile(path);

        uint counter = 0;
        foreach (var row in reader)
        {
            counter++;

            uint id = uint.Parse(row[0].Span);
            long allowableRace = long.Parse(row[1].Span);
            string description = row[2].ToString();
            string name4 = row[3].ToString();
            string name3 = row[4].ToString();
            string name2 = row[5].ToString();
            string name1 = row[6].ToString();
            float dmgVariance = float.Parse(row[7].Span);
            uint durationInInventory = uint.Parse(row[8].Span);
            float qualityModifier = float.Parse(row[9].Span);
            uint bagFamily = uint.Parse(row[10].Span);
            float rangeMod = float.Parse(row[11].Span);
            float statPercentageOfSocket1 = float.Parse(row[12].Span);
            float statPercentageOfSocket2 = float.Parse(row[13].Span);
            float statPercentageOfSocket3 = float.Parse(row[14].Span);
            float statPercentageOfSocket4 = float.Parse(row[15].Span);
            float statPercentageOfSocket5 = float.Parse(row[16].Span);
            float statPercentageOfSocket6 = float.Parse(row[17].Span);
            float statPercentageOfSocket7 = float.Parse(row[18].Span);
            float statPercentageOfSocket8 = float.Parse(row[19].Span);
            float statPercentageOfSocket9 = float.Parse(row[20].Span);
            float statPercentageOfSocket10 = float.Parse(row[21].Span);
            int statPercentEditor1 = int.Parse(row[22].Span);
            int statPercentEditor2 = int.Parse(row[23].Span);
            int statPercentEditor3 = int.Parse(row[24].Span);
            int statPercentEditor4 = int.Parse(row[25].Span);
            int statPercentEditor5 = int.Parse(row[26].Span);
            int statPercentEditor6 = int.Parse(row[27].Span);
            int statPercentEditor7 = int.Parse(row[28].Span);
            int statPercentEditor8 = int.Parse(row[29].Span);
            int statPercentEditor9 = int.Parse(row[30].Span);
            int statPercentEditor10 = int.Parse(row[31].Span);
            int stackable = int.Parse(row[32].Span);
            int maxCount = int.Parse(row[33].Span);
            uint requiredAbility = uint.Parse(row[34].Span);
            uint sellPrice = uint.Parse(row[35].Span);
            uint buyPrice = uint.Parse(row[36].Span);
            uint vendorStackCount = uint.Parse(row[37].Span);
            float priceVariance = float.Parse(row[38].Span);
            float priceRandomValue = float.Parse(row[39].Span);
            int flags1 = int.Parse(row[40].Span);
            int flags2 = int.Parse(row[41].Span);
            int flags3 = int.Parse(row[42].Span);
            int flags4 = int.Parse(row[43].Span);
            int oppositeFactionItemId = int.Parse(row[44].Span);
            uint maxDurability = uint.Parse(row[45].Span);
            ushort itemNameDescriptionId = ushort.Parse(row[46].Span);
            ushort requiredTransmogHoliday = ushort.Parse(row[47].Span);
            ushort requiredHoliday = ushort.Parse(row[48].Span);
            ushort limitCategory = ushort.Parse(row[49].Span);
            ushort gemProperties = ushort.Parse(row[50].Span);
            ushort socketMatchEnchantmentId = ushort.Parse(row[51].Span);
            ushort totemCategoryId = ushort.Parse(row[52].Span);
            ushort instanceBound = ushort.Parse(row[53].Span);
            ushort zoneBound1 = ushort.Parse(row[54].Span);
            ushort zoneBound2 = ushort.Parse(row[55].Span);
            ushort itemSet = ushort.Parse(row[56].Span);
            ushort lockId = ushort.Parse(row[57].Span);
            ushort startQuestId = ushort.Parse(row[58].Span);
            ushort pageText = ushort.Parse(row[59].Span);
            ushort delay = ushort.Parse(row[60].Span);
            ushort requiredReputationId = ushort.Parse(row[61].Span);
            ushort requiredSkillRank = ushort.Parse(row[62].Span);
            ushort requiredSkill = ushort.Parse(row[63].Span);
            ushort itemLevel = ushort.Parse(row[64].Span);
            short allowableClass = short.Parse(row[65].Span);
            ushort itemRandomSuffixGroupId = ushort.Parse(row[66].Span);
            ushort randomProperty = ushort.Parse(row[67].Span);
            ushort damageMin1 = ushort.Parse(row[68].Span);
            ushort damageMin2 = ushort.Parse(row[69].Span);
            ushort damageMin3 = ushort.Parse(row[70].Span);
            ushort damageMin4 = ushort.Parse(row[71].Span);
            ushort damageMin5 = ushort.Parse(row[72].Span);
            ushort damageMax1 = ushort.Parse(row[73].Span);
            ushort damageMax2 = ushort.Parse(row[74].Span);
            ushort damageMax3 = ushort.Parse(row[75].Span);
            ushort damageMax4 = ushort.Parse(row[76].Span);
            ushort damageMax5 = ushort.Parse(row[77].Span);
            short armor = short.Parse(row[78].Span);
            short holyResistance = short.Parse(row[79].Span);
            short fireResistance = short.Parse(row[80].Span);
            short natureResistance = short.Parse(row[81].Span);
            short frostResistance = short.Parse(row[82].Span);
            short shadowResistance = short.Parse(row[83].Span);
            short arcaneResistance = short.Parse(row[84].Span);
            ushort scalingStatDistributionId = ushort.Parse(row[85].Span);
            byte expansionId = byte.Parse(row[86].Span);
            byte artifactId = byte.Parse(row[87].Span);
            byte spellWeight = byte.Parse(row[88].Span);
            byte spellWeightCategory = byte.Parse(row[89].Span);
            byte socketType1 = byte.Parse(row[90].Span);
            byte socketType2 = byte.Parse(row[91].Span);
            byte socketType3 = byte.Parse(row[92].Span);
            byte sheatheType = byte.Parse(row[93].Span);
            byte material = byte.Parse(row[94].Span);
            byte pageMaterial = byte.Parse(row[95].Span);
            byte pageLanguage = byte.Parse(row[96].Span);
            byte bonding = byte.Parse(row[97].Span);
            byte damageType = byte.Parse(row[98].Span);
            sbyte statType1 = sbyte.Parse(row[99].Span);
            sbyte statType2 = sbyte.Parse(row[100].Span);
            sbyte statType3 = sbyte.Parse(row[101].Span);
            sbyte statType4 = sbyte.Parse(row[102].Span);
            sbyte statType5 = sbyte.Parse(row[103].Span);
            sbyte statType6 = sbyte.Parse(row[104].Span);
            sbyte statType7 = sbyte.Parse(row[105].Span);
            sbyte statType8 = sbyte.Parse(row[106].Span);
            sbyte statType9 = sbyte.Parse(row[107].Span);
            sbyte statType10 = sbyte.Parse(row[108].Span);
            byte containerSlots = byte.Parse(row[109].Span);
            byte requiredReputationRank = byte.Parse(row[110].Span);
            byte requiredCityRank = byte.Parse(row[111].Span);
            byte requiredHonorRank = byte.Parse(row[112].Span);
            byte inventoryType = byte.Parse(row[113].Span);
            byte overallQualityId = byte.Parse(row[114].Span);
            byte ammoType = byte.Parse(row[115].Span);
            sbyte statValue1 = sbyte.Parse(row[116].Span);
            sbyte statValue2 = sbyte.Parse(row[117].Span);
            sbyte statValue3 = sbyte.Parse(row[118].Span);
            sbyte statValue4 = sbyte.Parse(row[119].Span);
            sbyte statValue5 = sbyte.Parse(row[120].Span);
            sbyte statValue6 = sbyte.Parse(row[121].Span);
            sbyte statValue7 = sbyte.Parse(row[122].Span);
            sbyte statValue8 = sbyte.Parse(row[123].Span);
            sbyte statValue9 = sbyte.Parse(row[124].Span);
            sbyte statValue10 = sbyte.Parse(row[125].Span);
            sbyte requiredLevel = sbyte.Parse(row[126].Span);

            HotfixRecord record = new HotfixRecord();
            record.Status = HotfixStatus.Valid;
            record.TableHash = DB2Hash.ItemSparse;
            record.HotfixId = HotfixItemSparseBegin + counter;
            record.UniqueId = record.HotfixId;
            record.RecordId = id;
            record.HotfixContent.WriteInt64(allowableRace);
            record.HotfixContent.WriteCString(description);
            record.HotfixContent.WriteCString(name4);
            record.HotfixContent.WriteCString(name3);
            record.HotfixContent.WriteCString(name2);
            record.HotfixContent.WriteCString(name1);
            record.HotfixContent.WriteFloat(dmgVariance);
            record.HotfixContent.WriteUInt32(durationInInventory);
            record.HotfixContent.WriteFloat(qualityModifier);
            record.HotfixContent.WriteUInt32(bagFamily);
            if (ModernVersion.IsWotLKClassicOrLater)
            {
                // V3_4_3 (ItemSparseHandler341): StartQuestID (Int32) + ItemRange (Single).
                record.HotfixContent.WriteInt32(0);         // StartQuestID
                record.HotfixContent.WriteFloat(rangeMod);  // ItemRange
            }
            else
            {
                record.HotfixContent.WriteFloat(rangeMod);
            }
            record.HotfixContent.WriteFloat(statPercentageOfSocket1);
            record.HotfixContent.WriteFloat(statPercentageOfSocket2);
            record.HotfixContent.WriteFloat(statPercentageOfSocket3);
            record.HotfixContent.WriteFloat(statPercentageOfSocket4);
            record.HotfixContent.WriteFloat(statPercentageOfSocket5);
            record.HotfixContent.WriteFloat(statPercentageOfSocket6);
            record.HotfixContent.WriteFloat(statPercentageOfSocket7);
            record.HotfixContent.WriteFloat(statPercentageOfSocket8);
            record.HotfixContent.WriteFloat(statPercentageOfSocket9);
            record.HotfixContent.WriteFloat(statPercentageOfSocket10);
            record.HotfixContent.WriteInt32(statPercentEditor1);
            record.HotfixContent.WriteInt32(statPercentEditor2);
            record.HotfixContent.WriteInt32(statPercentEditor3);
            record.HotfixContent.WriteInt32(statPercentEditor4);
            record.HotfixContent.WriteInt32(statPercentEditor5);
            record.HotfixContent.WriteInt32(statPercentEditor6);
            record.HotfixContent.WriteInt32(statPercentEditor7);
            record.HotfixContent.WriteInt32(statPercentEditor8);
            record.HotfixContent.WriteInt32(statPercentEditor9);
            record.HotfixContent.WriteInt32(statPercentEditor10);
            record.HotfixContent.WriteInt32(stackable);
            record.HotfixContent.WriteInt32(maxCount);
            if (ModernVersion.IsWotLKClassicOrLater)
            {
                // V3_4_3 (ItemSparseHandler341): MinReputation as Int32 between MaxCount
                // and RequiredAbility. The trailing MinReputation byte is dropped.
                record.HotfixContent.WriteInt32(0);
            }
            record.HotfixContent.WriteUInt32(requiredAbility);
            record.HotfixContent.WriteUInt32(sellPrice);
            record.HotfixContent.WriteUInt32(buyPrice);
            record.HotfixContent.WriteUInt32(vendorStackCount);
            record.HotfixContent.WriteFloat(priceVariance);
            record.HotfixContent.WriteFloat(priceRandomValue);
            record.HotfixContent.WriteInt32(flags1);
            record.HotfixContent.WriteInt32(flags2);
            record.HotfixContent.WriteInt32(flags3);
            record.HotfixContent.WriteInt32(flags4);
            record.HotfixContent.WriteInt32(oppositeFactionItemId);
            if (ModernVersion.IsWotLKClassicOrLater)
            {
                // V3_4_3 (ItemSparseHandler341): three Int32 fields between FactionRelated
                // (oppositeFactionItemId) and MaxDurability.
                record.HotfixContent.WriteInt32(0);         // ModifiedCraftingReagentItemID
                record.HotfixContent.WriteInt32(0);         // ContentTuningID
                record.HotfixContent.WriteInt32(0);         // PlayerLevelToItemLevelCurveID
            }
            record.HotfixContent.WriteUInt32(maxDurability);
            record.HotfixContent.WriteUInt16(itemNameDescriptionId);
            record.HotfixContent.WriteUInt16(requiredTransmogHoliday);
            record.HotfixContent.WriteUInt16(requiredHoliday);
            record.HotfixContent.WriteUInt16(limitCategory);
            record.HotfixContent.WriteUInt16(gemProperties);
            record.HotfixContent.WriteUInt16(socketMatchEnchantmentId);
            record.HotfixContent.WriteUInt16(totemCategoryId);
            record.HotfixContent.WriteUInt16(instanceBound);
            record.HotfixContent.WriteUInt16(zoneBound1);
            record.HotfixContent.WriteUInt16(zoneBound2);
            record.HotfixContent.WriteUInt16(itemSet);
            record.HotfixContent.WriteUInt16(lockId);
            record.HotfixContent.WriteUInt16(startQuestId);
            record.HotfixContent.WriteUInt16(pageText);
            record.HotfixContent.WriteUInt16(delay);
            record.HotfixContent.WriteUInt16(requiredReputationId);
            record.HotfixContent.WriteUInt16(requiredSkillRank);
            record.HotfixContent.WriteUInt16(requiredSkill);
            record.HotfixContent.WriteUInt16(itemLevel);
            record.HotfixContent.WriteInt16(allowableClass);
            record.HotfixContent.WriteUInt16(itemRandomSuffixGroupId);
            record.HotfixContent.WriteUInt16(randomProperty);
            record.HotfixContent.WriteUInt16(damageMin1);
            record.HotfixContent.WriteUInt16(damageMin2);
            record.HotfixContent.WriteUInt16(damageMin3);
            record.HotfixContent.WriteUInt16(damageMin4);
            record.HotfixContent.WriteUInt16(damageMin5);
            record.HotfixContent.WriteUInt16(damageMax1);
            record.HotfixContent.WriteUInt16(damageMax2);
            record.HotfixContent.WriteUInt16(damageMax3);
            record.HotfixContent.WriteUInt16(damageMax4);
            record.HotfixContent.WriteUInt16(damageMax5);
            record.HotfixContent.WriteInt16(armor);
            record.HotfixContent.WriteInt16(holyResistance);
            record.HotfixContent.WriteInt16(fireResistance);
            record.HotfixContent.WriteInt16(natureResistance);
            record.HotfixContent.WriteInt16(frostResistance);
            record.HotfixContent.WriteInt16(shadowResistance);
            record.HotfixContent.WriteInt16(arcaneResistance);
            record.HotfixContent.WriteUInt16(scalingStatDistributionId);
            if (ModernVersion.IsWotLKClassicOrLater)
            {
                // V3_4_3 ItemSparse layout. Reference: WPP V3_4_0_45166 HotfixHandler.cs:4087-4113.
                // Note: statValue1..10 move from the trailing block to here as
                // StatModifierBonusAmount[10] (Int16). The trailing sbyte block is removed.
                record.HotfixContent.WriteInt16((short)statValue1);  // StatModifierBonusAmount[0]
                record.HotfixContent.WriteInt16((short)statValue2);
                record.HotfixContent.WriteInt16((short)statValue3);
                record.HotfixContent.WriteInt16((short)statValue4);
                record.HotfixContent.WriteInt16((short)statValue5);
                record.HotfixContent.WriteInt16((short)statValue6);
                record.HotfixContent.WriteInt16((short)statValue7);
                record.HotfixContent.WriteInt16((short)statValue8);
                record.HotfixContent.WriteInt16((short)statValue9);
                record.HotfixContent.WriteInt16((short)statValue10);
                record.HotfixContent.WriteUInt8(expansionId);
                record.HotfixContent.WriteUInt8(artifactId);
                record.HotfixContent.WriteUInt8(spellWeight);
                record.HotfixContent.WriteUInt8(spellWeightCategory);
                record.HotfixContent.WriteUInt8(socketType1);
                record.HotfixContent.WriteUInt8(socketType2);
                record.HotfixContent.WriteUInt8(socketType3);
                record.HotfixContent.WriteUInt8(sheatheType);
                record.HotfixContent.WriteUInt8(material);
                record.HotfixContent.WriteUInt8(pageMaterial);
                record.HotfixContent.WriteUInt8(pageLanguage);
                record.HotfixContent.WriteUInt8(bonding);
                record.HotfixContent.WriteUInt8(damageType);
                record.HotfixContent.WriteInt8(statType1);
                record.HotfixContent.WriteInt8(statType2);
                record.HotfixContent.WriteInt8(statType3);
                record.HotfixContent.WriteInt8(statType4);
                record.HotfixContent.WriteInt8(statType5);
                record.HotfixContent.WriteInt8(statType6);
                record.HotfixContent.WriteInt8(statType7);
                record.HotfixContent.WriteInt8(statType8);
                record.HotfixContent.WriteInt8(statType9);
                record.HotfixContent.WriteInt8(statType10);
                record.HotfixContent.WriteUInt8(containerSlots);
                record.HotfixContent.WriteUInt8(requiredReputationRank);
                record.HotfixContent.WriteUInt8(requiredCityRank);
                // No requiredHonorRank for V3_4_3 — see RequiredHonorRank removal in
                // WriteItemSparseHotfix above (341 layout drops the trailing MinReputation byte).
                record.HotfixContent.WriteInt8((sbyte)inventoryType);   // sbyte in V3_4_3
                record.HotfixContent.WriteInt8((sbyte)overallQualityId);
                record.HotfixContent.WriteUInt8(ammoType);
                record.HotfixContent.WriteInt8(requiredLevel);
            }
            else
            {
                // V1_14 / V2_5 layout — preserve original upstream byte sequence verbatim.
                record.HotfixContent.WriteUInt8(expansionId);
                record.HotfixContent.WriteUInt8(artifactId);
                record.HotfixContent.WriteUInt8(spellWeight);
                record.HotfixContent.WriteUInt8(spellWeightCategory);
                record.HotfixContent.WriteUInt8(socketType1);
                record.HotfixContent.WriteUInt8(socketType2);
                record.HotfixContent.WriteUInt8(socketType3);
                record.HotfixContent.WriteUInt8(sheatheType);
                record.HotfixContent.WriteUInt8(material);
                record.HotfixContent.WriteUInt8(pageMaterial);
                record.HotfixContent.WriteUInt8(pageLanguage);
                record.HotfixContent.WriteUInt8(bonding);
                record.HotfixContent.WriteUInt8(damageType);
                record.HotfixContent.WriteInt8(statType1);
                record.HotfixContent.WriteInt8(statType2);
                record.HotfixContent.WriteInt8(statType3);
                record.HotfixContent.WriteInt8(statType4);
                record.HotfixContent.WriteInt8(statType5);
                record.HotfixContent.WriteInt8(statType6);
                record.HotfixContent.WriteInt8(statType7);
                record.HotfixContent.WriteInt8(statType8);
                record.HotfixContent.WriteInt8(statType9);
                record.HotfixContent.WriteInt8(statType10);
                record.HotfixContent.WriteUInt8(containerSlots);
                record.HotfixContent.WriteUInt8(requiredReputationRank);
                record.HotfixContent.WriteUInt8(requiredCityRank);
                record.HotfixContent.WriteUInt8(requiredHonorRank);
                record.HotfixContent.WriteUInt8(inventoryType);
                record.HotfixContent.WriteUInt8(overallQualityId);
                record.HotfixContent.WriteUInt8(ammoType);
                record.HotfixContent.WriteInt8(statValue1);
                record.HotfixContent.WriteInt8(statValue2);
                record.HotfixContent.WriteInt8(statValue3);
                record.HotfixContent.WriteInt8(statValue4);
                record.HotfixContent.WriteInt8(statValue5);
                record.HotfixContent.WriteInt8(statValue6);
                record.HotfixContent.WriteInt8(statValue7);
                record.HotfixContent.WriteInt8(statValue8);
                record.HotfixContent.WriteInt8(statValue9);
                record.HotfixContent.WriteInt8(statValue10);
                record.HotfixContent.WriteInt8(requiredLevel);
            }
            Hotfixes[record.HotfixId] = record;
        }
    }

    public static void WriteItemSparseHotfix(ItemTemplate item, Framework.IO.ByteBuffer buffer)
    {
        // Kept at full width here. The two layouts below need different ranges:
        // pre-3.4.3 writes each value as a signed byte and has to clamp, while V3_4_3
        // writes StatModifierBonusAmount as Int16. Clamping up front truncated the
        // V3_4_3 values too, so a +520 spell power weapon was advertised as +127
        // whenever we actually pushed an ItemSparse override for it.
        int[] StatValues = new int[10];
        for (int i = 0; i < Math.Min(item.StatsCount, 10); i++)
            StatValues[i] = item.StatValues[i];

        buffer.WriteInt64(item.AllowedRaces);
        buffer.WriteCString(item.Description);
        buffer.WriteCString(item.Name[3]);
        buffer.WriteCString(item.Name[2]);
        buffer.WriteCString(item.Name[1]);
        buffer.WriteCString(item.Name[0]);
        buffer.WriteFloat(1);
        buffer.WriteUInt32(item.Duration);
        buffer.WriteFloat(0);
        buffer.WriteUInt32(item.BagFamily);
        if (ModernVersion.IsWotLKClassicOrLater)
        {
            // V3_4_3 (ItemSparseHandler341): StartQuestID (Int32) + ItemRange (Single).
            buffer.WriteInt32(0);                           // StartQuestID
            buffer.WriteFloat(item.RangedMod);              // ItemRange
        }
        else
        {
            buffer.WriteFloat(item.RangedMod);
        }
        buffer.WriteFloat(0);
        buffer.WriteFloat(0);
        buffer.WriteFloat(0);
        buffer.WriteFloat(0);
        buffer.WriteFloat(0);
        buffer.WriteFloat(0);
        buffer.WriteFloat(0);
        buffer.WriteFloat(0);
        buffer.WriteFloat(0);
        buffer.WriteFloat(0);
        buffer.WriteInt32(0);
        buffer.WriteInt32(0);
        buffer.WriteInt32(0);
        buffer.WriteInt32(0);
        buffer.WriteInt32(0);
        buffer.WriteInt32(0);
        buffer.WriteInt32(0);
        buffer.WriteInt32(0);
        buffer.WriteInt32(0);
        buffer.WriteInt32(0);
        buffer.WriteInt32(item.MaxStackSize);
        buffer.WriteInt32(item.MaxCount);
        if (ModernVersion.IsWotLKClassicOrLater)
        {
            // V3_4_3 (ItemSparseHandler341 layout): MinReputation moved here from a
            // trailing byte to a 4-byte field between MaxCount and RequiredAbility.
            buffer.WriteInt32(0);                           // MinReputation
        }
        buffer.WriteUInt32(item.RequiredSpell);
        buffer.WriteUInt32(item.SellPrice);
        buffer.WriteUInt32(item.BuyPrice);
        buffer.WriteUInt32(item.BuyCount);
        buffer.WriteFloat(1);
        buffer.WriteFloat(1);
        buffer.WriteUInt32(item.Flags);
        buffer.WriteUInt32(item.FlagsExtra);
        buffer.WriteInt32(0);
        buffer.WriteInt32(0);
        buffer.WriteInt32(0);
        if (ModernVersion.IsWotLKClassicOrLater)
        {
            // V3_4_3 (ItemSparseHandler341): three Int32 fields between FactionRelated
            // and MaxDurability — ModifiedCraftingReagentItemID, ContentTuningID,
            // PlayerLevelToItemLevelCurveID.
            buffer.WriteInt32(0);                           // ModifiedCraftingReagentItemID
            buffer.WriteInt32(0);                           // ContentTuningID
            buffer.WriteInt32(0);                           // PlayerLevelToItemLevelCurveID
        }
        buffer.WriteUInt32(item.MaxDurability);
        buffer.WriteUInt16(0);
        buffer.WriteUInt16(0);
        buffer.WriteUInt16((ushort)item.HolidayID);
        buffer.WriteUInt16((ushort)item.ItemLimitCategory);
        buffer.WriteUInt16((ushort)item.GemProperties);
        buffer.WriteUInt16((ushort)item.SocketBonus);
        buffer.WriteUInt16((ushort)item.TotemCategory);
        buffer.WriteUInt16((ushort)item.MapID);
        buffer.WriteUInt16((ushort)item.AreaID);
        buffer.WriteUInt16(0);
        buffer.WriteUInt16((ushort)item.ItemSet);
        buffer.WriteUInt16((ushort)item.LockId);
        buffer.WriteUInt16((ushort)item.StartQuestId);
        buffer.WriteUInt16((ushort)item.PageText);
        buffer.WriteUInt16((ushort)item.Delay);
        buffer.WriteUInt16((ushort)item.RequiredRepFaction);
        buffer.WriteUInt16((ushort)item.RequiredSkillLevel);
        buffer.WriteUInt16((ushort)item.RequiredSkillId);
        buffer.WriteUInt16((ushort)item.ItemLevel);
        buffer.WriteInt16((short)item.AllowedClasses);
        buffer.WriteUInt16((ushort)item.RandomSuffix);
        buffer.WriteUInt16((ushort)item.RandomProperty);
        buffer.WriteUInt16((ushort)item.DamageMins[0]);
        buffer.WriteUInt16((ushort)item.DamageMins[1]);
        buffer.WriteUInt16((ushort)item.DamageMins[2]);
        buffer.WriteUInt16((ushort)item.DamageMins[3]);
        buffer.WriteUInt16((ushort)item.DamageMins[4]);
        buffer.WriteUInt16((ushort)item.DamageMaxs[0]);
        buffer.WriteUInt16((ushort)item.DamageMaxs[1]);
        buffer.WriteUInt16((ushort)item.DamageMaxs[2]);
        buffer.WriteUInt16((ushort)item.DamageMaxs[3]);
        buffer.WriteUInt16((ushort)item.DamageMaxs[4]);
        buffer.WriteInt16((short)item.Armor);
        buffer.WriteInt16((short)item.HolyResistance);
        buffer.WriteInt16((short)item.FireResistance);
        buffer.WriteInt16((short)item.NatureResistance);
        buffer.WriteInt16((short)item.FrostResistance);
        buffer.WriteInt16((short)item.ShadowResistance);
        buffer.WriteInt16((short)item.ArcaneResistance);
        buffer.WriteUInt16((ushort)item.ScalingStatDistribution);
        if (ModernVersion.IsWotLKClassicOrLater)
        {
            // V3_4_3 ItemSparse format. Reference: WPP V3_4_0_45166 HotfixHandler.cs:4087-4113,
            // HermesProxy-WOTLK GameData.cs:2549-2581.
            for (int i = 0; i < 10; i++)
                buffer.WriteInt16((short)StatValues[i]);     // StatModifierBonusAmount[10]
            buffer.WriteUInt8(254);                          // ExpansionID
            buffer.WriteUInt8(0);                            // ArtifactID
            buffer.WriteUInt8(0);                            // SpellWeight
            buffer.WriteUInt8(0);                            // SpellWeightCategory
            buffer.WriteUInt8((byte)item.ItemSocketColors[0]); // SocketType[0]
            buffer.WriteUInt8((byte)item.ItemSocketColors[1]);
            buffer.WriteUInt8((byte)item.ItemSocketColors[2]);
            buffer.WriteUInt8((byte)item.SheathType);
            buffer.WriteUInt8((byte)item.Material);
            buffer.WriteUInt8((byte)item.PageMaterial);
            buffer.WriteUInt8((byte)item.Language);
            buffer.WriteUInt8((byte)item.Bonding);
            buffer.WriteUInt8((byte)item.DamageTypes[0]);
            for (int i = 0; i < 10; i++)
                buffer.WriteInt8((sbyte)item.StatTypes[i]);  // StatModifierBonusStat[10]
            buffer.WriteUInt8((byte)item.ContainerSlots);
            buffer.WriteUInt8((byte)item.RequiredRepValue);  // RequiredPVPMedal
            buffer.WriteUInt8((byte)item.RequiredCityRank);  // RequiredPVPRank
            // No RequiredHonorRank in V3_4_3 — the 341 layout removed the trailing
            // MinReputation byte (which V3_4_3 relocated to a 4-byte field above).
            buffer.WriteInt8((sbyte)item.InventoryType);     // sbyte in V3_4_3
            buffer.WriteInt8((sbyte)item.Quality);           // OverallQualityID (sbyte)
            buffer.WriteUInt8((byte)item.AmmoType);
            buffer.WriteInt8((sbyte)item.RequiredLevel);
        }
        else
        {
            // V1_14 / V2_5 layout — original upstream format. Do not alter without
            // a per-build WPP cross-check for the affected client.
            buffer.WriteUInt8(254);
            buffer.WriteUInt8(0);
            buffer.WriteUInt8(0);
            buffer.WriteUInt8(0);
            buffer.WriteUInt8((byte)item.ItemSocketColors[0]);
            buffer.WriteUInt8((byte)item.ItemSocketColors[1]);
            buffer.WriteUInt8((byte)item.ItemSocketColors[2]);
            buffer.WriteUInt8((byte)item.SheathType);
            buffer.WriteUInt8((byte)item.Material);
            buffer.WriteUInt8((byte)item.PageMaterial);
            buffer.WriteUInt8((byte)item.Language);
            buffer.WriteUInt8((byte)item.Bonding);
            buffer.WriteUInt8((byte)item.DamageTypes[0]);
            buffer.WriteInt8((sbyte)item.StatTypes[0]);
            buffer.WriteInt8((sbyte)item.StatTypes[1]);
            buffer.WriteInt8((sbyte)item.StatTypes[2]);
            buffer.WriteInt8((sbyte)item.StatTypes[3]);
            buffer.WriteInt8((sbyte)item.StatTypes[4]);
            buffer.WriteInt8((sbyte)item.StatTypes[5]);
            buffer.WriteInt8((sbyte)item.StatTypes[6]);
            buffer.WriteInt8((sbyte)item.StatTypes[7]);
            buffer.WriteInt8((sbyte)item.StatTypes[8]);
            buffer.WriteInt8((sbyte)item.StatTypes[9]);
            buffer.WriteUInt8((byte)item.ContainerSlots);
            buffer.WriteUInt8((byte)item.RequiredRepValue);
            buffer.WriteUInt8((byte)item.RequiredCityRank);
            buffer.WriteUInt8((byte)item.RequiredHonorRank);
            buffer.WriteUInt8((byte)item.InventoryType);
            buffer.WriteUInt8((byte)item.Quality);
            buffer.WriteUInt8((byte)item.AmmoType);
            // This layout stores each value in a signed byte, so anything wider has to
            // be clamped rather than wrapped -- a raw cast would turn +520 into +8.
            for (int i = 0; i < 10; i++)
                buffer.WriteInt8((sbyte)Math.Clamp(StatValues[i], sbyte.MinValue, sbyte.MaxValue));
            buffer.WriteInt8((sbyte)item.RequiredLevel);
        }
    }

    public static void WriteItemSparseHotfix(ItemSparseRecord row, Framework.IO.ByteBuffer buffer)
    {
        var startSize = buffer.GetSize();
        // Only the pre-3.4.3 layout below consumes this; the V3_4_3 branch writes
        // row.StatValue directly as Int16. Now that the store is short[], the clamp is
        // load-bearing: a WotLK-era stat genuinely does not fit the older Int8 field.
        Span<int> StatValues = stackalloc int[10];
        for (int i = 0; i < 10; i++)
            StatValues[i] = Math.Clamp(row.StatValue[i], sbyte.MinValue, sbyte.MaxValue);

        buffer.WriteInt64(row.AllowableRace);
        buffer.WriteCString(row.Description);
        buffer.WriteCString(row.Name4);
        buffer.WriteCString(row.Name3);
        buffer.WriteCString(row.Name2);
        buffer.WriteCString(row.Name1);
        buffer.WriteFloat(row.DmgVariance);
        buffer.WriteUInt32(row.DurationInInventory);
        buffer.WriteFloat(row.QualityModifier);
        buffer.WriteUInt32(row.BagFamily);
        if (ModernVersion.IsWotLKClassicOrLater)
        {
            // V3_4_3 (ItemSparseHandler341): split into StartQuestID (Int32) + ItemRange (Single).
            // Older V1_14/V2_5 layout has a single combined RangeMod here AND a UInt16
            // StartQuestId near ItemSet. V3_4_3 promotes StartQuestId to a 4-byte field
            // and drops the UInt16 from the later block (handled below).
            buffer.WriteInt32((int)row.StartQuestId);       // StartQuestID
            buffer.WriteFloat(row.RangeMod);                // ItemRange
        }
        else
        {
            buffer.WriteFloat(row.RangeMod);
        }
        buffer.WriteFloat(row.StatPercentageOfSocket[0]);
        buffer.WriteFloat(row.StatPercentageOfSocket[1]);
        buffer.WriteFloat(row.StatPercentageOfSocket[2]);
        buffer.WriteFloat(row.StatPercentageOfSocket[3]);
        buffer.WriteFloat(row.StatPercentageOfSocket[4]);
        buffer.WriteFloat(row.StatPercentageOfSocket[5]);
        buffer.WriteFloat(row.StatPercentageOfSocket[6]);
        buffer.WriteFloat(row.StatPercentageOfSocket[7]);
        buffer.WriteFloat(row.StatPercentageOfSocket[8]);
        buffer.WriteFloat(row.StatPercentageOfSocket[9]);
        buffer.WriteInt32(row.StatPercentEditor[0]);
        buffer.WriteInt32(row.StatPercentEditor[1]);
        buffer.WriteInt32(row.StatPercentEditor[2]);
        buffer.WriteInt32(row.StatPercentEditor[3]);
        buffer.WriteInt32(row.StatPercentEditor[4]);
        buffer.WriteInt32(row.StatPercentEditor[5]);
        buffer.WriteInt32(row.StatPercentEditor[6]);
        buffer.WriteInt32(row.StatPercentEditor[7]);
        buffer.WriteInt32(row.StatPercentEditor[8]);
        buffer.WriteInt32(row.StatPercentEditor[9]);
        buffer.WriteInt32(row.Stackable);
        buffer.WriteInt32(row.MaxCount);
        if (ModernVersion.IsWotLKClassicOrLater)
        {
            // V3_4_3 (ItemSparseHandler341): MinReputation Int32 between MaxCount
            // and RequiredAbility. The trailing MinReputation byte is dropped.
            buffer.WriteInt32(0);                           // MinReputation
        }
        buffer.WriteUInt32(row.RequiredAbility);
        buffer.WriteUInt32(row.SellPrice);
        buffer.WriteUInt32(row.BuyPrice);
        buffer.WriteUInt32(row.VendorStackCount);
        buffer.WriteFloat(row.PriceVariance);
        buffer.WriteFloat(row.PriceRandomValue);
        buffer.WriteUInt32(row.Flags[0]);
        buffer.WriteUInt32(row.Flags[1]);
        buffer.WriteUInt32(row.Flags[2]);
        buffer.WriteUInt32(row.Flags[3]);
        buffer.WriteInt32(row.OppositeFactionItemId);
        if (ModernVersion.IsWotLKClassicOrLater)
        {
            // V3_4_3 (ItemSparseHandler341): three Int32 fields between FactionRelated
            // and MaxDurability.
            buffer.WriteInt32(0);                           // ModifiedCraftingReagentItemID
            buffer.WriteInt32(0);                           // ContentTuningID
            buffer.WriteInt32(0);                           // PlayerLevelToItemLevelCurveID
        }
        buffer.WriteUInt32(row.MaxDurability);
        buffer.WriteUInt16(row.ItemNameDescriptionId);
        buffer.WriteUInt16(row.RequiredTransmogHoliday);
        buffer.WriteUInt16(row.RequiredHoliday);
        buffer.WriteUInt16(row.LimitCategory);
        buffer.WriteUInt16(row.GemProperties);
        buffer.WriteUInt16(row.SocketMatchEnchantmentId);
        buffer.WriteUInt16(row.TotemCategoryId);
        buffer.WriteUInt16(row.InstanceBound);
        buffer.WriteUInt16(row.ZoneBound[0]);
        buffer.WriteUInt16(row.ZoneBound[1]);
        buffer.WriteUInt16(row.ItemSet);
        buffer.WriteUInt16(row.LockId);
        if (!ModernVersion.IsWotLKClassicOrLater)
        {
            // V1_14/V2_5: StartQuestId UInt16 sits here. V3_4_3 promoted this to a
            // 4-byte StartQuestID Int32 written earlier (after BagFamily), so the
            // UInt16 slot here disappears.
            buffer.WriteUInt16(row.StartQuestId);
        }
        buffer.WriteUInt16(row.PageText);
        buffer.WriteUInt16(row.Delay);
        buffer.WriteUInt16(row.RequiredReputationId);
        buffer.WriteUInt16(row.RequiredSkillRank);
        buffer.WriteUInt16(row.RequiredSkill);
        buffer.WriteUInt16(row.ItemLevel);
        buffer.WriteInt16(row.AllowableClass);
        buffer.WriteUInt16(row.ItemRandomSuffixGroupId);
        buffer.WriteUInt16(row.RandomProperty);
        buffer.WriteUInt16(row.MinDamage[0]);
        buffer.WriteUInt16(row.MinDamage[1]);
        buffer.WriteUInt16(row.MinDamage[2]);
        buffer.WriteUInt16(row.MinDamage[3]);
        buffer.WriteUInt16(row.MinDamage[4]);
        buffer.WriteUInt16(row.MaxDamage[0]);
        buffer.WriteUInt16(row.MaxDamage[1]);
        buffer.WriteUInt16(row.MaxDamage[2]);
        buffer.WriteUInt16(row.MaxDamage[3]);
        buffer.WriteUInt16(row.MaxDamage[4]);
        buffer.WriteInt16(row.Resistances[0]);
        buffer.WriteInt16(row.Resistances[1]);
        buffer.WriteInt16(row.Resistances[2]);
        buffer.WriteInt16(row.Resistances[3]);
        buffer.WriteInt16(row.Resistances[4]);
        buffer.WriteInt16(row.Resistances[5]);
        buffer.WriteInt16(row.Resistances[6]);
        buffer.WriteUInt16(row.ScalingStatDistributionId);
        GameDataLogMessages.ItemSparseHotfixPreScaling(_melServer, _sourceFile, _netDirNone,
            row.Id, buffer.GetSize() - startSize, ModernVersion.Build);
        if (ModernVersion.IsWotLKClassicOrLater)
        {
            GameDataLogMessages.ItemSparseHotfixV343Path(_melServer, _sourceFile, _netDirNone, row.Id);
            // V3_4_3 ItemSparse format. Reference: WPP V3_4_0_45166 HotfixHandler.cs:4087-4113.
            for (int i = 0; i < 10; i++)
                buffer.WriteInt16((short)row.StatValue[i]);  // StatModifierBonusAmount[10]
            buffer.WriteUInt8(row.ExpansionId);
            buffer.WriteUInt8(row.ArtifactId);
            buffer.WriteUInt8(row.SpellWeight);
            buffer.WriteUInt8(row.SpellWeightCategory);
            buffer.WriteUInt8(row.SocketType[0]);
            buffer.WriteUInt8(row.SocketType[1]);
            buffer.WriteUInt8(row.SocketType[2]);
            buffer.WriteUInt8(row.SheatheType);
            buffer.WriteUInt8(row.Material);
            buffer.WriteUInt8(row.PageMaterial);
            buffer.WriteUInt8(row.PageLanguage);
            buffer.WriteUInt8(row.Bonding);
            buffer.WriteUInt8(row.DamageType);
            for (int i = 0; i < 10; i++)
                buffer.WriteInt8(row.StatType[i]);           // StatModifierBonusStat[10]
            buffer.WriteUInt8(row.ContainerSlots);
            buffer.WriteUInt8(row.RequiredReputationRank);   // RequiredPVPMedal
            buffer.WriteUInt8(row.RequiredCityRank);         // RequiredPVPRank
            // No RequiredHonorRank for V3_4_3 — 341 layout drops the trailing
            // MinReputation byte; MinReputation moved up to a 4-byte field above.
            buffer.WriteInt8((sbyte)row.InventoryType);      // InventoryType (sbyte in V3_4_3)
            buffer.WriteInt8((sbyte)row.OverallQualityId);   // OverallQualityID (sbyte)
            buffer.WriteUInt8(row.AmmoType);                 // AmmunitionType
            buffer.WriteInt8(row.RequiredLevel);
        }
        else
        {
            // V1_14 / V2_5 layout — preserve original upstream byte sequence.
            buffer.WriteUInt8(row.ExpansionId);
            buffer.WriteUInt8(row.ArtifactId);
            buffer.WriteUInt8(row.SpellWeight);
            buffer.WriteUInt8(row.SpellWeightCategory);
            buffer.WriteUInt8(row.SocketType[0]);
            buffer.WriteUInt8(row.SocketType[1]);
            buffer.WriteUInt8(row.SocketType[2]);
            buffer.WriteUInt8(row.SheatheType);
            buffer.WriteUInt8(row.Material);
            buffer.WriteUInt8(row.PageMaterial);
            buffer.WriteUInt8(row.PageLanguage);
            buffer.WriteUInt8(row.Bonding);
            buffer.WriteUInt8(row.DamageType);
            buffer.WriteInt8(row.StatType[0]);
            buffer.WriteInt8(row.StatType[1]);
            buffer.WriteInt8(row.StatType[2]);
            buffer.WriteInt8(row.StatType[3]);
            buffer.WriteInt8(row.StatType[4]);
            buffer.WriteInt8(row.StatType[5]);
            buffer.WriteInt8(row.StatType[6]);
            buffer.WriteInt8(row.StatType[7]);
            buffer.WriteInt8(row.StatType[8]);
            buffer.WriteInt8(row.StatType[9]);
            buffer.WriteUInt8(row.ContainerSlots);
            buffer.WriteUInt8(row.RequiredReputationRank);
            buffer.WriteUInt8(row.RequiredCityRank);
            buffer.WriteUInt8(row.RequiredHonorRank);
            buffer.WriteUInt8(row.InventoryType);
            buffer.WriteUInt8(row.OverallQualityId);
            buffer.WriteUInt8(row.AmmoType);
            buffer.WriteInt8((sbyte)StatValues[0]);
            buffer.WriteInt8((sbyte)StatValues[1]);
            buffer.WriteInt8((sbyte)StatValues[2]);
            buffer.WriteInt8((sbyte)StatValues[3]);
            buffer.WriteInt8((sbyte)StatValues[4]);
            buffer.WriteInt8((sbyte)StatValues[5]);
            buffer.WriteInt8((sbyte)StatValues[6]);
            buffer.WriteInt8((sbyte)StatValues[7]);
            buffer.WriteInt8((sbyte)StatValues[8]);
            buffer.WriteInt8((sbyte)StatValues[9]);
            buffer.WriteInt8(row.RequiredLevel);
        }
        GameDataLogMessages.ItemSparseHotfixSize(_melServer, _sourceFile, _netDirNone,
            row.Id, buffer.GetSize() - startSize);
    }
    public static void LoadItemHotfixes()
    {
        var path = Path.Combine("CSV", "Hotfix", $"Item{ModernVersion.ExpansionVersion}.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this expansion: the client's own DB2 already carries these
            // rows verbatim, so there is nothing to override. See scripts/compare-hotfix-csv.py.
            return;
        }

        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        uint counter = 0;
        foreach (var row in reader)
        {
            counter++;

            uint id = row[0].Parse<uint>();
            byte ClassID = row[1].Parse<byte>();
            byte SubclassID = row[2].Parse<byte>();
            byte Material = row[3].Parse<byte>();
            sbyte InventoryType = row[4].Parse<sbyte>();
            uint RequiredLevel = row[5].Parse<uint>();
            byte SheatheType = row[6].Parse<byte>();
            ushort RandomSelect = row[7].Parse<ushort>();
            ushort ItemRandomSuffixGroupID = row[8].Parse<ushort>();
            sbyte Sound_override_subclassID = row[9].Parse<sbyte>();
            ushort ScalingStatDistributionID = row[10].Parse<ushort>();
            int IconFileDataID = row[11].Parse<int>();
            byte ItemGroupSoundsID = row[12].Parse<byte>();
            int ContentTuningID = row[13].Parse<int>();
            uint MaxDurability = row[14].Parse<uint>();
            byte AmmunitionType = row[15].Parse<byte>();
            byte DamageType1 = row[16].Parse<byte>();
            byte DamageType2 = row[17].Parse<byte>();
            byte DamageType3 = row[18].Parse<byte>();
            byte DamageType4 = row[19].Parse<byte>();
            byte DamageType5 = row[20].Parse<byte>();
            short Resistances1 = row[21].Parse<short>();
            short Resistances2 = row[22].Parse<short>();
            short Resistances3 = row[23].Parse<short>();
            short Resistances4 = row[24].Parse<short>();
            short Resistances5 = row[25].Parse<short>();
            short Resistances6 = row[26].Parse<short>();
            short Resistances7 = row[27].Parse<short>();
            ushort MinDamage1 = row[28].Parse<ushort>();
            ushort MinDamage2 = row[29].Parse<ushort>();
            ushort MinDamage3 = row[30].Parse<ushort>();
            ushort MinDamage4 = row[31].Parse<ushort>();
            ushort MinDamage5 = row[32].Parse<ushort>();
            ushort MaxDamage1 = row[33].Parse<ushort>();
            ushort MaxDamage2 = row[34].Parse<ushort>();
            ushort MaxDamage3 = row[35].Parse<ushort>();
            ushort MaxDamage4 = row[36].Parse<ushort>();
            ushort MaxDamage5 = row[37].Parse<ushort>();

            HotfixRecord record = new HotfixRecord();
            record.Status = HotfixStatus.Valid;
            record.TableHash = DB2Hash.Item;
            record.HotfixId = HotfixItemBegin + counter;
            record.UniqueId = record.HotfixId;
            record.RecordId = id;
            record.HotfixContent.WriteUInt8(ClassID);
            record.HotfixContent.WriteUInt8(SubclassID);
            record.HotfixContent.WriteUInt8(Material);
            record.HotfixContent.WriteInt8(InventoryType);
            record.HotfixContent.WriteUInt32(RequiredLevel);
            record.HotfixContent.WriteUInt8(SheatheType);
            record.HotfixContent.WriteUInt16(RandomSelect);
            record.HotfixContent.WriteUInt16(ItemRandomSuffixGroupID);
            record.HotfixContent.WriteInt8(Sound_override_subclassID);
            record.HotfixContent.WriteUInt16(ScalingStatDistributionID);
            record.HotfixContent.WriteInt32(IconFileDataID);
            record.HotfixContent.WriteUInt8(ItemGroupSoundsID);
            record.HotfixContent.WriteInt32(ContentTuningID);
            record.HotfixContent.WriteUInt32(MaxDurability);
            record.HotfixContent.WriteUInt8(AmmunitionType);
            record.HotfixContent.WriteUInt8(DamageType1);
            record.HotfixContent.WriteUInt8(DamageType2);
            record.HotfixContent.WriteUInt8(DamageType3);
            record.HotfixContent.WriteUInt8(DamageType4);
            record.HotfixContent.WriteUInt8(DamageType5);
            record.HotfixContent.WriteInt16(Resistances1);
            record.HotfixContent.WriteInt16(Resistances2);
            record.HotfixContent.WriteInt16(Resistances3);
            record.HotfixContent.WriteInt16(Resistances4);
            record.HotfixContent.WriteInt16(Resistances5);
            record.HotfixContent.WriteInt16(Resistances6);
            record.HotfixContent.WriteInt16(Resistances7);
            record.HotfixContent.WriteUInt16(MinDamage1);
            record.HotfixContent.WriteUInt16(MinDamage2);
            record.HotfixContent.WriteUInt16(MinDamage3);
            record.HotfixContent.WriteUInt16(MinDamage4);
            record.HotfixContent.WriteUInt16(MinDamage5);
            record.HotfixContent.WriteUInt16(MaxDamage1);
            record.HotfixContent.WriteUInt16(MaxDamage2);
            record.HotfixContent.WriteUInt16(MaxDamage3);
            record.HotfixContent.WriteUInt16(MaxDamage4);
            record.HotfixContent.WriteUInt16(MaxDamage5);
            Hotfixes[record.HotfixId] = record;
        }
    }

    public static void WriteItemHotfix(ItemTemplate item, Framework.IO.ByteBuffer buffer)
    {
        int fileDataId = (int)GetItemIconFileDataIdByDisplayId(item.DisplayID);

        buffer.WriteUInt8((byte)item.Class);
        buffer.WriteUInt8((byte)item.SubClass);
        buffer.WriteUInt8((byte)item.Material);
        buffer.WriteInt8((sbyte)item.InventoryType);
        buffer.WriteInt32((int)item.RequiredLevel);
        buffer.WriteUInt8((byte)item.SheathType);
        buffer.WriteUInt16((ushort)item.RandomProperty);
        buffer.WriteUInt16((ushort)item.RandomSuffix);
        buffer.WriteInt8(-1);
        buffer.WriteUInt16(0);
        buffer.WriteInt32(fileDataId);
        buffer.WriteUInt8(0);
        buffer.WriteInt32(0);
        buffer.WriteUInt32(item.MaxDurability);
        buffer.WriteUInt8((byte)item.AmmoType);
        buffer.WriteUInt8((byte)item.DamageTypes[0]);
        buffer.WriteUInt8((byte)item.DamageTypes[1]);
        buffer.WriteUInt8((byte)item.DamageTypes[2]);
        buffer.WriteUInt8((byte)item.DamageTypes[3]);
        buffer.WriteUInt8((byte)item.DamageTypes[4]);
        buffer.WriteInt16((short)item.Armor);
        buffer.WriteInt16((short)item.HolyResistance);
        buffer.WriteInt16((short)item.FireResistance);
        buffer.WriteInt16((short)item.NatureResistance);
        buffer.WriteInt16((short)item.FrostResistance);
        buffer.WriteInt16((short)item.ShadowResistance);
        buffer.WriteInt16((short)item.ArcaneResistance);
        buffer.WriteUInt16((ushort)item.DamageMins[0]);
        buffer.WriteUInt16((ushort)item.DamageMins[1]);
        buffer.WriteUInt16((ushort)item.DamageMins[2]);
        buffer.WriteUInt16((ushort)item.DamageMins[3]);
        buffer.WriteUInt16((ushort)item.DamageMins[4]);
        buffer.WriteUInt16((ushort)item.DamageMaxs[0]);
        buffer.WriteUInt16((ushort)item.DamageMaxs[1]);
        buffer.WriteUInt16((ushort)item.DamageMaxs[2]);
        buffer.WriteUInt16((ushort)item.DamageMaxs[3]);
        buffer.WriteUInt16((ushort)item.DamageMaxs[4]);
    }

    public static void WriteItemHotfix(ItemRecord row, Framework.IO.ByteBuffer buffer)
    {
        buffer.WriteUInt8(row.ClassId);
        buffer.WriteUInt8(row.SubclassId);
        buffer.WriteUInt8(row.Material);
        buffer.WriteInt8(row.InventoryType);
        buffer.WriteInt32(row.RequiredLevel);
        buffer.WriteUInt8(row.SheatheType);
        buffer.WriteUInt16(row.RandomProperty);
        buffer.WriteUInt16(row.ItemRandomSuffixGroupId);
        buffer.WriteInt8(row.SoundOverrideSubclassId);
        buffer.WriteUInt16(row.ScalingStatDistributionId);
        buffer.WriteInt32(row.IconFileDataId);
        buffer.WriteUInt8(row.ItemGroupSoundsId);
        buffer.WriteInt32(row.ContentTuningId);
        buffer.WriteUInt32(row.MaxDurability);
        buffer.WriteUInt8(row.AmmoType);
        buffer.WriteUInt8(row.DamageType[0]);
        buffer.WriteUInt8(row.DamageType[1]);
        buffer.WriteUInt8(row.DamageType[2]);
        buffer.WriteUInt8(row.DamageType[3]);
        buffer.WriteUInt8(row.DamageType[4]);
        buffer.WriteInt16(row.Resistances[0]);
        buffer.WriteInt16(row.Resistances[1]);
        buffer.WriteInt16(row.Resistances[2]);
        buffer.WriteInt16(row.Resistances[3]);
        buffer.WriteInt16(row.Resistances[4]);
        buffer.WriteInt16(row.Resistances[5]);
        buffer.WriteInt16(row.Resistances[6]);
        buffer.WriteUInt16(row.MinDamage[0]);
        buffer.WriteUInt16(row.MinDamage[1]);
        buffer.WriteUInt16(row.MinDamage[2]);
        buffer.WriteUInt16(row.MinDamage[3]);
        buffer.WriteUInt16(row.MinDamage[4]);
        buffer.WriteUInt16(row.MaxDamage[0]);
        buffer.WriteUInt16(row.MaxDamage[1]);
        buffer.WriteUInt16(row.MaxDamage[2]);
        buffer.WriteUInt16(row.MaxDamage[3]);
        buffer.WriteUInt16(row.MaxDamage[4]);
    }

    public static void WriteItemAppearanceHotfix(ItemAppearance appearance, Framework.IO.ByteBuffer buffer)
    {
        buffer.WriteUInt8(appearance.DisplayType);
        buffer.WriteInt32(appearance.ItemDisplayInfoID);
        buffer.WriteInt32(appearance.DefaultIconFileDataID);
        buffer.WriteInt32(appearance.UiOrder);
    }

    public static void WriteItemModifiedAppearanceHotfix(ItemModifiedAppearance modAppearance, Framework.IO.ByteBuffer buffer)
    {
        buffer.WriteInt32(modAppearance.Id);
        buffer.WriteInt32(modAppearance.ItemID);
        buffer.WriteInt32(modAppearance.ItemAppearanceModifierID);
        buffer.WriteInt32(modAppearance.ItemAppearanceID);
        buffer.WriteInt32(modAppearance.OrderIndex);
        if (ModernVersion.IsWotLKClassicOrLater)
        {
            // V3_4_3: TransmogSourceTypeEnum is sbyte (1 byte), per WPP
            // V3_4_0_45166/HotfixHandler.cs:3725. Sending Int32 (4 bytes) like the
            // V1_14/V2_5 path adds 3 trailing bytes which the V3_4_3 client rejects
            // as "incorrect structure" — and silently fails to register the appearance.
            buffer.WriteInt8((sbyte)modAppearance.TransmogSourceTypeEnum);
        }
        else
        {
            buffer.WriteInt32(modAppearance.TransmogSourceTypeEnum);
        }
    }

    public static void WriteItemEffectHotfix(ItemEffect effect, Framework.IO.ByteBuffer buffer)
    {
        buffer.WriteUInt8(effect.LegacySlotIndex);
        buffer.WriteInt8(effect.TriggerType);
        buffer.WriteInt16(effect.Charges);
        buffer.WriteInt32(effect.CoolDownMSec);
        buffer.WriteInt32(effect.CategoryCoolDownMSec);
        buffer.WriteUInt16(effect.SpellCategoryID);
        buffer.WriteInt32(effect.SpellID);
        buffer.WriteUInt16(effect.ChrSpecializationID);
        buffer.WriteInt32(effect.ParentItemID);
    }

    public static List<HotfixRecord> FindHotfixesByRecordIdAndTable(uint id, DB2Hash table, uint startId = 0)
    {
        // Enumerate the dictionary itself. ConcurrentDictionary.Values takes every lock and copies
        // the whole store (tens of thousands of records) into a new list before anything is
        // filtered, and the item-query path runs this twice per hotfix. The enumerator walks the
        // same buckets in the same order without locking or copying; UpdateHotfix depends on that
        // order, since it keeps the last match and invalidates the rest.
        var found = new List<HotfixRecord>();
        foreach (var (_, hotfix) in Hotfixes)
        {
            if (hotfix.HotfixId >= startId && hotfix.TableHash == table && hotfix.RecordId == id)
                found.Add(hotfix);
        }
        return found;
    }

    public static void UpdateHotfix(object obj, bool remove = false)
    {
        void DoStuff(uint recordId, DB2Hash table, Action<ByteBuffer>? writer)
        {
            List<HotfixRecord> oldRecords = FindHotfixesByRecordIdAndTable(recordId, table, HotfixItemBegin);
            if (oldRecords.Count == 0)
            {
                // We have a new entry
                HotfixRecord record = new HotfixRecord();
                record.Status = remove ? HotfixStatus.RecordRemoved : HotfixStatus.Valid;
                record.TableHash = table;
                record.HotfixId = GetFirstFreeId(Hotfixes, ref _hotfixesCursor, HotfixItemBegin);
                record.UniqueId = record.HotfixId;
                record.RecordId = recordId;
                writer?.Invoke(record.HotfixContent);
                Hotfixes[record.HotfixId] = record;
            }
            else
            {
                IEnumerable<HotfixRecord> oldRecordsToBeInvalided = oldRecords.SkipLast(1);
                foreach (var record in oldRecordsToBeInvalided) // TODO maybe just delete these?
                {
                    record.Status = HotfixStatus.Invalid;
                    record.HotfixContent = new();
                    Log.Print(LogType.Storage, $"Got duplicate record for record {record.RecordId} in {record.TableHash}");
                }

                // Written in full before it replaces the old content: another session's client
                // may be sent this record at the same moment, and must not get it half written.
                HotfixRecord recordToOverwrite = oldRecords.Last();
                ByteBuffer content = new();
                writer?.Invoke(content);
                recordToOverwrite.HotfixContent = content;
                recordToOverwrite.Status = remove ? HotfixStatus.RecordRemoved : HotfixStatus.Valid;
                Hotfixes[recordToOverwrite.HotfixId] = recordToOverwrite;
            }
        }

        if (obj is ItemRecord item)
        {
            DoStuff((uint)item.Id, DB2Hash.Item, remove ? null : (hotfixContentTargetBuffer) => WriteItemHotfix(item, hotfixContentTargetBuffer));
        }
        if (obj is ItemSparseRecord itemSparse)
        {
            DoStuff((uint)itemSparse.Id, DB2Hash.ItemSparse, remove ? null : (hotfixContentTargetBuffer) => WriteItemSparseHotfix(itemSparse, hotfixContentTargetBuffer));
        }
        if (obj is ItemEffect effect)
        {
            DoStuff((uint)effect.Id, DB2Hash.ItemEffect, remove ? null : (hotfixContentTargetBuffer) => WriteItemEffectHotfix(effect, hotfixContentTargetBuffer));
        }
        if (obj is ItemAppearance appearance)
        {
            DoStuff((uint)appearance.Id, DB2Hash.ItemAppearance, remove ? null : (hotfixContentTargetBuffer) => WriteItemAppearanceHotfix(appearance, hotfixContentTargetBuffer));
        }
        if (obj is ItemModifiedAppearance modAppearance)
        {
            DoStuff((uint)modAppearance.Id, DB2Hash.ItemModifiedAppearance, remove ? null : (hotfixContentTargetBuffer) => WriteItemModifiedAppearanceHotfix(modAppearance, hotfixContentTargetBuffer));
        }
    }

    /// <summary>
    /// Brings the item record stores up to date with what the server said about an item, and
    /// returns what a client should have been sent for it: every record made for the item so far,
    /// by this query or an earlier one of any session. Null when the item never needed one.
    /// </summary>
    public static ItemRecordDelivery? UpdateItemRecords(ItemTemplate item)
    {
        // Held across the generators and the delivery: a session whose query finds the stores up
        // to date must find the records the query that brought them up to date made (issue #535).
        using var held = ItemRecordLock.EnterScope();

        List<ItemRecordMessage>? made = null;
        AddMade(ref made, GenerateItemUpdateIfNeeded(item), withDbReply: false);

        // The V3_4_3 ItemSparse layout has been brought into alignment with
        // WPP's ItemSparseHandler341 expectations (StartQuestID/ItemRange split,
        // MinReputation Int32, three new Int32 fields between FactionRelated and
        // MaxDurability, no trailing MinReputation byte, removed duplicate
        // StartQuestId UInt16). The HotFixMessage path is safe to send again.
        AddMade(ref made, GenerateItemSparseUpdateIfNeeded(item), withDbReply: true);

        // Mirror the ItemSparse path: a paired DBReply is needed for the modern client
        // to actually apply the corrected ItemEffect record in the running session.
        // Without this, SoM 1.14.1+ renumbered on-use spells (e.g. Diamond Flask) stay
        // bound to their modern spell id even after the hotfix is sent.
        for (byte slot = 0; slot < 5; slot++)
            AddMade(ref made, GenerateItemEffectUpdateIfNeeded(item, slot), withDbReply: true);

        if (ItemCanHaveModel(item))
        {
            AddMade(ref made, GenerateItemAppearanceUpdateIfNeeded(item), withDbReply: false);
            AddMade(ref made, GenerateItemModifiedAppearanceUpdateIfNeeded(item), withDbReply: false);
        }

        ItemRecordDeliveries.TryGetValue(item.Entry, out var delivery);
        if (made == null)
            return delivery;

        // A record made again replaces its earlier message. The new ones go last, in the order
        // they were made, so an appearance still comes before the modified appearance naming it.
        var messages = new List<ItemRecordMessage>();
        if (delivery != null)
        {
            foreach (var earlier in delivery.Messages)
            {
                bool remade = false;
                foreach (var now in made)
                    remade |= now.Records[0].TableHash == earlier.Records[0].TableHash &&
                              now.Records[0].RecordId == earlier.Records[0].RecordId;
                if (!remade)
                    messages.Add(earlier);
            }
        }
        messages.AddRange(made);

        delivery = new ItemRecordDelivery([.. messages]);
        ItemRecordDeliveries[item.Entry] = delivery;
        return delivery;
    }

    private static void AddMade(ref List<ItemRecordMessage>? made, Server.Packets.HotFixMessage? reply, bool withDbReply)
    {
        if (reply != null && reply.Hotfixes.Count != 0)
            (made ??= []).Add(new ItemRecordMessage([.. reply.Hotfixes], withDbReply));
    }

    public static Server.Packets.HotFixMessage? GenerateItemUpdateIfNeeded(ItemTemplate item)
    {
        // The check, the record and its hotfix id are one step for every session (issue #355).
        using var held = ItemRecordLock.EnterScope();

        // Skip proactive Item hotfix when our DisplayID -> FileDataID lookup fails.
        // The hotfix would set IconFileDataID=0 and OVERRIDE the client's baked-in
        // (correct) value — observed for item 38607 (Battle-worn Sword): TC's
        // DisplayID 50887 doesn't exist in V3_4_3 ItemDisplayInfo (0 rows on wago);
        // the V3_4_3 client has Item.IconFileDataID=135410 baked in and uses it
        // directly for the inventory icon, bypassing DisplayID. Sending our broken
        // hotfix replaces 135410 with 0 -> red "?" icon. If the client ever needs
        // Item table data we don't have baked in, it requests via CMSG_DB_QUERY_BULK
        // and HotfixHandler.HandleDbQueryBulk answers — that path is unaffected.
        if (GetItemIconFileDataIdByDisplayId(item.DisplayID) == 0)
        {
            Log.Print(LogType.Storage,
                $"Item #{item.Entry} (DisplayID {item.DisplayID}): no FileDataID mapping — " +
                "skipping Item hotfix to preserve V3_4_3 client's baked-in IconFileDataID.");
            return null;
        }

        if (ModernVersion.ExpansionVersion >= 3 && Heirlooms.Contains((int)item.Entry))
        {
            Log.Print(LogType.Storage,
                $"[HeirloomHotfixSkip] item={item.Entry} skipping Item hotfix (heirloom — let baked V3_4_3 DB2 render scaling).");
            return null;
        }

        if (ItemRecordsStore.TryGetValue(item.Entry, out var row))
        {
            int iconFileDataId = (int)GetItemIconFileDataIdByDisplayId(item.DisplayID);
            var r = row;

            // Excluded on purpose, same reasoning as GenerateItemSparseUpdateIfNeeded:
            // MinDamage / MaxDamage truncate a float through a (ushort) cast, and Resistances[0]
            // (Armor) was disabled by the original port for a reason that was never recorded.
            bool Diff(bool log)
            {
                bool d = false;
                d |= Cmp(log, "ClassId", r.ClassId, (byte)item.Class);
                d |= Cmp(log, "SubclassId", r.SubclassId, (byte)item.SubClass);
                d |= Cmp(log, "Material", r.Material, (byte)item.Material);
                d |= Cmp(log, "InventoryType", r.InventoryType, (sbyte)item.InventoryType);
                d |= Cmp(log, "RequiredLevel", r.RequiredLevel, (int)item.RequiredLevel);
                d |= Cmp(log, "SheatheType", r.SheatheType, (byte)item.SheathType);
                d |= Cmp(log, "RandomProperty", r.RandomProperty, (ushort)item.RandomProperty);
                d |= Cmp(log, "ItemRandomSuffixGroupId", r.ItemRandomSuffixGroupId, (ushort)item.RandomSuffix);
                // A zero lookup would overwrite the client's baked-in icon with 0; the guard is
                // belt-and-braces since the method already returned early on that case.
                d |= CmpGuarded(log, "IconFileDataId", r.IconFileDataId, iconFileDataId, iconFileDataId != 0);
                d |= Cmp(log, "MaxDurability", r.MaxDurability, item.MaxDurability);
                d |= Cmp(log, "AmmoType", r.AmmoType, (byte)item.AmmoType);
                for (int i = 0; i < 5; i++)
                    d |= Cmp(log, "DamageType", i, r.DamageType[i], (byte)item.DamageTypes[i]);
                d |= Cmp(log, "Resistances", 1, r.Resistances[1], (short)item.HolyResistance);
                d |= Cmp(log, "Resistances", 2, r.Resistances[2], (short)item.FireResistance);
                d |= Cmp(log, "Resistances", 3, r.Resistances[3], (short)item.NatureResistance);
                d |= Cmp(log, "Resistances", 4, r.Resistances[4], (short)item.FrostResistance);
                d |= Cmp(log, "Resistances", 5, r.Resistances[5], (short)item.ShadowResistance);
                d |= Cmp(log, "Resistances", 6, r.Resistances[6], (short)item.ArcaneResistance);
                return d;
            }

            if (Diff(false))
            {
                Log.Print(LogType.Storage, $"Item #{item.Entry} needs to be updated.");
                if (Log.IsEnabled(LogType.Storage))
                    Diff(true);

                // something is different so update current data
                UpdateItemRecord(row, item);
                UpdateHotfix(row);
                return GenerateHotFixMessage(row);
            }
        }
        else
        {
            // item is missing so add new record
            //Log.Print(LogType.Storage, $"Item #{item.Entry} needs to be created.");
            row = AddItemRecord(item);
            if (row == null)
                return null;

            UpdateHotfix(row);
            return GenerateHotFixMessage(row);
        }
        return null;
    }

    // Field comparators shared by the Generate*UpdateIfNeeded hotfix paths.
    //
    // The equal path — which is the overwhelming majority, one call per field per item — must not
    // allocate. The IEquatable<T> constraint makes Equals a constrained callvirt the JIT resolves
    // to the struct's own implementation, so nothing boxes; the field name is a literal, and the
    // interpolated message is only built once the values are known to differ.

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Cmp<T>(bool log, string field, T mine, T theirs) where T : IEquatable<T>
    {
        if (mine.Equals(theirs))
            return false;

        if (log)
            Log.Print(LogType.Storage, $"{field} {mine} vs {theirs}");
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Cmp<T>(bool log, string field, int index, T mine, T theirs) where T : IEquatable<T>
    {
        if (mine.Equals(theirs))
            return false;

        if (log)
            Log.Print(LogType.Storage, $"{field}[{index}] {mine} vs {theirs}");
        return true;
    }

    /// <summary>
    /// Indexed compare that only counts when <paramref name="guard"/> holds — for paired arrays
    /// where a difference in one is meaningless unless the other carries a value.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CmpGuarded<T>(bool log, string field, int index, T mine, T theirs, bool guard)
        where T : IEquatable<T>
        => guard && Cmp(log, field, index, mine, theirs);

    /// <summary>
    /// Compare that only counts when <paramref name="guard"/> holds — for fields whose difference
    /// is only meaningful under a side condition.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CmpGuarded<T>(bool log, string field, T mine, T theirs, bool guard)
        where T : IEquatable<T>
        => guard && Cmp(log, field, mine, theirs);

    /// <summary>Ordinal string compare; quotes both sides so a trailing-space diff is visible.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CmpStr(bool log, string field, string mine, string theirs)
    {
        if (string.Equals(mine, theirs, StringComparison.Ordinal))
            return false;

        if (log)
            Log.Print(LogType.Storage, $"{field} \"{mine}\" vs \"{theirs}\"");
        return true;
    }

    public static Server.Packets.HotFixMessage? GenerateItemSparseUpdateIfNeeded(ItemTemplate item)
    {
        using var held = ItemRecordLock.EnterScope();

        // Same skip heuristic as GenerateItemUpdateIfNeeded: if the V3_4_3 client has no
        // DisplayID -> FileDataID mapping for this item, it likely has no baked Item DBC
        // entry either. Sending an ItemSparse hotfix for a missing-from-baked-DBC item
        // crashed the V3_4_3.54261 client (Error 132 ACCESS_VIOLATION at 0x0 — observed
        // 2026-05-09 with .additem 45805). Let the client fall back to CMSG_DB_QUERY_BULK
        // for unknown items; HotfixHandler.HandleDbQueryBulk answers from server-authoritative data.
        if (GetItemIconFileDataIdByDisplayId(item.DisplayID) == 0)
        {
            Log.Print(LogType.Storage,
                $"Item #{item.Entry}: skipping ItemSparse hotfix (no V3_4_3 DisplayID mapping; client falls back to CMSG_DB_QUERY_BULK).");
            return null;
        }

        if (ModernVersion.ExpansionVersion >= 3 && Heirlooms.Contains((int)item.Entry))
        {
            Log.Print(LogType.Storage,
                $"[HeirloomHotfixSkip] item={item.Entry} skipping ItemSparse hotfix (heirloom — let baked V3_4_3 DB2 render scaling).");
            return null;
        }

        ItemSparseRecordsStore.TryGetValue(item.Entry, out var row);
        if (row != null)
        {
            var r = row;

            // Fields deliberately left out of the comparison. Re-enabling one means every item
            // that trips it gets a hotfix on every login, so each needs verifying first:
            //   AllowableRace / AllowableClass — legacy sends a 32-bit mask while the V3_4_3
            //       columns are Int64 / Int16, so -1 ("all races/classes") never compares equal.
            //   MinDamage / MaxDamage — ItemTemplate holds floats; the (ushort) cast truncates,
            //       so any item with fractional damage would differ permanently.
            //   Stackable / MaxCount / Flags[0] / Flags[1] / Resistances[0] (Armor) — excluded by
            //       the original port; the reason was never recorded and is not established here.
            //
            // Diff() runs twice on a mismatch: once silently to decide, once to print. The second
            // pass only happens when the Storage sink is on, and the closure is a stack-allocated
            // ref struct because the local function is never converted to a delegate.
            bool Diff(bool log)
            {
                bool d = false;
                d |= CmpStr(log, "Description", r.Description, item.Description);
                d |= CmpStr(log, "Name4", r.Name4, item.Name[3]);
                d |= CmpStr(log, "Name3", r.Name3, item.Name[2]);
                d |= CmpStr(log, "Name2", r.Name2, item.Name[1]);
                d |= CmpStr(log, "Name1", r.Name1, item.Name[0]);
                d |= Cmp(log, "DurationInInventory", r.DurationInInventory, item.Duration);
                d |= Cmp(log, "BagFamily", r.BagFamily, item.BagFamily);
                d |= Cmp(log, "RangeMod", r.RangeMod, item.RangedMod);
                d |= Cmp(log, "RequiredAbility", r.RequiredAbility, item.RequiredSpell);
                d |= Cmp(log, "SellPrice", r.SellPrice, item.SellPrice);
                d |= Cmp(log, "BuyPrice", r.BuyPrice, item.BuyPrice);
                d |= Cmp(log, "MaxDurability", r.MaxDurability, item.MaxDurability);
                d |= Cmp(log, "RequiredHoliday", r.RequiredHoliday, (ushort)item.HolidayID);
                d |= Cmp(log, "LimitCategory", r.LimitCategory, (ushort)item.ItemLimitCategory);
                d |= Cmp(log, "GemProperties", r.GemProperties, (ushort)item.GemProperties);
                d |= Cmp(log, "SocketMatchEnchantmentId", r.SocketMatchEnchantmentId, (ushort)item.SocketBonus);
                d |= Cmp(log, "TotemCategoryId", r.TotemCategoryId, (ushort)item.TotemCategory);
                d |= Cmp(log, "InstanceBound", r.InstanceBound, (ushort)item.MapID);
                d |= Cmp(log, "ZoneBound", 0, r.ZoneBound[0], (ushort)item.AreaID);
                d |= Cmp(log, "ItemSet", r.ItemSet, (ushort)item.ItemSet);
                d |= Cmp(log, "LockId", r.LockId, (ushort)item.LockId);
                d |= Cmp(log, "StartQuestId", r.StartQuestId, (ushort)item.StartQuestId);
                d |= Cmp(log, "PageText", r.PageText, (ushort)item.PageText);
                d |= Cmp(log, "Delay", r.Delay, (ushort)item.Delay);
                d |= Cmp(log, "RequiredReputationId", r.RequiredReputationId, (ushort)item.RequiredRepFaction);
                d |= Cmp(log, "RequiredSkillRank", r.RequiredSkillRank, (ushort)item.RequiredSkillLevel);
                d |= Cmp(log, "RequiredSkill", r.RequiredSkill, (ushort)item.RequiredSkillId);
                d |= Cmp(log, "ItemLevel", r.ItemLevel, (ushort)item.ItemLevel);
                d |= Cmp(log, "ItemRandomSuffixGroupId", r.ItemRandomSuffixGroupId, (ushort)item.RandomSuffix);
                d |= Cmp(log, "RandomProperty", r.RandomProperty, (ushort)item.RandomProperty);
                d |= Cmp(log, "Resistances", 1, r.Resistances[1], (short)item.HolyResistance);
                d |= Cmp(log, "Resistances", 2, r.Resistances[2], (short)item.FireResistance);
                d |= Cmp(log, "Resistances", 3, r.Resistances[3], (short)item.NatureResistance);
                d |= Cmp(log, "Resistances", 4, r.Resistances[4], (short)item.FrostResistance);
                d |= Cmp(log, "Resistances", 5, r.Resistances[5], (short)item.ShadowResistance);
                d |= Cmp(log, "Resistances", 6, r.Resistances[6], (short)item.ArcaneResistance);
                d |= Cmp(log, "ScalingStatDistributionId", r.ScalingStatDistributionId, (ushort)item.ScalingStatDistribution);
                for (int i = 0; i < 3; i++)
                    d |= Cmp(log, "SocketType", i, r.SocketType[i], ModernVersion.ConvertSocketColor((byte)item.ItemSocketColors[i]));
                d |= Cmp(log, "SheatheType", r.SheatheType, (byte)item.SheathType);
                d |= Cmp(log, "Material", r.Material, (byte)item.Material);
                d |= Cmp(log, "PageMaterial", r.PageMaterial, (byte)item.PageMaterial);
                d |= Cmp(log, "PageLanguage", r.PageLanguage, (byte)item.Language);
                d |= Cmp(log, "Bonding", r.Bonding, (byte)item.Bonding);
                d |= Cmp(log, "DamageType", r.DamageType, (byte)item.DamageTypes[0]);
                // A StatType mismatch only counts while at least one side carries a value; a type
                // change on a zero-valued slot is invisible to the client.
                for (int i = 0; i < 10; i++)
                    d |= CmpGuarded(log, "StatType", i, r.StatType[i], (sbyte)item.StatTypes[i],
                                    r.StatValue[i] != 0 || item.StatValues[i] != 0);
                d |= Cmp(log, "ContainerSlots", r.ContainerSlots, (byte)item.ContainerSlots);
                d |= Cmp(log, "RequiredReputationRank", r.RequiredReputationRank, (byte)item.RequiredRepValue);
                d |= Cmp(log, "RequiredCityRank", r.RequiredCityRank, (byte)item.RequiredCityRank);
                d |= Cmp(log, "RequiredHonorRank", r.RequiredHonorRank, (byte)item.RequiredHonorRank);
                d |= Cmp(log, "InventoryType", r.InventoryType, (byte)item.InventoryType);
                d |= Cmp(log, "OverallQualityId", r.OverallQualityId, (byte)item.Quality);
                d |= Cmp(log, "AmmoType", r.AmmoType, (byte)item.AmmoType);
                for (int i = 0; i < 10; i++)
                    d |= Cmp(log, "StatValue", i, r.StatValue[i], (short)item.StatValues[i]);
                d |= Cmp(log, "RequiredLevel", r.RequiredLevel, (sbyte)item.RequiredLevel);
                return d;
            }

            if (Diff(false))
            {
                Log.Print(LogType.Storage, $"ItemSparse #{item.Entry} needs to be updated.");
                if (Log.IsEnabled(LogType.Storage))
                    Diff(true);

                // something is different so update current data
                UpdateItemSparseRecord(row, item);

                // sending db reply for existing itemsparse entry crashes game, so prepare hotfix for next login
                UpdateHotfix(row);
                return null;
            }
        }
        else
        {
            // item is missing so add new record
            //Log.Print(LogType.Storage, $"ItemSparse #{item.Entry} needs to be created.");
            row = AddItemSparseRecord(item);
            if (row == null)
                return null;

            UpdateHotfix(row);
            return GenerateHotFixMessage(row);
        }
        return null;
    }

    public static Server.Packets.HotFixMessage? GenerateItemEffectUpdateIfNeeded(ItemTemplate item, byte slot)
    {
        using var held = ItemRecordLock.EnterScope();

        // Same skip heuristic as GenerateItemUpdateIfNeeded / GenerateItemSparseUpdateIfNeeded:
        // unknown-to-V3_4_3-client items get NO hotfix updates. Sending an ItemEffect for an
        // item with no baked Item DBC entry is part of the .additem 45805 client-crash chain
        // (iter-15 — see GenerateItemSparseUpdateIfNeeded for the full diagnosis).
        if (GetItemIconFileDataIdByDisplayId(item.DisplayID) == 0)
        {
            Log.Print(LogType.Storage,
                $"Item #{item.Entry} slot #{slot}: skipping ItemEffect hotfix (no V3_4_3 DisplayID mapping).");
            return null;
        }

        ItemEffect? effect = GetItemEffectByItemId(item.Entry, slot);
        if (effect != null)
        {
            // compare to spell data
            bool wrongCategory = false;
            bool wrongCooldown = false;
            bool wrongCatCooldown = false;
            if (item.TriggeredSpellIds[slot] > 0)
            {
                ItemSpellsData? data;
                ItemSpellsDataStore.TryGetValue((uint)item.TriggeredSpellIds[slot], out data);
                if (data != null)
                {
                    // category
                    if (effect.SpellCategoryID != item.TriggeredSpellCategories[slot])
                        wrongCategory = data.Category != item.TriggeredSpellCategories[slot];
                    // cooldown
                    if (Math.Abs(effect.CoolDownMSec - item.TriggeredSpellCooldowns[slot]) > 1)
                        wrongCooldown = data.RecoveryTime != item.TriggeredSpellCooldowns[slot];
                    // category cooldown
                    if (Math.Abs(effect.CategoryCoolDownMSec - item.TriggeredSpellCategoryCooldowns[slot]) > 1)
                        wrongCatCooldown = data.CategoryRecoveryTime != item.TriggeredSpellCategoryCooldowns[slot];
                }
            }
            if (effect.TriggerType != item.TriggeredSpellTypes[slot] ||
                effect.Charges != item.TriggeredSpellCharges[slot] ||
                wrongCooldown ||
                wrongCatCooldown ||
                wrongCategory ||
                effect.SpellID != item.TriggeredSpellIds[slot])
            {
                if (item.TriggeredSpellIds[slot] > 0)
                {
                    Log.Print(LogType.Storage, $"ItemEffect for item #{item.Entry} slot #{slot} needs to be updated.");

                    if (effect.TriggerType != item.TriggeredSpellTypes[slot])
                        Log.Print(LogType.Storage, $"TriggerType {effect.TriggerType} vs {item.TriggeredSpellTypes[slot]}");
                    if (effect.Charges != item.TriggeredSpellCharges[slot])
                        Log.Print(LogType.Storage, $"Charges {effect.Charges} vs {item.TriggeredSpellCharges[slot]}");
                    if (wrongCooldown)
                        Log.Print(LogType.Storage, $"CoolDownMSec {effect.CoolDownMSec} vs {item.TriggeredSpellCooldowns[slot]}");
                    if (wrongCatCooldown)
                        Log.Print(LogType.Storage, $"CategoryCoolDownMSec {effect.CategoryCoolDownMSec} vs {item.TriggeredSpellCategoryCooldowns[slot]}");
                    if (wrongCategory)
                        Log.Print(LogType.Storage, $"SpellCategoryId {effect.SpellCategoryID} vs {item.TriggeredSpellCategories[slot]}");
                    if (effect.SpellID != item.TriggeredSpellIds[slot])
                    {
                        Log.Print(LogType.Storage, $"SpellId {effect.SpellID} vs {item.TriggeredSpellIds[slot]}");
                        // Remember the legacy → modern remap so we can translate aura spell ids back
                        // when the modern client subscribes (otherwise the buff icon never appears).
                        LegacyToModernSpellId[(uint)item.TriggeredSpellIds[slot]] = (uint)effect.SpellID;
                    }

                    effect.TriggerType = (sbyte)item.TriggeredSpellTypes[slot];
                    effect.Charges = (short)item.TriggeredSpellCharges[slot];
                    effect.CoolDownMSec = wrongCooldown ? item.TriggeredSpellCooldowns[slot] : -1;
                    effect.CategoryCoolDownMSec = wrongCatCooldown ? item.TriggeredSpellCategoryCooldowns[slot] : -1;
                    effect.SpellCategoryID = wrongCategory ? (ushort)item.TriggeredSpellCategories[slot] : (ushort)0;
                    effect.SpellID = item.TriggeredSpellIds[slot];

                    // there is a spell so update current data
                    UpdateItemEffectRecord(effect, item);
                    UpdateHotfix(effect);
                    return GenerateHotFixMessage(effect);
                }
                else
                {
                    // there is no spell so remove the record
                    //Log.Print(LogType.Storage, $"ItemEffect for item #{item.Entry} slot #{slot} needs to be deleted.");
                    RemoveItemEffectRecord(effect);
                    UpdateHotfix(effect, true);
                    return GenerateHotFixMessage(effect, true);
                }
            }
        }
        else if (item.TriggeredSpellIds[slot] > 0)
        {
            // there is a spell so add new record
            //Log.Print(LogType.Storage, $"ItemEffect for item #{item.Entry} slot #{slot} needs to be created.");
            effect = AddItemEffectRecord(item, slot);
            if (effect == null)
                return null;

            UpdateHotfix(effect);
            return GenerateHotFixMessage(effect);
        }
        return null;
    }

    public static Server.Packets.HotFixMessage? GenerateItemAppearanceUpdateIfNeeded(ItemTemplate item)
    {
        using var held = ItemRecordLock.EnterScope();

        ItemAppearance? appearance = GetItemAppearanceByDisplayId(item.DisplayID);
        if (appearance != null)
        {
            // never can happen, should not edit existing ItemAppearance as can affect other items

            /*if (appearance.ItemDisplayInfoID != item.DisplayID)
            {
                Log.Print(LogType.Storage, $"ItemAppearance for item #{item.Entry}, DisplayID #{item.DisplayID} needs to be updated.");
                Log.Print(LogType.Storage, $"ItemDisplayID {appearance.ItemDisplayInfoID} vs {item.DisplayID}");

                // something is different so update current data
                UpdateItemAppearanceRecord(appearance, item);
                UpdateItemAppearanceHotfix(appearance);
                return GenerateDbReply(appearance);
            }*/
        }
        else
        {
            // item appearance is missing so add new record
            //Log.Print(LogType.Storage, $"ItemAppearance for item #{item.Entry}, DisplayID #{item.DisplayID} needs to be created.");
            appearance = AddItemAppearanceRecord(item);
            if (appearance == null)
                return null;

            UpdateHotfix(appearance);
            return GenerateHotFixMessage(appearance);
        }
        return null;
    }

    public static Server.Packets.HotFixMessage? GenerateItemModifiedAppearanceUpdateIfNeeded(ItemTemplate item)
    {
        using var held = ItemRecordLock.EnterScope();

        ItemModifiedAppearance? modAppearance = GetItemModifiedAppearanceByItemId(item.Entry);
        if (modAppearance != null)
        {
            ItemAppearance? appearance;
            ItemAppearanceStore.TryGetValue((uint)modAppearance.ItemAppearanceID, out appearance);
            if (appearance == null || appearance.ItemDisplayInfoID != item.DisplayID)
            {
                Log.Print(LogType.Storage, $"ItemModifiedAppearance #{modAppearance.Id} for item #{item.Entry} needs to be updated.");

                if (appearance == null)
                    Log.Print(LogType.Storage, $"ItemAppearance #{modAppearance.ItemAppearanceID} missing.");
                else if (appearance.ItemDisplayInfoID != item.DisplayID)
                    Log.Print(LogType.Storage, $"DisplayID {appearance.ItemDisplayInfoID} vs {item.DisplayID}");

                // something is different so update current data
                UpdateItemModifiedAppearanceRecord(modAppearance, item);
                UpdateHotfix(modAppearance);
                return GenerateHotFixMessage(modAppearance);
            }
        }
        else
        {
            // item modified appearance is missing so add new record
            //Log.Print(LogType.Storage, $"ItemModifiedAppearance for item #{item.Entry} needs to be created.");
            modAppearance = AddItemModifiedAppearanceRecord(item);
            if (modAppearance == null)
                return null;

            UpdateHotfix(modAppearance);
            return GenerateHotFixMessage(modAppearance);
        }
        return null;
    }

    public static Server.Packets.HotFixMessage? GenerateHotFixMessage(object obj, bool remove = false)
    {
        Server.Packets.HotFixMessage reply = new();

        if (obj == null)
        {
            Log.Print(LogType.Error, $"DBReply for NULL object requested!");
            return null;
        }
        System.Type type = obj.GetType();
        //Log.Print(LogType.Storage, $"DBReply generating for {type}");
        if (obj is ItemRecord itemRecord)
        {
            var records = FindHotfixesByRecordIdAndTable((uint)itemRecord.Id, DB2Hash.Item);
            reply.Hotfixes.AddRange(records);
        }
        else if (obj is ItemSparseRecord itemSparseRecord)
        {
            var records = FindHotfixesByRecordIdAndTable((uint)itemSparseRecord.Id, DB2Hash.ItemSparse);
            reply.Hotfixes.AddRange(records);
        }
        else if (obj is ItemEffect itemEffect)
        {
            var records = FindHotfixesByRecordIdAndTable((uint)itemEffect.Id, DB2Hash.ItemEffect);
            reply.Hotfixes.AddRange(records);
        }
        else if (obj is ItemAppearance itemAppearance)
        {
            var records = FindHotfixesByRecordIdAndTable((uint)itemAppearance.Id, DB2Hash.ItemAppearance);
            reply.Hotfixes.AddRange(records);
        }
        else if (obj is ItemModifiedAppearance itemModifiedAppearance)
        {
            var records = FindHotfixesByRecordIdAndTable((uint)itemModifiedAppearance.Id, DB2Hash.ItemModifiedAppearance);
            reply.Hotfixes.AddRange(records);
        }
        else
        {
            Log.Print(LogType.Error, $"Unsupported DBReply requested! ({type})");
            return null;
        }
        return reply;
    }

    public static ItemRecord AddItemRecord(ItemTemplate item)
    {
        ItemRecord record = new()
        {
            Id = (int)item.Entry
        };
        UpdateItemRecord(record, item);
        ItemRecordsStore.TryAdd((uint)record.Id, record);
        Log.Print(LogType.Storage, $"Item #{record.Id} created.");
        return record;
    }

    public static void UpdateItemRecord(ItemRecord row, ItemTemplate item)
    {
        row.ClassId = (byte)item.Class;
        row.SubclassId = (byte)item.SubClass;
        row.Material = (byte)item.Material;
        row.InventoryType = (sbyte)item.InventoryType;
        row.RequiredLevel = (int)item.RequiredLevel;
        row.SheatheType = (byte)item.SheathType;
        row.RandomProperty = (ushort)item.RandomProperty;
        row.ItemRandomSuffixGroupId = (ushort)item.RandomSuffix;
        row.SoundOverrideSubclassId = -1;
        row.ScalingStatDistributionId = 0;
        row.IconFileDataId = (int)GetItemIconFileDataIdByDisplayId(item.DisplayID);
        row.ItemGroupSoundsId = 0;
        row.ContentTuningId = 0;
        row.MaxDurability = item.MaxDurability;
        row.AmmoType = (byte)item.AmmoType;
        row.DamageType[0] = (byte)item.DamageTypes[0];
        row.DamageType[1] = (byte)item.DamageTypes[1];
        row.DamageType[2] = (byte)item.DamageTypes[2];
        row.DamageType[3] = (byte)item.DamageTypes[3];
        row.DamageType[4] = (byte)item.DamageTypes[4];
        row.Resistances[0] = (short)item.Armor;
        row.Resistances[1] = (short)item.HolyResistance;
        row.Resistances[2] = (short)item.FireResistance;
        row.Resistances[3] = (short)item.NatureResistance;
        row.Resistances[4] = (short)item.FrostResistance;
        row.Resistances[5] = (short)item.ShadowResistance;
        row.Resistances[6] = (short)item.ArcaneResistance;
        row.MinDamage[0] = (ushort)item.DamageMins[0];
        row.MinDamage[1] = (ushort)item.DamageMins[1];
        row.MinDamage[2] = (ushort)item.DamageMins[2];
        row.MinDamage[3] = (ushort)item.DamageMins[3];
        row.MinDamage[4] = (ushort)item.DamageMins[4];
        row.MaxDamage[0] = (ushort)item.DamageMaxs[0];
        row.MaxDamage[1] = (ushort)item.DamageMaxs[1];
        row.MaxDamage[2] = (ushort)item.DamageMaxs[2];
        row.MaxDamage[3] = (ushort)item.DamageMaxs[3];
        row.MaxDamage[4] = (ushort)item.DamageMaxs[4];
    }

    public static ItemSparseRecord AddItemSparseRecord(ItemTemplate item)
    {
        ItemSparseRecord record = new()
        {
            Id = (int)item.Entry
        };
        UpdateItemSparseRecord(record, item);
        ItemSparseRecordsStore.TryAdd((uint)record.Id, record);
        Log.Print(LogType.Storage, $"ItemSparse #{record.Id} created.");
        return record;
    }

    public static void UpdateItemSparseRecord(ItemSparseRecord row, ItemTemplate item)
    {
        // row.StatValue is short[], which spans every stat the game actually ships, so
        // the clamp only guards against a malformed legacy item_template.
        Span<int> StatValues = stackalloc int[10];
        for (int i = 0; i < Math.Min(item.StatsCount, 10); i++)
            StatValues[i] = Math.Clamp(item.StatValues[i], short.MinValue, short.MaxValue);

        row.AllowableRace = item.AllowedRaces;
        row.Description = item.Description;
        row.Name4 = item.Name[3];
        row.Name3 = item.Name[2];
        row.Name2 = item.Name[1];
        row.Name1 = item.Name[0];
        row.DurationInInventory = item.Duration;
        row.BagFamily = item.BagFamily;
        row.RangeMod = item.RangedMod;
        row.Stackable = item.MaxStackSize;
        row.MaxCount = item.MaxCount;
        row.RequiredAbility = item.RequiredSpell;
        row.SellPrice = item.SellPrice;
        row.BuyPrice = item.BuyPrice;
        row.Flags[0] = item.Flags;
        row.Flags[1] = item.FlagsExtra;
        row.MaxDurability = item.MaxDurability;
        row.RequiredHoliday = (ushort)item.HolidayID;
        row.LimitCategory = (ushort)item.ItemLimitCategory;
        row.GemProperties = (ushort)item.GemProperties;
        row.SocketMatchEnchantmentId = (ushort)item.SocketBonus;
        row.TotemCategoryId = (ushort)item.TotemCategory;
        row.InstanceBound = (ushort)item.MapID;
        row.ZoneBound[0] = (ushort)item.AreaID;
        row.ItemSet = (ushort)item.ItemSet;
        row.LockId = (ushort)item.LockId;
        row.StartQuestId = (ushort)item.StartQuestId;
        row.PageText = (ushort)item.PageText;
        row.Delay = (ushort)item.Delay;
        row.RequiredReputationId = (ushort)item.RequiredRepFaction;
        row.RequiredSkillRank = (ushort)item.RequiredSkillLevel;
        row.RequiredSkill = (ushort)item.RequiredSkillId;
        row.ItemLevel = (ushort)item.ItemLevel;
        row.AllowableClass = (short)item.AllowedClasses;
        row.ItemRandomSuffixGroupId = (ushort)item.RandomSuffix;
        row.RandomProperty = (ushort)item.RandomProperty;
        row.MinDamage[0] = (ushort)item.DamageMins[0];
        row.MinDamage[1] = (ushort)item.DamageMins[1];
        row.MinDamage[2] = (ushort)item.DamageMins[2];
        row.MinDamage[3] = (ushort)item.DamageMins[3];
        row.MinDamage[4] = (ushort)item.DamageMins[4];
        row.MaxDamage[0] = (ushort)item.DamageMaxs[0];
        row.MaxDamage[1] = (ushort)item.DamageMaxs[1];
        row.MaxDamage[2] = (ushort)item.DamageMaxs[2];
        row.MaxDamage[3] = (ushort)item.DamageMaxs[3];
        row.MaxDamage[4] = (ushort)item.DamageMaxs[4];
        row.Resistances[0] = (short)item.Armor;
        row.Resistances[1] = (short)item.HolyResistance;
        row.Resistances[2] = (short)item.FireResistance;
        row.Resistances[3] = (short)item.NatureResistance;
        row.Resistances[4] = (short)item.FrostResistance;
        row.Resistances[5] = (short)item.ShadowResistance;
        row.Resistances[6] = (short)item.ArcaneResistance;
        row.ScalingStatDistributionId = (ushort)item.ScalingStatDistribution;
        row.SocketType[0] = ModernVersion.ConvertSocketColor((byte)item.ItemSocketColors[0]);
        row.SocketType[1] = ModernVersion.ConvertSocketColor((byte)item.ItemSocketColors[1]);
        row.SocketType[2] = ModernVersion.ConvertSocketColor((byte)item.ItemSocketColors[2]);
        row.SheatheType = (byte)item.SheathType;
        row.Material = (byte)item.Material;
        row.PageMaterial = (byte)item.PageMaterial;
        row.PageLanguage = (byte)item.Language;
        row.Bonding = (byte)item.Bonding;
        row.DamageType = (byte)item.DamageTypes[0];
        row.StatType[0] = (sbyte)item.StatTypes[0];
        row.StatType[1] = (sbyte)item.StatTypes[1];
        row.StatType[2] = (sbyte)item.StatTypes[2];
        row.StatType[3] = (sbyte)item.StatTypes[3];
        row.StatType[4] = (sbyte)item.StatTypes[4];
        row.StatType[5] = (sbyte)item.StatTypes[5];
        row.StatType[6] = (sbyte)item.StatTypes[6];
        row.StatType[7] = (sbyte)item.StatTypes[7];
        row.StatType[8] = (sbyte)item.StatTypes[8];
        row.StatType[9] = (sbyte)item.StatTypes[9];
        row.ContainerSlots = (byte)item.ContainerSlots;
        row.RequiredReputationRank = (byte)item.RequiredRepValue;
        row.RequiredCityRank = (byte)item.RequiredCityRank;
        row.RequiredHonorRank = (byte)item.RequiredHonorRank;
        row.InventoryType = (byte)item.InventoryType;
        row.OverallQualityId = (byte)item.Quality;
        row.AmmoType = (byte)item.AmmoType;
        row.StatValue[0] = (short)StatValues[0];
        row.StatValue[1] = (short)StatValues[1];
        row.StatValue[2] = (short)StatValues[2];
        row.StatValue[3] = (short)StatValues[3];
        row.StatValue[4] = (short)StatValues[4];
        row.StatValue[5] = (short)StatValues[5];
        row.StatValue[6] = (short)StatValues[6];
        row.StatValue[7] = (short)StatValues[7];
        row.StatValue[8] = (short)StatValues[8];
        row.StatValue[9] = (short)StatValues[9];
        row.RequiredLevel = (sbyte)item.RequiredLevel;
    }

    public static ItemEffect AddItemEffectRecord(ItemTemplate item, byte slot)
    {
        // Prefer the client's baked-in DBC RecordID for this (item, slot) when
        // we have it. Pushing the hotfix at the same RecordID lands it in the slot
        // the client's pre-built ItemEffect-by-ParentItemID index already points at,
        // turning the wire packet into an UPDATE (which the client re-reads) rather
        // than an INSERT (which the client stores but doesn't re-index). Observed
        // for items 38607 / 41751 — byte-correct hotfix at fresh RecordID (1 or
        // HotfixItemBegin+) produced no "Use:" tooltip; matching the baked-in
        // 141239 / 142989 should re-route the existing index entry to our row.
        // For items genuinely missing from the baked-in lookup, fall back to
        // HotfixItemBegin+ so we don't collide with anything else.
        // The lookup starts from the running client's own table (3.4.3 and later): record ids
        // are build-specific, and another build's id can name a different row of this client's.
        // See BuildItemEffectRecordIds for the ids it gives the rest.
        int id;
        if (ModernVersion.IsWotLKClassicOrLater
            && ItemEffectRecordIdByItemSlot.TryGetValue(((uint)item.Entry, slot), out var bakedRecordId))
        {
            id = (int)bakedRecordId;
            Log.Print(LogType.Storage,
                $"AddItemEffect: item={item.Entry} slot={slot} -> using BAKED-IN RecordID={id}.");
        }
        else
        {
            id = (int)GetFirstFreeId(ItemEffectStore, ref _itemEffectCursor, HotfixItemBegin);
        }

        ItemEffect record = new()
        {
            Id = id,
            LegacySlotIndex = slot
        };
        UpdateItemEffectRecord(record, item);
        Log.Print(LogType.Storage, $"ItemEffect #{record.Id} created for item #{item.Entry} slot #{slot}.");
        return record;
    }

    public static void UpdateItemEffectRecord(ItemEffect effect, ItemTemplate item)
    {
        byte i = effect.LegacySlotIndex;
        effect.TriggerType = (sbyte)item.TriggeredSpellTypes[i];
        effect.Charges = (short)item.TriggeredSpellCharges[i];
        effect.CoolDownMSec = item.TriggeredSpellCooldowns[i];
        effect.CategoryCoolDownMSec = item.TriggeredSpellCategoryCooldowns[i];
        effect.SpellCategoryID = (ushort)item.TriggeredSpellCategories[i];
        effect.SpellID = item.TriggeredSpellIds[i];
        effect.ChrSpecializationID = 0;
        effect.ParentItemID = (int)item.Entry;

        CollectionsMarshal.GetValueRefOrAddDefault(ItemEffectStore, (uint)effect.Id, out _) = effect;
        //Log.Print(LogType.Storage, $"ItemEffect #{effect.Id} updated for item #{item.Entry} slot #{i}.");
    }

    public static void RemoveItemEffectRecord(ItemEffect effect)
    {
        ItemEffectStore.Remove((uint)effect.Id);
        Log.Print(LogType.Storage, $"ItemEffect #{effect.Id} removed for item #{effect.ParentItemID} slot #{effect.LegacySlotIndex}.");
    }

    public static ItemAppearance AddItemAppearanceRecord(ItemTemplate item)
    {
        ItemAppearance record = new();
        // Above baked-in DBC namespace (see AddItemEffectRecord comment).
        record.Id = (int)GetFirstFreeId(ItemAppearanceStore, ref _itemAppearanceCursor, HotfixItemBegin);
        UpdateItemAppearanceRecord(record, item);
        ItemAppearanceStore.Add((uint)record.Id, record);
        Log.Print(LogType.Storage, $"ItemAppearance #{record.Id} created for DisplayID #{item.DisplayID}.");
        return record;
    }

    public static void UpdateItemAppearanceRecord(ItemAppearance appearance, ItemTemplate item)
    {
        int fileDataId = (int)GetItemIconFileDataIdByDisplayId(item.DisplayID);

        appearance.DisplayType = 11; // todo find out
        appearance.ItemDisplayInfoID = (int)item.DisplayID;
        appearance.DefaultIconFileDataID = fileDataId;
        appearance.UiOrder = 0;
    }

    public static ItemModifiedAppearance? AddItemModifiedAppearanceRecord(ItemTemplate item)
    {
        ItemModifiedAppearance record = new();
        // Above baked-in DBC namespace (see AddItemEffectRecord comment).
        record.Id = (int)GetFirstFreeId(ItemModifiedAppearanceStore, ref _itemModifiedAppearanceCursor, HotfixItemBegin);
        UpdateItemModifiedAppearanceRecord(record, item);
        if (record.ItemID != item.Entry)
        {
            Log.Print(LogType.Error, $"ItemModifiedAppearance #{record.Id} create failed for item #{record.ItemID}.");
            return null;
        }
        ItemModifiedAppearanceStore.TryAdd((uint)record.Id, record);
        ItemModifiedAppearanceByItemStore.TryAdd((uint)record.ItemID, record);
        Log.Print(LogType.Storage, $"ItemModifiedAppearance #{record.Id} created for item #{record.ItemID}.");
        return record;
    }

    public static void UpdateItemModifiedAppearanceRecord(ItemModifiedAppearance modAppearance, ItemTemplate item)
    {
        ItemAppearance? appearance = GetItemAppearanceByDisplayId(item.DisplayID);
        if (appearance == null) // should not happen
        {
            Log.Print(LogType.Error, $"ItemModifiedAppearance #{modAppearance.Id} update failed: no ItemAppearance for DisplayID #{item.DisplayID}");
            return;
        }

        modAppearance.ItemID = (int)item.Entry;
        modAppearance.ItemAppearanceModifierID = 0;
        modAppearance.ItemAppearanceID = appearance.Id;
        modAppearance.OrderIndex = 0;
        modAppearance.TransmogSourceTypeEnum = 0;
    }

    public static bool ItemCanHaveModel(ItemTemplate item)
    {
        // weapons
        if (item.Class == 2)
            return true;

        // armor (except necklaces, rings, trinkets, relics)
        if (item.Class == 4)
        {
            if (item.SubClass != 7 &&
                item.SubClass != 8 &&
                item.SubClass != 9 &&
                item.InventoryType != 0 &&
                item.InventoryType != 2 &&
                item.InventoryType != 11 &&
                item.InventoryType != 12 &&
                item.InventoryType != 18 &&
                item.InventoryType != 28)
                return true;
        }

        // quivers
        if (item.Class == 11 && item.SubClass == 2)
            return true;

        // Quest items (Class 12) — many use weapon/armor display data and need
        // ItemAppearance + ItemModifiedAppearance pushed for the icon to render.
        // Without this, the modern V3_4_3 client falls back to the red "?" icon
        // for looted quest items (observed: Battle-worn Sword item 38607 from
        // DK starter quest 12619 — name showed via baked-in ItemSparse but the
        // icon was missing because the proxy never emitted DisplayID -> file
        // mapping records).
        if (item.Class == 12)
            return true;

        return false;
    }

    public static void LoadCreatureDisplayInfoHotfixes()
    {
        var path = Path.Combine("CSV", "Hotfix", $"CreatureDisplayInfo{ModernVersion.ExpansionVersion}.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this expansion: the client's own DB2 already carries these
            // rows verbatim, so there is nothing to override. See scripts/compare-hotfix-csv.py.
            return;
        }

        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        uint counter = 0;
        foreach (var row in reader)
        {
            counter++;

            uint id = row[0].Parse<uint>();
            ushort modelId = row[1].Parse<ushort>();
            ushort soundId = row[2].Parse<ushort>();
            sbyte sizeClass = row[3].Parse<sbyte>();
            float creatureModelScale = row[4].Parse<float>();
            byte creatureModelAlpha = row[5].Parse<byte>();
            byte bloodId = row[6].Parse<byte>();
            int extendedDisplayInfoId = row[7].Parse<int>();
            ushort nPCSoundId = row[8].Parse<ushort>();
            ushort particleColorId = row[9].Parse<ushort>();
            int portraitCreatureDisplayInfoId = row[10].Parse<int>();
            int portraitTextureFileDataId = row[11].Parse<int>();
            ushort objectEffectPackageId = row[12].Parse<ushort>();
            ushort animReplacementSetId = row[13].Parse<ushort>();
            byte flags = row[14].Parse<byte>();
            int stateSpellVisualKitId = row[15].Parse<int>();
            float playerOverrideScale = row[16].Parse<float>();
            float petInstanceScale = row[17].Parse<float>();
            sbyte unarmedWeaponType = row[18].Parse<sbyte>();
            int mountPoofSpellVisualKitId = row[19].Parse<int>();
            int dissolveEffectId = row[20].Parse<int>();
            sbyte gender = row[21].Parse<sbyte>();
            int dissolveOutEffectId = row[22].Parse<int>();
            sbyte creatureModelMinLod = row[23].Parse<sbyte>();
            int textureVariationFileDataId1 = row[24].Parse<int>();
            int textureVariationFileDataId2 = row[25].Parse<int>();
            int textureVariationFileDataId3 = row[26].Parse<int>();

            HotfixRecord record = new HotfixRecord();
            record.TableHash = DB2Hash.CreatureDisplayInfo;
            record.HotfixId = HotfixCreatureDisplayInfoBegin + counter;
            record.UniqueId = record.HotfixId;
            record.RecordId = id;
            record.Status = HotfixStatus.Valid;
            record.HotfixContent.WriteUInt32(id);
            record.HotfixContent.WriteUInt16(modelId);
            record.HotfixContent.WriteUInt16(soundId);
            record.HotfixContent.WriteInt8(sizeClass);
            record.HotfixContent.WriteFloat(creatureModelScale);
            record.HotfixContent.WriteUInt8(creatureModelAlpha);
            record.HotfixContent.WriteUInt8(bloodId);
            record.HotfixContent.WriteInt32(extendedDisplayInfoId);
            record.HotfixContent.WriteUInt16(nPCSoundId);
            record.HotfixContent.WriteUInt16(particleColorId);
            record.HotfixContent.WriteInt32(portraitCreatureDisplayInfoId);
            record.HotfixContent.WriteInt32(portraitTextureFileDataId);
            record.HotfixContent.WriteUInt16(objectEffectPackageId);
            record.HotfixContent.WriteUInt16(animReplacementSetId);
            record.HotfixContent.WriteUInt8(flags);
            record.HotfixContent.WriteInt32(stateSpellVisualKitId);
            record.HotfixContent.WriteFloat(playerOverrideScale);
            record.HotfixContent.WriteFloat(petInstanceScale);
            record.HotfixContent.WriteInt8(unarmedWeaponType);
            record.HotfixContent.WriteInt32(mountPoofSpellVisualKitId);
            record.HotfixContent.WriteInt32(dissolveEffectId);
            record.HotfixContent.WriteInt8(gender);
            record.HotfixContent.WriteInt32(dissolveOutEffectId);
            record.HotfixContent.WriteInt8(creatureModelMinLod);
            record.HotfixContent.WriteInt32(textureVariationFileDataId1);
            record.HotfixContent.WriteInt32(textureVariationFileDataId2);
            record.HotfixContent.WriteInt32(textureVariationFileDataId3);
            Hotfixes[record.HotfixId] = record;
        }
    }
    public static void LoadCreatureDisplayInfoExtraHotfixes()
    {
        var path = Path.Combine("CSV", "Hotfix", $"CreatureDisplayInfoExtra{ModernVersion.ExpansionVersion}.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this expansion: the client's own DB2 already carries these
            // rows verbatim, so there is nothing to override. See scripts/compare-hotfix-csv.py.
            return;
        }


        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        uint counter = 0;
        foreach (var row in reader)
        {
            counter++;

            uint id = row[0].Parse<uint>();
            sbyte displayRaceId = row[1].Parse<sbyte>();
            sbyte displaySexId = row[2].Parse<sbyte>();
            sbyte displayClassId = row[3].Parse<sbyte>();
            sbyte skinId = row[4].Parse<sbyte>();
            sbyte faceId = row[5].Parse<sbyte>();
            sbyte hairStyleId = row[6].Parse<sbyte>();
            sbyte hairColorId = row[7].Parse<sbyte>();
            sbyte facialHairId = row[8].Parse<sbyte>();
            sbyte flags = row[9].Parse<sbyte>();
            int bakeMaterialResourcesId = row[10].Parse<int>();
            int hDBakeMaterialResourcesId = row[11].Parse<int>();
            byte customDisplayOption1 = row[12].Parse<byte>();
            byte customDisplayOption2 = row[13].Parse<byte>();
            byte customDisplayOption3 = row[14].Parse<byte>();

            HotfixRecord record = new HotfixRecord();
            record.TableHash = DB2Hash.CreatureDisplayInfoExtra;
            record.HotfixId = HotfixCreatureDisplayInfoExtraBegin + counter;
            record.UniqueId = record.HotfixId;
            record.RecordId = id;
            record.Status = HotfixStatus.Valid;
            record.HotfixContent.WriteUInt32(id);
            record.HotfixContent.WriteInt8(displayRaceId);
            record.HotfixContent.WriteInt8(displaySexId);
            record.HotfixContent.WriteInt8(displayClassId);
            record.HotfixContent.WriteInt8(skinId);
            record.HotfixContent.WriteInt8(faceId);
            record.HotfixContent.WriteInt8(hairStyleId);
            record.HotfixContent.WriteInt8(hairColorId);
            record.HotfixContent.WriteInt8(facialHairId);
            record.HotfixContent.WriteInt8(flags);
            record.HotfixContent.WriteInt32(bakeMaterialResourcesId);
            record.HotfixContent.WriteInt32(hDBakeMaterialResourcesId);
            record.HotfixContent.WriteUInt8(customDisplayOption1);
            record.HotfixContent.WriteUInt8(customDisplayOption2);
            record.HotfixContent.WriteUInt8(customDisplayOption3);
            Hotfixes[record.HotfixId] = record;
        }
    }
    public static void LoadCreatureDisplayInfoOptionHotfixes()
    {
        var path = Path.Combine("CSV", "Hotfix", $"CreatureDisplayInfoOption{ModernVersion.ExpansionVersion}.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this expansion: the client's own DB2 already carries these
            // rows verbatim, so there is nothing to override. See scripts/compare-hotfix-csv.py.
            return;
        }

        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        uint counter = 0;
        foreach (var row in reader)
        {
            counter++;

            uint id = row[0].Parse<uint>();
            int chrCustomizationOptionId = row[1].Parse<int>();
            int chrCustomizationChoiceId = row[2].Parse<int>();
            int creatureDisplayInfoExtraId = row[3].Parse<int>();

            HotfixRecord record = new HotfixRecord();
            record.Status = HotfixStatus.Valid;
            record.TableHash = DB2Hash.CreatureDisplayInfoOption;
            record.HotfixId = HotfixCreatureDisplayInfoOptionBegin + counter;
            record.UniqueId = record.HotfixId;
            record.RecordId = id;
            record.HotfixContent.WriteInt32(chrCustomizationOptionId);
            record.HotfixContent.WriteInt32(chrCustomizationChoiceId);
            record.HotfixContent.WriteInt32(creatureDisplayInfoExtraId);
            Hotfixes[record.HotfixId] = record;
        }
    }
    /// <summary>
    /// The server's vendor prices, where the client's own ItemExtendedCost rows differ. A vendor
    /// list names a price by its id alone, and Wrath Classic and Cataclysm Classic changed many of
    /// 3.3.5a's rows (386: 15300 honor on 3.3.5a, 7650 on the 3.4.3 client), so the client showed
    /// one price and the server charged another. The rows are the server's in the client's layout:
    /// 3.3.5a's in ItemExtendedCost{3,4}.csv (honor in hundredths for 4.4.2), 4.3.4's in
    /// ItemExtendedCostCata4.csv (2285, 175 honor at the arena vendors, which the 4.4.2 client
    /// lacks). Built by scripts/build-item-extended-cost-hotfix.py.
    /// </summary>
    public static void LoadItemExtendedCostHotfixes()
    {
        string? file = LegacyVersion.ExpansionVersion switch
        {
            3 => $"ItemExtendedCost{ModernVersion.ExpansionVersion}.csv",
            4 => $"ItemExtendedCostCata{ModernVersion.ExpansionVersion}.csv",
            _ => null,
        };
        var path = Path.Combine("CSV", "Hotfix", file ?? "");
        if (file == null || !File.Exists(path))
            return;

        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        Span<int> values = stackalloc int[ItemExtendedCostColumns];
        foreach (var row in reader)
        {
            for (int i = 0; i < values.Length; i++)
                values[i] = row[i].Parse<int>();
            HotfixRecord record = ItemExtendedCostHotfix(values);
            Hotfixes[record.HotfixId] = record;
        }
    }

    // ID, the rating, bracket, flags, faction, reputation and achievement, then five items, five
    // item counts, five currencies and five currency counts.
    internal const int ItemExtendedCostColumns = 27;

    /// <summary>
    /// One ItemExtendedCost row as the 3.4.3 and 4.4.2 clients read a hotfix of it (TrinityCore
    /// wotlk_classic / cata_classic ItemExtendedCostLoadInfo), from the columns of
    /// CSV/Hotfix/ItemExtendedCost*.csv.
    /// </summary>
    internal static HotfixRecord ItemExtendedCostHotfix(ReadOnlySpan<int> row)
    {
        HotfixRecord record = new HotfixRecord();
        record.Status = HotfixStatus.Valid;
        record.TableHash = DB2Hash.ItemExtendedCost;
        record.RecordId = (uint)row[0];
        record.HotfixId = HotfixIdForRecord(HotfixItemExtendedCostBegin, record.RecordId, record.TableHash);
        record.UniqueId = record.HotfixId;
        record.HotfixContent.WriteUInt16((ushort)row[1]); // RequiredArenaRating
        record.HotfixContent.WriteInt8((sbyte)row[2]);    // ArenaBracket
        record.HotfixContent.WriteUInt8((byte)row[3]);    // Flags
        record.HotfixContent.WriteUInt8((byte)row[4]);    // MinFactionID
        record.HotfixContent.WriteInt32(row[5]);          // MinReputation
        record.HotfixContent.WriteUInt8((byte)row[6]);    // RequiredAchievement
        for (int i = 0; i < 5; i++)
            record.HotfixContent.WriteInt32(row[7 + i]);            // ItemID
        for (int i = 0; i < 5; i++)
            record.HotfixContent.WriteUInt16((ushort)row[12 + i]);  // ItemCount
        for (int i = 0; i < 5; i++)
            record.HotfixContent.WriteUInt16((ushort)row[17 + i]);  // CurrencyID
        for (int i = 0; i < 5; i++)
            record.HotfixContent.WriteUInt32((uint)row[22 + i]);    // CurrencyCount
        return record;
    }

    /// <summary>
    /// A 4.3.4 server's weekly caps, where the 4.4.2 client's CurrencyTypes rows have none:
    /// Cataclysm Classic gave Conquest and Valor Points a season's total instead, and the client
    /// takes a weekly cap from its own row alone (from the server's SMSG_SETUP_CURRENCY only when
    /// the row has ComputedWeeklyMaximum). The rows are the client's with 4.3.4's caps, in
    /// CurrencyTypesCata4.csv. Built by scripts/build-currency-types-hotfix.py.
    /// </summary>
    public static void LoadCurrencyTypesHotfixes()
    {
        var path = Path.Combine("CSV", "Hotfix", $"CurrencyTypesCata{ModernVersion.ExpansionVersion}.csv");
        if (LegacyVersion.ExpansionVersion != 4 || !File.Exists(path))
            return;

        using var reader = Sep.Reader(o => o with { HasHeader = true, Unescape = true }).FromFile(path);
        var columns = new string[CurrencyTypesColumns];
        foreach (var row in reader)
        {
            for (int i = 0; i < columns.Length; i++)
                columns[i] = row[i].ToString();
            HotfixRecord record = CurrencyTypesHotfix(columns);
            Hotfixes[record.HotfixId] = record;
        }
    }

    // ID, name, description, category, icon, spell weight and category, the two caps, quality,
    // faction, award condition, the world state of the cap, one float and the two flag words.
    internal const int CurrencyTypesColumns = 16;

    /// <summary>
    /// One CurrencyTypes row as the 4.4.2 client reads a hotfix of it (TrinityCore cata_classic
    /// CurrencyTypesLoadInfo; the ID is not in the row), from the columns of CurrencyTypesCata4.csv.
    /// </summary>
    internal static HotfixRecord CurrencyTypesHotfix(ReadOnlySpan<string> row)
    {
        HotfixRecord record = new HotfixRecord();
        record.Status = HotfixStatus.Valid;
        record.TableHash = DB2Hash.CurrencyTypes;
        record.RecordId = uint.Parse(row[0], CultureInfo.InvariantCulture);
        record.HotfixId = HotfixIdForRecord(HotfixCurrencyTypesBegin, record.RecordId, record.TableHash);
        record.UniqueId = record.HotfixId;
        record.HotfixContent.WriteCString(row[1]);                                                // Name
        record.HotfixContent.WriteCString(row[2]);                                                // Description
        record.HotfixContent.WriteUInt8(byte.Parse(row[3], CultureInfo.InvariantCulture));       // CategoryID
        record.HotfixContent.WriteInt32(int.Parse(row[4], CultureInfo.InvariantCulture));        // InventoryIconFileID
        record.HotfixContent.WriteUInt32(uint.Parse(row[5], CultureInfo.InvariantCulture));      // SpellWeight
        record.HotfixContent.WriteUInt8(byte.Parse(row[6], CultureInfo.InvariantCulture));       // SpellCategory
        record.HotfixContent.WriteUInt32(uint.Parse(row[7], CultureInfo.InvariantCulture));      // MaxQty
        record.HotfixContent.WriteUInt32(uint.Parse(row[8], CultureInfo.InvariantCulture));      // MaxEarnablePerWeek
        record.HotfixContent.WriteInt8(sbyte.Parse(row[9], CultureInfo.InvariantCulture));       // Quality
        record.HotfixContent.WriteInt32(int.Parse(row[10], CultureInfo.InvariantCulture));       // FactionID
        record.HotfixContent.WriteInt32(int.Parse(row[11], CultureInfo.InvariantCulture));       // AwardConditionID
        record.HotfixContent.WriteInt32(int.Parse(row[12], CultureInfo.InvariantCulture));       // MaxQtyWorldStateID
        record.HotfixContent.WriteFloat(float.Parse(row[13], CultureInfo.InvariantCulture));     // Unknown1154
        record.HotfixContent.WriteInt32(int.Parse(row[14], CultureInfo.InvariantCulture));       // Flags
        record.HotfixContent.WriteInt32(int.Parse(row[15], CultureInfo.InvariantCulture));       // FlagsB
        return record;
    }

    /// <summary>
    /// The honor chat lines of a 4.4.2 client in front of a server older than 4.3.4. Below
    /// Cataclysm's expansion level the client passes an honor gain to its strings as a whole
    /// number (rva 1e15220, and 1e15760 at the first expansion level), and its strings read a
    /// "%.2f", so every line said 0.00 honor.
    /// GlobalStrings4.csv has those strings in each of the client's locales with "%d" instead.
    /// Built by scripts/build-global-strings-hotfix.py.
    /// </summary>
    public static void LoadGlobalStringsHotfixes()
    {
        var path = Path.Combine("CSV", "Hotfix", $"GlobalStrings{ModernVersion.ExpansionVersion}.csv");
        if (LegacyVersion.ExpansionVersion >= 4 || !File.Exists(path))
            return;

        using var reader = Sep.Reader(o => o with { HasHeader = true, Unescape = true }).FromFile(path);
        string[] locales = [.. reader.Header.ColNames.Skip(3)];
        foreach (var row in reader)
        {
            uint id = row[0].Parse<uint>();
            uint hotfixId = HotfixIdForRecord(HotfixGlobalStringsBegin, id, DB2Hash.GlobalStrings);
            string tag = row[1].ToString();
            byte flags = row[2].Parse<byte>();
            var byLocale = new Dictionary<string, HotfixRecord>(locales.Length);
            for (int i = 0; i < locales.Length; i++)
                byLocale[locales[i]] = GlobalStringsHotfix(id, tag, row[3 + i].ToString(), flags);
            Hotfixes[hotfixId] = byLocale["enUS"];
            LocalizedHotfixes[hotfixId] = byLocale.ToFrozenDictionary();
        }
    }

    /// <summary>One GlobalStrings row as the 4.4.2 client reads a hotfix of it (WoWDBDefs; the ID is not in the row).</summary>
    internal static HotfixRecord GlobalStringsHotfix(uint id, string tag, string text, byte flags)
    {
        HotfixRecord record = new HotfixRecord();
        record.Status = HotfixStatus.Valid;
        record.TableHash = DB2Hash.GlobalStrings;
        record.RecordId = id;
        record.HotfixId = HotfixIdForRecord(HotfixGlobalStringsBegin, id, record.TableHash);
        record.UniqueId = record.HotfixId;
        record.HotfixContent.WriteCString(tag);
        record.HotfixContent.WriteCString(text);
        record.HotfixContent.WriteUInt8(flags);
        return record;
    }

    public static void LoadItemDisplayInfoHotfixes()
    {
        var path = Path.Combine("CSV", "Hotfix", $"ItemDisplayInfo{ModernVersion.ExpansionVersion}.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this expansion: the client's own DB2 already carries these
            // rows verbatim, so there is nothing to override. See scripts/compare-hotfix-csv.py.
            return;
        }

        using var reader = Sep.Reader(o => o with { HasHeader = true }).FromFile(path);
        uint counter = 0;
        foreach (var row in reader)
        {
            counter++;

            uint id = row[0].Parse<uint>();
            int itemVisual = row[1].Parse<int>();
            int particleColorID = row[2].Parse<int>();
            uint itemRangedDisplayInfoID = row[3].Parse<uint>();
            uint overrideSwooshSoundKitID = row[4].Parse<uint>();
            int sheatheTransformMatrixID = row[5].Parse<int>();
            int stateSpellVisualKitID = row[6].Parse<int>();
            int sheathedSpellVisualKitID = row[7].Parse<int>();
            uint unsheathedSpellVisualKitID = row[8].Parse<uint>();
            int flags = row[9].Parse<int>();
            uint modelResourcesID1 = row[10].Parse<uint>();
            uint modelResourcesID2 = row[11].Parse<uint>();
            int modelMaterialResourcesID1 = row[12].Parse<int>();
            int modelMaterialResourcesID2 = row[13].Parse<int>();
            int modelType1 = row[14].Parse<int>();
            int modelType2 = row[15].Parse<int>();
            int geosetGroup1 = row[16].Parse<int>();
            int geosetGroup2 = row[17].Parse<int>();
            int geosetGroup3 = row[18].Parse<int>();
            int geosetGroup4 = row[19].Parse<int>();
            int geosetGroup5 = row[20].Parse<int>();
            int geosetGroup6 = row[21].Parse<int>();
            int attachmentGeosetGroup1 = row[22].Parse<int>();
            int attachmentGeosetGroup2 = row[23].Parse<int>();
            int attachmentGeosetGroup3 = row[24].Parse<int>();
            int attachmentGeosetGroup4 = row[25].Parse<int>();
            int attachmentGeosetGroup5 = row[26].Parse<int>();
            int attachmentGeosetGroup6 = row[27].Parse<int>();
            int helmetGeosetVis1 = row[28].Parse<int>();
            int helmetGeosetVis2 = row[29].Parse<int>();

            HotfixRecord record = new HotfixRecord();
            record.Status = HotfixStatus.Valid;
            record.TableHash = DB2Hash.ItemDisplayInfo;
            record.HotfixId = HotfixItemDisplayInfoBegin + counter;
            record.UniqueId = record.HotfixId;
            record.RecordId = id;
            record.HotfixContent.WriteInt32(itemVisual);
            record.HotfixContent.WriteInt32(particleColorID);
            record.HotfixContent.WriteUInt32(itemRangedDisplayInfoID);
            record.HotfixContent.WriteUInt32(overrideSwooshSoundKitID);
            record.HotfixContent.WriteInt32(sheatheTransformMatrixID);
            record.HotfixContent.WriteInt32(stateSpellVisualKitID);
            record.HotfixContent.WriteInt32(sheathedSpellVisualKitID);
            record.HotfixContent.WriteUInt32(unsheathedSpellVisualKitID);
            record.HotfixContent.WriteInt32(flags);
            record.HotfixContent.WriteUInt32(modelResourcesID1);
            record.HotfixContent.WriteUInt32(modelResourcesID2);
            record.HotfixContent.WriteInt32(modelMaterialResourcesID1);
            record.HotfixContent.WriteInt32(modelMaterialResourcesID2);
            record.HotfixContent.WriteInt32(modelType1);
            record.HotfixContent.WriteInt32(modelType2);
            record.HotfixContent.WriteInt32(geosetGroup1);
            record.HotfixContent.WriteInt32(geosetGroup2);
            record.HotfixContent.WriteInt32(geosetGroup3);
            record.HotfixContent.WriteInt32(geosetGroup4);
            record.HotfixContent.WriteInt32(geosetGroup5);
            record.HotfixContent.WriteInt32(geosetGroup6);
            record.HotfixContent.WriteInt32(attachmentGeosetGroup1);
            record.HotfixContent.WriteInt32(attachmentGeosetGroup2);
            record.HotfixContent.WriteInt32(attachmentGeosetGroup3);
            record.HotfixContent.WriteInt32(attachmentGeosetGroup4);
            record.HotfixContent.WriteInt32(attachmentGeosetGroup5);
            record.HotfixContent.WriteInt32(attachmentGeosetGroup6);
            record.HotfixContent.WriteInt32(helmetGeosetVis1);
            record.HotfixContent.WriteInt32(helmetGeosetVis2);
            Hotfixes[record.HotfixId] = record;
        }
    }

    // ChrCustomizationChoice: per-row choices the V3_4_3 client looks up when rendering a
    // character (e.g. choice IDs 17161/17177/17193 for Human Male, 18079/18093 for Draenei
    // Female). Without these the client silently drops multi-char enums for races whose
    // choice IDs aren't in its baseline DB2 cache. Field/byte order matches CypherCore's
    // ChrCustomizationChoiceRecord (Source/Game/DataStorage/Structs/C_Records.cs:200-213).
    public static void LoadChrCustomizationChoiceHotfixes()
    {
        var path = Path.Combine("CSV", "Hotfix", $"ChrCustomizationChoice{ModernVersion.ExpansionVersion}.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this expansion: the client's own DB2 already carries these
            // rows verbatim, so there is nothing to override. See scripts/compare-hotfix-csv.py.
            return;
        }

        using var reader = Sep.Reader(o => o with { HasHeader = true, Unescape = true }).FromFile(path);
        uint counter = 0;
        foreach (var row in reader)
        {
            counter++;

            string name = row[0].ToString();
            uint id = row[1].Parse<uint>();
            int chrCustomizationOptionId = row[2].Parse<int>();
            int chrCustomizationReqId = row[3].Parse<int>();
            int chrCustomizationVisReqId = row[4].Parse<int>();
            ushort sortOrder = row[5].Parse<ushort>();
            ushort uiOrderIndex = row[6].Parse<ushort>();
            int flags = row[7].Parse<int>();
            int addedInPatch = row[8].Parse<int>();
            int soundKitId = row[9].Parse<int>();
            int swatchColor0 = row[10].Parse<int>();
            int swatchColor1 = row[11].Parse<int>();

            HotfixRecord record = new HotfixRecord();
            record.Status = HotfixStatus.Valid;
            record.TableHash = DB2Hash.ChrCustomizationChoice;
            record.HotfixId = HotfixChrCustomizationChoiceBegin + counter;
            record.UniqueId = record.HotfixId;
            record.RecordId = id;
            record.HotfixContent.WriteCString(name);
            record.HotfixContent.WriteInt32((int)id);
            record.HotfixContent.WriteInt32(chrCustomizationOptionId);
            record.HotfixContent.WriteInt32(chrCustomizationReqId);
            record.HotfixContent.WriteInt32(chrCustomizationVisReqId);
            record.HotfixContent.WriteUInt16(sortOrder);
            record.HotfixContent.WriteUInt16(uiOrderIndex);
            record.HotfixContent.WriteInt32(flags);
            record.HotfixContent.WriteInt32(addedInPatch);
            record.HotfixContent.WriteInt32(soundKitId);
            record.HotfixContent.WriteInt32(swatchColor0);
            record.HotfixContent.WriteInt32(swatchColor1);
            Hotfixes[record.HotfixId] = record;
        }
    }

    // ChrCustomizationOption: the customization slots themselves (Skin Color, Face, ...).
    // Pairs with ChrCustomizationChoice. Field order matches CypherCore's
    // ChrCustomizationOptionRecord (C_Records.cs:245-259).
    public static void LoadChrCustomizationOptionHotfixes()
    {
        var path = Path.Combine("CSV", "Hotfix", $"ChrCustomizationOption{ModernVersion.ExpansionVersion}.csv");

        if (!File.Exists(path))
        {
            // Not shipped for this expansion: the client's own DB2 already carries these
            // rows verbatim, so there is nothing to override. See scripts/compare-hotfix-csv.py.
            return;
        }

        using var reader = Sep.Reader(o => o with { HasHeader = true, Unescape = true }).FromFile(path);
        uint counter = 0;
        foreach (var row in reader)
        {
            counter++;

            string name = row[0].ToString();
            uint id = row[1].Parse<uint>();
            ushort secondaryId = row[2].Parse<ushort>();
            int flags = row[3].Parse<int>();
            int chrModelId = row[4].Parse<int>();
            int sortIndex = row[5].Parse<int>();
            int chrCustomizationCategoryId = row[6].Parse<int>();
            int optionType = row[7].Parse<int>();
            float barberShopCostModifier = row[8].Parse<float>();
            int chrCustomizationId = row[9].Parse<int>();
            int chrCustomizationReqId = row[10].Parse<int>();
            int uiOrderIndex = row[11].Parse<int>();

            HotfixRecord record = new HotfixRecord();
            record.Status = HotfixStatus.Valid;
            record.TableHash = DB2Hash.ChrCustomizationOption;
            record.HotfixId = HotfixChrCustomizationOptionBegin + counter;
            record.UniqueId = record.HotfixId;
            record.RecordId = id;
            record.HotfixContent.WriteCString(name);
            record.HotfixContent.WriteInt32((int)id);
            record.HotfixContent.WriteUInt16(secondaryId);
            record.HotfixContent.WriteInt32(flags);
            record.HotfixContent.WriteInt32(chrModelId);
            record.HotfixContent.WriteInt32(sortIndex);
            record.HotfixContent.WriteInt32(chrCustomizationCategoryId);
            record.HotfixContent.WriteInt32(optionType);
            record.HotfixContent.WriteFloat(barberShopCostModifier);
            record.HotfixContent.WriteInt32(chrCustomizationId);
            record.HotfixContent.WriteInt32(chrCustomizationReqId);
            record.HotfixContent.WriteInt32(uiOrderIndex);
            Hotfixes[record.HotfixId] = record;
        }
    }
    #endregion


    // Data structures
    public sealed class BroadcastText
    {
        public uint Entry;
        public string MaleText = string.Empty;
        public string FemaleText = string.Empty;
        public uint Language;
        public ushort[] Emotes = new ushort[3];
        public ushort[] EmoteDelays = new ushort[3];
    }

    public sealed class ItemRecord
    {
        public int Id;
        public byte ClassId;
        public byte SubclassId;
        public byte Material;
        public sbyte InventoryType;
        public int RequiredLevel;
        public byte SheatheType;
        public ushort RandomProperty;
        public ushort ItemRandomSuffixGroupId;
        public sbyte SoundOverrideSubclassId;
        public ushort ScalingStatDistributionId;
        public int IconFileDataId;
        public byte ItemGroupSoundsId;
        public int ContentTuningId;
        public uint MaxDurability;
        public byte AmmoType;
        public byte[] DamageType = new byte[5];
        public short[] Resistances = new short[7];
        public ushort[] MinDamage = new ushort[5];
        public ushort[] MaxDamage = new ushort[5];
    }

    public sealed class ItemSparseRecord
    {
        public int Id;
        public long AllowableRace;
        public string Description = string.Empty;
        public string Name4 = string.Empty;
        public string Name3 = string.Empty;
        public string Name2 = string.Empty;
        public string Name1 = string.Empty;
        public float DmgVariance = 1;
        public uint DurationInInventory;
        public float QualityModifier;
        public uint BagFamily;
        public float RangeMod;
        public float[] StatPercentageOfSocket = new float[10];
        public int[] StatPercentEditor = new int[10];
        public int Stackable;
        public int MaxCount;
        public uint RequiredAbility;
        public uint SellPrice;
        public uint BuyPrice;
        public uint VendorStackCount = 1;
        public float PriceVariance = 1;
        public float PriceRandomValue = 1;
        public uint[] Flags = new uint[4];
        public int OppositeFactionItemId;
        public uint MaxDurability;
        public ushort ItemNameDescriptionId;
        public ushort RequiredTransmogHoliday;
        public ushort RequiredHoliday;
        public ushort LimitCategory;
        public ushort GemProperties;
        public ushort SocketMatchEnchantmentId;
        public ushort TotemCategoryId;
        public ushort InstanceBound;
        public ushort[] ZoneBound = new ushort[2];
        public ushort ItemSet;
        public ushort LockId;
        public ushort StartQuestId;
        public ushort PageText;
        public ushort Delay;
        public ushort RequiredReputationId;
        public ushort RequiredSkillRank;
        public ushort RequiredSkill;
        public ushort ItemLevel;
        public short AllowableClass;
        public ushort ItemRandomSuffixGroupId;
        public ushort RandomProperty;
        public ushort[] MinDamage = new ushort[5];
        public ushort[] MaxDamage = new ushort[5];
        public short[] Resistances = new short[7];
        public ushort ScalingStatDistributionId;
        public byte ExpansionId = 254;
        public byte ArtifactId;
        public byte SpellWeight;
        public byte SpellWeightCategory;
        public byte[] SocketType = new byte[3];
        public byte SheatheType;
        public byte Material;
        public byte PageMaterial;
        public byte PageLanguage;
        public byte Bonding;
        public byte DamageType;
        public sbyte[] StatType = new sbyte[10];
        public byte ContainerSlots;
        public byte RequiredReputationRank;
        public byte RequiredCityRank;
        public byte RequiredHonorRank;
        public byte InventoryType;
        public byte OverallQualityId;
        public byte AmmoType;
        // short, not sbyte: WotLK raid gear exceeds a signed byte (item 51219
        // Sanctified Ymirjar Lord's Breastplate is +162 Str / +219 Sta) and the
        // V3_4_3 wire field is Int16. Older layouts still narrow on write.
        public short[] StatValue = new short[10];
        public sbyte RequiredLevel;
    }

    public sealed class ItemAppearance
    {
        public int Id;
        public byte DisplayType;
        public int ItemDisplayInfoID;
        public int DefaultIconFileDataID;
        public int UiOrder;
    }
    public sealed class ItemModifiedAppearance
    {
        public int Id;
        public int ItemID;
        public int ItemAppearanceModifierID;
        public int ItemAppearanceID;
        public int OrderIndex;
        public int TransmogSourceTypeEnum;
    }
    public sealed class ItemEffect
    {
        public int Id;
        public byte LegacySlotIndex;
        public sbyte TriggerType;
        public short Charges;
        public int CoolDownMSec;
        public int CategoryCoolDownMSec;
        public ushort SpellCategoryID;
        public int SpellID;
        public ushort ChrSpecializationID;
        public int ParentItemID;
    }
    public sealed class ItemSpellsData
    {
        public int Id;
        public int Category;
        public int RecoveryTime;
        public int CategoryRecoveryTime;
    }
    public sealed class Battleground
    {
        public bool IsArena;
        public List<uint> MapIds = new List<uint>();
    }
    public sealed class TaxiPath
    {
        public uint Id;
        public uint From;
        public uint To;
        public int Cost;
    }
    public sealed class TaxiNode
    {
        public uint Id;
        public uint mapId;
        public float x, y, z;
    }
    public sealed class TaxiPathNode
    {
        public uint Id;
        public uint pathId;
        public uint nodeIndex;
        public uint mapId;
        public float x, y, z;
        public uint flags;
        public uint delay;
    }
    public sealed class ChatChannel
    {
        public uint Id;
        public ChannelFlags Flags;
        public string Name = string.Empty;
    }

    public record CreatureDisplayInfo(uint ModelId, float DisplayScale);
    public readonly record struct BattlePetSpeciesInfo(uint SpeciesId, uint CreatureId, uint Flags);
    public record CreatureModelCollisionHeight(float ModelScale, float Height, float MountHeight);

    // Hotfix structures
    public sealed class AreaTrigger
    {
        public string Message = string.Empty;
        public float PositionX;
        public float PositionY;
        public float PositionZ;
        public uint Id;
        public ushort MapId;
        public byte PhaseUseFlags;
        public ushort PhaseId;
        public ushort PhaseGroupId;
        public float Radius;
        public float BoxLength;
        public float BoxWidth;
        public float BoxHeight;
        public float BoxYaw;
        public byte ShapeType;
        public ushort ShapeId;
        public ushort ActionSetId;
        public byte Flags;
    }
}