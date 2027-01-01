using HermesProxy.Auth;
using HermesProxy.Configuration.Options;
using HermesProxy.World;
using HermesProxy.World.Client;
using HermesProxy.World.Enums;
using HermesProxy.World.Objects;
using HermesProxy.World.Outbox;
using HermesProxy.World.Server;
using HermesProxy.World.Server.Packets;
using HermesProxy.World.Session;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Linq;
using System.Text;
using System.Threading;
using Framework.Realm;
using ArenaTeamInspectData = HermesProxy.World.Server.Packets.ArenaTeamInspectData;
using System;

namespace HermesProxy;

public class PlayerCache
{
    public string? Name;
    public Race RaceId = Race.None;
    public Class ClassId = Class.None;
    public Gender SexId = Gender.None;
    public byte Level = 0;
}

public sealed class OwnCharacterInfo : PlayerCache
{
    public WowGuid128 AccountId;
    public WowGuid128 CharacterGuid;
    public Realm Realm = null!;
    public ulong LastLoginUnixSec;
    public uint MapId;
}

public sealed class TradeSession
{
    public static uint GlobalTradeIdCounter; // Fallback for pre 2.0.0 servers
    public uint TradeId;

    public WowGuid128 Partner;
    public WowGuid128 PartnerAccount;

    public uint ClientStateIndex = 1; // incremented for every update on our side
    public uint ServerStateIndex = 1; // incremented by any trade action
}

// Death Knight rune snapshot. Allocated only for DK players on V3_4_3, where
// the modern client expects rune state inside ActivePlayerData (CREATE) and in
// SpellCastData.RemainingRunes (per cast). The legacy 3.3.5 server delivers
// state via SMSG_RESYNC_RUNES / SMSG_CONVERT_RUNE / SMSG_ADD_RUNE_POWER plus
// embedded CastFlag.RuneInfo; those handlers mutate this snapshot.
public sealed class RuneStateData
{
    public const int MaxRunes = 6;

    // Wire byte semantics confirmed against a CypherCore native V3_4_3 sniff:
    //   255 = rune is fully ready (cooldown elapsed)
    //     0 = rune is on full cooldown (just consumed)
    // Initialize to 255 so a freshly-allocated RuneState (e.g. on player login)
    // represents all 6 runes available.
    public readonly byte[] Cooldowns =
    {
        255, 255, 255, 255, 255, 255,
    };

    // Current rune type per slot: Blood=0, Unholy=1, Frost=2, Death=3 (TC convention).
    public readonly byte[] RuneTypes = { 0, 0, 1, 1, 2, 2 };

    // Last seen RunicPower value (from SMSG_POWER_UPDATE for the local player).
    // V3_4_3 SpellGo for rune-cost spells embeds a RemainingPower entry with
    // Type=RunicPower, Cost=<post-cast value>. We cache the most recent value so
    // we can inject it inline per CypherCore's wire shape.
    public int LastRunicPower;

    public byte RechargingRuneMask
    {
        get
        {
            byte mask = 0;
            for (int i = 0; i < MaxRunes; i++)
                if (Cooldowns[i] != 255)
                    mask |= (byte)(1 << i);
            return mask;
        }
    }

    public byte UsableRuneMask => (byte)(~RechargingRuneMask & 0x3F);
}

/// <summary>
/// One arena bracket's personal rated standing, as the 3.4.3 client asks for it.
/// </summary>
/// <remarks>
/// Only the five values 3.3.5a actually carries: the legacy arena-team player fields give personal
/// rating plus the weekly and season counters. The rest of the native bracket record — rounds,
/// tier, best-rating history — has no 3.3.5a equivalent and stays zero.
/// </remarks>
public class RatedBracketInfo
{
    public uint PersonalRating;
    public uint WeeklyPlayed;
    public uint WeeklyWon;
    public uint SeasonPlayed;
    public uint SeasonWon;
}

/// <summary>One open group-loot roll, as SMSG_LOOT_START_ROLL announced it.</summary>
public readonly record struct LootRollEntry(byte LootListID, uint ItemID, WowGuid128 LootObj, long ExpiresAt);

public sealed class GameSessionData
{
    // Back-reference to the owning session. Set by CreateNewGameSessionData. Used by writers
    // (e.g. ObjectUpdateBuilder) that need helpers on GlobalSessionData like
    // GetBnetAccountGuidForPlayer without threading the session through every call.
    public GlobalSessionData GlobalSession = null!;

    // The legacy server's offset from UTC, from the local time it sends at login.
    public System.TimeSpan? LegacyServerUtcOffset;

    /// <summary>
    /// Debug-only: the object cache should now be touched only by the session's owner thread. A
    /// playtest that never fires this is the evidence for deleting <see cref="ObjectCacheLock"/>.
    /// </summary>
    [System.Diagnostics.Conditional("DEBUG")]
    private void AssertObjectCacheOwner() => GlobalSession?.Executor.AssertOwner("object cache");
    public bool HasWsgHordeFlagCarrier;
    public bool HasWsgAllyFlagCarrier;
    public bool ChannelDisplayList;
    public bool ShowPlayedTime;
    public bool IsInFarSight;
    public bool IsInTaxiFlight;
    public bool IsWaitingForTaxiStart;
    public bool IsWaitingForNewWorld;
    public bool IsWaitingForWorldPortAck;
    public bool IsFirstEnterWorld;
    // Far teleports since the character entered the world; the 4.4 NEW_WORLD carries it.
    public int NewWorldCounter;
    public bool IsInWorld;
    // Purchased stable slots, learned from legacy MSG_LIST_STABLED_PETS. V3_4_3 keeps this
    // in ActivePlayerData, and the client greys out every slot it thinks is unpurchased,
    // so a hardcoded 0 here makes bought slots stay locked (issue #224).
    public byte NumStableSlots;
    // Stable master currently being talked to. Needed because a slot purchase has to
    // re-request the stable list to learn the new count (#224).
    public WowGuid128? LastStableMaster;
    // The PetStable last sent to a 4.4.2 client. Once it has one, every update of its group says
    // it is still there (or the client drops it), and a create of the player carries it again.
    internal PetStableData? PetStable;
    // A 4.3.4 server's pet bar as it last sent it and as the proxy's moves changed it, in its own
    // encoding (action in the low 24 bits, state in the high byte). A command or stance moves on
    // that server only as one two-slot packet, which the proxy builds from it.
    public uint[]? PetActionBarLegacy;
    // The slot a command or stance was picked up from, held back until it is dropped.
    public int PetActionPickup = -1;
    // The pet of the last rename the client asked for: a legacy server's refusal names only the
    // reason and the name, the modern client's names the pet as well.
    public WowGuid128 LastPetRenameGuid;
    public int LastPetRenameNumber;
    // The stable master whose window the proxy opened, until the client closes it: the list that
    // answers the open window's own request must not open it a second time.
    public WowGuid128 OpenStableMaster;
    public uint? CurrentMapId;
    public uint CurrentZoneId;
    public uint CurrentTaxiNode;
    public List<byte> UsableTaxiNodes = [];
    public uint PendingTransferMapId;

    // Non-zero while a pending map change is being driven by a transport the player is
    // standing on. The legacy SMSG_NEW_WORLD that follows carries a transport-relative
    // offset instead of an absolute position, so the position needs different handling.
    public uint TransferPendingShipEntry;
    public uint LastEnteredAreaTrigger;

    // Proximity area triggers for CurrentMapId, resolved lazily on the movement path so a map
    // change needs no extra hook. ProximityTriggersMapId is the map the array was resolved for;
    // ProximityTriggersInsideMask has one bit per entry, set while the player stands inside it,
    // so each entry fires once per entry rather than once per movement packet.
    public ProximityAreaTrigger[]? ProximityTriggers;
    public uint ProximityTriggersMapId;
    public uint ProximityTriggersInsideMask;
    public uint LastDispellSpellId;
    public string LeftChannelName = "";
    public bool IsPassingOnLoot;
    public ulong LastUsedEquipmentSetGuid;
    public int GroupUpdateCounter;
    public uint GroupReadyCheckResponses;
    public World.Server.Packets.PartyUpdate?[] CurrentGroups = new World.Server.Packets.PartyUpdate?[2];
    // Raid-frame tank/healer/dps assignments. AC never accepts CMSG_GROUP_SET_ROLES,
    // so the proxy keeps the last CMSG_SET_ROLE per guid and overlays it on GROUP_LIST.
    public Dictionary<WowGuid128, byte> GroupAssignedRoles = new();
    public bool WeWantToLeaveGroup; // Only send kick message when we dont initiated the group-leave
    public List<OwnCharacterInfo> OwnCharacters = [];

    // V3_4_3 SMSG_CREATE_CHAR.Guid synthesis. Legacy 3.3.5 SMSG_CHAR_CREATE is a
    // 1-byte response (code only) — but the V3_4_3 client uses the GUID in the
    // modern reply to auto-select the just-created char on the next char-list
    // render. We cache the requested name on CMSG_CREATE_CHARACTER, defer the
    // modern SMSG_CREATE_CHAR until we issue our own internal CMSG_CHAR_ENUM,
    // look up the FirstLogin entry by name, and stamp its GUID into the reply.
    public string? PendingCreateCharName;
    public byte? PendingCreateCharLegacyResult;
    public bool IsInternalCharEnumPending;
    public WowGuid128 CurrentPlayerGuid;
    public long CurrentPlayerCreateTime;
    public OwnCharacterInfo? CurrentPlayerInfo;
    public CurrentPlayerStorage CurrentPlayerStorage = null!;
    public uint CurrentGuildCreateTime;
    public uint CurrentGuildNumAccounts;
    public WowGuid128 CurrentInteractedWithNPC;

    /// <summary>The name of the exact-match auction search last sent; null after any other search.</summary>
    public string? AuctionExactMatchName;

    private World.Server.Systems.RetailAuctionHouse? _retailAuctions;

    /// <summary>The 4.4.2 client's auction house searches. Created on its first request.</summary>
    internal World.Server.Systems.RetailAuctionHouse RetailAuctions
        => _retailAuctions ??= new(new World.Server.Systems.SessionRetailAuctionWire(GlobalSession));

    private World.GuildClub? _guildClub;

    /// <summary>The player's guild as the 4.4.2 client knows it, a Battle.net club.</summary>
    internal World.GuildClub GuildClub => _guildClub ??= new(this);
    public readonly Dictionary<uint, int> GossipQuestTypesById = new();
    public uint AwaitingQuestRewardId;
    public WowGuid128 AwaitingQuestGiver = WowGuid128.Empty;
    public bool JustSentOfferReward;
    public bool JustSentRequestItems;
    public HermesProxy.World.Server.Packets.QuestGiverRequestItems? LastRequestItems;
    public GossipMessagePkt? LastGossip;
    public QuestGiverQuestListMessage? LastQuestList;
    public QuestGiverQuestDetails? LastQuestDetails;
    public bool QuestDetailsOpen;
    public bool JustLeftGossipForDetails;
    // Last (quest, item) count pushed to the client as SMSG_QUEST_UPDATE_ADD_CREDIT.
    // Resends are skipped so an unrelated pickup does not replay every objective toast.
    public readonly Dictionary<(uint QuestId, uint ItemId), ushort> SentItemQuestCredits = new();
    public readonly HashSet<uint> RequestedQuestTemplateIds = new();
    public bool InventoryChangedSinceQuestResync;

    /// The last currency snapshot published to the client, so an unchanged inventory does not
    /// re-emit SMSG_SETUP_CURRENCY on every item update, and so a currency the client has already
    /// seen can be republished at zero instead of silently vanishing when the last one is spent.
    public Dictionary<uint, uint>? LastPublishedCurrencies;
    public WowGuid128 CurrentInteractedWithGO;
    // Per-slot QuestID cache used by ReadQuestLogEntry. Legacy 3.3.5a often sends
    // partial Values updates where StateFlags / Progress changes but the QuestID
    // field isn't re-marked dirty. Without this cache, those partial updates
    // produce QuestLog entries with QuestID=null which our writer treats as
    // empty slots — making active quests "disappear" from the V3_4_3 client log.
    public readonly int[] QuestLogQuestIDs = new int[QuestConst.MaxQuestLogSize];
    // Last known 3.4.3 objective counters per log slot. AC often sends a
    // StateFlags-only Values update (item turn-in flips complete). The writer
    // emits all 24 counters, so missing inbound progress would wipe ADD_CREDIT.
    public readonly short[] QuestLogProgress = new short[QuestConst.MaxQuestLogSize * QuestConst.MaxQuestCounts];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    Span<short> QuestLogProgressSlot(int slot) =>
        QuestLogProgress.AsSpan(slot * QuestConst.MaxQuestCounts, QuestConst.MaxQuestCounts);

    public void ClearQuestLogProgress(int slot)
    {
        if ((uint)slot < (uint)QuestConst.MaxQuestLogSize)
            QuestLogProgressSlot(slot).Clear();
    }

    public void RememberQuestLogProgress(int slot, QuestLog log)
    {
        if ((uint)slot >= (uint)QuestConst.MaxQuestLogSize)
            return;
        Span<short> dest = QuestLogProgressSlot(slot);
        for (int i = 0; i < dest.Length; i++)
        {
            if (log.ObjectiveProgress[i].HasValue)
                dest[i] = log.ObjectiveProgress[i]!.Value;
        }
    }

    /// <summary>
    /// Fills counters the inbound update did not carry. A null counter means "not in this
    /// update", so the cached value stands; a counter the server really cleared arrives as 0,
    /// not null. Returns how many non-zero counters were recovered.
    /// </summary>
    public int RestoreQuestLogProgress(int slot, QuestLog log)
    {
        if ((uint)slot >= (uint)QuestConst.MaxQuestLogSize)
            return 0;
        Span<short> src = QuestLogProgressSlot(slot);
        int recovered = 0;
        for (int i = 0; i < src.Length; i++)
        {
            if (log.ObjectiveProgress[i].HasValue)
                continue;
            log.ObjectiveProgress[i] = src[i];
            if (src[i] != 0)
                recovered++;
        }
        return recovered;
    }

    public void RememberObjectiveCount(uint questId, QuestObjectiveType type, int objectId, short count)
    {
        for (int slot = 0; slot < QuestLogQuestIDs.Length; slot++)
        {
            if (QuestLogQuestIDs[slot] != (int)questId)
                continue;
            QuestTemplate? template = GameData.GetQuestTemplate(questId);
            if (template == null)
            {
                if (type != QuestObjectiveType.Item)
                    QuestLogProgressSlot(slot)[0] = count;
                return;
            }
            foreach (QuestObjective obj in template.Objectives)
            {
                if (obj.Type != type || obj.ObjectID != objectId)
                    continue;
                if ((uint)obj.StorageIndex < (uint)QuestConst.MaxQuestCounts)
                    QuestLogProgressSlot(slot)[obj.StorageIndex] = count;
                return;
            }
        }
    }

    // Drops every per-quest cache keyed on a quest that just left the log, so
    // re-accepting it later starts from a clean slate instead of a stale count.
    public void ForgetQuestState(uint questId)
    {
        if (questId == 0)
            return;

        RequestedQuestTemplateIds.Remove(questId);
        GossipQuestTypesById.Remove(questId);
        for (int slot = 0; slot < QuestLogQuestIDs.Length; slot++)
        {
            if (QuestLogQuestIDs[slot] == (int)questId)
                ClearQuestLogProgress(slot);
        }
        if (SentItemQuestCredits.Count == 0)
            return;
        foreach (var key in SentItemQuestCredits.Keys.ToList())
        {
            if (key.QuestId == questId)
                SentItemQuestCredits.Remove(key);
        }
    }

    public void ClearQuestRewardWait()
    {
        AwaitingQuestRewardId = 0;
        AwaitingQuestGiver = WowGuid128.Empty;
        LastRequestItems = null;
        JustSentOfferReward = false;
        JustSentRequestItems = false;
    }

    public void CloseQuestDetails()
    {
        QuestDetailsOpen = false;
        JustLeftGossipForDetails = false;
        LastQuestDetails = null;
    }
    public uint LastWhoRequestId;
    public WowGuid128 CurrentPetGuid;
    public WowGuid64[] TotemGuids = new WowGuid64[4];   // by SMSG_TOTEM_CREATED slot
    public WowGuid64 CurrentAttackTarget;        // active CMSG_ATTACK_SWING victim; see MeleeAttackOrder
    public uint[] CurrentArenaTeamIds = new uint[3];
    // Personal rated standing per arena bracket, mirrored from the legacy arena-team player
    // fields. The 3.4.3 client asks for this with CMSG_REQUEST_RATED_PVP_INFO every time the PvP
    // panel opens and renders its bracket tiles from the reply, so it has to be answerable at any
    // moment rather than only while an update is being parsed.
    public RatedBracketInfo[] CurrentArenaBrackets = [new(), new(), new()];
    public ConcurrentQueue<ClientCastRequest> PendingNormalCasts = new();  // regular spell casts (queue for proper FIFO handling)
    public ClientCastRequest? CurrentClientNextMeleeCast; // next melee spells (Raptor Strike, Heroic Strike, etc.)
    public ClientCastRequest? CurrentClientAutoRepeatCast; // auto repeat spells (Auto Shot, Shoot, etc.)
    // SPELL_GO dequeues the pending cast. AC EffectDuel (and other hit-time
    // checks) then send SMSG_CAST_FAILED. Keep the last completed one so that
    // fail can still be forwarded instead of disappearing. On 3.3.5a and 4.3.4 a cast
    // that SMSG_CAST_FAILED refused is kept here too, for the failures sent after it.
    public ClientCastRequest? LastCompletedNormalCast;
    // Set when the player's create goes to the client, cleared by the first movement packet the
    // client sends without Falling. See MovementHandler.SendOwnCanFlyChange.
    public bool OwnSpawnFallPending;
    // Whether the player's last movement report to a vanilla server was falling. See
    // MovementSystem.ReportLeftOutLanding.
    public bool OwnMoverReportedFalling;
    public ConcurrentQueue<ClientCastRequest> PendingPetCasts = new();  // pet spell casts (queue for proper FIFO handling)
    public WowGuid64 LastLootTargetGuid;
    public List<WowGuid128>? MasterLootCandidates;
    public WowGuid64 LastMasterLootSentTarget;
    // V3_4_3 only: legacy 3.3.5a backends emit SMSG_LOOT_RELEASE mid-drain (after each
    // auto-looted item), which closes the modern client's loot session before subsequent
    // SMSG_LOOT_REMOVED packets can clear the remaining slots. We track which legacy
    // LootListIDs are still un-drained, plus coins, to recognize a genuinely-drained
    // session, and a flag for client-initiated releases. The list also doubles as the
    // slot-translation table for TC 3.3.5 master's auto-loot, which echoes the *clicked*
    // slot byte for every drained item rather than the real per-item slot.
    public bool ExpectingLootReleaseResponse;
    public List<byte> RemainingLootSlots = new();
    // 4.3.4 only: the currency slots of the open loot. They count from the same list as the
    // items, and a 4.3.4 server hands one out only on CMSG_LOOT_CURRENCY.
    public List<byte> RemainingLootCurrencySlots = new();
    public uint RemainingLootCoins;
    public bool LootDrained => RemainingLootSlots.Count == 0 && RemainingLootCurrencySlots.Count == 0 && RemainingLootCoins == 0;
    // V3_4_3 only: set when HandleLootItem pre-claims coins via an injected CMSG_LOOT_MONEY
    // (TC 3.3.5 master closes the loot session after auto-looting items, orphaning any
    // un-claimed coins). The next CMSG_LOOT_MONEY from the modern client is the redundant
    // half of the client's auto-loot pair and must be suppressed to avoid "+0 copper"
    // feedback when the legacy session is already drained.
    public bool LootMoneyPreClaimed;
    public List<int> ActionButtons = [];
    public ushort[] ActiveGlyphs = new ushort[LegacyVersion.ExpansionVersion >= 4 ? PlayerConst.MaxGlyphSlotsCata : PlayerConst.MaxGlyphSlots];
    // Per-class GlyphSlot.dbc record IDs, read from legacy PLAYER_FIELD_GLYPH_SLOTS_1..6.
    // Default {21..26} preserves prior hardcoded behavior until the legacy server's first
    // Values update arrives. The V3_4_3 client renders UI position + Major/Minor from these.
    // A 4.x server has three more, the prime slots.
    public uint[] ActiveGlyphSlotIds = LegacyVersion.ExpansionVersion >= 4 ? [21, 22, 23, 24, 25, 26, 41, 42, 43] : [21, 22, 23, 24, 25, 26];
    // One bit per slot: nine of them on a 4.x server.
    public ushort GlyphsEnabled;
    // A 4.3.4 player's archaeology, two uint16 per field in eight fields each: the project of
    // every race (PLAYER_FIELD_RESEARCHING_1) and the dig sites (PLAYER_FIELD_RESERACH_SITE_1),
    // 0 for none. Dirty sends them again in the next player Values update.
    public ushort[] ResearchProjects = new ushort[16];
    public ushort[] ResearchSites = new ushort[16];
    public bool ResearchDirty;
    // A 4.3.4 player's completed archaeology projects (SMSG_SETUP_RESEARCH_HISTORY at login, then
    // SMSG_RESEARCH_COMPLETE per solve): the 4.4.2 client keeps them in ActivePlayerData.
    public List<(uint ProjectId, long FirstCompleted, uint Count)> ResearchHistory = [];
    public bool ResearchHistoryDirty;
    // Set true when ActiveGlyphs[6] changes (talent push, spec switch, glyph apply/remove
    // via legacy PLAYER_FIELD_GLYPHS_1..6). Consumed by V3_4_3 ObjectUpdateBuilder, which
    // writes the new GlyphSlots in the next player Values update. Without this re-emit,
    // the modern client's UnitData.GlyphSlots stays stale after a spec switch and the
    // "already applied this glyph" check fires against the previous spec's glyphs.
    public bool ActiveGlyphsDirty;
    // Last-received talent state from legacy SMSG_UPDATE_TALENT_DATA. Populated by
    // WorldClient.HandleTalentsInfoUpdate; consumed by CharacterHandler.HandleLoginVerifyWorld
    // (V3_4_3) so a relog re-emits real data without waiting for the legacy server's
    // post-login push.
    public TalentInfoCache? TalentInfo;
    // Companion / battle-pet journal. KnownSpells is the full legacy spellbook
    // (SMSG_SEND_KNOWN_SPELLS + SMSG_LEARNED_SPELL). BattlePetGuidToSummonSpell
    // is rebuilt whenever we emit SMSG_BATTLE_PET_JOURNAL.
    public HashSet<uint> KnownSpells = [];

    /// <summary>
    /// The open group-loot rolls, in the order they started.
    ///
    /// 3.3.5a only sends the loot object in SMSG_LOOT_START_ROLL and SMSG_LOOT_ALL_PASSED
    /// (both use <c>roll.itemGUID</c>). The result packets pass <c>ObjectGuid::Empty</c> —
    /// see AzerothCore Group.cpp SendLootRoll / SendLootRollWon — so forwarding what the
    /// wire carries gave the modern client a roll for a loot object it had never been told
    /// about, and it could not tie the roll back to the open dialog. Native 3.4.3 repeats
    /// the same guid in every packet of the roll. Issue #162.
    ///
    /// The slot alone does not find a roll: it counts within one corpse, so two corpses looted
    /// together each have a slot 0, and the item tells those apart. The same item in the same slot
    /// twice cannot be told apart on the wire, and the older roll is taken.
    ///
    /// A roll can end without a word, when the server drops it with its corpse, and an entry left
    /// behind would take the votes of the next roll of that item. So an entry expires, at twice the
    /// roll's time: AzerothCore overruns it (89 s for a 60 s roll on a live session).
    /// </summary>
    public List<LootRollEntry> LootRolls = [];

    /// <summary>
    /// Whether the legacy server still has us subscribed to guild-bank delta updates.
    ///
    /// AzerothCore subscribes on CMSG_GUILD_BANKER_ACTIVATE (Guild::SendBankTabsInfo) and
    /// deliberately unsubscribes on every permissions query (Guild::SendPermissions —
    /// "the only reliable way to handle /reload"). The 3.4.3 client sends
    /// CMSG_GUILD_PERMISSIONS_QUERY regularly and never sends an activate of its own, so
    /// the proxy has to re-activate after each permissions query or post-move deltas stop
    /// arriving. Re-sending it on *every* tab query instead made the server answer with a
    /// full tab-0 list that dragged the UI back, which is why the "Buy new guild bank tab"
    /// slot could never be opened. Issue #157.
    /// </summary>
    public bool GuildBankSubscribed;

    /// <summary>
    /// Number of guild bank tabs actually purchased, from the last SMSG_GUILD_BANK_QUERY_RESULTS
    /// that carried the tab list. A query for an index at or beyond this is the client opening
    /// the purchase slot rather than a real tab.
    /// </summary>
    public int GuildBankPurchasedTabs;
    public Dictionary<WowGuid128, uint> BattlePetGuidToSummonSpell = [];
    public WowGuid128 SummonedBattlePetGuid;
    public WowGuid128 SummonedCompanionCreatureGuid;
    public WowGuid64 SummonedCompanionLegacyGuid;
    public CollectionFavorites? CollectionFavorites;
    public uint[] LastSentUsableToys = [];
    // V3_4_3 DK rune snapshot. Null for non-DK or non-V3_4_3 sessions; allocated by
    // CharacterHandler.HandlePlayerLogin when the chosen char is a DK and the modern
    // client is V3_4_3_54261. Read by V3_4_3 ObjectUpdateBuilder (CREATE path) and
    // mutated by the rune handlers in SpellHandler.
    public RuneStateData? RuneState;
    public Dictionary<WowGuid128, Dictionary<byte, int>> UnitAuraDurationUpdateTime = [];
    public Dictionary<WowGuid128, Dictionary<byte, int>> UnitAuraDurationLeft = [];
    public Dictionary<WowGuid128, Dictionary<byte, int>> UnitAuraDurationFull = [];
    public Dictionary<WowGuid128, Dictionary<byte, WowGuid128>> UnitAuraCaster = [];
    public Dictionary<WowGuid128, PlayerCache> CachedPlayers = [];
    public HashSet<WowGuid128> IgnoredPlayers = [];
    public Dictionary<WowGuid128, uint> PlayerGuildIds = [];
    public readonly Lock ObjectCacheLock = new();
    public Dictionary<WowGuid128, Dictionary<int, UpdateField>> ObjectCacheLegacy = [];
    public Dictionary<WowGuid128, UpdateFieldsArray> ObjectCacheModern = [];
    // Current player's legacy/modern explored-zone shadows, for the TBC/WotLK/Classic AreaBit
    // remap. Kept out of ObjectCacheModern because the remapped words may differ from the raw
    // legacy values and only changed words should be sent.
    internal ExploredZoneState? ExploredZoneState;
    public Dictionary<WowGuid128, ObjectType> OriginalObjectTypes = [];
    public Dictionary<WowGuid128, uint[]> ItemGems = [];
    public Dictionary<WowGuid128, Class> CreatureClasses = [];
    // 4.4.2: the creatures created with the FVendor_C fragment, and its flags. Their values
    // updates have to keep the fragment active. Written and read by the update builder only.
    public Dictionary<WowGuid128, int> VendorFragmentFlags = [];

    public Dictionary<string, int> ChannelIds = [];
    public Dictionary<int, string> ChannelNamesById = [];
    // The member list in the client's channel window, which only the channel it shows keeps.
    public string? ShownChannel;
    public HashSet<WowGuid128> ShownChannelMembers = [];
    public Dictionary<uint, uint> ItemBuyCount = [];
    public Dictionary<uint, uint> RealSpellToLearnSpell = [];
    public Dictionary<uint, ArenaTeamData> ArenaTeams = [];
    public Dictionary<uint, string> ItemTexts = [];
    // Pre-3.3.0 legacy keys a letter body by item_text id and carries that id on the item;
    // the modern client only ever asks by item GUID. Both directions of that translation.
    public Dictionary<WowGuid128, uint> ItemTextIds = [];
    public Dictionary<uint, List<WowGuid128>> PendingItemTextQueries = [];
    public Dictionary<uint, uint> BattleFieldQueueTypes = [];
    public Dictionary<uint, byte> BattleFieldQueueArenaTypes = [];
    public Dictionary<uint, byte> BattleFieldQueueBracketIds = [];
    public Dictionary<uint, long> BattleFieldQueueTimes = [];
    public Dictionary<uint, uint> BattleFieldQueueJoinTimes = [];
    // A 4.3.4 battlefield's GUID, by battle: its client answers with it (TrinityCore 4.3.4 leaves it empty).
    public Dictionary<uint, ulong> BattlefieldMgrGuids = [];
    // The roles the last battleground join was sent with: a 4.3.4 invitation does not say them back.
    public byte BattlefieldJoinRoles;
    // A 4.3.4 battleground's clock: when it runs out by the server's time, and on which map.
    public long BattlegroundClockEnd;
    public uint? BattlegroundClockMap;
    // What a random battleground pays now, from a 4.3.4 battlefield list (whole points): a 4.3.4
    // server says it there and not in its answer to CMSG_REQUEST_PVP_REWARDS.
    public (int WinHonor, int WinConquest, int LossHonor)? CataRandomBattlegroundRewards;
    // The same from a 3.3.5a battlefield list (whole points). A 3.3.5a server has no
    // CMSG_REQUEST_PVP_REWARDS; the proxy answers it with these.
    public (int WinHonor, int WinArena, int LossHonor)? WotLKBattlegroundRewards;
    // The legacy server's unix time minus this machine's, from the last time query that went by.
    public long LegacyServerClockOffset;
    public Dictionary<uint, uint> DailyQuestsDone = [];
    public HashSet<WowGuid128> FlagCarrierGuids = [];
    public Dictionary<WowGuid64, ushort> ObjectSpawnCount = [];

    // GameObjects already established as WMO map objects, i.e. that need GO_FLAG_MAP_OBJECT.
    // A Values update only carries the type and display when its mask happened to include
    // GAMEOBJECT_BYTES_1 / GAMEOBJECT_DISPLAYID, so the flag cannot be re-derived from a
    // delta alone. Only transports and destructible buildings ever land here.
    public HashSet<WowGuid128> WmoMapObjectGuids = [];

    // Type 11 GAMEOBJECT_TYPE_TRANSPORT objects with a stop frame, whose parking and
    // sailing the proxy drives on the modern client. TrinityCore 3.3.5a does not relocate
    // them; AzerothCore does, but its modern client still needs the same stop-frame state
    // and deadline to stay in phase. Captured from the create: a later state flip
    // arrives as a Values update carrying only GAMEOBJECT_BYTES_1, so the stop frame it has
    // to sail to is no longer on the wire, and a rider's deck-relative offset can only be
    // derived from where the deck actually is. Keyed by the modern guid; a struct value so
    // registering a boat does not allocate. Emptied at every world port (HandleNewWorld).
    public Dictionary<WowGuid128, SynthesizedTransport> SynthesizedTransports = [];

    // The transport guid the client last reported in its own movement, so boarding and
    // leaving can be logged as transitions rather than on every packet.
    public WowGuid128 LastReportedTransportGuid;

    // The proxy's own hold on the player's gravity while it sits in a vehicle seat it took on a
    // transport, and whether the server has gravity off for the player on its own account, in
    // which case the proxy leaves it alone. See SeatGravity.
    public World.Client.SeatGravityState SeatGravity;
    public bool ServerDisabledGravity;

    // gameobject_template.data[18] (destructibleData -> DestructibleModelData.db2 id) keyed by
    // GameObject entry, harvested from SMSG_QUERY_GAME_OBJECT_RESPONSE as it passes through.
    // A V3_4_3 client resolves a type-33 object's model through this id and will draw nothing
    // without a valid one. See the ParentRotation handling in UpdateHandler. Issue #184.
    public Dictionary<uint, int> DestructibleModelIdByEntry = [];

    // gameobject_template lock id keyed by GameObject entry, harvested from the same
    // SMSG_QUERY_GAME_OBJECT_RESPONSE. Concurrent where DestructibleModelIdByEntry is not:
    // this one is written on the WorldClient thread and read on the WorldSocket thread when
    // a GO-targeted lock-open cast is rewritten. See GameObjectLockRemap, issue #269.
    public readonly ConcurrentDictionary<uint, uint> GoLockIdByEntry = new();

    // Entries the proxy has already asked the legacy server about itself. The modern client
    // only sends CMSG_QUERY_GAME_OBJECT on a cold Cache/WDB, so the lock ids above cannot
    // depend on it having asked. Issue #269.
    public readonly ConcurrentDictionary<uint, byte> GoLockTemplateRequested = new();

    // Transport and destructible building entries the proxy has asked the legacy server about:
    // the client learns a transport's path id from the relayed answer, and the model id lands in
    // DestructibleModelIdByEntry above. Written and read only by the update handler.
    public readonly HashSet<uint> TransportTemplateRequested = [];
    public HashSet<WowGuid64> DespawnedGameObjects = [];
    // The legacy server's current selected dungeon difficulty (Normal or Heroic), as sent on
    // login and changed by the client. Used to filter TBC instance portal doodads the modern
    // client no longer filters itself.
    public DifficultyLegacy LegacyDungeonDifficulty = DifficultyLegacy.Normal;
    // TBC 2.5.x shows both the normal portal doodad and the heroic skull icon when both are
    // forwarded, so the skull icon's create is withheld in normal mode and re-emitted if the
    // player switches to heroic. Keyed by modern guid.
    public Dictionary<WowGuid128, ObjectUpdate> TbcPortalIconUpdates = [];
    public HashSet<WowGuid128> VisibleTbcPortalIcons = [];
    public HashSet<WowGuid128> HunterPetGuids = [];
    // NPCs whose window a 4.3.4 client opened from an NPC flag alone and the 4.4.2 client opens
    // when told to after a gossip hello (NpcSystem): the reforger and the transmogrifier.
    public Dictionary<WowGuid128, PlayerInteractionType> GossipInteractions = [];

    // Pet GUID translation tables for cMaNGOS-style backends. MaNGOS-era TBC/WotLK
    // encodes Pet GUIDs with pet_number (a per-character spawn counter) in the entry
    // slot, while the modern client expects creature_template.entry there. The legacy
    // server's OBJECT_FIELD_ENTRY does carry the real entry, so on the first
    // CreateObject for a pet we register the mapping and rewrite the modern GUID.
    // On TC backends pet_number == real entry, so the rewrite branch is skipped.
    // All access guarded by ObjectCacheLock to match ObjectCacheLegacy/Modern style.
    public Dictionary<WowGuid64, uint> PetRealEntryByLegacyGuid = [];
    public Dictionary<WowGuid128, WowGuid64> PetLegacyGuidByModern = [];
    public Dictionary<uint, WowGuid128> PetModernGuidByNumber = [];
    // SMSG_QUERY_PET_NAME_RESPONSE identifies the pet only by the pet_number the request carried
    // (AzerothCore, cMaNGOS and VMaNGOS all echo it straight back), and every response answers a
    // request we sent. Remembering which modern guid each outgoing number stood for is what makes
    // the response routable even when the pet's create has not registered that number yet, which
    // is every pet on a fresh GameState (issue #299).
    public Dictionary<uint, WowGuid128> PetNameQueryGuidByNumber = [];
    // GUIDs for which we've successfully forwarded a modern CreateObject to the V3_4_3
    // client. Used by the Values-update filter so we don't ship deltas for objects the
    // client doesn't have in its world model — those would round-trip as
    // CMSG_OBJECT_UPDATE_FAILED rejections (e.g. Transports we filter at create time).
    public HashSet<WowGuid128> ClientKnownGuids = [];

    /// <summary>
    /// Whether the client has been given its own player object. Mirrors
    /// <c>ClientKnownGuids.Contains(CurrentPlayerGuid)</c>, but readable from a socket thread: the
    /// set is mutated on the legacy thread and enumerating it from another is not safe. Set when
    /// the player's create is registered, cleared when the client's world is torn down.
    /// </summary>
    public volatile bool ClientHasPlayerObject;

    /// <summary>
    /// Whether the client has been given the object for <see cref="CurrentPetGuid"/>. Same reason
    /// as <see cref="ClientHasPlayerObject"/>: readable from a socket thread.
    /// </summary>
    public volatile bool ClientHasPetObject;

    /// <summary>
    /// <see cref="Environment.TickCount64"/> when <see cref="CurrentPetGuid"/> last changed, so the
    /// diagnostic that watches the summon window can stop after it. Without a bound, a pet guid
    /// whose create never arrives -- a charm that ended, a dismiss the proxy did not see -- would
    /// make every later packet log a line.
    /// </summary>
    public long PetGuidSetAt;
    public Dictionary<WowGuid128, ArenaTeamInspectData[]> PlayerArenaTeams = [];
    public HashSet<string> AddonPrefixes = [];
    public Dictionary<byte, Dictionary<byte, int>> FlatSpellMods = [];
    public Dictionary<byte, Dictionary<byte, int>> PctSpellMods = [];
    public Dictionary<WowGuid128, Dictionary<uint, WowGuid128>> LastAuraCasterOnTarget = [];

    // Live aura state per unit, keyed by slot. Updated on every legacy SMSG_AURA_UPDATE
    // (and SMSG_AURA_UPDATE_ALL clears the unit's dict before reapplying). Used by the
    // post-CreateObject deferred-flush to re-send the player's auras AFTER the V3_4_3
    // client has created the player object — pre-Create aura updates are dropped client-
    // side, and the cached legacy UNIT_FIELD_AURA fields don't carry SMSG_AURA_UPDATE
    // payloads (TC sends shapeshift / debuff state via the aura packet, not via the
    // CreateObject's UnitData), so a separate authoritative tracker is required.
    public Dictionary<WowGuid128, Dictionary<byte, AuraInfo>> KnownAuras = [];

    /// <summary>
    /// Vehicle.dbc id of each unit the server has said is a vehicle, by guid. A 3.3.5a movement
    /// block names what a passenger rides but not that vehicle's id, which the modern transport
    /// block carries as VehicleRecID, so it is looked up here. Fed by a create's vehicle part and
    /// by SMSG_PLAYER_VEHICLE_DATA, forgotten with the object.
    /// </summary>
    public Dictionary<WowGuid128, uint> VehicleRecIds = [];

    /// <summary>The vehicle id of <paramref name="guid"/>, or 0 when it is not a known vehicle.</summary>
    public uint GetVehicleRecId(WowGuid128 guid) => VehicleRecIds.GetValueOrDefault(guid);

    /// <summary>Records the vehicle id of <paramref name="guid"/>; id 0 forgets it.</summary>
    public void SetVehicleRecId(WowGuid128 guid, uint vehicleId)
    {
        if (vehicleId != 0)
            VehicleRecIds[guid] = vehicleId;
        else
            VehicleRecIds.Remove(guid);
    }
    public TradeSession? CurrentTrade = null;
    // The client clears the trade slots it filled after the legacy server has already closed a
    // completed trade, so a trade action with no session is expected only while this is set.
    public bool TradeJustCompleted;
    public HashSet<uint> RequestedItemHotfixes = [];
    public HashSet<uint> RequestedItemSparseHotfixes = [];
    // Per item, the records (GameData.ItemRecordDeliveries) this client has been sent (#535).
    public Dictionary<uint, GameData.ItemRecordDelivery> SentItemRecords = [];

    // Cache of the last SMSG_INIT_WORLD_STATES we sent to the modern client. TC reference
    // re-emits INIT_WORLD_STATES AFTER the player CreateObject (#146 in World_login_parsed.txt),
    // but cmangos sends it earlier and we forward immediately. The deferred-flush re-emits this
    // cached copy AFTER the player Create so the V3_4_3 client sees TC's ordering.
    public InitWorldStates? LastInitWorldStates;

    // Dungeon IDs (low 24 bits of an LFG slot) the legacy backend listed in
    // SMSG_LFG_PLAYER_INFO, available and locked alike. The V3_4_3 client offers
    // content that shipped after 3.3.5a (Titan Rune Protocol), and queueing for it
    // makes the legacy server drop CMSG_LFG_JOIN without any reply, leaving the
    // client waiting forever. Used to answer those joins ourselves.
    // Roles the client asked for in CMSG_DF_JOIN / CMSG_DF_SET_ROLES. Legacy
    // SMSG_LFG_UPDATE_PLAYER carries no roles, but the modern DF frame checks
    // RequestedRoles against the queued dungeons: at 0 it greys out Leave Queue
    // with "Role unavailable for some dungeons". Native 3.4.3 echoes the stored
    // roles back (LFGHandler.cpp: sLFGMgr->GetRoles).
    // Last time a party-member state update was forwarded, per member. A bot-filled
    // battleground on AzerothCore produced 1,608 SMSG_PARTY_MEMBER_PARTIAL_STATE per
    // second (roughly 107 per member per second): every bot step re-sends position and
    // health for the whole raid. Only high-frequency-only updates are rate limited, and
    // only for members the client cannot see — AzerothCore sends this packet exclusively
    // to group members outside visibility range, so the data feeds raid frames and minimap
    // dots, never a rendered unit's position.
    // Interval is configurable: ThrottlingOptions.PartyMemberStateMinIntervalMs.
    public readonly Dictionary<WowGuid128, long> LastPartyMemberStateTickMs = new();

    // The options of each raid frame profile that only a 4.3.4 client has, by profile name, as the
    // server last sent them: handed back to it when the 4.4.2 client saves the profile.
    internal readonly Dictionary<string, CufLegacyOnlyOptions> CufOptionsKeptForServer = [];

    // The forced reactions of the session's player, by slot, as a client that keeps them in its
    // player object has them (see ForcedReactionSlots). Null until a server has sent one.
    internal ForcedReaction[]? ForcedReactionSlots;

    public byte LfgRequestedRoles;
    public readonly HashSet<uint> LfgKnownDungeonIds = new();
    // The slots the client was last told it is queued for (SMSG_LFG_UPDATE_STATUS).
    public List<uint> LfgQueuedSlots = [];

    // Dungeon ID -> the full LFG slot (dungeon ID with the type in the high byte) the legacy
    // backend used for it. SMSG_LFG_PLAYER_INFO / SMSG_LFG_PARTY_INFO carry full slots, but
    // SMSG_LFG_UPDATE_PLAYER / SMSG_LFG_UPDATE_PARTY carry bare dungeon IDs (AC masks incoming
    // slots with 0x00FFFFFF and stores the remainder), while the V3_4_3 client expects the full
    // slot everywhere — TC 3.4.3 sends LFGDungeonData::Entry() == id + (type << 24). The proxy
    // has no LFGDungeons table of its own, so it learns the type byte from the info packets.
    // Written on the WorldClient thread, read on the WorldSocket thread.
    private readonly ConcurrentDictionary<uint, uint> _lfgDungeonSlots = new();

    // Which party category (PartyIndex: 0 = home, 1 = instance) the last non-empty
    // SMSG_GROUP_LIST was announced under. A disbanded group arrives with its type flags
    // already cleared, so the LFG/BG bits that put it in the instance category are gone by
    // then — without remembering it, the destroy notification would be addressed to the home
    // category and the client would keep showing the instance group (stale minimap LFG eye).
    public byte LastAnnouncedPartyIndex;

    // Whether the last SMSG_GROUP_LIST described an LFG group. Legacy never announces the end
    // of an LFG association: AC's LFGMgr::LeaveLfg has no LFG_STATE_DUNGEON case and disbanding
    // an LFG group emits only SMSG_GROUP_LIST, so the client keeps whatever LFG status it last
    // received and the minimap eye stays up forever. Watching this flag go true -> false is the
    // only signal the proxy has that the association is over.
    public bool LastGroupWasLfg;

    // TC creates exactly one RideTicket per queue in LFGMgr::JoinLfg (Id = GetQueueId,
    // Time = GameTime::GetGameTime()), stores it per player and reuses it for every subsequent
    // LFG packet via GetTicket(). The proxy used to stamp Time with UtcNow on every call, so
    // each packet carried a different ticket and nothing the client received could be tied back
    // to the queue it actually knew about.
    private RideTicket? _lfgTicket;

    /// <summary>
    /// The session's stable LFG ride ticket, created on first use and reused until the LFG
    /// association ends.
    /// </summary>
    public RideTicket GetOrCreateLfgTicket(WowGuid128 requesterGuid, long unixTime)
    {
        return _lfgTicket ??= new RideTicket
        {
            RequesterGuid = requesterGuid,
            Id = 1,
            Type = RideType.Lfg,
            Time = unixTime,
        };
    }

    /// <summary>Forgets the ticket so the next queue gets a fresh one.</summary>
    public void ResetLfgTicket() => _lfgTicket = null;

    private RideTicket? _lfgServerTicket;

    /// <summary>
    /// A 4.3.4 server's world markers: the mask it last sent, and where each marker is, as its
    /// dynamic object showed it (the server sends no places, the 4.4.2 client needs them).
    /// </summary>
    public uint RaidMarkerMask;
    public readonly System.Numerics.Vector3?[] RaidMarkerPlaces = new System.Numerics.Vector3?[8];
    public readonly uint[] RaidMarkerMaps = new uint[8];

    /// <summary>
    /// A 4.3.4 server issues the queue's ticket itself and sends it with each queue packet; it is
    /// kept so the requests that name the queue (leaving it) can carry it back. The client is
    /// given the session's own ticket instead.
    /// </summary>
    public void SetLfgServerTicket(RideTicket ticket) => _lfgServerTicket = ticket;

    public RideTicket? LfgServerTicket => _lfgServerTicket;

    /// <summary>
    /// Records the type byte carried by a full LFG slot so bare dungeon IDs can be widened later.
    /// </summary>
    public void RememberLfgSlot(uint slot)
    {
        _lfgDungeonSlots[slot & 0xFFFFFF] = slot;
    }

    /// <summary>
    /// Widens a bare legacy dungeon ID back into the full LFG slot the modern client expects.
    /// Falls back to the value as-given when the backend never mentioned that dungeon, and
    /// passes through anything that already carries a type byte.
    /// </summary>
    public uint GetLfgSlotForDungeon(uint dungeonIdOrSlot)
    {
        if ((dungeonIdOrSlot & 0xFF000000) != 0)
            return dungeonIdOrSlot;

        return _lfgDungeonSlots.TryGetValue(dungeonIdOrSlot, out uint slot) ? slot : dungeonIdOrSlot;
    }

    private GameSessionData()
    {
        
    }

    public static GameSessionData CreateNewGameSessionData(GlobalSessionData globalSession)
    {
        var self = new GameSessionData();
        self.GlobalSession = globalSession;
        self.CurrentPlayerStorage = new CurrentPlayerStorage(globalSession);
        return self;
    }
    
    public uint GetCurrentGroupSize()
    {
        var group = GetCurrentGroup();
        if (group == null)
            return 0;

        // Don't count self.
        return (uint)(group.PlayerList.Count > 1 ? group.PlayerList.Count - 1 : 0);
    }
    public WowGuid128 GetCurrentGroupLeader()
    {
        var group = GetCurrentGroup();
        if (group == null)
            return WowGuid128.Empty;

        return group.LeaderGUID;
    }
    public LootMethod GetCurrentLootMethod()
    {
        // a group of one has no loot settings: nobody to share with
        return GetCurrentGroup()?.LootSettings?.Method ?? LootMethod.FreeForAll;
    }
    public WowGuid128 GetCurrentGroupGuid()
    {
        var group = GetCurrentGroup();
        if (group == null)
            return WowGuid128.Empty;

        return group.PartyGUID;
    }
    public World.Server.Packets.PartyUpdate? GetCurrentGroup()
    {
        // A group is filed under one of two categories: home (0) or instance (1).
        // GetCurrentPartyIndex only recognises battlegrounds, so an LFG dungeon group
        // - which the group-list handler files under the instance category, matching
        // TC's GROUP_CATEGORY_INSTANCE - was stored in slot 1 and looked up in slot 0,
        // and every caller saw "no group" while the client showed a party. Prefer the
        // category matching the current context, then fall back to the other.
        var index = GetCurrentPartyIndex();
        return CurrentGroups[index] ?? CurrentGroups[index == 0 ? 1 : 0];
    }
    /// <summary>
    /// The category the client was told the group is in by its last SMSG_PARTY_UPDATE: home (0),
    /// or instance (1) for a battleground's or the dungeon finder's group. The packets about the
    /// group (ready checks, raid markers) name it, and the client drops one that names a group it
    /// does not have: in a dungeon finder group, "in a battleground or not" sent 0 and every raid
    /// marker vanished.
    /// </summary>
    public sbyte GetCurrentPartyIndex()
    {
        return (sbyte)LastAnnouncedPartyIndex;
    }
    public byte GetItemSpellSlot(WowGuid128 guid, uint spellId)
    {
        int OBJECT_FIELD_ENTRY = LegacyVersion.GetUpdateField(ObjectField.OBJECT_FIELD_ENTRY);
        if (OBJECT_FIELD_ENTRY < 0)
            return 0;

        var updates = GetCachedObjectFieldsLegacy(guid);
        if (updates == null)
            return 0;

        // TryGetValue, not the indexer: these are the fields some block actually carried for this
        // guid, so an item we only ever saw a Values update for has no entry to read. The indexer
        // threw KeyNotFoundException, and one caller sits in the update translator, where that
        // costs the whole packet.
        if (!updates.TryGetValue(OBJECT_FIELD_ENTRY, out var entryField))
            return 0;

        return GameData.GetItemEffectSlot(entryField.UInt32Value, spellId);
    }
    /// <summary>
    /// If the modern client sent a spell id that the legacy server doesn't know for this item
    /// (e.g. SoM 1.14.1+ renumbered Diamond Flask 17626 → 363880), resolve the legacy spell id
    /// from the item's cached ItemEffects (slot 0 = on-use trinket/potion entry).
    /// Returns 0 when no remap is needed (modern id == legacy id) or when item data isn't cached yet.
    /// </summary>
    public uint GetLegacyItemSpellId(WowGuid128 itemGuid, uint modernSpellId)
    {
        uint itemId = GetItemId(itemGuid);
        if (itemId == 0)
            return 0;

        var slotMap = GameData.GetItemEffectSlotMap(itemId);
        if (slotMap == null)
            return 0;

        // Modern spell id is already known to the legacy server — no remap needed.
        if (slotMap.ContainsKey(modernSpellId))
            return 0;

        // On-use items keep their effect at slot 0; return that legacy spell id.
        foreach (var kvp in slotMap)
        {
            if (kvp.Value == 0)
            {
                // Also remember the legacy → modern direction so subsequent aura updates
                // (which carry the legacy spell id) can be translated back to the modern id
                // the client recognizes — otherwise the buff icon never appears next to the minimap.
                // We learn it here from the client's actual CMSG_USE_ITEM rather than relying on
                // ItemEffect CSV data, which can be stale for SoM-renumbered items.
                GameData.LegacyToModernSpellId[kvp.Key] = modernSpellId;
                return kvp.Key;
            }
        }
        return 0;
    }
    /// <summary>
    /// A legacy SMSG_ENCHANTMENTLOG waiting for the item UPDATE_OBJECT that names the
    /// guid and slot it applies to. The legacy packet carries only (owner, caster,
    /// item entry, enchant id) — see AzerothCore Item.cpp SendEnchantmentLog — while the
    /// modern SMSG_ENCHANTMENT_LOG needs the item guid and enchantment slot too.
    /// </summary>
    public struct PendingEnchantmentLogData
    {
        public bool IsSet;
        public WowGuid128 Owner;
        public WowGuid128 Caster;
        public uint ItemId;
        public int EnchantId;
    }

    public PendingEnchantmentLogData PendingEnchantmentLog;

    public uint GetItemId(WowGuid128 guid)
    {
        int OBJECT_FIELD_ENTRY = LegacyVersion.GetUpdateField(ObjectField.OBJECT_FIELD_ENTRY);
        if (OBJECT_FIELD_ENTRY < 0)
            return 0;

        var updates = GetCachedObjectFieldsLegacy(guid);
        if (updates == null)
            return 0;

        // See GetItemSpellSlot: the cached field set only holds what a block carried.
        return updates.TryGetValue(OBJECT_FIELD_ENTRY, out var entryField) ? entryField.UInt32Value : 0;
    }
    public void SetFlatSpellMod(byte spellMod, byte spellMask, int amount)
    {
        ref var dict = ref CollectionsMarshal.GetValueRefOrAddDefault(FlatSpellMods, spellMod, out _);
        dict ??= [];
        dict[spellMask] = amount;
    }
    public void SetPctSpellMod(byte spellMod, byte spellMask, int amount)
    {
        ref var dict = ref CollectionsMarshal.GetValueRefOrAddDefault(PctSpellMods, spellMod, out _);
        dict ??= [];
        dict[spellMask] = amount;
    }
    public ArenaTeamInspectData GetArenaTeamDataForPlayer(WowGuid128 guid, byte slot)
    {
        if (PlayerArenaTeams.TryGetValue(guid, out var teams) && teams[slot] != null)
            return teams[slot];

        return new ArenaTeamInspectData();
    }
    public void StoreArenaTeamDataForPlayer(WowGuid128 guid, byte slot, ArenaTeamInspectData team)
    {
        ref var teams = ref CollectionsMarshal.GetValueRefOrAddDefault(PlayerArenaTeams, guid, out _);
        teams ??= new ArenaTeamInspectData[ArenaTeamConst.MaxArenaSlot];
        teams[slot] = team;
    }
    public WowGuid64 GetInventorySlotItem(int slot)
    {
        int PLAYER_FIELD_INV_SLOT_HEAD = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_INV_SLOT_HEAD);
        if (PLAYER_FIELD_INV_SLOT_HEAD >= 0)
        {
            var updates = GetCachedObjectFieldsLegacy(CurrentPlayerGuid);
            if (updates != null)
                return updates.GetGuidValue(PLAYER_FIELD_INV_SLOT_HEAD + slot * 2).To64();
        }
        return WowGuid64.Empty;
    }
    public WowGuid64 GetInventorySlotItem(byte containerSlot, byte slot)
    {
        // Main backpack: read directly from player inventory fields
        if (containerSlot == ItemConst.NullSlot)
            return GetInventorySlotItem(slot);

        // Extra bag: read from the bag container's slot fields
        var bagGuid64 = GetInventorySlotItem(containerSlot);
        if (bagGuid64 == WowGuid64.Empty)
            return WowGuid64.Empty;

        int containerSlotField = LegacyVersion.GetUpdateField(ContainerField.CONTAINER_FIELD_SLOT_1);
        if (containerSlotField < 0)
            return WowGuid64.Empty;

        var bagGuid128 = bagGuid64.To128(this);
        var bagFields = GetCachedObjectFieldsLegacy(bagGuid128);
        if (bagFields == null)
            return WowGuid64.Empty;

        return bagFields.GetGuidValue(containerSlotField + slot * 2);
    }
    public uint GetItemStackCount(WowGuid128 itemGuid)
    {
        uint count = GetLegacyFieldValueUInt32(itemGuid, ItemField.ITEM_FIELD_STACK_COUNT);
        return count > 0 ? count : 1;
    }
    public uint GetItemCountInInventory(uint itemId)
    {
        uint total = 0;

        for (int i = 0; i < World.Enums.Vanilla.InventorySlots.ItemEnd; i++)
        {
            var itemGuid64 = GetInventorySlotItem(i);
            if (itemGuid64 == WowGuid64.Empty)
                continue;

            var itemGuid128 = itemGuid64.To128(this);
            if (GetItemId(itemGuid128) == itemId)
                total += GetItemStackCount(itemGuid128);
        }

        total += CountKeyringAndTokenItems(itemId);

        int containerSlotField = LegacyVersion.GetUpdateField(ContainerField.CONTAINER_FIELD_SLOT_1);
        int numSlotsField = LegacyVersion.GetUpdateField(ContainerField.CONTAINER_FIELD_NUM_SLOTS);
        if (containerSlotField < 0 || numSlotsField < 0)
            return total;

        for (int bagIdx = World.Enums.Vanilla.InventorySlots.BagStart; bagIdx < World.Enums.Vanilla.InventorySlots.BagEnd; bagIdx++)
        {
            var bagGuid64 = GetInventorySlotItem(bagIdx);
            if (bagGuid64 == WowGuid64.Empty)
                continue;

            var bagGuid128 = bagGuid64.To128(this);
            var bagFields = GetCachedObjectFieldsLegacy(bagGuid128);
            if (bagFields == null)
                continue;

            if (!bagFields.TryGetValue(numSlotsField, out var numSlotsValue))
                continue;
            int numSlots = (int)numSlotsValue.UInt32Value;

            for (int slot = 0; slot < numSlots; slot++)
            {
                var slotGuid = bagFields.GetGuidValue(containerSlotField + slot * 2);
                if (slotGuid == WowGuid64.Empty)
                    continue;

                var slotGuid128 = slotGuid.To128(this);
                if (GetItemId(slotGuid128) == itemId)
                    total += GetItemStackCount(slotGuid128);
            }
        }

        return total;
    }
    // WotLK keeps currency-like items - emblems, battleground marks, Champion's Seals - out of
    // the bags entirely, in 32 dedicated slots behind PLAYER_FIELD_CURRENCYTOKEN_SLOT_1
    // (CURRENCYTOKEN_SLOT_START 118 .. CURRENCYTOKEN_SLOT_END 150). A bag sweep never sees them,
    // which is why the modern currency panel came up empty for a character holding emblems.
    public Dictionary<uint, uint> GetCurrencyTokenCounts()
    {
        const int CurrencyTokenSlots = 32;

        Dictionary<uint, uint> counts = new();
        int tokenSlotField = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_CURRENCYTOKEN_SLOT_1);
        if (tokenSlotField < 0)
            return counts;

        var updates = GetCachedObjectFieldsLegacy(CurrentPlayerGuid);
        if (updates == null)
            return counts;

        for (int slot = 0; slot < CurrencyTokenSlots; slot++)
        {
            var guid64 = updates.GetGuidValue(tokenSlotField + slot * 2);
            if (guid64 == WowGuid64.Empty)
                continue;

            var guid128 = guid64.To128(this);
            uint id = GetItemId(guid128);
            if (id == 0)
                continue;

            counts.TryGetValue(id, out uint have);
            counts[id] = have + GetItemStackCount(guid128);
        }

        return counts;
    }

    // Keys (item class 13) and currency-like items never reach a bag, so the bag sweep below
    // reports 0 for them. The backend counts them: AzerothCore/TrinityCore Player::GetItemCount
    // sweeps KEYRING_SLOT_START..CURRENCYTOKEN_SLOT_END next to the bags. Without this the proxy
    // contradicted a backend that had already called a key-collect quest completable, and forced
    // SMSG_QUEST_GIVER_REQUEST_ITEMS to StatusIncomplete (issue #322).
    private const int KeyringSlotCount = 32;
    private const int CurrencyTokenSlotCount = 32;

    private uint CountKeyringAndTokenItems(uint itemId)
    {
        var updates = GetCachedObjectFieldsLegacy(CurrentPlayerGuid);
        if (updates == null)
            return 0;

        uint total = 0;
        total += CountBlock(LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_KEYRING_SLOT_1), KeyringSlotCount);
        total += CountBlock(LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_CURRENCYTOKEN_SLOT_1), CurrencyTokenSlotCount);
        return total;

        uint CountBlock(int fieldIndex, int slotCount)
        {
            if (fieldIndex < 0)
                return 0;

            uint blockTotal = 0;
            for (int slot = 0; slot < slotCount; slot++)
            {
                var guid64 = updates.GetGuidValue(fieldIndex + slot * 2);
                if (guid64 == WowGuid64.Empty)
                    continue;

                var guid128 = guid64.To128(this);
                if (GetItemId(guid128) == itemId)
                    blockTotal += GetItemStackCount(guid128);
            }
            return blockTotal;
        }
    }

    private void AddKeyringAndTokenItems(Dictionary<uint, uint> counts)
    {
        var updates = GetCachedObjectFieldsLegacy(CurrentPlayerGuid);
        if (updates == null)
            return;

        AddBlock(LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_KEYRING_SLOT_1), KeyringSlotCount);
        AddBlock(LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_CURRENCYTOKEN_SLOT_1), CurrencyTokenSlotCount);

        void AddBlock(int fieldIndex, int slotCount)
        {
            if (fieldIndex < 0)
                return;

            for (int slot = 0; slot < slotCount; slot++)
            {
                var guid64 = updates.GetGuidValue(fieldIndex + slot * 2);
                if (guid64 == WowGuid64.Empty)
                    continue;

                var guid128 = guid64.To128(this);
                uint id = GetItemId(guid128);
                if (id == 0)
                    continue;

                counts.TryGetValue(id, out uint have);
                counts[id] = have + GetItemStackCount(guid128);
            }
        }
    }

    // One pass over equipped slots, bags and the keyring/currency-token blocks. Callers that
    // need counts for several item ids at once must use this instead of GetItemCountInInventory
    // per id.
    public Dictionary<uint, uint> GetInventoryItemCounts()
    {
        Dictionary<uint, uint> counts = new();
        void Add(WowGuid64 guid64)
        {
            if (guid64 == WowGuid64.Empty)
                return;
            var guid128 = guid64.To128(this);
            uint id = GetItemId(guid128);
            if (id == 0)
                return;
            counts.TryGetValue(id, out uint have);
            counts[id] = have + GetItemStackCount(guid128);
        }

        for (int i = 0; i < World.Enums.Vanilla.InventorySlots.ItemEnd; i++)
            Add(GetInventorySlotItem(i));

        AddKeyringAndTokenItems(counts);

        int containerSlotField = LegacyVersion.GetUpdateField(ContainerField.CONTAINER_FIELD_SLOT_1);
        int numSlotsField = LegacyVersion.GetUpdateField(ContainerField.CONTAINER_FIELD_NUM_SLOTS);
        if (containerSlotField < 0 || numSlotsField < 0)
            return counts;

        for (int bagIdx = World.Enums.Vanilla.InventorySlots.BagStart; bagIdx < World.Enums.Vanilla.InventorySlots.BagEnd; bagIdx++)
        {
            var bagGuid64 = GetInventorySlotItem(bagIdx);
            if (bagGuid64 == WowGuid64.Empty)
                continue;

            var bagFields = GetCachedObjectFieldsLegacy(bagGuid64.To128(this));
            if (bagFields == null)
                continue;
            if (!bagFields.TryGetValue(numSlotsField, out var numSlotsValue))
                continue;

            int numSlots = (int)numSlotsValue.UInt32Value;
            for (int slot = 0; slot < numSlots; slot++)
                Add(bagFields.GetGuidValue(containerSlotField + slot * 2));
        }

        return counts;
    }
    public (byte containerSlot, byte slot)? FindItemInInventory(WowGuid64 itemGuid64)
    {
        // Search main backpack
        for (int i = World.Enums.Vanilla.InventorySlots.ItemStart; i < World.Enums.Vanilla.InventorySlots.ItemEnd; i++)
        {
            if (GetInventorySlotItem(i) == itemGuid64)
                return (ItemConst.NullSlot, (byte)i);
        }

        // Search extra bag containers
        int containerSlotField = LegacyVersion.GetUpdateField(ContainerField.CONTAINER_FIELD_SLOT_1);
        int numSlotsField = LegacyVersion.GetUpdateField(ContainerField.CONTAINER_FIELD_NUM_SLOTS);
        if (containerSlotField < 0 || numSlotsField < 0)
            return null;

        for (int bagIdx = World.Enums.Vanilla.InventorySlots.BagStart; bagIdx < World.Enums.Vanilla.InventorySlots.BagEnd; bagIdx++)
        {
            var bagGuid64 = GetInventorySlotItem(bagIdx);
            if (bagGuid64 == WowGuid64.Empty)
                continue;

            var bagGuid128 = bagGuid64.To128(this);
            var bagFields = GetCachedObjectFieldsLegacy(bagGuid128);
            if (bagFields == null)
                continue;

            if (!bagFields.TryGetValue(numSlotsField, out var numSlotsValue))
                continue;
            int numSlots = (int)numSlotsValue.UInt32Value;

            for (int slot = 0; slot < numSlots; slot++)
            {
                var slotGuid = bagFields.GetGuidValue(containerSlotField + slot * 2);
                if (slotGuid == itemGuid64)
                    return ((byte)bagIdx, (byte)slot);
            }
        }

        return null;
    }
    (WowGuid128 guid, byte containerSlot, byte slot)? MatchInventorySlotItem(byte slot, uint itemId)
    {
        var itemGuid64 = GetInventorySlotItem(slot);
        if (itemGuid64 == WowGuid64.Empty)
            return null;
        var itemGuid128 = itemGuid64.To128(this);
        if (GetItemId(itemGuid128) != itemId)
            return null;
        return (itemGuid128, ItemConst.NullSlot, slot);
    }
    public (WowGuid128 guid, byte containerSlot, byte slot)? FindItemInInventoryById(uint itemId)
    {
        // Equipped first so Use Toy finds a worn trinket/head instead of a bag copy
        for (int i = EquipmentSlot.Start; i < EquipmentSlot.End; i++)
        {
            var equipped = MatchInventorySlotItem((byte)i, itemId);
            if (equipped != null)
                return equipped;
        }

        for (int i = World.Enums.Vanilla.InventorySlots.ItemStart; i < World.Enums.Vanilla.InventorySlots.ItemEnd; i++)
        {
            var packed = MatchInventorySlotItem((byte)i, itemId);
            if (packed != null)
                return packed;
        }

        int containerSlotField = LegacyVersion.GetUpdateField(ContainerField.CONTAINER_FIELD_SLOT_1);
        int numSlotsField = LegacyVersion.GetUpdateField(ContainerField.CONTAINER_FIELD_NUM_SLOTS);
        if (containerSlotField < 0 || numSlotsField < 0)
            return null;

        for (int bagIdx = World.Enums.Vanilla.InventorySlots.BagStart; bagIdx < World.Enums.Vanilla.InventorySlots.BagEnd; bagIdx++)
        {
            var bagGuid64 = GetInventorySlotItem(bagIdx);
            if (bagGuid64 == WowGuid64.Empty)
                continue;

            var bagFields = GetCachedObjectFieldsLegacy(bagGuid64.To128(this));
            if (bagFields == null)
                continue;
            if (!bagFields.TryGetValue(numSlotsField, out var numSlotsValue))
                continue;

            int numSlots = (int)numSlotsValue.UInt32Value;
            for (int slot = 0; slot < numSlots; slot++)
            {
                var slotGuid = bagFields.GetGuidValue(containerSlotField + slot * 2);
                if (slotGuid == WowGuid64.Empty)
                    continue;
                var slotGuid128 = slotGuid.To128(this);
                if (GetItemId(slotGuid128) == itemId)
                    return (slotGuid128, (byte)bagIdx, (byte)slot);
            }
        }

        return null;
    }
    public uint[] GetUsableToysOrdered()
    {
        var usable = new List<uint>();
        if (!CurrentPlayerGuid.IsEmpty() && ObjectCacheLock != null)
            CollectInventoryToyIds(usable);
        var learned = CollectionFavorites?.LearnedToys;
        if (learned != null)
        {
            foreach (uint id in learned)
            {
                if (usable.Contains(id))
                    continue;
                if (GameData.TryGetItemOnUseSpellId(id, out uint spellId)
                    && spellId != 0
                    && KnownSpells.Contains(spellId))
                    usable.Add(id);
            }
        }
        if (usable.Count == 0)
            return [];
        usable.Sort();
        return usable.ToArray();
    }
    /// <summary>
    /// The items the player wears and carries in the backpack and bags: GUID, entry, and the
    /// equipment slot (-1 for one in a bag). What a 4.3.4 server transmogrifies from, and so the
    /// appearances the 4.4.2 wardrobe offers.
    /// </summary>
    public List<(WowGuid64 Guid, uint Entry, int EquipSlot)> GetCarriedItems()
    {
        var items = new List<(WowGuid64, uint, int)>();
        if (CurrentPlayerGuid.IsEmpty() || ObjectCacheLock == null)
            return items;

        void Add(WowGuid64 guid64, int equipSlot)
        {
            if (guid64 == WowGuid64.Empty)
                return;
            uint itemId = GetItemId(guid64.To128(this));
            if (itemId != 0)
                items.Add((guid64, itemId, equipSlot));
        }

        for (int i = EquipmentSlot.Start; i < EquipmentSlot.End; i++)
            Add(GetInventorySlotItem(i), i);
        for (int i = World.Enums.Vanilla.InventorySlots.ItemStart; i < World.Enums.Vanilla.InventorySlots.ItemEnd; i++)
            Add(GetInventorySlotItem(i), -1);

        int containerSlotField = LegacyVersion.GetUpdateField(ContainerField.CONTAINER_FIELD_SLOT_1);
        int numSlotsField = LegacyVersion.GetUpdateField(ContainerField.CONTAINER_FIELD_NUM_SLOTS);
        if (containerSlotField < 0 || numSlotsField < 0)
            return items;

        for (int bagIdx = World.Enums.Vanilla.InventorySlots.BagStart; bagIdx < World.Enums.Vanilla.InventorySlots.BagEnd; bagIdx++)
        {
            var bagGuid64 = GetInventorySlotItem(bagIdx);
            if (bagGuid64 == WowGuid64.Empty)
                continue;
            var bagFields = GetCachedObjectFieldsLegacy(bagGuid64.To128(this));
            if (bagFields == null || !bagFields.TryGetValue(numSlotsField, out var numSlotsValue))
                continue;
            int numSlots = (int)numSlotsValue.UInt32Value;
            for (int slot = 0; slot < numSlots; slot++)
                Add(bagFields.GetGuidValue(containerSlotField + slot * 2), -1);
        }
        return items;
    }

    /// <summary>
    /// The appearances of the items the player carries (ItemModifiedAppearance ids, each once), for
    /// the 4.4.2 wardrobe's ConditionalTransmog list.
    /// </summary>
    public List<uint> GetCarriedItemAppearances()
    {
        var appearances = new List<uint>();
        foreach (var (_, entry, _) in GetCarriedItems())
        {
            if (GameData.GetItemModifiedAppearanceByItemId(entry) is { } appearance
                && !appearances.Contains((uint)appearance.Id))
                appearances.Add((uint)appearance.Id);
        }
        return appearances;
    }

    /// <summary>
    /// The 4.4.2 client's ActivePlayerData.Transmog, the appearances it counts as collected: bit n of
    /// block n / 32 is ItemModifiedAppearance n. A 4.3.4 server keeps no collection and takes an
    /// appearance from an item the player carries, so these are the carried items' appearances.
    /// </summary>
    public readonly List<uint> TransmogBlocks = [];

    /// <summary>The blocks of <see cref="TransmogBlocks"/> the client has not been sent, a bit per block.</summary>
    public readonly List<uint> TransmogBlocksChanged = [];

    /// <summary>Whether <see cref="TransmogBlocks"/> changed since the client last got it.</summary>
    public bool TransmogDirty;

    // The appearances TransmogBlocks was last set from, sorted.
    private readonly List<int> _carriedAppearanceIds = [];

    /// <summary>
    /// Sets <see cref="TransmogBlocks"/> to the appearances of the items the player carries now.
    /// Returns whether a bit changed; the blocks the size grew by count as changed, as TrinityCore's
    /// resize marks them.
    /// </summary>
    public bool RefreshCarriedAppearances()
    {
        var carried = new List<int>();
        foreach (var (_, entry, _) in GetCarriedItems())
        {
            if (GameData.GetItemModifiedAppearanceByItemId(entry) is { } appearance)
                carried.Add(appearance.Id);
        }
        carried.Sort();

        bool changed = false;
        foreach (int id in _carriedAppearanceIds)
        {
            if (carried.BinarySearch(id) < 0)
                changed |= SetTransmogBit(id, false);
        }
        foreach (int id in carried)
            changed |= SetTransmogBit(id, true);

        _carriedAppearanceIds.Clear();
        _carriedAppearanceIds.AddRange(carried);
        return changed;
    }

    internal bool SetTransmogBit(int appearanceId, bool collected)
    {
        int block = appearanceId / 32;
        uint flag = 1u << (appearanceId % 32);
        if (block >= TransmogBlocks.Count)
        {
            if (!collected)
                return false;
            while (TransmogBlocks.Count <= block)
            {
                TransmogBlocks.Add(0);
                MarkTransmogBlockChanged(TransmogBlocks.Count - 1);
            }
        }

        uint before = TransmogBlocks[block];
        uint after = collected ? before | flag : before & ~flag;
        if (after == before)
            return false;
        TransmogBlocks[block] = after;
        MarkTransmogBlockChanged(block);
        return true;
    }

    private void MarkTransmogBlockChanged(int block)
    {
        while (TransmogBlocksChanged.Count <= block / 32)
            TransmogBlocksChanged.Add(0);
        TransmogBlocksChanged[block / 32] |= 1u << (block % 32);
        TransmogDirty = true;
    }

    /// <summary>The client has every block now: the player's create or a Values update carried them.</summary>
    public void ClearTransmogChanges()
    {
        TransmogBlocksChanged.Clear();
        TransmogDirty = false;
    }

    void CollectInventoryToyIds(List<uint> dest)
    {
        void Consider(WowGuid64 guid64)
        {
            if (guid64 == WowGuid64.Empty)
                return;
            uint itemId = GetItemId(guid64.To128(this));
            if (itemId == 0 || !GameData.IsToyItem(itemId) || dest.Contains(itemId))
                return;
            dest.Add(itemId);
        }

        for (int i = EquipmentSlot.Start; i < EquipmentSlot.End; i++)
            Consider(GetInventorySlotItem(i));
        for (int i = World.Enums.Vanilla.InventorySlots.ItemStart; i < World.Enums.Vanilla.InventorySlots.ItemEnd; i++)
            Consider(GetInventorySlotItem(i));

        int containerSlotField = LegacyVersion.GetUpdateField(ContainerField.CONTAINER_FIELD_SLOT_1);
        int numSlotsField = LegacyVersion.GetUpdateField(ContainerField.CONTAINER_FIELD_NUM_SLOTS);
        if (containerSlotField < 0 || numSlotsField < 0)
            return;

        for (int bagIdx = World.Enums.Vanilla.InventorySlots.BagStart; bagIdx < World.Enums.Vanilla.InventorySlots.BagEnd; bagIdx++)
        {
            var bagGuid64 = GetInventorySlotItem(bagIdx);
            if (bagGuid64 == WowGuid64.Empty)
                continue;
            var bagFields = GetCachedObjectFieldsLegacy(bagGuid64.To128(this));
            if (bagFields == null || !bagFields.TryGetValue(numSlotsField, out var numSlotsValue))
                continue;
            int numSlots = (int)numSlotsValue.UInt32Value;
            for (int slot = 0; slot < numSlots; slot++)
            {
                var slotGuid = bagFields.GetGuidValue(containerSlotField + slot * 2);
                Consider(slotGuid);
            }
        }
    }
    public (byte containerSlot, byte slot)? FindEmptyInventorySlot()
    {
        // Search main backpack first
        for (int i = World.Enums.Vanilla.InventorySlots.ItemStart; i < World.Enums.Vanilla.InventorySlots.ItemEnd; i++)
        {
            if (GetInventorySlotItem(i) == WowGuid64.Empty)
                return (ItemConst.NullSlot, (byte)i);
        }

        // Search extra bag containers
        int containerSlotField = LegacyVersion.GetUpdateField(ContainerField.CONTAINER_FIELD_SLOT_1);
        int numSlotsField = LegacyVersion.GetUpdateField(ContainerField.CONTAINER_FIELD_NUM_SLOTS);
        if (containerSlotField < 0 || numSlotsField < 0)
            return null;

        for (int bagIdx = World.Enums.Vanilla.InventorySlots.BagStart; bagIdx < World.Enums.Vanilla.InventorySlots.BagEnd; bagIdx++)
        {
            var bagGuid64 = GetInventorySlotItem(bagIdx);
            if (bagGuid64 == WowGuid64.Empty)
                continue;

            var bagGuid128 = bagGuid64.To128(this);
            var bagFields = GetCachedObjectFieldsLegacy(bagGuid128);
            if (bagFields == null)
                continue;

            if (!bagFields.TryGetValue(numSlotsField, out var numSlotsValue))
                continue;
            int numSlots = (int)numSlotsValue.UInt32Value;

            for (int slot = 0; slot < numSlots; slot++)
            {
                var slotGuid = bagFields.GetGuidValue(containerSlotField + slot * 2);
                if (slotGuid == WowGuid64.Empty)
                    return ((byte)bagIdx, (byte)slot);
            }
        }

        return null;
    }
    public ushort GetObjectSpawnCounter(WowGuid64 guid)
    {
        if (ObjectSpawnCount.TryGetValue(guid, out ushort count))
            return count;
        return 0;
    }
    public void IncrementObjectSpawnCounter(WowGuid64 guid)
    {
        ref ushort count = ref CollectionsMarshal.GetValueRefOrAddDefault(ObjectSpawnCount, guid, out bool existed);
        if (existed)
            count++;
        // else: default(ushort) = 0, matching the original "Add(guid, 0)" behavior.
    }
    public void SetDailyQuestSlot(uint slot, uint questId)
    {
        if (questId != 0)
            DailyQuestsDone[slot] = questId;
        else
            DailyQuestsDone.Remove(slot);
    }
    public bool TryGetCachedPlayerAppearance(WowGuid128 guid, out Race race, out Class classId, out Gender sex)
    {
        race = Race.None;
        classId = Class.None;
        sex = Gender.None;
        if (CachedPlayers.TryGetValue(guid, out var cache))
        {
            race = cache.RaceId;
            classId = cache.ClassId;
            sex = cache.SexId;
        }
        if (race == Race.None)
        {
            uint bytes0 = GetLegacyFieldValueUInt32(guid, UnitField.UNIT_FIELD_BYTES_0);
            if (bytes0 != 0)
            {
                race = (Race)(bytes0 & 0xFF);
                classId = (Class)((bytes0 >> 8) & 0xFF);
                sex = (Gender)((bytes0 >> 16) & 0xFF);
            }
        }
        return race != Race.None;
    }

    public bool IsAlliancePlayer(WowGuid128 guid)
    {
        if (TryGetCachedPlayerAppearance(guid, out var race, out _, out _))
            return GameData.IsAllianceRace(race);
        return false;
    }
    public bool IsInBattleground()
    {
        if (CurrentMapId == null)
            return false;

        uint bgId = GameData.GetBattlegroundIdFromMapId((uint)CurrentMapId);
        if (bgId == 0)
        {
            return false;
        }

        // Only if we are properly queued for the BG.
        foreach (var queue in BattleFieldQueueTypes)
        {
            if (LegacyVersion.RemovedInVersion(Enums.ClientVersionBuild.V2_0_1_6180))
            {
                if (queue.Value == CurrentMapId)
                    return true;
            }
            else
            {
                if (queue.Value == bgId)
                    return true;
            }
        }

        return false;
    }
    public long GetBattleFieldQueueTime(uint queueSlot)
    {
        if (BattleFieldQueueTimes.TryGetValue(queueSlot, out var time))
            return time;

        time = Time.UnixTime;
        BattleFieldQueueTimes.Add(queueSlot, time);
        return time;
    }
    public void StoreBattleFieldQueueType(uint queueSlot, uint mapOrBgId)
    {
        BattleFieldQueueTypes[queueSlot] = mapOrBgId;
    }
    public uint GetBattleFieldQueueType(uint queueSlot)
    {
        return BattleFieldQueueTypes.TryGetValue(queueSlot, out var value) ? value : 0u;
    }
    public void StoreBattleFieldQueueArenaType(uint queueSlot, byte arenaType)
    {
        BattleFieldQueueArenaTypes[queueSlot] = arenaType;
    }
    public byte GetBattleFieldQueueArenaType(uint queueSlot)
    {
        return BattleFieldQueueArenaTypes.TryGetValue(queueSlot, out var value) ? value : (byte)0;
    }
    // Legacy CMSG_BATTLEFIELD_PORT packs (BattlemasterListId, BracketId, TeamSize) into
    // the leading uint64. TrinityCore matches the whole struct, so a hardcoded bracket
    // misses the queue of any character above the first level bracket. The value comes
    // back on every SMSG_BATTLEFIELD_STATUS.
    public void StoreBattleFieldQueueBracketId(uint queueSlot, byte bracketId)
    {
        BattleFieldQueueBracketIds[queueSlot] = bracketId;
    }
    public byte GetBattleFieldQueueBracketId(uint queueSlot)
    {
        return BattleFieldQueueBracketIds.TryGetValue(queueSlot, out var value) ? value : (byte)0;
    }
    // A 4.3.4 server names the moment a slot was queued in every status packet, and its client
    // sends that back in CMSG_BATTLEFIELD_PORT.
    public void StoreBattleFieldQueueJoinTime(uint queueSlot, uint joinTime)
    {
        BattleFieldQueueJoinTimes[queueSlot] = joinTime;
    }
    public uint GetBattleFieldQueueJoinTime(uint queueSlot)
    {
        return BattleFieldQueueJoinTimes.TryGetValue(queueSlot, out var value) ? value : 0u;
    }
    public void RemoveBattleFieldQueue(uint queueSlot)
    {
        BattleFieldQueueTypes.Remove(queueSlot);
        BattleFieldQueueArenaTypes.Remove(queueSlot);
        BattleFieldQueueBracketIds.Remove(queueSlot);
        BattleFieldQueueTimes.Remove(queueSlot);
        BattleFieldQueueJoinTimes.Remove(queueSlot);
    }
    public void StoreAuraDurationLeft(WowGuid128 guid, byte slot, int duration, int currentTime)
    {
        ref var leftDict = ref CollectionsMarshal.GetValueRefOrAddDefault(UnitAuraDurationLeft, guid, out _);
        leftDict ??= [];
        leftDict[slot] = duration;

        ref var timeDict = ref CollectionsMarshal.GetValueRefOrAddDefault(UnitAuraDurationUpdateTime, guid, out _);
        timeDict ??= [];
        timeDict[slot] = currentTime;
    }
    public void StoreAuraDurationFull(WowGuid128 guid, byte slot, int duration)
    {
        ref var dict = ref CollectionsMarshal.GetValueRefOrAddDefault(UnitAuraDurationFull, guid, out _);
        dict ??= [];
        dict[slot] = duration;
    }
    public void ClearAuraDuration(WowGuid128 guid, byte slot)
    {
        if (UnitAuraDurationUpdateTime.TryGetValue(guid, out var timeDict))
            timeDict.Remove(slot);

        if (UnitAuraDurationLeft.TryGetValue(guid, out var leftDict))
            leftDict.Remove(slot);

        if (UnitAuraDurationFull.TryGetValue(guid, out var fullDict))
            fullDict.Remove(slot);
    }
    public void GetAuraDuration(WowGuid128 guid, byte slot, out int left, out int full)
    {
        left = -1;
        if (UnitAuraDurationLeft.TryGetValue(guid, out var leftDict) &&
            leftDict.TryGetValue(slot, out var leftVal))
            left = leftVal;

        full = left;
        if (UnitAuraDurationFull.TryGetValue(guid, out var fullDict) &&
            fullDict.TryGetValue(slot, out var fullVal))
            full = fullVal;

        if (left > 0 &&
            UnitAuraDurationUpdateTime.TryGetValue(guid, out var timeDict) &&
            timeDict.TryGetValue(slot, out var time))
            left -= Environment.TickCount - time;
    }
    public void StoreAuraCaster(WowGuid128 target, byte slot, WowGuid128 caster)
    {
        ref var dict = ref CollectionsMarshal.GetValueRefOrAddDefault(UnitAuraCaster, target, out _);
        dict ??= [];
        dict[slot] = caster;
    }
    public void ClearAuraCaster(WowGuid128 guid, byte slot)
    {
        if (UnitAuraCaster.TryGetValue(guid, out var dict))
            dict.Remove(slot);
    }
    public WowGuid128 GetAuraCaster(WowGuid128 target, byte slot)
    {
        if (UnitAuraCaster.TryGetValue(target, out var dict) &&
            dict.TryGetValue(slot, out var caster))
            return caster;

        return default;
    }
    public WowGuid128 GetAuraCaster(WowGuid128 target, byte slot, uint spellId)
    {
        WowGuid128 caster = GetAuraCaster(target, slot);
        if (caster == default)
        {
            caster = GetLastAuraCasterOnTarget(target, spellId);
            if (caster != default)
                StoreAuraCaster(target, slot, caster);
        }

        return caster;
    }
    public void StoreLastAuraCasterOnTarget(WowGuid128 target, uint spellId, WowGuid128 caster)
    {
        ref var dict = ref CollectionsMarshal.GetValueRefOrAddDefault(LastAuraCasterOnTarget, target, out _);
        dict ??= [];
        dict[spellId] = caster;
    }
    public WowGuid128 GetLastAuraCasterOnTarget(WowGuid128 target, uint spellId)
    {
        if (LastAuraCasterOnTarget.TryGetValue(target, out var dict) &&
            dict.TryGetValue(spellId, out var caster))
        {
            dict.Remove(spellId);
            return caster;
        }

        return default;
    }

    // Spell Cast Queue Helper Methods

    private byte _lastCastCount;

    /// <summary>
    /// The number a 3.3.5a client gives each of its casts, 1 to 255 and round again. 0 is for casts
    /// no client asked for, and with it the server leaves out its "already casting" check.
    /// </summary>
    public byte NextCastCount()
    {
        _lastCastCount = _lastCastCount == byte.MaxValue ? (byte)1 : (byte)(_lastCastCount + 1);
        return _lastCastCount;
    }

    /// <summary>
    /// The pending cast a server packet is about, the oldest if several fit (TCP keeps the order).
    /// </summary>
    public ClientCastRequest? FindPendingNormalCast(uint spellId, byte castCount)
    {
        foreach (var item in PendingNormalCasts)
        {
            if (item.IsAnsweredBy(spellId, castCount))
                return item;
        }

        return null;
    }

    /// <summary>
    /// Try to find and dequeue the pending cast a server packet is about.
    /// </summary>
    public bool TryDequeuePendingNormalCast(uint spellId, byte castCount, out ClientCastRequest? cast)
    {
        cast = FindPendingNormalCast(spellId, castCount);
        if (cast == null)
            return false;

        for (int left = PendingNormalCasts.Count; left > 0 && PendingNormalCasts.TryDequeue(out var current); left--)
        {
            if (!ReferenceEquals(current, cast))
                PendingNormalCasts.Enqueue(current);
        }

        return true;
    }

    /// <summary>
    /// TrinityCore 4.3.4 casts the spell an aura overrides the requested one with (Trap Launcher
    /// turns Ice Trap 13809 into the thrown 82941), so no pending cast carries the id it starts.
    /// Gives that id to the pending cast not yet started that the server took up: the one with its
    /// count, the oldest if several fit.
    /// </summary>
    public bool TryClaimOverriddenNormalCast(uint serverSpellId, byte castCount)
    {
        foreach (var item in PendingNormalCasts)
        {
            if (!item.HasStarted && item.IsAnsweredBy(item.SpellId, castCount))
            {
                item.OverrideSpellId = serverSpellId;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Try to find the pending cast of a SPELL_START and mark it as started.
    /// </summary>
    public bool TryMarkPendingNormalCastStarted(uint spellId, byte castCount, out ClientCastRequest? cast)
    {
        cast = null;

        foreach (var item in PendingNormalCasts)
        {
            if (!item.HasStarted && item.IsAnsweredBy(spellId, castCount))
            {
                item.HasStarted = true;
                cast = item;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Check if there's a normal cast that has already started (is in progress).
    /// Used to reject new casts without forwarding to server.
    /// </summary>
    public bool HasStartedNormalCast()
    {
        foreach (var item in PendingNormalCasts)
        {
            if (item.HasStarted)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Takes out the pending casts that haven't started, so they can be failed. Started ones stay
    /// for SPELL_GO to dequeue.
    /// </summary>
    /// <param name="unansweredFor">Only those sent at least this many milliseconds ago.</param>
    public IReadOnlyList<ClientCastRequest> ClearNonStartedNormalCasts(int unansweredFor = 0) =>
        TakeWaitingNormalCasts(static (cast, age) => unchecked(Environment.TickCount - (int)cast.Timestamp) >= age, unansweredFor);

    /// <summary>
    /// Notes that the client has stopped casting after it sent these.
    /// </summary>
    public void MarkWaitingNormalCastsStopped()
    {
        foreach (var item in PendingNormalCasts)
        {
            if (!item.HasStarted)
                item.StopSent = true;
        }
    }

    /// <summary>
    /// Takes out the pending casts the client sent before it stopped casting and that never started.
    /// </summary>
    public IReadOnlyList<ClientCastRequest> TakeStoppedNormalCasts() =>
        TakeWaitingNormalCasts(static (cast, _) => cast.StopSent, 0);

    private IReadOnlyList<ClientCastRequest> TakeWaitingNormalCasts(Func<ClientCastRequest, int, bool> take, int argument)
    {
        List<ClientCastRequest>? taken = null;
        for (int left = PendingNormalCasts.Count; left > 0 && PendingNormalCasts.TryDequeue(out var current); left--)
        {
            if (!current.HasStarted && take(current, argument))
                (taken ??= []).Add(current);
            else
                PendingNormalCasts.Enqueue(current);
        }

        return taken ?? (IReadOnlyList<ClientCastRequest>)[];
    }

    /// <summary>
    /// Try to find and dequeue a pending pet cast by SpellId.
    /// </summary>
    public bool TryDequeuePendingPetCast(uint spellId, out ClientCastRequest? cast)
    {
        var pending = new List<ClientCastRequest>();
        cast = null;

        while (PendingPetCasts.TryDequeue(out var current))
        {
            if (cast == null && current.IsAnsweredBy(spellId, castCount: 0))
            {
                cast = current;
            }
            else
            {
                pending.Add(current);
            }
        }

        foreach (var item in pending)
        {
            PendingPetCasts.Enqueue(item);
        }

        return cast != null;
    }

    /// <summary>
    /// Try to find a pending pet cast by SpellId and mark it as started.
    /// </summary>
    public bool TryMarkPendingPetCastStarted(uint spellId, out ClientCastRequest? cast)
    {
        cast = null;

        foreach (var item in PendingPetCasts)
        {
            if (!item.HasStarted && item.IsAnsweredBy(spellId, castCount: 0))
            {
                item.HasStarted = true;
                cast = item;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Clear all pending pet casts.
    /// </summary>
    public void ClearPendingPetCasts()
    {
        while (PendingPetCasts.TryDequeue(out _)) { }
    }

    /// <summary>
    /// Check if there's a pet cast that has already started (is in progress).
    /// Used to reject new casts without forwarding to server.
    /// </summary>
    public bool HasStartedPetCast()
    {
        foreach (var item in PendingPetCasts)
        {
            if (item.HasStarted)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Clear only pending pet casts that haven't started yet.
    /// Keeps started casts so SPELL_GO can dequeue them later.
    /// Returns the cleared casts so they can be failed.
    /// </summary>
    public List<ClientCastRequest> ClearNonStartedPetCasts()
    {
        var cleared = new List<ClientCastRequest>();
        var keep = new List<ClientCastRequest>();

        while (PendingPetCasts.TryDequeue(out var current))
        {
            if (current.HasStarted)
                keep.Add(current);
            else
                cleared.Add(current);
        }

        // Re-enqueue started casts
        foreach (var item in keep)
        {
            PendingPetCasts.Enqueue(item);
        }

        return cleared;
    }

    /// <summary>
    /// Try to find and dequeue a pending cast by ItemGUID (for item use failures).
    /// Only matches casts that haven't started yet.
    /// </summary>
    public bool TryDequeueItemCast(WowGuid128 itemGuid, out ClientCastRequest? cast)
    {
        var pending = new List<ClientCastRequest>();
        cast = null;

        while (PendingNormalCasts.TryDequeue(out var current))
        {
            if (cast == null && !current.HasStarted && current.ItemGUID == itemGuid)
            {
                cast = current;
            }
            else
            {
                pending.Add(current);
            }
        }

        // Re-enqueue non-matching casts
        foreach (var item in pending)
        {
            PendingNormalCasts.Enqueue(item);
        }

        return cast != null;
    }

    public void StorePlayerGuildId(WowGuid128 guid, uint guildId)
    {
        PlayerGuildIds[guid] = guildId;
    }
    public uint GetPlayerGuildId(WowGuid128 guid)
    {
        return PlayerGuildIds.TryGetValue(guid, out var value) ? value : 0u;
    }

    /// <summary>
    /// A player known to be in that guild: the session's own character first, else anyone seen
    /// wearing it. Empty when nobody is. A guild query is rare (the client keeps the answer), so
    /// the scan is not on a hot path.
    /// </summary>
    public WowGuid128 GetKnownGuildMember(uint guildId)
    {
        if (guildId == 0)
            return WowGuid128.Empty;
        if (GetPlayerGuildId(CurrentPlayerGuid) == guildId)
            return CurrentPlayerGuid;
        foreach (var pair in PlayerGuildIds)
        {
            if (pair.Value == guildId)
                return pair.Key;
        }
        return WowGuid128.Empty;
    }
    public uint[]? GetGemsForItem(WowGuid128 guid)
    {
        return ItemGems.TryGetValue(guid, out var gems) ? gems : null;
    }
    public void SaveGemsForItem(WowGuid128 guid, ReadOnlySpan<uint?> gems)
    {
        ref var existing = ref CollectionsMarshal.GetValueRefOrAddDefault(ItemGems, guid, out _);
        existing ??= new uint[ItemConst.MaxGemSockets];

        for (int i = 0; i < ItemConst.MaxGemSockets; i++)
        {
            if (gems[i] != null)
                existing[i] = (uint)gems[i]!;
        }
    }
    public WowGuid128 GetPetGuidByNumber(uint petNumber)
    {
        AssertObjectCacheOwner();
        lock (ObjectCacheLock)
        {
            return PetModernGuidByNumber.TryGetValue(petNumber, out var guid) ? guid : default;
        }
    }

    public void RegisterPet(WowGuid64 legacyGuid, WowGuid128 modernGuid, uint realEntry, uint petNumber)
    {
        AssertObjectCacheOwner();
        lock (ObjectCacheLock)
        {
            PetRealEntryByLegacyGuid[legacyGuid] = realEntry;
            PetLegacyGuidByModern[modernGuid] = legacyGuid;
            PetModernGuidByNumber[petNumber] = modernGuid;
        }
    }

    public void RegisterPetNameQuery(uint petNumber, WowGuid128 modernGuid)
    {
        AssertObjectCacheOwner();
        lock (ObjectCacheLock)
        {
            PetNameQueryGuidByNumber[petNumber] = modernGuid;
        }
    }

    // Consumes the registration. The client re-asks (and so re-registers) for as long as it still
    // needs the name, so keeping answered entries would only grow the map.
    public WowGuid128 TakePetNameQueryGuid(uint petNumber)
    {
        AssertObjectCacheOwner();
        lock (ObjectCacheLock)
        {
            return PetNameQueryGuidByNumber.Remove(petNumber, out var guid) ? guid : default;
        }
    }

    public uint? GetPetRealEntryFromLegacy(WowGuid64 legacyGuid)
    {
        AssertObjectCacheOwner();
        lock (ObjectCacheLock)
        {
            return PetRealEntryByLegacyGuid.TryGetValue(legacyGuid, out var entry) ? entry : null;
        }
    }

    public WowGuid64? GetLegacyPetGuid(WowGuid128 modernGuid)
    {
        AssertObjectCacheOwner();
        lock (ObjectCacheLock)
        {
            return PetLegacyGuidByModern.TryGetValue(modernGuid, out var legacy) ? legacy : null;
        }
    }

    // Re-resolve a possibly-stale modern Pet GUID (entry=pet_number, because the .To128
    // translation ran before RegisterPet had populated the map) to the corrected modern
    // Pet GUID (entry=creature_template.entry). PetModernGuidByNumber maps pet_number →
    // the last registered GUID for that pet. Returns null if not a Pet GUID, the pet isn't
    // registered, or the GUID is already correct.
    //
    // Only the entry comes from the registration. A pet keeps its number across spawns but
    // gets a new counter each time it is summoned or taken out of the stable, so the
    // registered GUID can belong to the previous spawn. Taking it whole pointed the player's
    // Summon at the spawn that had just gone into the stable: the new pet's model appeared
    // but its unit frame never bound.
    public WowGuid128? ResolveStalePetGuid(WowGuid128 stale)
    {
        if (stale.GetHighType() != HighGuidType.Pet) return null;
        uint realEntry;
        AssertObjectCacheOwner();
        lock (ObjectCacheLock)
        {
            if (!PetModernGuidByNumber.TryGetValue(stale.GetEntry(), out var registered))
                return null;
            realEntry = registered.GetEntry();
        }

        var corrected = WowGuid128.Create(HighGuidType703.Pet, 0, realEntry, stale.GetCounter());
        return corrected == stale ? null : corrected;
    }

    public void StoreOriginalObjectType(WowGuid128 guid, ObjectType type)
    {
        OriginalObjectTypes[guid] = type;
    }
    public ObjectType GetOriginalObjectType(WowGuid128 guid)
    {
        return OriginalObjectTypes.TryGetValue(guid, out var type) ? type : guid.GetObjectType();
    }
    public void StoreRealSpell(uint realSpellId, uint learnSpellId)
    {
        RealSpellToLearnSpell[realSpellId] = learnSpellId;
    }
    public uint GetLearnSpellFromRealSpell(uint spellId)
    {
        return RealSpellToLearnSpell.TryGetValue(spellId, out var learnSpell) ? learnSpell : spellId;
    }
    public void StoreCreatureClass(WowGuid128 guid, Class classId)
    {
        CreatureClasses[guid] = classId;
    }
    public void SetItemBuyCount(uint itemId, uint buyCount)
    {
        ItemBuyCount[itemId] = buyCount;
    }
    public uint GetItemBuyCount(uint itemId)
    {
        return ItemBuyCount.TryGetValue(itemId, out var count) ? count : 1u;
    }
    public void SetChannelId(string name, int id)
    {
        // If the name was previously mapped to a different id, evict the stale
        // reverse entry so ChannelNamesById can't accumulate dead ids.
        if (ChannelIds.TryGetValue(name, out var oldId) && oldId != id)
            ChannelNamesById.Remove(oldId);

        ChannelIds[name] = id;
        ChannelNamesById[id] = name;
    }
    public string GetChannelName(int id)
    {
        return ChannelNamesById.TryGetValue(id, out var name) ? name : "";
    }

    public string GetPlayerName(WowGuid128 guid)
    {
        if (CachedPlayers.TryGetValue(guid, out var cache) && cache.Name != null)
            return cache.Name;
        return "";
    }

    public WowGuid128 GetPlayerGuidByName(string name)
    {
        name = name.Trim().Replace("\0", "");
        foreach (var player in CachedPlayers)
        {
            if (player.Value.Name == name && !WowGuid128.IsUnknownPlayerGuid(player.Key))
                return player.Key;
        }
        return default;
    }

    public void UpdatePlayerCache(WowGuid128 guid, PlayerCache data)
    {
        if (data.Name != null)
            data.Name = data.Name.Trim().Replace("\0", "");

        if (CachedPlayers.TryGetValue(guid, out var existing))
        {
            if (!string.IsNullOrEmpty(data.Name))
                existing.Name = data.Name;
            if (data.RaceId != Race.None)
                existing.RaceId = data.RaceId;
            if (data.ClassId != Class.None)
                existing.ClassId = data.ClassId;
            if (data.SexId != Gender.None)
                existing.SexId = data.SexId;
            if (data.Level != 0)
                existing.Level = data.Level;
        }
        else
            CachedPlayers.Add(guid, data);
    }

    public Class GetUnitClass(WowGuid128 guid)
    {
        if (CachedPlayers.TryGetValue(guid, out var cache))
            return cache.ClassId;

        if (CreatureClasses.TryGetValue(guid, out var classId))
            return classId;

        return Class.Warrior;
    }

    public int GetLegacyFieldValueInt32<T>(WowGuid128 guid, T field) where T : Enum
    {
        int fieldIndex = LegacyVersion.GetUpdateField(field);
        if (fieldIndex < 0)
            return 0;

        var updates = GetCachedObjectFieldsLegacy(guid);
        if (updates != null && updates.TryGetValue(fieldIndex, out var value))
            return value.Int32Value;

        return 0;
    }

    public uint GetLegacyFieldValueUInt32<T>(WowGuid128 guid, T field) where T : Enum
    {
        int fieldIndex = LegacyVersion.GetUpdateField(field);
        if (fieldIndex < 0)
            return 0;

        var updates = GetCachedObjectFieldsLegacy(guid);
        if (updates != null && updates.TryGetValue(fieldIndex, out var value))
            return value.UInt32Value;

        return 0;
    }

    public float GetLegacyFieldValueFloat<T>(WowGuid128 guid, T field) where T : Enum
    {
        int fieldIndex = LegacyVersion.GetUpdateField(field);
        if (fieldIndex < 0)
            return 0;

        var updates = GetCachedObjectFieldsLegacy(guid);
        if (updates != null && updates.TryGetValue(fieldIndex, out var value))
            return value.FloatValue;

        return 0;
    }

    public Dictionary<int, UpdateField>? GetCachedObjectFieldsLegacy(WowGuid128 guid)
    {
        AssertObjectCacheOwner();
        lock (ObjectCacheLock)
        {
            ObjectCacheLegacy.TryGetValue(guid, out var dict);
            return dict;
        }
    }

}

public class ClientCastRequest
{
    public bool HasStarted;
    public bool PrepareSent;
    public bool StopSent; // the client stopped casting after it sent this one
    public uint SpellId;
    public uint LegacySpellId; // 0 = same as SpellId; non-zero when modern client used a renumbered spell (e.g. SoM 1.14.1+ items)
    public uint OverrideSpellId; // 0 = none; the spell a 4.3.4 server cast in its place (Trap Launcher's thrown traps)
    public uint SpellXSpellVisualId;
    public byte CastCount; // what the server echoes for this cast (WotLK and later); 0 = not counted
    public long Timestamp;
    public WowGuid128 ClientGUID;
    public WowGuid128 ServerGUID;
    public WowGuid128 ItemGUID;

    /// <summary>
    /// Whether a server packet with this spell and cast count is about this cast. The spell can be the
    /// one the client sent, the LegacySpellId resolved at item-use time (SoM 1.14.1+ renumbered
    /// on-use spells, Diamond Flask 17626 → 363880, and the legacy server replies with the old id) or
    /// the override. The count tells two casts of one spell apart, where both sides have one.
    /// </summary>
    public bool IsAnsweredBy(uint spellId, byte castCount) =>
        (castCount == 0 || CastCount == 0 || castCount == CastCount)
        && (SpellId == spellId
            || (LegacySpellId != 0 && LegacySpellId == spellId)
            || (OverrideSpellId != 0 && OverrideSpellId == spellId));
}
public class ArenaTeamData
{
    public string Name = null!;
    public uint TeamSize;
    public uint WeekPlayed;
    public uint WeekWins;
    public uint SeasonPlayed;
    public uint SeasonWins;
    public uint Rating;
    public uint Rank;
    public uint BackgroundColor;
    public uint EmblemStyle;
    public uint EmblemColor;
    public uint BorderStyle;
    public uint BorderColor;
}
public class GlobalSessionData
{
    public BNetServer.Networking.AccountInfo AccountInfo = null!;
    public BNetServer.Networking.GameAccountInfo GameAccountInfo = null!;
    public string Username = null!;
    public string LoginTicket = null!;
    public byte[] SessionKey = null!;
    public string Locale = null!;
    public string OS = null!;
    public uint Build;
    // The client's standard offset from UTC, from its Battle.net logon (null when it sent none),
    // and the zone its calendar goes by when this machine's zone has that offset.
    public System.TimeSpan? ClientUtcOffset;
    public System.TimeZoneInfo? ClientTimeZone;
    public GameSessionData GameState;
    
    public RealmId RealmId;
    public RealmManager RealmManager;
    public Realm? Realm => RealmManager.GetRealm(RealmId);

    public AccountMetaDataManager AccountMetaDataMgr = null!;
    public AccountDataManager AccountDataMgr = null!;

    public WorldSocket RealmSocket = null!;
    public WorldSocket InstanceSocket = null!;
    public AuthClient AuthClient = null!;
    public WorldClient? WorldClient;
    public SniffFile ModernSniff = null!;
    // Sniff of the cMangos↔HermesProxy legacy stream. Created lazily by WorldClient
    // on the first incoming SMSG once decryption is established. Used to capture an
    // (almost-)unaltered view of what the legacy server sends, so we can diff cMangos's
    // CreateObject content against TC's reference parse for the V3_4_3 canary investigation.
    public SniffFile LegacySniff = null!;

    public Dictionary<string, WowGuid128> GuildsByName = [];
    public Dictionary<uint, List<string>> GuildRanks = [];

    // Snapshots of the proxy-wide options captured at session creation.
    // Used by per-session components (AuthClient, WorldClient, packet log) to read
    // configuration without static Framework.Settings reads.
    public ClientOptions ClientOptions { get; }
    public LegacyServerOptions LegacyServerOptions { get; }
    public ProxyNetworkOptions NetworkOptions { get; }
    public DiagnosticsOptions DiagnosticsOptions { get; }
    public ThrottlingOptions ThrottlingOptions { get; }

    // Pre-computed read-only struct used on the per-packet LogPacket hot path to avoid
    // an IOptions<T> getter chain on every send/recv.
    public PacketLogContext PacketLogContext { get; }

    /// <summary>Packets to the modern client, sent now or held. See World/Outbox/CLAUDE.md.</summary>
    public ClientOutbox ToClient { get; }

    /// <summary>Packets to the legacy server, sent now or held. See World/Outbox/CLAUDE.md.</summary>
    public ServerOutbox ToServer { get; }

    /// <summary>
    /// The one thread at a time that runs this session's work. Packet handlers, timer callbacks and
    /// teardown are posted here rather than run wherever they arrived. See World/Session/CLAUDE.md.
    /// </summary>
    public SessionExecutor Executor { get; }

    public GlobalSessionData(
        ClientOptions clientOptions,
        LegacyServerOptions legacyServerOptions,
        ProxyNetworkOptions networkOptions,
        DiagnosticsOptions diagnosticsOptions,
        ThrottlingOptions throttlingOptions)
    {
        ClientOptions = clientOptions;
        LegacyServerOptions = legacyServerOptions;
        NetworkOptions = networkOptions;
        DiagnosticsOptions = diagnosticsOptions;
        ThrottlingOptions = throttlingOptions;
        PacketLogContext = new PacketLogContext(diagnosticsOptions.PacketsLog, clientOptions.ClientBuild);

        RealmManager = new RealmManager(clientOptions, networkOptions);
        Executor = new SessionExecutor(nameof(GlobalSessionData));
        ToClient = new ClientOutbox(new SessionClientWire(this));
        ToServer = new ServerOutbox(new SessionServerWire(this));
        // Deadlines are session work: they run on the owner, not on the timer thread.
        ToClient.RunDeadlinesOn(Executor);
        ToServer.RunDeadlinesOn(Executor);
        ToServer.SetGate(OutboxGate.SwingAnswered, open: true);
        GameState = GameSessionData.CreateNewGameSessionData(this);
    }

    /// <summary>
    /// Starts a fresh GameState. Holds tied to the old one are dropped first: a held packet that
    /// refers to the previous character must not reach the client after the switch.
    /// </summary>
    public void ReplaceGameState()
    {
        ToClient.Discard(OutboxScope.GameState);
        ToServer.Discard(OutboxScope.GameState);
        // Parked packets were built from the old state too, and the new one starts outside the world.
        ToClient.DiscardParked();
        ToClient.SetGate(OutboxGate.InWorld, open: false);
        ToServer.SetGate(OutboxGate.InWorld, open: false);
        // The new character has swung at nothing, and Discard(Session) closes every gate.
        ToServer.SetGate(OutboxGate.SwingAnswered, open: true);
        GameState = GameSessionData.CreateNewGameSessionData(this);
    }

    /// <summary>
    /// Runs after each legacy packet's handler: releases holds waiting for this opcode, closes the
    /// update batch if it was one, and acts on deadlines that must run on this thread.
    /// </summary>
    public void OnLegacyPacketHandled(Opcode opcode)
    {
        ToServer.Notify(OutboxEvent.OpcodeHandled(opcode));
        ToClient.Notify(OutboxEvent.OpcodeHandled(opcode));
        if (opcode is Opcode.SMSG_UPDATE_OBJECT or Opcode.SMSG_COMPRESSED_UPDATE_OBJECT)
        {
            ToClient.Notify(OutboxEvent.Signal(OutboxSignal.UpdateBatchEnd));
            ToServer.Notify(OutboxEvent.Signal(OutboxSignal.UpdateBatchEnd));
        }
        ToClient.Tick();
        ToServer.Tick();
        ToClient.TickParks();
    }
    
    public void StoreGuildRankNames(uint guildId, List<string> ranks)
    {
        GuildRanks[guildId] = ranks;
    }
    public uint GetGuildRankIdByName(uint guildId, string name)
    {
        if (GuildRanks.TryGetValue(guildId, out var ranks))
        {
            for (int i = 0; i < ranks.Count; i++)
            {
                if (ranks[i] == name)
                    return (uint)i;
            }
        }
        return 0;
    }
    public string GetGuildRankNameById(uint guildId, byte rankId)
    {
        if (GuildRanks.TryGetValue(guildId, out var ranks))
            return ranks[rankId];

        return $"Rank {rankId}";
    }
    public void StoreGuildGuidAndName(WowGuid128 guid, string name)
    {
        GuildsByName[name] = guid;
    }
    public WowGuid128 GetGuildGuid(string name)
    {
        if (GuildsByName.TryGetValue(name, out var guid))
            return guid;

        guid = WowGuid128.Create(HighGuidType703.Guild, (ulong)(GuildsByName.Count + 1));
        GuildsByName.Add(name, guid);
        return guid;
    }

    public WowGuid128 GetGameAccountGuidForPlayer(WowGuid128 playerGuid)
    {
        if (GameState.OwnCharacters.Any(own => own.CharacterGuid == playerGuid))
            return WowGuid128.Create(HighGuidType703.WowAccount, GameAccountInfo.Id);
        else
            return WowGuid128.Create(HighGuidType703.WowAccount, playerGuid.GetCounter());
    }

    public WowGuid128 GetBnetAccountGuidForPlayer(WowGuid128 playerGuid)
    {
        if (GameState.OwnCharacters.Any(own => own.CharacterGuid == playerGuid))
            return WowGuid128.Create(HighGuidType703.BNetAccount, AccountInfo.Id);
        else
            return WowGuid128.Create(HighGuidType703.BNetAccount, playerGuid.GetCounter());
    }

    public void OnDisconnect()
    {
        if (ModernSniff != null)
        {
            ModernSniff.CloseFile();
            ModernSniff = null!;
        }
        if (LegacySniff != null)
        {
            LegacySniff.CloseFile();
            LegacySniff = null!;
        }
        if (AuthClient != null)
        {
            AuthClient.Disconnect();
            AuthClient = null!;
        }
        // The ticket stood for the legacy login just dropped. Left behind, a launcher or a
        // reconnecting client could log in to this dead session with it.
        if (LoginTicket != null)
            BNetServer.BnetSessionTicketStorage.SessionsByTicket.TryRemove(KeyValuePair.Create(LoginTicket, this));
        if (WorldClient != null)
        {
            WorldClient.Disconnect();
            WorldClient = null;
        }
        if (RealmSocket != null)
        {
            RealmSocket.CloseSocket();
            RealmSocket = null!;
        }
        if (InstanceSocket != null)
        {
            InstanceSocket.CloseSocket();
            InstanceSocket = null!;
        }

        ToClient.Detach(Framework.Constants.ConnectionType.Realm);
        ToClient.Detach(Framework.Constants.ConnectionType.Instance);
        ToClient.Discard(OutboxScope.Session);
        ToServer.Discard(OutboxScope.Session);
        ReplaceGameState();
    }

    public void SendHermesTextMessage(string message, bool isError = false)
    {
        var socket = InstanceSocket;
        if (socket == null)
        {
            return;
        }

        var wholeMessage = new StringBuilder();
        wholeMessage.Append("|cFF111111[|r|cFF33DD22HermesProxy|r|cFF111111]|r ");
        if (isError)
            wholeMessage.Append("|cFFFF0000");
        wholeMessage.Append(message);

        var chatPkt = new ChatPkt(this, ChatMessageTypeModern.System, wholeMessage.ToString());
        socket.SendPacket(chatPkt);
    }
}
