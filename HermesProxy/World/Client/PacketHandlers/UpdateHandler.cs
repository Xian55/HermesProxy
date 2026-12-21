//#define DEBUG_UPDATES

using Framework.GameMath;
using Framework.Logging;
using HermesProxy.Enums;
using HermesProxy.World.Dispatch;
using HermesProxy.World.Enums;
using HermesProxy.World.Logging;
using HermesProxy.World.Objects;
using HermesProxy.World.Outbox;
using HermesProxy.World.Server;
using HermesProxy.World.Server.Packets;
using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.Linq;

namespace HermesProxy.World.Client;

public partial class WorldClient
{
    // TrinityCore 4.3.4 UNIT_NPC_FLAG_REFORGER and UNIT_NPC_FLAG_TRANSMOGRIFIER.
    private const uint CataNpcFlagReforger = 0x08000000;
    private const uint CataNpcFlagTransmogrifier = 0x10000000;

    // TrinityCore 4.3.4 PLAYER_EXPLORED_ZONES_1: 156 fields.
    private const int CataExploredZoneFields = 156;

    private static readonly Microsoft.Extensions.Logging.ILogger _melObjLifeClient =
        Log.CreateMelLogger(Log.CategoryServer);

    private static readonly Microsoft.Extensions.Logging.ILogger _melGoFields =
        Log.CreateMelLogger(Log.CategoryServer);

    private static readonly Microsoft.Extensions.Logging.ILogger _melUpdateValues =
        Log.CreateMelLogger(Log.CategoryServer);

    /// <summary>
    /// Writes a quaternion into GameObjectData's pre-allocated ParentRotation buffer. This runs
    /// once per GameObject create, so it must not allocate.
    /// </summary>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static void SetParentRotation(float?[] target, float x, float y, float z, float w)
    {
        target[0] = x;
        target[1] = y;
        target[2] = z;
        target[3] = w;
    }

    /// <summary>
    /// ParentRotation for a destructible building (GAMEOBJECT_TYPE_DESTRUCTIBLE_BUILDING).
    ///
    /// The client does not read this slot's first component as a rotation. It reinterprets the
    /// float's raw bits as a <c>DestructibleModelData.db2</c> id and draws that record's
    /// <c>State0WMO</c>. Given an id it cannot resolve it still creates the object — targetable,
    /// hit-tested, health tooltip — but attaches no geometry and no collision, which is exactly
    /// how issue #184 presented. We wrote 0 here, which is not a valid id.
    ///
    /// This is upstream behaviour, not a guess. TrinityCore 3.4.3 does the same memcpy for the
    /// same reason (GameObject.cpp, GameObject::Create, GAMEOBJECT_TYPE_DESTRUCTIBLE_BUILDING):
    ///
    ///     // yes, even after the updatefield rewrite this garbage hack is still in client
    ///     QuaternionData reinterpretId;
    ///     memcpy(&amp;reinterpretId.x, &amp;m_goInfo->destructibleBuilding.DestructibleModelRec, sizeof(float));
    ///     SetUpdateFieldValue(... GameObjectData::ParentRotation), reinterpretId);
    ///
    /// Independently reproduced on a GM-spawned gate (entry 190722, DisplayID 7906) in Durotar
    /// with every other field byte-identical to a native capture: bits 0 and 100 drew nothing,
    /// bits 42 and 43 (both State0WMO 7906) drew the gate, and bits 44 (State0WMO 8208) drew a
    /// visibly different building — which is what proves it is an id lookup rather than any
    /// "non-zero" quirk.
    ///
    /// A real rotation cannot be expressed here at all; the object's facing travels in the
    /// create's own rotation block, which we already forward.
    ///
    /// The id is gameobject_template.data[18] (destructibleBuilding.DestructibleModelRec),
    /// learned from SMSG_QUERY_GAME_OBJECT_RESPONSE and cached per entry.
    /// </summary>
    private void SetDestructibleParentRotation(float?[] target, uint entry, int? displayId)
    {
        // gameobject_template.data[18] is authoritative when we have already seen the entry's
        // template go past.
        int modelId;
        if (entry == 0
            || !GetSession().GameState.DestructibleModelIdByEntry.TryGetValue(entry, out modelId)
            || modelId == 0)
        {
            // First sight of this entry: the query response has not arrived yet and would land
            // after this create, leaving the building invisible for the rest of the
            // battleground. Recover the id from the DisplayID instead — every
            // DestructibleModelData record names its intact model in State0WMO — and ask for
            // the template so later creates use the server's own value.
            RequestTransportTemplate(entry);
            modelId = displayId is int display
                ? DestructibleModelLookup.GetModelIdForDisplay(display)
                : 0;
        }

        target[0] = modelId != 0 ? BitConverter.Int32BitsToSingle(modelId) : 0f;
        target[1] = 0f;
        target[2] = 0f;
        target[3] = 1f;
    }

    // A V3_4_3 corpse destroy waits for the end of the next update batch; a create for the same
    // corpse in that batch cancels both (ShouldSkipV343CorpseRecreate). The timeout only matters
    // if no update batch follows at all.
    private static readonly HoldOptions CorpseDestroyHold = new(
        Timeout: TimeSpan.FromSeconds(5),
        OnTimeout: OutboxTimeoutAction.Release);

    private static HoldKey CorpseDestroyKey(WowGuid128 guid) => new(HoldKeyKind.CorpseDestroy, guid.Low, guid.High);

    /// <summary>
    /// A V3_4_3 update batch with a pet create, held until the client has the player object. Goes
    /// out on its own when the player becomes known, or is claimed by the player's deferred batch
    /// (<see cref="FlushDeferredUpdate"/>) and merged into it.
    /// </summary>
    private sealed record HeldPetUpdateBatch(UpdateObject UpdateObject, List<AuraUpdate> AuraUpdates)
    {
        public static readonly HoldKey Key = new(HoldKeyKind.PetUpdateBatch);

        // Longer than the deferred player batch's timeout, so that batch claims these first.
        public static readonly HoldOptions Hold = new(
            Timeout: TimeSpan.FromSeconds(20),
            OnTimeout: OutboxTimeoutAction.Release,
            Key: Key);
    }

    /// <summary>
    /// A V3_4_3 <c>SMSG_UPDATE_OBJECT</c> carrying only the player's own Values, which arrived while
    /// the client did not have the player object yet: at login its create is still held for item
    /// templates (issue #34), and at a teleport the client is between <c>SMSG_NEW_WORLD</c> and the
    /// re-create. These used to be stripped, which lost whatever state they carried — a new
    /// warrior's Battle Stance, so the client showed the empty non-stance action bar, and a
    /// mounted login's MountDisplayID, so the character rode nothing (issue #300).
    /// </summary>
    private sealed record HeldPlayerValues(UpdateObject UpdateObject)
    {
        public static readonly HoldKey Key = new(HoldKeyKind.PlayerValuesBatch);

        // Longer than the deferred player batch's 10 s, so a create that only goes out on that
        // timeout still gets its Values. Discarded rather than released when it expires: Values
        // for a guid the client never received come straight back as CMSG_OBJECT_UPDATE_FAILED.
        public static readonly HoldOptions Hold = new(
            Timeout: TimeSpan.FromSeconds(20),
            OnTimeout: OutboxTimeoutAction.Discard,
            Key: Key);
    }

    /// <summary>Takes every held player-Values batch, oldest first, so the caller can send them itself.</summary>
    private static List<UpdateObject> ClaimHeldPlayerValues(GlobalSessionData session)
    {
        List<UpdateObject> batches = [];
        while (session.ToClient.Peek<HeldPlayerValues>(HeldPlayerValues.Key) is { } held &&
               session.ToClient.Claim(HeldPlayerValues.Key, held))
            batches.Add(held.UpdateObject);
        return batches;
    }

    /// <summary>Takes every held pet batch, oldest first, so the caller can send them itself.</summary>
    private static List<UpdateObject> ClaimHeldPetUpdateBatches(GlobalSessionData session)
    {
        List<UpdateObject> batches = [];
        while (session.ToClient.Peek<HeldPetUpdateBatch>(HeldPetUpdateBatch.Key) is { } held &&
               session.ToClient.Claim(HeldPetUpdateBatch.Key, held))
            batches.Add(held.UpdateObject);
        return batches;
    }

    // Handlers for SMSG opcodes coming the legacy world server
    [HandlesSmsg(Opcode.SMSG_DESTROY_OBJECT)]
    internal void HandleDestroyObject(WorldPacket packet)
    {
        WowGuid128 guid = packet.ReadGuid().To128(GetSession().GameState);
        if (ModernVersion.IsWotLKClassicOrLater
            && guid.GetHighType() == HighGuidType.Corpse)
        {
            var toClient = GetSession().ToClient;
            var key = CorpseDestroyKey(guid);
            // A second destroy for the same corpse replaces the first, so the client gets one.
            toClient.Cancel(key);
            toClient.When(OutboxEvent.Signal(OutboxSignal.UpdateBatchEnd),
                () => FlushDeferredCorpseDestroy(guid),
                CorpseDestroyHold with { Key = key });
            World.Logging.ObjectLifecycleLogMessages.CorpseDestroyDeferred(
                _melObjLifeClient, guid.Low, guid.High,
                toClient.PendingCount);
            return;
        }

        bool hiddenTbcPortalIcon = IsHiddenTbcPortalIcon(guid);
        lock (GetSession().GameState.ObjectCacheLock)
        {
            GetSession().GameState.ObjectCacheLegacy.Remove(guid);
            GetSession().GameState.ObjectCacheModern.Remove(guid);
        }
        GetSession().GameState.LastAuraCasterOnTarget.Remove(guid);
        GetSession().GameState.VehicleRecIds.Remove(guid);
        ForgetAurasOfDroppedObject(guid);
        ForgetTbcPortalIcon(guid);
        // The client is about to drop this object, so it must stop counting as "known".
        // ClientKnownGuids gates Values forwarding in FilterV3_4_3Values; leaving a
        // destroyed guid in the set lets later Values deltas through for an object the
        // client no longer has, and it answers CMSG_OBJECT_UPDATE_FAILED. If the object
        // comes back it arrives as a fresh CreateObject, which re-adds it.

        bool wasKnown = GetSession().GameState.ClientKnownGuids.Remove(guid);
        ForgetPetObjectIfLost(guid, wasKnown);
        World.Logging.ObjectLifecycleLogMessages.KnownGuidRemoved(
            _melObjLifeClient, guid.Low, guid.High, "destroy-object", wasKnown);

        var companion = GetSession().GameState.SummonedCompanionCreatureGuid;
        if (!companion.IsEmpty() && guid == companion)
        {
            GetSession().GameState.SummonedCompanionCreatureGuid = WowGuid128.Empty;
            GetSession().GameState.SummonedCompanionLegacyGuid = WowGuid64.Empty;
        }

        if (hiddenTbcPortalIcon)
            return;

        UpdateObject updateObject = new UpdateObject(GetSession().GameState);
        updateObject.DestroyedGuids.Add(guid);
        SendPacketToClient(updateObject);

        ClearBarOfDestroyedVehicle(guid);
    }

    bool ShouldSkipV343CorpseRecreate(WowGuid128 guid)
    {
        if (!ModernVersion.IsWotLKClassicOrLater
            || guid.GetHighType() != HighGuidType.Corpse)
            return false;
        if (GetSession().ToClient.Cancel(CorpseDestroyKey(guid)))
        {
            World.Logging.ObjectLifecycleLogMessages.CorpseRecreateSkipped(
                _melObjLifeClient, guid.Low, guid.High, "paired-with-deferred-destroy");
            return true;
        }
        if (GetSession().GameState.ClientKnownGuids.Contains(guid))
        {
            World.Logging.ObjectLifecycleLogMessages.CorpseRecreateSkipped(
                _melObjLifeClient, guid.Low, guid.High, "already-known");
            return true;
        }
        return false;
    }

    void FlushDeferredCorpseDestroy(WowGuid128 guid)
    {
        lock (GetSession().GameState.ObjectCacheLock)
        {
            GetSession().GameState.ObjectCacheLegacy.Remove(guid);
            GetSession().GameState.ObjectCacheModern.Remove(guid);
        }
        GetSession().GameState.LastAuraCasterOnTarget.Remove(guid);
        GetSession().GameState.VehicleRecIds.Remove(guid);
        bool wasKnown = GetSession().GameState.ClientKnownGuids.Remove(guid);
        ForgetPetObjectIfLost(guid, wasKnown);
        World.Logging.ObjectLifecycleLogMessages.KnownGuidRemoved(
            _melObjLifeClient, guid.Low, guid.High, "deferred-corpse-destroy", wasKnown);
        UpdateObject destroy = new UpdateObject(GetSession().GameState);
        destroy.DestroyedGuids.Add(guid);
        SendPacketToClient(destroy);
    }

    [HandlesSmsg(Opcode.SMSG_COMPRESSED_UPDATE_OBJECT)]
    internal void HandleCompressedUpdateObject(WorldPacket packet)
    {
        using (var packet2 = packet.Inflate(packet.ReadInt32()))
        {
            HandleUpdateObject(packet2);
        }
    }

    /// <summary>
    /// Whether a legacy transport CreateObject may reach a V3_4_3 client. Covers both
    /// legacy TRANSPORT (gameobject type 11: elevators, subway cars, ICC sleds) and
    /// MO_TRANSPORT (type 15: zeppelins, boats). The V1_14 and V2_5 targets forward both
    /// unconditionally; this filter exists only on the V3_4_3 path. Upstream issue #96.
    /// </summary>
    private bool MayForwardTransport(HighGuidTypeLegacy legacyHigh, ObjectUpdate updateData) =>
        GetSession().DiagnosticsOptions.ForwardTransportsV343 &&
        HasUsableTransportPosition(updateData.GameObjectData?.TypeID, updateData.CreateData?.MoveInfo?.Position);

    /// <summary>
    /// Whether a transport create's position is one the client can place the transport from.
    /// Testing the position rather than the backend keeps a placeholder create filtered
    /// wherever it comes from.
    /// </summary>
    internal static bool HasUsableTransportPosition(sbyte? gameObjectType, Vector3? position)
    {
        if (position == null)
            return false;

        // cMaNGOS writes (0,0,0) for every MO_TRANSPORT (GameObject::GetStationaryX): a 3.3.5a
        // client places those from their taxi path and the clock alone, and so does the 3.4.3
        // client (#101: The Mighty Wind docked, took a rider on board and crossed to Northrend
        // from such a create). A type 11 transport animates around the position its create
        // carries, so one at the origin is still a placeholder. The type, not the guid: cMaNGOS
        // gives some type 11 elevators an MO_TRANSPORT guid.
        if (position.Value == Vector3.Zero)
            return gameObjectType == (sbyte)GameObjectTypeModern.MOTransport;

        return true;
    }

    // Enum.GetValues is reflection and allocates a new array on every call. The GameObject
    // ingest trace walks this list per object per update batch, so it is materialised once.
    private static readonly GameObjectField[] _goFieldsForTrace = Enum.GetValues<GameObjectField>();

    // The modern client never sends CMSG_QUERY_GAME_OBJECT for a transport it is merely
    // looking at, so it never learns gameobject_template.Data0 — the taxi path id a
    // MO_TRANSPORT flies along. Ask the legacy server ourselves the first time we forward
    // one; SMSG_QUERY_GAME_OBJECT_RESPONSE is relayed to the client unconditionally.
    // Once per GameState, as for lock templates below: another client on this proxy, or this
    // one after a relog, needs the answer again.
    internal void RequestTransportTemplate(uint entry)
    {
        if (entry == 0)
            return;
        if (!GetSession().GameState.TransportTemplateRequested.Add(entry))
            return;

        var query = new WorldPacket(Opcode.CMSG_QUERY_GAME_OBJECT);
        query.WriteUInt32(entry);
        query.WriteGuid(new WowGuid64(HighGuidTypeLegacy.GameObject, entry, 1));
        SendPacketToServer(query);
        Log.Print(LogType.Trace, $"[Transport] requested gameobject template for transport entry={entry}");
    }

    // The modern client only sends CMSG_QUERY_GAME_OBJECT when its own Cache/WDB has no
    // entry for the template, so the lock id the cast rewrite depends on cannot be harvested
    // from a query the client may never make. Ask for it ourselves the first time a
    // lock-bearing GameObject is forwarded; the response is relayed to the client
    // unconditionally, exactly as for transports above. See GameObjectLockRemap, issue #269.
    private void RequestGameObjectLockTemplate(uint entry, sbyte? typeId)
    {
        if (entry == 0 || typeId is not { } type)
            return;

        // Only the types that carry a Lock.dbc id are worth a round-trip. A zone holds a few
        // dozen distinct lock-bearing entries and each is asked about once per session.
        if (!IsLockBearingGameObjectType(type))
            return;

        var gameState = GetSession().GameState;
        if (gameState.GoLockIdByEntry.ContainsKey(entry))
            return;
        if (!gameState.GoLockTemplateRequested.TryAdd(entry, 0))
            return;

        var query = new WorldPacket(Opcode.CMSG_QUERY_GAME_OBJECT);
        query.WriteUInt32(entry);
        query.WriteGuid(new WowGuid64(HighGuidTypeLegacy.GameObject, entry, 1));
        SendPacketToServer(query);
    }

    // TBC 2.5.x displays both the normal portal doodad and the heroic skull icon when both
    // are forwarded; the client no longer filters them by difficulty. The skull icon is the
    // icon display; hide it while the legacy server's dungeon difficulty is Normal.
    internal const int TbcPortalIconDisplayId = 7149;

    internal bool FilterTbcPortalIcon(ObjectUpdate updateData, bool filtered)
    {
        if (ModernVersion.ExpansionVersion != 2 || filtered)
            return filtered;

        var gameObject = updateData.GameObjectData;
        if (gameObject?.TypeID != (sbyte)GameObjectTypeLegacy.DungeonDifficulty
            || gameObject.DisplayID != TbcPortalIconDisplayId)
            return filtered;

        var state = GetSession().GameState;
        state.TbcPortalIconUpdates[updateData.Guid] = updateData;
        if (state.LegacyDungeonDifficulty == DifficultyLegacy.Normal)
            return true;

        state.VisibleTbcPortalIcons.Add(updateData.Guid);
        return filtered;
    }

    internal bool IsHiddenTbcPortalIcon(WowGuid128 guid)
    {
        if (ModernVersion.ExpansionVersion != 2)
            return false;

        var state = GetSession().GameState;
        return state.TbcPortalIconUpdates.ContainsKey(guid)
            && !state.VisibleTbcPortalIcons.Contains(guid);
    }

    /// <summary>
    /// Handles a legacy game-object despawn for a tracked TBC portal icon. Returns true when the
    /// icon was handled and the caller must not forward the plain despawn. A hidden icon was
    /// never sent to the client; a visible one has to leave the client's world with OutOfRange,
    /// because the 2.5.x client only plays the despawn animation on SMSG_GAME_OBJECT_DESPAWN.
    /// </summary>
    internal bool HandleTbcPortalIconDespawn(WowGuid128 guid)
    {
        if (ModernVersion.ExpansionVersion != 2)
            return false;

        var state = GetSession().GameState;
        bool visible = state.VisibleTbcPortalIcons.Remove(guid);
        bool tracked = state.TbcPortalIconUpdates.Remove(guid);
        if (!tracked && !visible)
            return false;

        if (visible)
        {
            var gone = new UpdateObject(state);
            gone.OutOfRangeGuids.Add(guid);
            SendPacketToClient(gone);
        }
        return true;
    }

    internal void ForgetTbcPortalIcon(WowGuid128 guid)
    {
        if (ModernVersion.ExpansionVersion != 2)
            return;

        var state = GetSession().GameState;
        state.TbcPortalIconUpdates.Remove(guid);
        state.VisibleTbcPortalIcons.Remove(guid);
    }

    internal void ClearTbcPortalIcons()
    {
        var state = GetSession().GameState;
        state.TbcPortalIconUpdates.Clear();
        state.VisibleTbcPortalIcons.Clear();
    }

    internal void ApplyTbcPortalIconDifficulty()
    {
        if (ModernVersion.ExpansionVersion != 2)
            return;

        var state = GetSession().GameState;
        if (state.LegacyDungeonDifficulty == DifficultyLegacy.Normal)
        {
            // SMSG_GAME_OBJECT_DESPAWN only plays the despawn on the 2.5.x client and leaves the
            // object in its world, so the skull went on showing. Out of range takes it away.
            if (state.VisibleTbcPortalIcons.Count != 0)
            {
                var gone = new UpdateObject(state);
                foreach (var guid in state.VisibleTbcPortalIcons)
                    gone.OutOfRangeGuids.Add(guid);
                SendPacketToClient(gone);
            }
            state.VisibleTbcPortalIcons.Clear();
            return;
        }

        if (state.TbcPortalIconUpdates.Count == 0)
            return;

        UpdateObject? batch = null;
        foreach (var pair in state.TbcPortalIconUpdates)
        {
            if (state.VisibleTbcPortalIcons.Add(pair.Key))
            {
                batch ??= new UpdateObject(state);
                batch.ObjectUpdates.Add(pair.Value);
            }
        }
        if (batch != null)
            SendPacketToClient(batch);
    }

    private static bool IsLockBearingGameObjectType(sbyte typeId) => (GameObjectTypeLegacy)typeId switch
    {
        GameObjectTypeLegacy.Door or
        GameObjectTypeLegacy.Button or
        GameObjectTypeLegacy.QuestGiver or
        GameObjectTypeLegacy.Chest or
        GameObjectTypeLegacy.Trap or
        GameObjectTypeLegacy.Goober or
        GameObjectTypeLegacy.AreaDamage or
        GameObjectTypeLegacy.Camera or
        GameObjectTypeLegacy.FlagStand or
        GameObjectTypeLegacy.FishingHole or
        GameObjectTypeLegacy.FlagDrop => true,
        _ => false,
    };

    // A Values or create block needs somewhere to put the auras and powers it carries before it
    // knows whether it carries any, and on a 3.3.5a backend it almost never does: auras arrive
    // through SMSG_AURA_UPDATE (the legacy field block has no UNIT_FIELD_AURA at all), and powers
    // are only forwarded for the player and their pet. So one of each is reused from block to
    // block and handed over only when a block has filled it, at which point the next block builds
    // a fresh one. A packet whose blocks are read one at a time on the session owner is the only
    // reader, and the scratch is released before the filled packet is sent, so nothing downstream
    // can be holding the instance that gets reused.
    private AuraUpdate? _blockAuraUpdate;
    private PowerUpdate? _blockPowerUpdate;

    /// <summary>
    /// Adds a translated block to the batch, unless no writer could build it.
    /// </summary>
    /// <remarks>
    /// Both <c>ObjectUpdateBuilder</c>s resolve the type the same way — the create block's own
    /// type, otherwise the guid's — and their constructors throw on anything outside the set
    /// below. A guid whose high we do not map comes back from <c>GetObjectType</c> as
    /// <see cref="ObjectType.Object"/>, so such a block used to travel all the way to
    /// <c>WritePacketData</c> and throw there: at send time, inside the outbox, after the batch
    /// had already been split and partly written. Dropping the one block here costs the rest of
    /// the batch nothing.
    /// </remarks>
    private bool AddUpdateIfWritable(UpdateObject updateObject, ObjectUpdate updateData, string blockType)
    {
        ObjectType type = updateData.CreateData?.ObjectType ?? updateData.Guid.GetObjectType();
        if (type is not (ObjectType.Item or ObjectType.Container or ObjectType.Unit or ObjectType.Player
            or ObjectType.ActivePlayer or ObjectType.GameObject or ObjectType.DynamicObject or ObjectType.Corpse))
        {
            UpdateHandlerLogMessages.UnwritableObjectTypeDropped(
                _melUpdateValues, blockType, updateData.Guid.Low, updateData.Guid.High, (int)type);
            return false;
        }

        updateObject.ObjectUpdates.Add(updateData);
        return true;
    }

    private AuraUpdate RentBlockAuraUpdate(WowGuid128 guid, bool updateAll)
    {
        if (_blockAuraUpdate is not { } reused)
            return _blockAuraUpdate = new AuraUpdate(guid, updateAll);

        reused.UnitGUID = guid;
        reused.UpdateAll = updateAll;
        reused.Auras.Clear();
        return reused;
    }

    private PowerUpdate RentBlockPowerUpdate(WowGuid128 guid)
    {
        if (_blockPowerUpdate is not { } reused)
            return _blockPowerUpdate = new PowerUpdate(guid);

        reused.Guid = guid;
        reused.Powers.Clear();
        return reused;
    }

    // A 4.3.4 power field is the class's slot, not the power type; see LegacyPowerSlotsCata.
    PowerType LegacyPowerTypeAt(WowGuid128 guid, ObjectUpdate updateData, int slot)
    {
        var state = GetSession().GameState;
        if (state.HunterPetGuids.Contains(guid))
            return LegacyPowerSlotsCata.PetTypeAt(slot);

        Class classId = updateData.UnitData.ClassId != null
            ? (Class)updateData.UnitData.ClassId
            : state.GetUnitClass(guid);
        return LegacyPowerSlotsCata.TypeAt(classId, slot);
    }

    // A 3.4.3 or later client keeps a creature's powers in no class's slots: its own power type is
    // slot 0 and combo points slot 2, whatever its class (TrinityCore wotlk_classic
    // Creature::GetPowerIndex, and every creature in a native capture). By the class table a
    // warrior-class vehicle whose power display is energy, such as Soo-holu in Will of the Titans,
    // had no energy at all, and the client refused its spells for want of it. Invalid where the
    // class table applies: players, hunter pets, the older clients, and a 4.3.4 server, whose
    // power fields are the class's slots already.
    PowerType CreatureDisplayPower(WowGuid128 guid, ObjectType objectType, Dictionary<int, UpdateField> updates)
    {
        if (objectType != ObjectType.Unit || IsCataLegacy || !ModernVersion.IsWotLKClassicOrLater
            || GetSession().GameState.HunterPetGuids.Contains(guid))
            return PowerType.Invalid;

        int bytes0 = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_BYTES_0);
        return bytes0 >= 0 && updates.TryGetValue(bytes0, out var field)
            ? (PowerType)((field.UInt32Value >> 24) & 0xFF)
            : PowerType.Mana;
    }

    // 3.3.5 and 4.3.4 send what a power's regeneration adds to its power type's base (mana's is the
    // whole rate), 3.3.5 by power type and 4.3.4 in the class's power slot. The 3.4.3 and 4.4.2
    // clients add the same bases from their PowerType table, so the modifiers go over as they are.
    // Without them the 4.4.2 client counted a hunter's focus back at the bare 5 a second while the
    // server gave 4, and let shots go out that the server refused for want of focus; the 3.4.3
    // client counted a rogue's energy at 10 a second through Adrenaline Rush, where the server gave 20.
    void CopyPowerRegenModifiers(WowGuid128 guid, ObjectUpdate updateData, BitArray updateMaskArray, Dictionary<int, UpdateField> updates)
    {
        int flat = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_POWER_REGEN_FLAT_MODIFIER);
        int interrupted = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_POWER_REGEN_INTERRUPTED_FLAT_MODIFIER);
        if (flat < 0 || interrupted < 0)
            return;

        var state = GetSession().GameState;
        for (int i = 0; i < LegacyVersion.GetPowersCount(); i++)
        {
            bool hasFlat = updateMaskArray[flat + i];
            bool hasInterrupted = updateMaskArray[interrupted + i];
            if (!hasFlat && !hasInterrupted)
                continue;

            PowerType power = IsCataLegacy ? LegacyPowerTypeAt(guid, updateData, i) : (PowerType)i;
            if (power == PowerType.Invalid)
                continue;

            sbyte slot;
            if (state.HunterPetGuids.Contains(guid))
                slot = ClassPowerTypes.GetPowerSlotForPet(power);
            else
            {
                Class classId = updateData.UnitData.ClassId != null
                    ? (Class)updateData.UnitData.ClassId
                    : state.GetUnitClass(guid);
                slot = ClassPowerTypes.GetPowerSlotForClass(classId, power);
            }
            if (slot < 0)
                continue;

            if (hasFlat)
                updateData.UnitData.EnsurePowerRegenFlatModifier()[slot] = updates[flat + i].FloatValue;
            if (hasInterrupted)
                updateData.UnitData.EnsurePowerRegenInterruptedFlatModifier()[slot] = updates[interrupted + i].FloatValue;
        }
    }

    [HandlesSmsg(Opcode.SMSG_UPDATE_OBJECT)]
    internal void HandleUpdateObject(WorldPacket packet)
    {
        // 4.3.4 leads with the map id (TrinityCore 4.3.4 UpdateData::BuildPacket).
        if (IsCataLegacy)
            packet.ReadUInt16();
        var count = packet.ReadUInt32();
        PrintString($"Updates Count = {count}");

        if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V3_0_2_9056))
            packet.ReadBool(); // Has Transport

        // Null until an item create names an unknown template, which almost no batch does.
        HashSet<uint>? missingItemTemplates = null;
        List<AuraUpdate> auraUpdates = new List<AuraUpdate>();
        UpdateObject updateObject = new UpdateObject(GetSession().GameState);

        for (var i = 0; i < count; i++)
        {
            UpdateTypeLegacy type = IsCataLegacy ? ReadUpdateTypeCata(packet) : (UpdateTypeLegacy)packet.ReadUInt8();
            PrintString($"Update Type = {type}", i);

            switch (type)
            {
                case UpdateTypeLegacy.Values:
                {
                    var oldGuid = packet.ReadPackedGuid();
                    var guid = oldGuid.To128(GetSession().GameState);
                    PrintString($"Guid = {guid.ToString()}", i);

                    ObjectUpdate updateData = new ObjectUpdate(guid, UpdateTypeModern.Values, GetSession());
                    AuraUpdate auraUpdate = RentBlockAuraUpdate(guid, false);
                    PowerUpdate powerUpdate = RentBlockPowerUpdate(guid);
                    ReadValuesUpdateBlock(packet, ref guid, updateData, auraUpdate, powerUpdate, i);

                    // The client never received a withheld TBC portal skull, so forwarding its
                    // Values would only come back as CMSG_OBJECT_UPDATE_FAILED.
                    if (IsHiddenTbcPortalIcon(guid))
                        break;

                    // Bag contents and stack counts arrive as Item/Container Values
                    // updates, which is how a sold or destroyed quest item shows up.
                    var valuesObjectType = guid.GetObjectType();
                    if (valuesObjectType == ObjectType.Item ||
                        valuesObjectType == ObjectType.Container)
                        GetSession().GameState.InventoryChangedSinceQuestResync = true;

                    // Correlates legacy-side reads with the modern-side WriteValuesUpdate
                    // output: the legacy GUID type and entry/counter (which explains why the
                    // client may never have had a CreateObject for a repeating guid), and
                    // which modern descriptor sections carry any concrete field -- a non-empty
                    // delta being what actually transmits. Every argument below walks arrays
                    // or reads through nullables, and this runs on every Values block of every
                    // SMSG_UPDATE_OBJECT, so the whole thing sits behind an explicit gate
                    // rather than relying on the LoggerMessage IsEnabled check.
                    if (Log.IsTraceEnabled)
                    {
                        var u = updateData.UnitData;
                        var o = updateData.ObjectData;
                        var pd = updateData.PlayerData;
                        var a = updateData.ActivePlayerData;
                        // The generated V3_4_3 descriptor predicates, which are also what the
                        // Values filter and the update writer use. These flags exist to answer
                        // "will this delta transmit?", so anything else here is a wrong answer
                        // wearing the right name: they were three hand-written field lists, and
                        // PlayerData's covered six of its fields with QuestLog not among them.
                        // That printed playerAnyField=false for a live quest-accept and sent the
                        // 2026-09-12 investigation looking at ActivePlayerData for two days.
                        var gs = GetSession().GameState;
                        bool objectHasAnyField = Objects.Version.V3_4_3_54261.ObjectUpdateBuilder.HasAnyObjectFieldSet(updateData, gs);
                        bool unitHasAnyField = Objects.Version.V3_4_3_54261.ObjectUpdateBuilder.HasAnyUnitFieldSet(updateData, gs);
                        bool playerHasAnyField = Objects.Version.V3_4_3_54261.ObjectUpdateBuilder.HasAnyPlayerFieldSet(updateData, gs);
                        bool activeHasAnyField = Objects.Version.V3_4_3_54261.ObjectUpdateBuilder.HasAnyActivePlayerFieldSet(updateData, gs);

                        UpdateHandlerLogMessages.ValuesUpdateIn(
                            _melUpdateValues, i, guid.Low, guid.High,
                            oldGuid.GetHighGuidTypeLegacy(), oldGuid.GetEntry(), oldGuid.GetCounter(),
                            guid == gs.CurrentPlayerGuid,
                            objectHasAnyField,
                            u != null, unitHasAnyField, u?.Health, u?.MaxHealth, u?.Flags ?? 0,
                            pd != null, playerHasAnyField,
                            a != null, activeHasAnyField,
                            auraUpdate.Auras.Count, powerUpdate.Powers.Count);
                    }

                    // The span getters fall back to a shared all-null sentinel, so a span is never
                    // null — "was this array sent" means "does any slot hold a value".
                    if (powerUpdate.Powers.Count != 0)
                    {
                        _blockPowerUpdate = null;
                        SendPacketToClient(powerUpdate);
                    }

                    // ItemContainer (cmangos's non-standard 0x4700 high-guid for equipped/
                    // container items) Values updates flow through unchanged. The matching
                    // CreateObject for these guids is already forwarded (see CreateObject1/2
                    // branches below), so the V3_4_3 client has the item object to bind to.
                    // The HighGuid mapping (ItemContainer → Item, HighGuid.FromLegacy) ensures
                    // To128() produces a normal Item-typed guid.

                    if (AddUpdateIfWritable(updateObject, updateData, "Values") &&
                        auraUpdate.Auras.Count != 0)
                    {
                        _blockAuraUpdate = null;
                        auraUpdates.Add(auraUpdate);
                    }
                    break;
                }
                case UpdateTypeLegacy.Movement:
                {
                    var guid = LegacyVersion.AddedInVersion(ClientVersionBuild.V3_1_2_9901) ? packet.ReadPackedGuid() : packet.ReadGuid();
                    PrintString($"Guid = {guid.ToString()}", i);
                    ReadMovementUpdateBlock(packet, guid, null, i);
                    break;
                }
                case UpdateTypeLegacy.CreateObject1:
                {
                    var oldGuid = packet.ReadPackedGuid();

                    // workaround for lack of dynamic guids on private servers
                    if (oldGuid.GetHighType() == HighGuidType.Creature || oldGuid.GetHighType() == HighGuidType.GameObject)
                    {
                        if (!GetSession().GameState.ObjectSpawnCount.ContainsKey(oldGuid))
                            GetSession().GameState.ObjectSpawnCount.Add(oldGuid, 0);
                        else if (oldGuid.GetHighType() == HighGuidType.GameObject && GetSession().GameState.DespawnedGameObjects.Contains(oldGuid))
                                GetSession().GameState.IncrementObjectSpawnCounter(oldGuid);
                    }

                    var guid = oldGuid.To128(GetSession().GameState);
                    PrintString($"Guid = {guid.ToString()}", i);

                    // workaround for mind vision and mind control
                    // mangos sends a create object for own player upon interrupt
                    // instead of a values update like on official servers
                    // modern client seems to ignore create packets for existing objects
                    if (guid == GetSession().GameState.CurrentPlayerGuid &&
                        GetSession().GameState.IsInFarSight)
                    {
                        UpdateObject updateObject2 = new UpdateObject(GetSession().GameState);
                        ObjectUpdate updateData2 = new ObjectUpdate(guid, UpdateTypeModern.Values, GetSession());
                        updateData2.EnsureActivePlayerData().FarsightObject = WowGuid128.Empty;
                        updateObject2.ObjectUpdates.Add(updateData2);
                        SendPacketToClient(updateObject2);
                    }

                    ObjectUpdate updateData = new ObjectUpdate(guid, UpdateTypeModern.CreateObject1, GetSession());
                    AuraUpdate auraUpdate = RentBlockAuraUpdate(guid, true);
                    ReadCreateObjectBlock(packet, ref guid, updateData, auraUpdate, i);
                    HermesProxy.World.Server.CollectionSync.StampCompanionCreature(updateData, GetSession(), oldGuid);

                    TraceNpcBotCreateObject("CreateObject1", oldGuid, guid, updateData);

                    // The TC reference parse (CypherCoreClassicWOTLK World_login_parsed.txt
                    // packet #140) sends the player as CreateObject1, not CreateObject2 —
                    // the player is part of the first 15-object UPDATE_OBJECT batch and
                    // arrives as a fresh CreateObject1 with ThisIsYou=true. Forwarding
                    // cmangos's CreateObject1 verbatim matches that wire pattern; no
                    // promotion to CreateObject2 here. (Earlier in this port we promoted
                    // to CreateObject2; the audit against the live TC capture proved
                    // CreateObject1 is correct, and the canary-trigger sensitivity is
                    // tied to first-creation type.)

                    if (updateData.Guid == GetSession().GameState.CurrentPlayerGuid)
                    {
                        GetSession().GameState.CurrentPlayerStorage.CompletedQuests.WriteAllCompletedIntoArray(updateData.EnsureActivePlayerData());
                        HermesProxy.World.Server.CollectionSync.StampSummonedBattlePet(updateData, GetSession().GameState);
                    }

                    if (guid.IsItem())
                    {
                        // A bag slot pointing at an item that has no CreateObject yet reads back as
                        // entry 0, so the player's own create - which carries the slot guids - is
                        // always swept too early. Re-arm on the item's create so the inventory is
                        // re-read once the object it names actually exists.
                        GetSession().GameState.InventoryChangedSinceQuestResync = true;

                        if (LegacyHasItemQuery && updateData.ObjectData.EntryID != null)
                        {
                            uint itemEntry = (uint)updateData.ObjectData.EntryID;
                            if (!GameData.ItemTemplates.ContainsKey(itemEntry))
                                (missingItemTemplates ??= []).Add(itemEntry);
                            // Nothing is asked about a known item, so the records a query made
                            // for it reach this client here (issue #535).
                            else if (GameData.ItemRecordDeliveries.TryGetValue(itemEntry, out var records))
                                SendItemRecords(itemEntry, records);
                        }
                    }

                    if (updateData.CreateData.MoveInfo != null || !guid.IsWorldObject() )
                    {
                        // V3_4_3-only: a Transport/MOTransport create goes through
                        // MayForwardTransport. Static GameObjects forward fine.
                        // ItemContainer (0x4700) is also forwarded (HighGuid mapping
                        // converts to a normal Item guid).
                        bool filtered = ShouldSkipV343CorpseRecreate(guid);
                        filtered = FilterTbcPortalIcon(updateData, filtered);
                        if (ModernVersion.IsWotLKClassicOrLater)
                        {
                            var legacyHigh = oldGuid.GetHighGuidTypeLegacy();
                            // By kind, not by legacy value: an MO transport has two (#590).
                            var highType = HighGuid.FromLegacy(legacyHigh);
                            if (highType == HighGuidType.Transport ||
                                highType == HighGuidType.MOTransport)
                            {
                                filtered = !MayForwardTransport(legacyHigh, updateData);
                                if (!filtered && highType == HighGuidType.MOTransport)
                                    RequestTransportTemplate((uint)(updateData.ObjectData.EntryID ?? 0));
                                UpdateHandlerLogMessages.TransportCreate(_melUpdateValues,
                                    filtered ? "Skipping" : "Forwarding", "CreateObject1", legacyHigh,
                                    guid.Low, guid.High, updateData.ObjectData.EntryID);
                            }
                            else if (legacyHigh == HighGuidTypeLegacy.GameObject)
                            {
                                RequestGameObjectLockTemplate(
                                    (uint)(updateData.ObjectData.EntryID ?? 0),
                                    updateData.GameObjectData?.TypeID);
                                Quaternion? rot = updateData.CreateData?.MoveInfo != null ? updateData.CreateData.Rotation : null;
                                UpdateHandlerLogMessages.GameObjectCreate(_melUpdateValues, "CreateObject1",
                                    guid.Low, guid.High, updateData.ObjectData.EntryID,
                                    updateData.GameObjectData?.TypeID, updateData.GameObjectData?.State,
                                    rot?.X, rot?.Y, rot?.Z, rot?.W);
                            }
                            else if (legacyHigh == HighGuidTypeLegacy.ItemContainer)
                            {
                                UpdateHandlerLogMessages.ItemContainerCreate(_melUpdateValues, "CreateObject1",
                                    guid.Low, guid.High, updateData.ObjectData.EntryID);
                            }
                        }

                        if (!filtered)
                        {
                            if (AddUpdateIfWritable(updateObject, updateData, "CreateObject") &&
                                auraUpdate.Auras.Count != 0)
                            {
                                _blockAuraUpdate = null;
                                auraUpdates.Add(auraUpdate);
                            }
                        }
                    }
                    else
                        Log.Print(LogType.Error, $"Broken create1 without position for {guid}");

                    break;
                }
                case UpdateTypeLegacy.CreateObject2:
                {
                    var oldGuid = packet.ReadPackedGuid();

                    // workaround for lack of dynamic guids on private servers
                    if (oldGuid.GetHighType() == HighGuidType.Creature || oldGuid.GetHighType() == HighGuidType.GameObject)
                        GetSession().GameState.IncrementObjectSpawnCounter(oldGuid);

                    var guid = oldGuid.To128(GetSession().GameState);
                    PrintString($"Guid = {guid.ToString()}", i);

                    ObjectUpdate updateData = new ObjectUpdate(guid, UpdateTypeModern.CreateObject2, GetSession());
                    AuraUpdate auraUpdate = RentBlockAuraUpdate(guid, true);
                    ReadCreateObjectBlock(packet, ref guid, updateData, auraUpdate, i);
                    HermesProxy.World.Server.CollectionSync.StampCompanionCreature(updateData, GetSession(), oldGuid);

                    TraceNpcBotCreateObject("CreateObject2", oldGuid, guid, updateData);

                    // AzerothCore and TrinityCore send the player's own create as CreateObject2.
                    if (updateData.Guid == GetSession().GameState.CurrentPlayerGuid)
                        GetSession().GameState.CurrentPlayerStorage.CompletedQuests.WriteAllCompletedIntoArray(updateData.EnsureActivePlayerData());

                    if (guid.IsItem())
                    {
                        // A bag slot pointing at an item that has no CreateObject yet reads back as
                        // entry 0, so the player's own create - which carries the slot guids - is
                        // always swept too early. Re-arm on the item's create so the inventory is
                        // re-read once the object it names actually exists.
                        GetSession().GameState.InventoryChangedSinceQuestResync = true;

                        if (LegacyHasItemQuery && updateData.ObjectData.EntryID != null)
                        {
                            uint itemEntry = (uint)updateData.ObjectData.EntryID;
                            if (!GameData.ItemTemplates.ContainsKey(itemEntry))
                                (missingItemTemplates ??= []).Add(itemEntry);
                            // Nothing is asked about a known item, so the records a query made
                            // for it reach this client here (issue #535).
                            else if (GameData.ItemRecordDeliveries.TryGetValue(itemEntry, out var records))
                                SendItemRecords(itemEntry, records);
                        }
                    }

                    if (updateData.CreateData.MoveInfo != null || !guid.IsWorldObject())
                    {
                        // Mirror of CreateObject1 — see filter comments there for rationale.
                        bool filtered = ShouldSkipV343CorpseRecreate(guid);
                        filtered = FilterTbcPortalIcon(updateData, filtered);
                        if (ModernVersion.IsWotLKClassicOrLater)
                        {
                            var legacyHigh = oldGuid.GetHighGuidTypeLegacy();
                            var highType = HighGuid.FromLegacy(legacyHigh);
                            if (highType == HighGuidType.Transport ||
                                highType == HighGuidType.MOTransport)
                            {
                                filtered = !MayForwardTransport(legacyHigh, updateData);
                                if (!filtered && highType == HighGuidType.MOTransport)
                                    RequestTransportTemplate((uint)(updateData.ObjectData.EntryID ?? 0));
                                UpdateHandlerLogMessages.TransportCreate(_melUpdateValues,
                                    filtered ? "Skipping" : "Forwarding", "CreateObject2", legacyHigh,
                                    guid.Low, guid.High, updateData.ObjectData.EntryID);
                            }
                            else if (legacyHigh == HighGuidTypeLegacy.GameObject)
                            {
                                RequestGameObjectLockTemplate(
                                    (uint)(updateData.ObjectData.EntryID ?? 0),
                                    updateData.GameObjectData?.TypeID);
                                Quaternion? rot = updateData.CreateData?.MoveInfo != null ? updateData.CreateData.Rotation : null;
                                UpdateHandlerLogMessages.GameObjectCreate(_melUpdateValues, "CreateObject2",
                                    guid.Low, guid.High, updateData.ObjectData.EntryID,
                                    updateData.GameObjectData?.TypeID, updateData.GameObjectData?.State,
                                    rot?.X, rot?.Y, rot?.Z, rot?.W);
                            }
                            else if (legacyHigh == HighGuidTypeLegacy.ItemContainer)
                            {
                                UpdateHandlerLogMessages.ItemContainerCreate(_melUpdateValues, "CreateObject2",
                                    guid.Low, guid.High, updateData.ObjectData.EntryID);
                            }
                        }

                        if (!filtered)
                        {
                            if (AddUpdateIfWritable(updateObject, updateData, "CreateObject") &&
                                auraUpdate.Auras.Count != 0)
                            {
                                _blockAuraUpdate = null;
                                auraUpdates.Add(auraUpdate);
                            }
                        }
                    }
                    else
                        Log.Print(LogType.Error, $"Broken create2 without position for {guid}");

                    break;
                }
                case UpdateTypeLegacy.NearObjects:
                {
                    ReadNearObjectsBlock(packet, i);
                    break;
                }
                case UpdateTypeLegacy.FarObjects:
                {
                    ReadFarObjectsBlock(packet, updateObject, i);
                    break;
                }
            }
        }

        // Destroys still have to reach the client mid-transfer. A transport that does not
        // follow the player to the new map is destroyed by a batch carrying nothing but
        // out-of-range guids (AzerothCore MovementHandler.cpp:132-138, "Client was never
        // told to destroy its own transport / Destroy it now or it keeps a phantom copy of
        // the transport on the new map") — swallowing it strands a ghost zeppelin.
        if (updateObject.ObjectUpdates.Count == 0 &&
            updateObject.OutOfRangeGuids.Count == 0 &&
            updateObject.DestroyedGuids.Count == 0 &&
            GetSession().GameState.IsWaitingForNewWorld)
            return;

        if (GetSession().GameState.InventoryChangedSinceQuestResync)
        {
            GetSession().GameState.InventoryChangedSinceQuestResync = false;
            ResyncItemQuestCredits();
            RefreshCurrencies();
            CollectionSync.RefreshUsableToys(GetSession());
            CollectionSync.RefreshCollectedAppearances(GetSession());
        }

        if (missingItemTemplates != null)
        {
            foreach (uint itemId in missingItemTemplates)
            {
                WorldPacket packet2 = new WorldPacket(Opcode.CMSG_ITEM_QUERY_SINGLE);
                packet2.WriteUInt32(itemId);
                if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_0_1_6180))
                    packet2.WriteGuid(WowGuid64.Empty);
                SendPacketToServer(packet2);
            }
        }

        int activePlayerUpdateIndex = -1;
        for (int i = 0; i < updateObject.ObjectUpdates.Count; i++)
        {
            if (updateObject.ObjectUpdates[i].CreateData != null &&
                updateObject.ObjectUpdates[i].CreateData.ThisIsYou)
            {
                activePlayerUpdateIndex = i;
                break;
            }
        }

        // resend spell mods on player create
        if (activePlayerUpdateIndex >= 0)
        {
            if (GetSession().GameState.FlatSpellMods.Count > 0)
            {
                SetSpellModifier spell = new SetSpellModifier(Opcode.SMSG_SET_FLAT_SPELL_MODIFIER);
                foreach (var modItr in GetSession().GameState.FlatSpellMods)
                {
                    SpellModifierInfo mod = new SpellModifierInfo();
                    mod.ModIndex = modItr.Key;
                    foreach (var dataItr in modItr.Value)
                    {
                        SpellModifierData data = new SpellModifierData();
                        data.ClassIndex = dataItr.Key;
                        data.ModifierValue = dataItr.Value;
                        mod.ModifierData.Add(data);
                    }
                    spell.Modifiers.Add(mod);
                }
                SendPacketToClient(spell);
            }
            if (GetSession().GameState.PctSpellMods.Count > 0)
            {
                SetSpellModifier spell = new SetSpellModifier(Opcode.SMSG_SET_PCT_SPELL_MODIFIER);
                foreach (var modItr in GetSession().GameState.PctSpellMods)
                {
                    SpellModifierInfo mod = new SpellModifierInfo();
                    mod.ModIndex = modItr.Key;
                    foreach (var dataItr in modItr.Value)
                    {
                        SpellModifierData data = new SpellModifierData();
                        data.ClassIndex = dataItr.Key;
                        data.ModifierValue = dataItr.Value;
                        mod.ModifierData.Add(data);
                    }
                    spell.Modifiers.Add(mod);
                }
                SendPacketToClient(spell);
            }
        }

        if (activePlayerUpdateIndex > 0)
        {
            ObjectUpdate tmp = updateObject.ObjectUpdates[0];
            updateObject.ObjectUpdates[0] = updateObject.ObjectUpdates[activePlayerUpdateIndex];
            updateObject.ObjectUpdates[activePlayerUpdateIndex] = tmp;
        }

        // Fix flag carrier positions on map bugging out when player goes out of range
        if (GetSession().GameState.CurrentMapId == (uint)BattlegroundMapID.WarsongGulch)
        {
            bool resetBgPlayerPositions = false;
            foreach (var guid in updateObject.OutOfRangeGuids)
            {
                if (guid.IsPlayer() && GetSession().GameState.FlagCarrierGuids.Contains(guid))
                {
                    resetBgPlayerPositions = true;
                    break;
                }
            }
            if (resetBgPlayerPositions)
            {
                BattlegroundPlayerPositions bglist = new BattlegroundPlayerPositions();
                SendPacketToClient(bglist);
            }
        }

        // Issue #34: when the player CreateObject in this batch references item
        // templates the modern client doesn't know (custom items, typically
        // entry > 60000), the ItemModifiedAppearance hotfix has to land before
        // the UpdateObject — otherwise the player renders naked because the
        // client falls through the missing DB2 lookup. Hold the batch until
        // the legacy server has answered every dependent CMSG_ITEM_QUERY_SINGLE
        // and SendItemUpdatesIfNeeded has emitted the hotfixes.
        //
        // Vanilla 1.12 player CreateObjects don't reliably populate
        // PlayerData.VisibleItems via the translator (the field block layout
        // differs from later expansions), so the load-bearing signal is
        // missingItemTemplates — items that came in the same batch as
        // inventory CreateObject2 blocks. Scan PlayerData.VisibleItems
        // additionally to cover partial-update reconnects where bag Creates
        // aren't part of this batch.
        HashSet<uint>? deferredFor = null;
        if (activePlayerUpdateIndex >= 0)
        {
            if (missingItemTemplates != null)
            {
                deferredFor = new HashSet<uint>(missingItemTemplates);
            }

            var playerUpdate = updateObject.ObjectUpdates[activePlayerUpdateIndex];
            if (LegacyHasItemQuery && playerUpdate.PlayerData != null)
            {
                foreach (var visible in playerUpdate.PlayerData.VisibleItems)
                {
                    if (visible.HasValue && visible.Value.ItemID > 0 &&
                        !GameData.ItemTemplates.ContainsKey((uint)visible.Value.ItemID))
                    {
                        deferredFor ??= new HashSet<uint>();
                        deferredFor.Add((uint)visible.Value.ItemID);
                    }
                }
            }
        }

        if (deferredFor != null && deferredFor.Count > 0)
        {
            // Items only seen via PlayerData.VisibleItems still need their own
            // CMSG_ITEM_QUERY_SINGLE — items already in missingItemTemplates
            // were dispatched by the loop above.
            foreach (uint itemId in deferredFor)
            {
                if (missingItemTemplates?.Contains(itemId) == true)
                    continue;
                WorldPacket reqPacket = new WorldPacket(Opcode.CMSG_ITEM_QUERY_SINGLE);
                reqPacket.WriteUInt32(itemId);
                if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_0_1_6180))
                    reqPacket.WriteGuid(WowGuid64.Empty);
                SendPacketToServer(reqPacket);
            }

            var pending = new DeferredObjectUpdate(updateObject, auraUpdates);
            var itemTemplates = new OutboxEvent[deferredFor.Count];
            int n = 0;
            foreach (uint itemId in deferredFor)
                itemTemplates[n++] = OutboxEvent.ItemTemplate(itemId);

            // Released once every SMSG_ITEM_QUERY_SINGLE_RESPONSE (valid or invalid)
            // is in. A server that never answers one gets the batch sent anyway after
            // the timeout: a player missing an item's look beats a loading screen.
            GetSession().ToClient.WhenAll(itemTemplates, () => FlushDeferredUpdate(pending), DeferredObjectUpdateHold);
            return;
        }

        // V3_4_3-only: hold pet CreateObject batches when the player isn't yet known
        // to the client (i.e. player's CreateObject is still deferred waiting on item
        // hotfixes, or hasn't arrived yet). The V3_4_3 client requires the player object to
        // exist BEFORE a child pet arrives — otherwise the pet's SummonedBy back-ref
        // can't bind and the pet UI (portrait, action bar) never renders. Held pet
        // batches are merged into the player's deferred batch in QueryHandler
        // .FlushDeferredUpdate so they ship atomically alongside the player; when the
        // player's batch was not deferred, they go out on their own right after it.
        // A batch carrying the player's own create is never held: nothing would release it.
        if (ModernVersion.IsWotLKClassicOrLater &&
            activePlayerUpdateIndex < 0 &&
            ContainsPetCreateObject(updateObject) &&
            !GetSession().GameState.ClientKnownGuids.Contains(GetSession().GameState.CurrentPlayerGuid))
        {
            Log.Print(LogType.Trace,
                $"[PetHoldTrace] holding pet update batch ({updateObject.ObjectUpdates.Count} obj(s)) — player CreateObject not yet delivered");
            GetSession().ToClient.When(
                OutboxEvent.GuidKnown(GetSession().GameState.CurrentPlayerGuid),
                new HeldPetUpdateBatch(updateObject, auraUpdates),
                held => SendUpdateBatch(held.UpdateObject, held.AuraUpdates),
                HeldPetUpdateBatch.Hold);
            return;
        }

        SendUpdateBatch(updateObject, auraUpdates);
    }

    /// <summary>
    /// Sends the packet carrying the player's own Values, or holds it until the client has the
    /// player object. <see cref="UpdateObject.FilterV3_4_3Values"/> deliberately does not strip
    /// these for an unknown guid, so this is the one place that decides what happens to an update
    /// that lands while the player's create is still on its way (issue #300).
    /// </summary>
    void SendPlayerValuesUpdate(UpdateObject playerValues)
    {
        var session = GetSession();
        WowGuid128 playerGuid = session.GameState.CurrentPlayerGuid;
        if (session.GameState.ClientHasPlayerObject)
        {
            SendPacketToClient(playerValues);
            return;
        }

        // Released by the GuidKnown notify at the end of this method's own batch path and by
        // QueryHandler.FlushDeferredUpdate, both of which run after the create has been sent.
        // Several of these can pile up during one hold; they share a key and the outbox releases
        // them in registration order, so the client sees them in the order the server sent them.
        World.Logging.ObjectLifecycleLogMessages.PlayerValuesHeld(
            _melObjLifeClient, playerGuid.Low, playerGuid.High, playerValues.ObjectUpdates.Count,
            "player-create-pending");
        session.ToClient.When(
            OutboxEvent.GuidKnown(playerGuid),
            new HeldPlayerValues(playerValues),
            held => SendPacketToClient(held.UpdateObject),
            HeldPlayerValues.Hold);
    }

    private void MarkPlayerCreateQueued(UpdateObject packet)
    {
        if (ContainsPlayerCreate(packet.ObjectUpdates))
            GetSession().GameState.ClientHasPlayerObject = true;
    }

    private bool ContainsPlayerCreate(List<ObjectUpdate> updates)
    {
        WowGuid128 playerGuid = GetSession().GameState.CurrentPlayerGuid;
        foreach (var update in updates)
        {
            if (update.Guid == playerGuid && update.CreateData != null &&
                (update.Type == UpdateTypeModern.CreateObject1 || update.Type == UpdateTypeModern.CreateObject2))
                return true;
        }
        return false;
    }

    /// <summary>
    /// The half of <see cref="HandleUpdateObject"/> after the batch is read and any hold decided:
    /// filters, splits and sends it, then whatever has to follow it. Also sends a held pet batch.
    /// </summary>
    void SendUpdateBatch(UpdateObject updateObject, List<AuraUpdate> auraUpdates)
    {
        // Re-resolve pet-pointing UnitData fields. Mirrors the
        // QueryHandler.FlushDeferredUpdate call so non-deferred batches also
        // get the player.Summon → realEntry rebind. No-op on TC native repacks.
        UpdateObject.ReseatStalePetGuids(updateObject, GetSession().GameState);

        // Pre-filter Values updates BEFORE the emptiness check so we don't ship
        // 11-byte empty SMSG_UPDATE_OBJECT packets to the V3_4_3 client. cmangos
        // sends Values updates for ~6 nearby GameObjects every ~500ms; without
        // the pre-filter, every one becomes a no-op packet that floods the modern
        // client and may prevent it from completing the world-ready handshake.
        UpdateObject.FilterV3_4_3Values(updateObject, GetSession().GameState);

        // V3_4_3-only: split player Values updates into a separate
        // SMSG_UPDATE_OBJECT. Per HermesProxy-WOTLK fork commit 18caaf7 ("multiple
        // combat dc should be fixed — split creature and player packets to be
        // separate"). When combat starts, the legacy server emits a single
        // SMSG_UPDATE_OBJECT carrying both the target creature's HP/Aura delta and
        // the player's Power delta. Even with StripPlayerCrashingBlocks already
        // applied above, the combined batch corrupts the V3_4_3 client's
        // changedMask cascade and triggers a reason-7 disconnect within ~4-10s of
        // the first auto-attack swing. Sending creature updates first preserves
        // the order legacy servers emit (target state arrives before owner deltas).
        // The older clients only need it while the player's create is still on its way: their
        // player Values have to wait for it as well (SendPlayerValuesUpdate, issue #325).
        List<ObjectUpdate>? playerValuesUpdates = null;
        if (ModernVersion.IsWotLKClassicOrLater || !GetSession().GameState.ClientHasPlayerObject)
        {
            WowGuid128 playerGuidForSplit = GetSession().GameState.CurrentPlayerGuid;
            foreach (var upd in updateObject.ObjectUpdates)
            {
                if (upd.Type == UpdateTypeModern.Values && upd.Guid == playerGuidForSplit)
                {
                    playerValuesUpdates ??= new List<ObjectUpdate>();
                    playerValuesUpdates.Add(upd);
                }
            }
            if (playerValuesUpdates != null)
            {
                updateObject.ObjectUpdates.RemoveAll(u =>
                    u.Type == UpdateTypeModern.Values && u.Guid == playerGuidForSplit);
                if (Log.IsTraceEnabled)
                    Log.Print(LogType.Trace,
                        $"[UpdateObjectTrace] V3_4_3 split: deferring {playerValuesUpdates.Count} player Values update(s) to a follow-up SMSG_UPDATE_OBJECT");
            }
        }

        // V3_4_3-only: split CreateObject entries into per-packet SMSG_UPDATE_OBJECT
        // sends. The V3_4_3.54261 client OOMs when one envelope carries multiple
        // CreateObjects in dense scripted-event spawns (observed: 11-Create batch at
        // 8771 bytes → ~6 GB WOWGUID-array allocation → freeze → reason=7; 5-Create
        // batch at 3632 bytes survives). Splitting keeps each packet's per-object
        // allocation bounded; total wire bytes are unchanged. Creates ship first so
        // any same-tick Values updates the client receives next reference already-
        // created guids.
        List<ObjectUpdate>? createsToSplit = null;
        if (ModernVersion.IsWotLKClassicOrLater)
        {
            int createCount = 0;
            foreach (var u in updateObject.ObjectUpdates)
            {
                if (u.Type == UpdateTypeModern.CreateObject1 || u.Type == UpdateTypeModern.CreateObject2)
                    createCount++;
            }
            if (createCount > 1)
            {
                createsToSplit = new List<ObjectUpdate>(createCount);
                foreach (var u in updateObject.ObjectUpdates)
                {
                    if (u.Type == UpdateTypeModern.CreateObject1 || u.Type == UpdateTypeModern.CreateObject2)
                        createsToSplit.Add(u);
                }
                updateObject.ObjectUpdates.RemoveAll(u =>
                    u.Type == UpdateTypeModern.CreateObject1 || u.Type == UpdateTypeModern.CreateObject2);
                if (Log.IsTraceEnabled)
                    Log.Print(LogType.Trace,
                        $"[UpdateObjectTrace] V3_4_3 CreateObject split: extracted {createsToSplit.Count} Creates to per-packet sends (avoid client OOM on multi-Create batches)");
            }
        }

        // Ship the per-Create packets first so their guids are known before any
        // remaining Values reach the client.
        if (createsToSplit != null)
        {
            // Transports have to be created before anything standing on them. The legacy
            // batch orders the player ahead of the transport it is riding, which is fine
            // in one envelope but not once the split turns it into separate packets: the
            // client got "this player is on transport X" before it had X, dropped the
            // attachment, and the player fell through the deck on arriving in a new map.
            // Transports reference nothing themselves, so hoisting them is safe.
            int transportCreates = TransportCreateOrdering.CountTransports(createsToSplit, u => u.Guid);
            createsToSplit = TransportCreateOrdering.TransportsFirst(createsToSplit, u => u.Guid);

            if (transportCreates != 0 && Log.IsTraceEnabled)
                Log.Print(LogType.Trace,
                    $"[UpdateObjectTrace] V3_4_3 CreateObject split: hoisted {transportCreates} transport create(s) ahead of {createsToSplit.Count - transportCreates} other create(s)");

            foreach (var create in createsToSplit)
            {
                UpdateObject perCreate = new UpdateObject(GetSession().GameState);
                perCreate.ObjectUpdates.Add(create);
                SendPacketToClient(perCreate);
                MarkPlayerCreateQueued(perCreate);
            }
        }

        if (updateObject.ObjectUpdates.Count != 0 ||
            updateObject.DestroyedGuids.Count != 0 ||
            updateObject.OutOfRangeGuids.Count != 0)
        {
            SendPacketToClient(updateObject);
            MarkPlayerCreateQueued(updateObject);
        }

        // V3_4_3-only: if a SMSG_PET_SPELLS_MESSAGE was held back because its pet
        // wasn't in ClientKnownGuids yet, and the batch we just sent contained a
        // CreateObject for that pet, flush the cached spells with the corrected
        // PetGUID (the pet was registered during ReadCreateObjectBlock, so
        // legacyGuid.To128 now resolves correctly).
        if (ModernVersion.IsWotLKClassicOrLater && GetSession().ToClient.HasPending)
        {
            var heldSpells = GetSession().ToClient.Peek<HeldPetSpells>(HeldPetSpells.Key);
            var pendingSpells = heldSpells?.Spells;
            var pendingLegacy = heldSpells?.LegacyGuid;
            if (pendingSpells != null && pendingLegacy.HasValue)
            {
                WowGuid128 correctedPetGuid = pendingLegacy.Value.To128(GetSession().GameState);
                bool petWasCreatedInBatch = false;
                // Search both lists — Creates may have been moved to createsToSplit.
                foreach (var u in updateObject.ObjectUpdates)
                {
                    if (u.CreateData != null
                        && (u.Type == UpdateTypeModern.CreateObject1 || u.Type == UpdateTypeModern.CreateObject2)
                        && u.Guid == correctedPetGuid)
                    {
                        petWasCreatedInBatch = true;
                        break;
                    }
                }
                if (!petWasCreatedInBatch && createsToSplit != null)
                {
                    foreach (var u in createsToSplit)
                    {
                        if (u.CreateData != null && u.Guid == correctedPetGuid)
                        {
                            petWasCreatedInBatch = true;
                            break;
                        }
                    }
                }
                if (petWasCreatedInBatch && GetSession().ToClient.Claim(HeldPetSpells.Key, heldSpells!))
                {
                    var stalePetGuid = pendingSpells.PetGUID;
                    pendingSpells.PetGUID = correctedPetGuid;

                    // No LEARNED synthesis: real SMSG_PET_LEARNED_SPELLS is forwarded
                    // by PetHandler.HandlePetLearnedSpells only on actual server learn
                    // events. Native TC 3.4.3 sniff shows zero LEARNED on login /
                    // re-summon, and the pet tab binds from SPELLS_MESSAGE alone.
                    Log.Print(LogType.Trace,
                        $"[PetSpellsFlush] sending cached SMSG_PET_SPELLS_MESSAGE — stale={stalePetGuid} corrected={correctedPetGuid}");
                    SendPacketToClient(pendingSpells);
                }
            }
        }

        if (playerValuesUpdates != null && playerValuesUpdates.Count > 0)
        {
            UpdateObject playerUpdateObject = new UpdateObject(GetSession().GameState);
            playerUpdateObject.ObjectUpdates.AddRange(playerValuesUpdates);
            SendPlayerValuesUpdate(playerUpdateObject);
        }

        foreach (var auraUpdate in auraUpdates)
            SendPacketToClient(auraUpdate);

        // V3_4_3-only: when this batch contained any CreateObject for the player
        // (matched by GUID, not just ThisIsYou — cmangos doesn't always set
        // UpdateFlag.Self), immediately follow it with an
        // SMSG_AURA_UPDATE_ALL for the player.
        // TC reference packet #148 sends a 329-byte player UpdateAll right after the
        // CreateObject and before SMSG_UPDATE_ACTION_BUTTONS — it's part of the
        // sequence the V3_4_3 client expects before triggering
        // CMSG_MOVE_INIT_ACTIVE_MOVER_COMPLETE. cmangos sends per-aura updates
        // BEFORE the create and the client drops those, so we need to synthesize the
        // post-create UpdateAll ourselves from what they tracked. Empty list is fine
        // for a fresh / unbuffed character.
        if (ModernVersion.IsWotLKClassicOrLater)
        {
            WowGuid128 currentPlayerGuid = GetSession().GameState.CurrentPlayerGuid;
            int objectsAfterFilter = updateObject.ObjectUpdates.Count;
            // Both lists, as for the pet above: a login whose items are all known is not held,
            // and the player's create is one of many, so it has left updateObject by now. Missed,
            // the server's own list after the create reads as a repeat of what was tracked.
            bool playerCreateInBatch = ContainsPlayerCreate(updateObject.ObjectUpdates)
                                       || (createsToSplit != null && ContainsPlayerCreate(createsToSplit));

            // Trace at end-of-batch so we can see whether the player CreateObject is
            // reaching this code path at all. Gated: it runs on every batch.
            if (Log.IsTraceEnabled)
                Log.Print(LogType.Trace,
                    $"[PlayerEnterTrace] batch end: objectsRemainingAfterWrite={objectsAfterFilter} " +
                    $"playerCreateMatched={playerCreateInBatch} playerGuid={currentPlayerGuid} " +
                    $"types=[{string.Join(",", updateObject.ObjectUpdates.Select(o => $"{o.Guid.Low}:{o.Type}"))}]");

            if (playerCreateInBatch)
            {
                var playerAuraSync = BuildPlayerAuraSync(currentPlayerGuid);
                SendPacketToClient(playerAuraSync);
                Log.Print(LogType.Trace,
                    $"[PlayerEnterTrace] post-CreateObject AURA_UPDATE_ALL sent for player guid={currentPlayerGuid} populatedAuras={playerAuraSync.Auras.Count}");
            }
        }

        // Releases what waits for the client to have the player object: the toy box sync
        // (CollectionSync.SendToys), pet batches held above, and the player's own Values and
        // movement held while its create was on its way. Raised at every batch end after the
        // player's create was queued, not once, so a hold registered late still goes out.
        // This deliberately does not hang off playerCreateInBatch: the player's CreateObject
        // is usually split out into its own per-create packet above, so by the time we get
        // here it is no longer in updateObject.ObjectUpdates and that flag reads false on
        // most logins. ClientHasPlayerObject is marked only after the create has been
        // passed to the outbox; FilterV3_4_3Values marks ClientKnownGuids earlier.
        if (GetSession().ToClient.HasPending &&
            GetSession().GameState.ClientHasPlayerObject)
        {
            GetSession().ToClient.Notify(OutboxEvent.GuidKnown(GetSession().GameState.CurrentPlayerGuid));
        }
        NotifyPetKnown();
    }

    /// <summary>
    /// Releases what waited for the pet's create. ClientHasPetObject is set when that create is
    /// written, so this goes behind every path that sends one, the deferred player batch included.
    /// </summary>
    internal void NotifyPetKnown()
    {
        if (GetSession().ToClient.HasPending && GetSession().GameState.ClientHasPetObject)
            GetSession().ToClient.Notify(OutboxEvent.GuidKnown(GetSession().GameState.CurrentPetGuid));
    }

    public void ReadNearObjectsBlock(WorldPacket packet, int index)
    {
        var objCount = packet.ReadInt32();
        PrintString($"NearObjectsCount = {objCount}", index);
        for (var j = 0; j < objCount; j++)
        {
            var guid = packet.ReadPackedGuid();
            PrintString($"Guid = {objCount}", index, j);
        }
    }

    public void ReadFarObjectsBlock(WorldPacket packet, UpdateObject updateObject, int index)
    {
        var objCount = packet.ReadInt32();
        PrintString($"FarObjectsCount = {objCount}", index);
        for (var j = 0; j < objCount; j++)
        {
            var guid = packet.ReadPackedGuid().To128(GetSession().GameState);
            // Temporary fix for freeze issue after hunter 'Eyes of the Beast' exclude current player guid when update OutOfRangeGuids.
            // It was fixed in vmangos but some cores might not have been updated yet
            // See: https://github.com/vmangos/core/commit/14b2598d8d9f0910cb1a492b81502296d272dad3
            if (guid == GetSession().GameState.CurrentPlayerGuid)
                continue;
            // A transport the proxy is sailing must not be range-destroyed under its rider.
            // Native never sends OUT_OF_RANGE for a transport, and TrinityCore's own
            // GameObject::IsTransport() comment says the same -- yet on a 3.3.5a core the
            // boat's server-side position stays at spawn while the client carries the
            // player away from it, and once past the visibility distance the core did drop
            // it mid-crossing: the client removed the boat and the player fell into the sea
            // (observed once in twelve crossings). Keep it; a later create is a no-op for a
            // guid the client holds, and an explicit SMSG_DESTROY_OBJECT -- the round-2
            // respawn -- still goes through HandleDestroyObject untouched.
            //
            // AzerothCore moves its boats itself (a StaticTransport with a HighGuid::Transport
            // guid), so it never loses one under a rider, and its OUT_OF_RANGE is how it
            // removes the previous round's boats: that one has to reach the client, or the old
            // boat stays docked under the new one.
            if (ModernVersion.IsWotLKClassicOrLater
                && guid.GetHighType() != HighGuidType.Transport
                && GetSession().GameState.SynthesizedTransports.ContainsKey(guid))
            {
                if (_melGoFields.IsEnabled(Microsoft.Extensions.Logging.LogLevel.Trace))
                    TransportLogMessages.OutOfRangeSuppressed(_melGoFields, guid.Low, guid.GetEntry());
                continue;
            }
            PrintString($"Guid = {objCount}", index, j);
            bool hiddenTbcPortalIcon = IsHiddenTbcPortalIcon(guid);
            lock (GetSession().GameState.ObjectCacheLock)
            {
                GetSession().GameState.ObjectCacheLegacy.Remove(guid);
                GetSession().GameState.ObjectCacheModern.Remove(guid);
            }
            GetSession().GameState.LastAuraCasterOnTarget.Remove(guid);
            GetSession().GameState.VehicleRecIds.Remove(guid);
            ForgetTbcPortalIcon(guid);
            // A boat that comes back is a new crossing, joined from its own path progress.
            GetSession().GameState.SynthesizedTransports.Remove(guid);

            // If the pet is too far away, sends a SMSG_UPDATE_OBJECT protocol
            if (GetSession().GameState.CurrentPetGuid == guid)
            {
                UpdateObject updateObject2 = new UpdateObject(GetSession().GameState);
                ObjectUpdate updateData2 = new ObjectUpdate(guid, UpdateTypeModern.Values, GetSession());
                updateObject2.ObjectUpdates.Add(updateData2);
                SendPacketToClient(updateObject2);

            }
            if (guid.IsTransport())
                Log.Print(LogType.Trace, $"[Transport] destroy (out of range) for transport {guid}");
            if (!hiddenTbcPortalIcon)
                updateObject.OutOfRangeGuids.Add(guid);
            // Out-of-range is a destroy as far as the client is concerned — same reasoning
            // as HandleDestroyObject above.
            bool wasKnown = GetSession().GameState.ClientKnownGuids.Remove(guid);
            ForgetPetObjectIfLost(guid, wasKnown);
            ForgetAurasOfDroppedObject(guid);
            World.Logging.ObjectLifecycleLogMessages.KnownGuidRemoved(
                _melObjLifeClient, guid.Low, guid.High, "out-of-range", wasKnown);
        }
    }

    /// <summary>
    /// Closes the window the no-pet-object diagnostic watches when the client loses the pet's
    /// object, so a later summon of the same guid starts from "not known" again.
    /// </summary>
    private void ForgetPetObjectIfLost(WowGuid128 guid, bool wasKnown)
    {
        if (wasKnown && guid == GetSession().GameState.CurrentPetGuid)
            GetSession().GameState.ClientHasPetObject = false;
    }

    /// <summary>
    /// The client drops a unit's auras with the unit. When the unit comes back into view the
    /// server sends its whole aura list again, and while the old list is still remembered
    /// HandleAuraUpdate takes that list for a repeat of what the client has and drops it: a unit
    /// that left and came back showed none of its permanent auras.
    /// </summary>
    private void ForgetAurasOfDroppedObject(WowGuid128 guid)
        => GetSession().GameState.KnownAuras.Remove(guid);

    private static bool ContainsPetCreateObject(UpdateObject obj)
    {
        foreach (var u in obj.ObjectUpdates)
        {
            if (u.CreateData != null
                && (u.Type == UpdateTypeModern.CreateObject1 || u.Type == UpdateTypeModern.CreateObject2)
                && u.Guid.GetHighType() == HighGuidType.Pet)
                return true;
        }
        return false;
    }

    private void ReadCreateObjectBlock(WorldPacket packet, ref WowGuid128 guid, ObjectUpdate updateData, AuraUpdate auraUpdate, int index)
    {
        updateData.CreateData.ObjectType = ObjectTypeConverter.Convert((ObjectTypeLegacy)packet.ReadUInt8());
        GetSession().GameState.StoreOriginalObjectType(guid, updateData.CreateData.ObjectType);
        ReadMovementUpdateBlock(packet, guid, updateData, index);
        ReadValuesUpdateBlockOnCreate(packet, ref guid, updateData.CreateData.ObjectType, updateData, auraUpdate, index);
    }

    public void ReadValuesUpdateBlockOnCreate(WorldPacket packet, ref WowGuid128 guid, ObjectType type, ObjectUpdate updateData, AuraUpdate auraUpdate, int index)
    {
        BitArray? updateMaskArray = null;
        var updates = ReadValuesUpdateBlock(packet, ref type, index, true, null, out updateMaskArray, out var actuallyChangedValuesMaskArray);
        StoreObjectUpdate(ref guid, type, updateMaskArray, updates, auraUpdate, null, true, updateData, actuallyChangedValuesMaskArray, hasCompleteLegacyState: true);
        lock (GetSession().GameState.ObjectCacheLock)
        {
            GetSession().GameState.ObjectCacheLegacy[guid] = updates;
        }
    }

    public void ReadValuesUpdateBlock(WorldPacket packet, ref WowGuid128 guid, ObjectUpdate updateData, AuraUpdate auraUpdate, PowerUpdate powerUpdate, int index)
    {
        BitArray? updateMaskArray = null;
        ObjectType type = GetSession().GameState.GetOriginalObjectType(guid);
        Dictionary<int, UpdateField>? oldValues = GetSession().GameState.GetCachedObjectFieldsLegacy(guid);
        var updates = ReadValuesUpdateBlock(packet, ref type, index, false, oldValues, out updateMaskArray, out var actuallyChangedValuesMaskArray);
        StoreObjectUpdate(ref guid, type, updateMaskArray, updates, auraUpdate, powerUpdate, false, updateData, actuallyChangedValuesMaskArray, oldValues != null);
    }

    private string GetIndexString(params object[] values)
    {
        var list = values.Flatten();

        return list.Where(value => value != null)
            .Aggregate(string.Empty, (current, value) =>
            {
                var s = value is string ? "()" : "[]";
                return current + (s[0] + value.ToString() + s[1] + ' ');
            });
    }

    // [Conditional] rather than an #if body: the symbol is defined in no build, so with a
    // live signature every call site still interpolated its string, allocated a params
    // object[] and boxed the indexes into it before calling a method that does nothing.
    // ReadValuesUpdateBlock alone hits these eleven times per field block. Conditional makes
    // the compiler drop the call and its arguments outright.
    [System.Diagnostics.Conditional("DEBUG_UPDATES")]
    private void PrintString(string txt, params object[] indexes)
    {
#if DEBUG_UPDATES
        Console.WriteLine("{0}{1}", GetIndexString(indexes), txt);
#endif
    }

    /// Renders a packed uint as its four bytes, low byte first, for DEBUG_UPDATES output.
    /// Called only from a [Conditional] PrintValue argument, so it disappears with the call.
    private static string FormatByteQuad(uint packed)
        => $"{packed & 0xFF}/{(packed >> 8) & 0xFF}/{(packed >> 16) & 0xFF}/{packed >> 24}";

    /// <summary>
    /// Builds a legacy update mask of <paramref name="length"/> bits from its 32-bit words, bit 0
    /// of word 0 first (the layout BitArray(int[]) uses), without an intermediate array. Never
    /// shorter than the words themselves, matching BitArray(int[]) widened through Length.
    /// </summary>
    internal static BitArray BuildUpdateMask(ReadOnlySpan<int> words, int length)
    {
        var mask = new BitArray(0);
        FillUpdateMask(mask, words, length);
        return mask;
    }

    /// <summary>
    /// <see cref="BuildUpdateMask"/> into an existing BitArray, which ends up exactly as a fresh
    /// one would: resized, cleared, then the words' bits set.
    /// </summary>
    internal static void FillUpdateMask(BitArray mask, ReadOnlySpan<int> words, int length)
    {
        mask.Length = Math.Max(length, words.Length * 32);
        mask.SetAll(false);
        for (int w = 0; w < words.Length; w++)
        {
            uint word = (uint)words[w];
            while (word != 0)
            {
                mask[(w << 5) + BitOperations.TrailingZeroCount(word)] = true;
                word &= word - 1;
            }
        }
    }

    /// <summary>
    /// Vanilla/TBC drunkenness (low 16 bits of PLAYER_BYTES_3, gender in bit 0) as the 0-100
    /// percentage modern clients expect. The legacy scale is 256 per percent: a drink adds
    /// damage * 256 and sobering takes 256 every 10 s, but the value runs up to 0xFFFF.
    /// </summary>
    internal static byte LegacyDrunkValueToInebriation(ushort genderAndDrunk)
    {
        int drunk = genderAndDrunk & 0xFFFE;
        int percent = Math.Min(drunk >> 8, 100);
        // Keep the server's own state: legacy GetDrunkenstateByValue says smashed from 23000
        // (89.8%) and tipsy for anything nonzero, where the modern cutoffs are 90 and 1.
        if (drunk >= 23000)
            return (byte)Math.Max(percent, 90);
        return (byte)(drunk != 0 ? Math.Max(percent, 1) : 0);
    }

    // Refilled for every Values block this client reads, instead of two fresh BitArrays per block
    // (21 MB over an 18-minute Alterac Valley). Safe because each block's masks are consumed by
    // StoreObjectUpdate before the next block is read, nothing keeps a reference to either, and a
    // session runs one handler at a time.
    private readonly BitArray _updateMaskScratch = new(0);
    private readonly BitArray _changedMaskScratch = new(0);

    [System.Diagnostics.Conditional("DEBUG_UPDATES")]
    private void PrintValue<T>(string name, T obj, params object[] indexes)
    {
#if DEBUG_UPDATES
        Console.WriteLine("{0}{1}: {2}", GetIndexString(indexes), name, obj);
#endif
    }

    private Dictionary<int, UpdateField> ReadValuesUpdateBlock(WorldPacket packet, ref ObjectType type, int index, bool isCreating, Dictionary<int, UpdateField>? oldValues, out BitArray outUpdateMaskArray, out BitArray outActuallyChangedValuesMaskArray)
    {
        bool missingCreateObject = !isCreating && oldValues == null;
        var maskSize = packet.ReadUInt8();

        // Staged on the stack (maskSize is a byte, so at most 1 KB), counting set bits on the way;
        // the count sizes the field cache below.
        Span<int> maskWords = stackalloc int[maskSize];
        int setBits = 0;
        for (var i = 0; i < maskSize; i++)
        {
            maskWords[i] = packet.ReadInt32();
            setBits += BitOperations.PopCount((uint)maskWords[i]);
        }
        int maskBits = maskSize * 32;

        if (missingCreateObject)
        {
            switch (type)
            {
                case ObjectType.Item:
                {
                    if (maskBits >= LegacyVersion.GetUpdateField(ItemField.ITEM_END))
                    {
                        // Container MaskSize = 8 (6.1.0 - 8.0.1) 5 (2.4.3 - 6.0.3)
                        if (maskSize == Convert.ToInt32((LegacyVersion.GetUpdateField(ContainerField.CONTAINER_END) + 32) / 32))
                            type = ObjectType.Container;
                    }
                    break;
                }
                case ObjectType.Player:
                {
                    if (maskBits >= LegacyVersion.GetUpdateField(PlayerField.PLAYER_END))
                    {
                        // ActivePlayer MaskSize = 184 (8.0.1)
                        if (maskSize == Convert.ToInt32((LegacyVersion.GetUpdateField(ActivePlayerField.ACTIVE_PLAYER_END) + 32) / 32))
                            type = ObjectType.ActivePlayer;
                    }
                    break;
                }
                default:
                    break;
            }
        }
        // A delta's mask stops at the highest word that changed, while the ~200 reads below index
        // it by field id, so it is widened to the object's whole field range. Widening only ever
        // adds false bits (see FillUpdateMask), which is what a field the packet did not carry
        // reads as anyway — but without it, a mask that stops short throws
        // ArgumentOutOfRangeException out of HandleUpdateObject and loses every block in the
        // packet. This used to cover only objects with a cached create, so a Values block for a
        // guid we have no create for still had the whole set.
        int objectFieldEnd = type switch
        {
            ObjectType.Item => LegacyVersion.GetUpdateField(ItemField.ITEM_END),
            ObjectType.Container => LegacyVersion.GetUpdateField(ContainerField.CONTAINER_END),
            ObjectType.Unit => LegacyVersion.GetUpdateField(UnitField.UNIT_END),
            ObjectType.Player => LegacyVersion.GetUpdateField(PlayerField.PLAYER_END),
            // The block above can infer ActivePlayer from the mask size, and its own fields sit
            // past PLAYER_END.
            ObjectType.ActivePlayer => LegacyVersion.GetUpdateField(ActivePlayerField.ACTIVE_PLAYER_END),
            ObjectType.GameObject => LegacyVersion.GetUpdateField(GameObjectField.GAMEOBJECT_END),
            ObjectType.DynamicObject => LegacyVersion.GetUpdateField(DynamicObjectField.DYNAMICOBJECT_END),
            ObjectType.Corpse => LegacyVersion.GetUpdateField(CorpseField.CORPSE_END),
            _ => 0,
        };
        // Floored at the object section, which every type carries and which the reads below start
        // with: a guid whose high we do not map comes back as ObjectType.Object (or AreaTrigger)
        // from GetObjectType, and those would otherwise fall through the switch to no widening at
        // all — including for a mask of zero words, where even OBJECT_FIELD_GUID is out of range.
        int maskLength = Math.Max(maskBits, Math.Max(objectFieldEnd, LegacyVersion.GetUpdateField(ObjectField.OBJECT_END)));

        var mask = _updateMaskScratch;
        FillUpdateMask(mask, maskWords, maskLength);
        outUpdateMaskArray = mask;
        // All-false at maskSize * 32 bits, which is what BitArray(new int[maskSize]) produced. The
        // in-range check in the write-back relies on that length, so it is deliberately not widened.
        _changedMaskScratch.Length = maskBits;
        _changedMaskScratch.SetAll(false);
        outActuallyChangedValuesMaskArray = _changedMaskScratch;
        // A create starts this object's field cache from empty; sizing it for the fields the mask
        // carries avoids growing it through every intermediate capacity on the way there.
        var dict = oldValues ?? new Dictionary<int, UpdateField>(setBits);

        int objectEnd = LegacyVersion.GetUpdateField(ObjectField.OBJECT_END);
        // Every field group's values go through this one buffer instead of a List each. If parsing
        // throws, the rental is simply not returned, which ArrayPool tolerates.
        UpdateField[] fieldScratch = ArrayPool<UpdateField>.Shared.Rent(16);
        for (var i = 0; i < mask.Count; ++i)
        {
            if (!mask[i])
                continue;

            UpdateField blockVal = packet.ReadUpdateField();

            UpdateFieldInfo? fieldInfo = null;

            if (i < objectEnd)
            {
                fieldInfo = LegacyVersion.GetUpdateFieldInfo<ObjectField>(i);
            }
            else
            {
                switch (type)
                {
                    case ObjectType.Container:
                    {
                        if (i < LegacyVersion.GetUpdateField(ItemField.ITEM_END))
                            goto case ObjectType.Item;

                        fieldInfo = LegacyVersion.GetUpdateFieldInfo<ContainerField>(i);
                        break;
                    }
                    case ObjectType.Item:
                    {
                        fieldInfo = LegacyVersion.GetUpdateFieldInfo<ItemField>(i);
                        break;
                    }
                    case ObjectType.AzeriteEmpoweredItem:
                    {
                        if (i < LegacyVersion.GetUpdateField(ItemField.ITEM_END))
                            goto case ObjectType.Item;

                        fieldInfo = LegacyVersion.GetUpdateFieldInfo<AzeriteEmpoweredItemField>(i);
                        break;
                    }
                    case ObjectType.AzeriteItem:
                    {
                        if (i < LegacyVersion.GetUpdateField(ItemField.ITEM_END))
                            goto case ObjectType.Item;

                        fieldInfo = LegacyVersion.GetUpdateFieldInfo<AzeriteItemField>(i);
                        break;
                    }
                    case ObjectType.Player:
                    {
                        if (i < LegacyVersion.GetUpdateField(UnitField.UNIT_END) || i < LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_END))
                            goto case ObjectType.Unit;

                        fieldInfo = LegacyVersion.GetUpdateFieldInfo<PlayerField>(i);
                        break;
                    }
                    case ObjectType.ActivePlayer:
                    {
                        if (i < LegacyVersion.GetUpdateField(PlayerField.PLAYER_END))
                            goto case ObjectType.Player;

                        fieldInfo = LegacyVersion.GetUpdateFieldInfo<ActivePlayerField>(i);
                        break;
                    }
                    case ObjectType.Unit:
                    {
                        fieldInfo = LegacyVersion.GetUpdateFieldInfo<UnitField>(i);
                        break;
                    }
                    case ObjectType.GameObject:
                    {
                        fieldInfo = LegacyVersion.GetUpdateFieldInfo<GameObjectField>(i);
                        break;
                    }
                    case ObjectType.DynamicObject:
                    {
                        fieldInfo = LegacyVersion.GetUpdateFieldInfo<DynamicObjectField>(i);
                        break;
                    }
                    case ObjectType.Corpse:
                    {
                        fieldInfo = LegacyVersion.GetUpdateFieldInfo<CorpseField>(i);
                        break;
                    }
                    case ObjectType.AreaTrigger:
                    {
                        fieldInfo = LegacyVersion.GetUpdateFieldInfo<AreaTriggerField>(i);
                        break;
                    }
                    case ObjectType.SceneObject:
                    {
                        fieldInfo = LegacyVersion.GetUpdateFieldInfo<SceneObjectField>(i);
                        break;
                    }
                    case ObjectType.Conversation:
                    {
                        fieldInfo = LegacyVersion.GetUpdateFieldInfo<ConversationField>(i);
                        break;
                    }
                }
            }
            int start = i;
            int size = 1;
            string key;
            UpdateFieldType updateFieldType = UpdateFieldType.Default;
            if (fieldInfo != null)
            {
                key = fieldInfo.Name;
                size = fieldInfo.Size;
                start = fieldInfo.Value;
                updateFieldType = fieldInfo.Format;
            }
            else
            {
                key = "Block Value " + i;
            }

            // Usually exactly `size` values: the slots before i, i itself, and the slots after it.
            // But GetUpdateFieldInfo answers an index in a gap with the nearest preceding field,
            // so i can sit past start + size, and then the group runs from start to i instead.
            int groupLength = Math.Max(size, i - start + 1);
            if (fieldScratch.Length < groupLength)
            {
                ArrayPool<UpdateField>.Shared.Return(fieldScratch);
                fieldScratch = ArrayPool<UpdateField>.Shared.Rent(groupLength);
            }
            Span<UpdateField> fieldData = fieldScratch.AsSpan(0, groupLength);
            int filled = 0;
            for (int k = start; k < i; ++k)
            {
                UpdateField updateField;
                if (oldValues == null || !oldValues.TryGetValue(k, out updateField))
                    updateField = new UpdateField(0);

                fieldData[filled++] = updateField;
            }
            fieldData[filled++] = blockVal;
            for (int k = i - start + 1; k < size; ++k)
            {
                int currentPosition = ++i;
                UpdateField updateField;
                if (mask[currentPosition])
                    updateField = packet.ReadUpdateField();
                else if (oldValues == null || !oldValues.TryGetValue(currentPosition, out updateField))
                    updateField = new UpdateField(0);

                fieldData[filled++] = updateField;
            }
            fieldData = fieldData[..filled];

            switch (updateFieldType)
            {
                case UpdateFieldType.Guid:
                {
                    var guidSize = LegacyVersion.AddedInVersion(ClientVersionBuild.V6_0_2_19033) ? 4 : 2;
                    var guidCount = size / guidSize;
                    for (var guidI = 0; guidI < guidCount; ++guidI)
                    {
                        bool hasGuidValue = false;
                        for (var guidPart = 0; guidPart < guidSize; ++guidPart)
                            if (mask[start + guidI * guidSize + guidPart])
                                hasGuidValue = true;

                        if (!hasGuidValue)
                            continue;

                        if (!LegacyVersion.AddedInVersion(ClientVersionBuild.V6_0_2_19033))
                        {
                            ulong guid = fieldData[guidI * guidSize + 1].UInt32Value;
                            guid <<= 32;
                            guid |= fieldData[guidI * guidSize + 0].UInt32Value;
                            if (isCreating && guid == 0)
                                continue;

                            PrintValue(key + (guidCount > 1 ? " + " + guidI : ""), new WowGuid64(guid), index);
                        }
                        else
                        {
                            ulong low = (fieldData[guidI * guidSize + 1].UInt32Value << 32);
                            low <<= 32;
                            low |= fieldData[guidI * guidSize + 0].UInt32Value;
                            ulong high = fieldData[guidI * guidSize + 3].UInt32Value;
                            high <<= 32;
                            high |= fieldData[guidI * guidSize + 2].UInt32Value;
                            if (isCreating && (high == 0 && low == 0))
                                continue;

                            PrintValue(key + (guidCount > 1 ? " + " + guidI : ""), new WowGuid128(low, high), index);
                        }
                    }
                    break;
                }
                case UpdateFieldType.Quaternion:
                {
                    var quaternionCount = size / 4;
                    for (var quatI = 0; quatI < quaternionCount; ++quatI)
                    {
                        bool hasQuatValue = false;
                        for (var guidPart = 0; guidPart < 4; ++guidPart)
                            if (mask[start + quatI * 4 + guidPart])
                                hasQuatValue = true;

                        if (!hasQuatValue)
                            continue;

                        PrintValue(key + (quaternionCount > 1 ? " + " + quatI : ""), new Quaternion(fieldData[quatI * 4 + 0].FloatValue, fieldData[quatI * 4 + 1].FloatValue,
                            fieldData[quatI * 4 + 2].FloatValue, fieldData[quatI * 4 + 3].FloatValue), index);
                    }
                    break;
                }
                case UpdateFieldType.PackedQuaternion:
                {
                    var quaternionCount = size / 2;
                    for (var quatI = 0; quatI < quaternionCount; ++quatI)
                    {
                        bool hasQuatValue = false;
                        for (var guidPart = 0; guidPart < 2; ++guidPart)
                            if (mask[start + quatI * 2 + guidPart])
                                hasQuatValue = true;

                        if (!hasQuatValue)
                            continue;

                        long quat = fieldData[quatI * 2 + 1].UInt32Value;
                        quat <<= 32;
                        quat |= fieldData[quatI * 2 + 0].UInt32Value;
                        PrintValue(key + (quaternionCount > 1 ? " + " + quatI : ""), NumericsExtensions.FromPackedLong(quat), index);
                    }
                    break;
                }
                case UpdateFieldType.Uint:
                {
                    for (int k = 0; k < fieldData.Length; ++k)
                        if (mask[start + k] && (!isCreating || fieldData[k].UInt32Value != 0))
                            PrintValue(k > 0 ? key + " + " + k : key, fieldData[k].UInt32Value, index);
                    break;
                }
                case UpdateFieldType.Int:
                {
                    for (int k = 0; k < fieldData.Length; ++k)
                        if (mask[start + k] && (!isCreating || fieldData[k].UInt32Value != 0))
                            PrintValue(k > 0 ? key + " + " + k : key, fieldData[k].Int32Value, index);
                    break;
                }
                case UpdateFieldType.Float:
                {
                    for (int k = 0; k < fieldData.Length; ++k)
                        if (mask[start + k] && (!isCreating || fieldData[k].UInt32Value != 0))
                            PrintValue(k > 0 ? key + " + " + k : key, fieldData[k].FloatValue, index);
                    break;
                }
                case UpdateFieldType.Bytes:
                {
                    for (int k = 0; k < fieldData.Length; ++k)
                    {
                        if (mask[start + k] && (!isCreating || fieldData[k].UInt32Value != 0))
                            PrintValue(k > 0 ? key + " + " + k : key, FormatByteQuad(fieldData[k].UInt32Value), index);
                    }
                    break;
                }
                case UpdateFieldType.Short:
                {
                    for (int k = 0; k < fieldData.Length; ++k)
                    {
                        if (mask[start + k] && (!isCreating || fieldData[k].UInt32Value != 0))
                            PrintValue(k > 0 ? key + " + " + k : key, ((short)(fieldData[k].UInt32Value & 0xffff)) + "/" + ((short)(fieldData[k].UInt32Value >> 16)), index);
                    }
                    break;
                }
                case UpdateFieldType.Custom:
                default:
                    for (int k = 0; k < fieldData.Length; ++k)
                        if (mask[start + k] && (!isCreating || fieldData[k].UInt32Value != 0))
                            PrintValue(k > 0 ? key + " + " + k : key, fieldData[k].UInt32Value + "/" + fieldData[k].FloatValue, index);
                    break;
            }

            for (int k = 0; k < fieldData.Length; ++k)
            {
                int absoluteIndex = start + k;
                // V3_4_3 field-table iterates past the legacy mask's bit count when
                // the modern descriptor schema has fields beyond what 3.3.5 ships
                // (observed: legacy mask covers 1056 bits, V3_4_3 player descriptors
                // continue past that). Skip the out-of-range writes — missing fields
                // are V3_4_3-only descriptors that have no legacy source anyway.
                bool inRange = absoluteIndex < outActuallyChangedValuesMaskArray.Length;
                if (!dict.ContainsKey(absoluteIndex))
                {
                    if (inRange)
                        outActuallyChangedValuesMaskArray.Set(absoluteIndex, true);
                    dict.Add(absoluteIndex, fieldData[k]);
                }
                else
                {
                    if (dict[absoluteIndex] != fieldData[k] && inRange)
                        outActuallyChangedValuesMaskArray.Set(absoluteIndex, true);
                    dict[absoluteIndex] = fieldData[k];
                }
            }
        }

        ArrayPool<UpdateField>.Shared.Return(fieldScratch);
        return dict;
    }

    // Overload for WowGuid64 - converts to WowGuid128
    void ReadMovementUpdateBlock(WorldPacket packet, WowGuid64 guid, ObjectUpdate? updateData, int index)
    {
        ReadMovementUpdateBlock(packet, guid.To128(GetSession().GameState), updateData, index);
    }

    void ReadMovementUpdateBlock(WorldPacket packet, WowGuid128 guid, ObjectUpdate? updateData, int index)
    {
        if (IsCataLegacy)
        {
            ReadMovementUpdateBlockCata(packet, guid, updateData);
            return;
        }

        MovementInfo? moveInfo = null;
        MovementSpeeds speeds = default;
        bool playHoverAnim = false;
        uint transportPathTimer = 0;
        uint vehicleId = 0;
        float vehicleOrientation = 0f;
        Quaternion? rotation = null;

        UpdateFlag flags;
        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_1_0_9767))
            flags = (UpdateFlag)packet.ReadUInt16();
        else
            flags = (UpdateFlag)packet.ReadUInt8();

        bool legacySelf = flags.HasAnyFlag(UpdateFlag.Self);

        // V3_4_3 client only sends CMSG_MOVE_INIT_ACTIVE_MOVER_COMPLETE in response
        // to a CreateObject2 carrying ThisIsYou=true (TC Map.cpp:1857). cMangos
        // frequently omits the legacy UpdateFlag.Self for the player's own
        // CreateObject, so guid-match against CurrentPlayerGuid as the canonical
        // signal that this is the active player and force the flag. Gated to
        // V3_4_3 to avoid altering the legacy Self semantics for V1_14/V2_5.
        bool guidMatchesPlayer =
            ModernVersion.IsWotLKClassicOrLater &&
            guid == GetSession().GameState.CurrentPlayerGuid;
        if (legacySelf || guidMatchesPlayer)
        {
            if (updateData != null)
                updateData.CreateData.ThisIsYou = true;
            GetSession().GameState.CurrentPlayerCreateTime = packet.GetReceivedTime();
        }

        if (flags.HasAnyFlag(UpdateFlag.Living))
        {
            LegacyMovementCodec.Read(packet, GetSession().GameState, out MovementInfo living, out LegacyMovementExtras legacy);
            moveInfo = living;
            MovementFlagWotLK moveFlags = legacy.Flags;
            playHoverAnim = legacy.FixedZ;

            speeds.Walk = packet.ReadFloat();
            speeds.Run = packet.ReadFloat();
            speeds.RunBack = packet.ReadFloat();
            speeds.Swim = packet.ReadFloat();
            speeds.SwimBack = packet.ReadFloat();
            if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
            {
                speeds.Flight = packet.ReadFloat();
                speeds.FlightBack = packet.ReadFloat();
            }
            else
            { // Convenience in vanilla to use SwimSpeed as FlySpeed
                speeds.Flight = speeds.Swim;
                speeds.FlightBack = speeds.SwimBack;
            }
            speeds.TurnRate = packet.ReadFloat();
            if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
                speeds.PitchRate = packet.ReadFloat();

            if (moveFlags.HasAnyFlag(MovementFlagWotLK.SplineEnabled))
            {
                living.HasSplineData = true;
                moveInfo = living;
                ServerSideMovement monsterMove = new ServerSideMovement();

                if (living.TransportGuid != default)
                    monsterMove.TransportGuid = living.TransportGuid;
                monsterMove.TransportSeat = living.Transport?.Seat ?? -1;

                bool isFlyingSpline;
                bool isSmoothSpline;
                bool hasTrajectory = false;
                monsterMove.SplineFlags = SplineFlagModern.None;
                monsterMove.SplineType = SplineTypeModern.None;
                if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
                {
                    SplineFlagWotLK splineFlags = (SplineFlagWotLK)packet.ReadUInt32();
                    monsterMove.SplineFlags = splineFlags.CastFlags<SplineFlagWotLK, SplineFlagModern>()
                                              | SplineFlagTranslation.SeatMoveFlags(splineFlags);
                    isFlyingSpline = SplineFlagTranslation.IsServerFlight(splineFlags);
                    isSmoothSpline = SplineFlagTranslation.IsSmoothPath(splineFlags);
                    hasTrajectory = splineFlags.HasAnyFlag(SplineFlagWotLK.Trajectory);

                    if (splineFlags.HasAnyFlag(SplineFlagWotLK.FinalTarget))
                    {
                        monsterMove.FinalFacingGuid = packet.ReadGuid().To128(GetSession().GameState);
                        monsterMove.SplineType = SplineTypeModern.FacingTarget;
                    }
                    else if (splineFlags.HasAnyFlag(SplineFlagWotLK.FinalOrientation))
                    {
                        monsterMove.FinalOrientation = packet.ReadFloat();
                        MovementSanitizer.ClampOrientation(ref monsterMove.FinalOrientation);
                        monsterMove.SplineType = SplineTypeModern.FacingAngle;
                    }
                    else if (splineFlags.HasAnyFlag(SplineFlagWotLK.FinalPoint))
                    {
                        monsterMove.FinalFacingSpot = packet.ReadVector3();
                        monsterMove.SplineType = SplineTypeModern.FacingSpot;
                    }
                }
                else if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
                {
                    SplineFlagTBC splineFlags = (SplineFlagTBC)packet.ReadUInt32();
                    monsterMove.SplineFlags = splineFlags.CastFlags<SplineFlagTBC, SplineFlagModern>();
                    isFlyingSpline = SplineFlagTranslation.IsServerFlight(splineFlags);
                    isSmoothSpline = SplineFlagTranslation.IsSmoothPath(splineFlags);

                    if (splineFlags.HasAnyFlag(SplineFlagTBC.FinalTarget))
                    {
                        monsterMove.FinalFacingGuid = packet.ReadGuid().To128(GetSession().GameState);
                        monsterMove.SplineType = SplineTypeModern.FacingTarget;
                    }
                    else if (splineFlags.HasAnyFlag(SplineFlagTBC.FinalOrientation))
                    {
                        monsterMove.FinalOrientation = packet.ReadFloat();
                        MovementSanitizer.ClampOrientation(ref monsterMove.FinalOrientation);
                        monsterMove.SplineType = SplineTypeModern.FacingAngle;
                    }
                    else if (splineFlags.HasAnyFlag(SplineFlagTBC.FinalPoint))
                    {
                        monsterMove.FinalFacingSpot = packet.ReadVector3();
                        monsterMove.SplineType = SplineTypeModern.FacingSpot;
                    }
                }
                else
                {
                    SplineFlagVanilla splineFlags = (SplineFlagVanilla)packet.ReadUInt32();
                    monsterMove.SplineFlags = splineFlags.CastFlags<SplineFlagVanilla, SplineFlagModern>();
                    isFlyingSpline = SplineFlagTranslation.IsServerFlight(splineFlags);
                    isSmoothSpline = SplineFlagTranslation.IsSmoothPath(splineFlags);

                    if (splineFlags.HasAnyFlag(SplineFlagVanilla.FinalTarget))
                    {
                        monsterMove.FinalFacingGuid = packet.ReadGuid().To128(GetSession().GameState);
                        monsterMove.SplineType = SplineTypeModern.FacingTarget;
                    }
                    else if (splineFlags.HasAnyFlag(SplineFlagVanilla.FinalOrientation))
                    {
                        monsterMove.FinalOrientation = packet.ReadFloat();
                        MovementSanitizer.ClampOrientation(ref monsterMove.FinalOrientation);
                        monsterMove.SplineType = SplineTypeModern.FacingAngle;
                    }
                    else if (splineFlags.HasAnyFlag(SplineFlagVanilla.FinalPoint))
                    {
                        monsterMove.FinalFacingSpot = packet.ReadVector3();
                        monsterMove.SplineType = SplineTypeModern.FacingSpot;
                    }
                }

                // Same smooth-path translation as MovementHandler.HandleMonsterMove.
                if (isSmoothSpline)
                    monsterMove.SplineFlags |= SplineFlagModern.CatmullRom;

                // V3_4_3 excluded for the same reason as the taxi branch in
                // MovementHandler.HandleMonsterMove: a native 3.4.3 taxi spline carries
                // Flying|Catmullrom|CanSwim|UncompressedPath and nothing else, so the translated
                // flags are already the right shape and this decoration would only add flags the
                // 3.4.3 client lists under Mask_Unused.
                if (!ModernVersion.IsWotLKClassicOrLater &&
                    isFlyingSpline && guid.IsPlayer() &&
                    flags.HasAnyFlag(UpdateFlag.Self))
                {
                    // Same modern Classic decoration as MovementHandler.HandleMonsterMove — universal
                    // across V1_14 / V2_5 / V3_4_3 (issue #74 reopen confirmed V1_14 also needs them).
                    monsterMove.SplineFlags = SplineFlagModern.Flying |
                                              SplineFlagModern.CatmullRom |
                                              SplineFlagModern.CanSwim |
                                              SplineFlagModern.UncompressedPath |
                                              SplineFlagModern.Unknown5 |
                                              SplineFlagModern.Steering |
                                              SplineFlagModern.Unknown10;
                }

                monsterMove.SplineTime = packet.ReadUInt32();
                monsterMove.SplineTimeFull = packet.ReadUInt32();
                monsterMove.SplineId = packet.ReadUInt32();
                
                if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_1_0_9767))
                {
                    packet.ReadFloat(); // Spline Duration Multiplier
                    packet.ReadFloat(); // Spline Duration Multiplier Next
                    float gravity = packet.ReadFloat();
                    uint startTime = packet.ReadUInt32();
                    // A unit seen first in mid-leap: the arc goes on with its jump data, as in a
                    // monster move. Without Trajectory both numbers mean nothing.
                    if (hasTrajectory)
                    {
                        monsterMove.JumpGravity = gravity;
                        monsterMove.JumpStartTime = startTime;
                        monsterMove.SplineFlags |= SplineFlagModern.Parabolic;
                    }
                }

                var splineCount = packet.ReadUInt32();
                monsterMove.SplineCount = splineCount;
                monsterMove.SplinePoints = new List<Vector3>();

                for (var i = 0; i < splineCount; i++)
                {
                    Vector3 vec = packet.ReadVector3();
                    monsterMove.SplinePoints.Add(vec);
                }

                if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_8_9464))
                    monsterMove.SplineMode = packet.ReadUInt8();

                monsterMove.EndPosition = packet.ReadVector3();

                if (updateData != null)
                    updateData.CreateData.MoveSpline = monsterMove;
            }
        }
        else // !UpdateFlag.Living
        {
            if (flags.HasAnyFlag(UpdateFlag.GOPosition))
            {
                WowGuid128 transportGuid = packet.ReadPackedGuid().To128(GetSession().GameState);
                Vector3 position = packet.ReadVector3();
                Vector3 transportOffset = packet.ReadVector3();
                float orientation = packet.ReadFloat();
                packet.ReadFloat(); // corpse orientation

                moveInfo = new MovementInfo
                {
                    Position = position,
                    Orientation = orientation,
                    Transport = new TransportInfo { Guid = transportGuid, Offset = transportOffset, Orientation = orientation },
                };
            }
            else if (flags.HasAnyFlag(UpdateFlag.StationaryObject))
            {
                Vector3 position = packet.ReadVector3();
                float orientation = packet.ReadFloat();
                moveInfo = new MovementInfo { Position = position, Orientation = orientation };
            }
        }

        if (flags.HasAnyFlag(UpdateFlag.LowGuid))
            packet.ReadUInt32();

        if (flags.HasAnyFlag(UpdateFlag.HighGuid))
            packet.ReadUInt32();

        if (flags.HasAnyFlag(UpdateFlag.AttackingTarget))
        {
            WowGuid64 attackGuid = packet.ReadPackedGuid();
            if (updateData != null)
                updateData.CreateData.AutoAttackVictim = attackGuid.To128(GetSession().GameState);
        }

        if (flags.HasAnyFlag(UpdateFlag.Transport))
            transportPathTimer = packet.ReadUInt32();

        if (flags.HasAnyFlag(UpdateFlag.Vehicle))
        {
            vehicleId = packet.ReadUInt32();
            vehicleOrientation = packet.ReadFloat();
            // Remembered so a passenger's transport block can name the vehicle it rides. The
            // object's own id does not go into its own transport block: a native 3.4.3 server
            // sends a vehicle standing on a boat with no VehicleRecID there, and a passenger
            // with the id of what it sits on (issue #344).
            GetSession().GameState.SetVehicleRecId(guid, vehicleId);
        }

        if (flags.HasAnyFlag(UpdateFlag.GORotation))
            rotation = packet.ReadPackedQuaternion();

        // Only when the object claims to be riding something — this is the state that
        // decides whether a passenger ends up on the deck or on the ground.
        if (updateData != null && moveInfo is { Transport: { } passenger } && passenger.Guid != default)
        {
            // Gated: clientKnowsTransport is a set probe passed as an argument.
            if (_melGoFields.IsEnabled(Microsoft.Extensions.Logging.LogLevel.Trace))
            {
                TransportLogMessages.PassengerCreate(
                    _melGoFields, guid.Low,
                    passenger.Guid.Low, passenger.Guid.High,
                    GetSession().GameState.ClientKnownGuids.Contains(passenger.Guid),
                    passenger.Offset.X, passenger.Offset.Y, passenger.Offset.Z,
                    passenger.Seat);
            }
        }

        if (updateData != null && moveInfo is { } read)
        {
            MovementSanitizer.Sanitize(ref read);
            var create = updateData.CreateData;
            create.MoveInfo = read;
            create.Speeds = speeds;
            create.PlayHoverAnim = playHoverAnim;
            create.TransportPathTimer = transportPathTimer;
            create.HasTransportPathTimer = flags.HasAnyFlag(UpdateFlag.Transport);
            create.VehicleId = vehicleId;
            create.VehicleOrientation = vehicleOrientation;
            if (rotation is { } sentRotation)
                create.Rotation = sentRotation;
        }
    }

    private WowGuid64 GetGuidValue64<T>(Dictionary<int, UpdateField> UpdateFields, T field) where T : System.Enum
    {
        var parts = UpdateFields.GetArray<T, uint>(field, 2);
        return new WowGuid64(MathFunctions.MakePair64(parts[0], parts[1]));
    }

    private WowGuid128 GetGuidValue128<T>(Dictionary<int, UpdateField> UpdateFields, T field) where T : System.Enum
    {
        var parts = UpdateFields.GetArray<T, uint>(field, 4);
        return new WowGuid128(MathFunctions.MakePair64(parts[2], parts[3]), MathFunctions.MakePair64(parts[0], parts[1]));
    }

    private WowGuid128 GetGuidValue<T>(Dictionary<int, UpdateField> UpdateFields, T field) where T : System.Enum
    {
        if (!LegacyVersion.AddedInVersion(ClientVersionBuild.V6_0_2_19033))
            return GetGuidValue64(UpdateFields, field).To128(GetSession().GameState);
        else
            return GetGuidValue128(UpdateFields, field);
    }

    private WowGuid64 GetGuidValue64(Dictionary<int, UpdateField> UpdateFields, int field)
    {
        var parts = UpdateFields.GetArray<uint>(field, 2);
        return new WowGuid64(MathFunctions.MakePair64(parts[0], parts[1]));
    }

    private WowGuid128 GetGuidValue128(Dictionary<int, UpdateField> UpdateFields, int field)
    {
        var parts = UpdateFields.GetArray<uint>(field, 4);
        return new WowGuid128(MathFunctions.MakePair64(parts[2], parts[3]), MathFunctions.MakePair64(parts[0], parts[1]));
    }

    private WowGuid128 GetGuidValue(Dictionary<int, UpdateField> UpdateFields, int field)
    {
        if (!LegacyVersion.AddedInVersion(ClientVersionBuild.V6_0_2_19033))
            return GetGuidValue64(UpdateFields, field).To128(GetSession().GameState);
        else
            return GetGuidValue128(UpdateFields, field);
    }

    // Reads a player-equipment slot guid (PLAYER_FIELD_INV_SLOT_HEAD,
    // PACK_SLOT, BANK_SLOT, etc.) from the legacy update field stream and
    // converts to the modern 128-bit form. Pre-Warlords legacy uses 64-bit
    // guids; 6.0+ already uses 128-bit and pass through.
    //
    // cMangos packs equipped/container items under a non-standard 0x4700
    // ItemContainer high-guid (TC/AC use the standard 0x4000 Item). The
    // HighGuid mapping (HighGuid.FromLegacy) maps ItemContainer → Item, and the
    // matching CreateObject blocks for these items are forwarded to the
    // V3_4_3 client (see UpdateHandler:232+ / :292+), so a normal To128()
    // conversion produces an Item-typed modern guid the client can resolve.
    //
    // (Earlier in the port we returned WowGuid128.Empty here as a defensive
    // measure when CreateObject was ALSO filtered — that would have caused
    // null-deref crashes. With creates now forwarded, the conversion is safe.)
    private WowGuid128 GetSlotGuidValue(Dictionary<int, UpdateField> updates, int field)
    {
        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V6_0_2_19033))
            return GetGuidValue128(updates, field);

        return GetGuidValue64(updates, field).To128(GetSession().GameState);
    }

    private const int EquipmentSlots = 19;

    private static bool AnyEquipmentSlotChanged(BitArray updateMaskArray, int invSlotHead)
    {
        for (int slot = 0; slot < EquipmentSlots; slot++)
            if (updateMaskArray[invSlotHead + slot * 2])
                return true;
        return false;
    }

    /// <summary>
    /// The average level of what the player wears, the way the server's dungeon finder works it
    /// out (<see cref="AverageItemLevel"/>). No legacy server sends one, so the character sheet
    /// read 0 / 0. The overall average would count better items in the bags too, which needs to
    /// know what the player can wear; it is given the equipped one.
    /// </summary>
    private void SetAverageItemLevel(WowGuid128 guid, Dictionary<int, UpdateField> updates, int invSlotHead, ObjectUpdate updateData)
    {
        GameSessionData state = GetSession().GameState;
        Span<(InventoryType Type, uint Level)> worn = stackalloc (InventoryType, uint)[EquipmentSlots];
        int count = 0;
        for (int slot = 0; slot < EquipmentSlots; slot++)
        {
            WowGuid128 item = GetSlotGuidValue(updates, invSlotHead + slot * 2);
            if (!item.IsEmpty() && GameData.TryGetItemLevel(state.GetItemId(item), out var type, out uint level))
                worn[count++] = (type, level);
        }

        float average = AverageItemLevel.OfEquipped(state.GetUnitClass(guid), worn[..count]);
        float?[] slots = updateData.EnsurePlayerData().AvgItemLevel;
        slots[0] = average;
        slots[1] = average;
        slots[2] = average;
    }

    /// <summary>
    /// The melee and ranged haste multipliers, which a 3.3.5a server keeps to itself: it sends the
    /// attack times they make of the base ones, in whole milliseconds (it keeps them as floats and
    /// converts them on the way out). The 3.4.3 and 4.4.2 clients show haste from the
    /// multipliers (ModHaste, ModRangedHaste), so GetMeleeHaste() read 0% under any haste while the
    /// swing itself was hasted. Each is the attack time over the base the server used
    /// (<see cref="AttackHaste"/>). A base moves the attack time with it, so only an update that
    /// carries the attack time needs them again.
    /// </summary>
    private void SetHasteFromAttackTimes(BitArray updateMaskArray, Dictionary<int, UpdateField> updates, ObjectUpdate updateData)
    {
        int baseAttackTime = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_BASEATTACKTIME);
        int rangedAttackTime = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_RANGEDATTACKTIME);
        int invSlotHead = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_INV_SLOT_HEAD);
        if (baseAttackTime < 0 || rangedAttackTime < 0 || invSlotHead < 0)
            return;

        bool melee = updateMaskArray[baseAttackTime] && updates.ContainsKey(baseAttackTime);
        bool ranged = updateMaskArray[rangedAttackTime] && updates.ContainsKey(rangedAttackTime);
        if (!melee && !ranged)
            return;

        uint formTime = AttackHaste.FormAttackTime((byte)(FieldOrZero(updates, UnitField.UNIT_FIELD_BYTES_2) >> 24));
        if (melee)
        {
            // In a feral form the form's speed stands whatever is in the hand.
            uint baseTime = formTime != 0 ? formTime
                : (FieldOrZero(updates, UnitField.UNIT_FIELD_FLAGS) & (uint)UnitFlags.Disarmed) != 0 ? AttackHaste.UnarmedAttackTime
                : WeaponAttackTime(updates, invSlotHead, EquipmentSlot.MainHand);
            if (baseTime != 0)
                updateData.UnitData.ModHaste = (float)updates[baseAttackTime].UInt32Value / baseTime;
        }
        if (ranged)
        {
            uint baseTime = formTime != 0 || (FieldOrZero(updates, UnitField.UNIT_FIELD_FLAGS_2) & (uint)UnitFlags2.DisarmRanged) != 0
                ? AttackHaste.UnarmedAttackTime
                : WeaponAttackTime(updates, invSlotHead, EquipmentSlot.Ranged);
            if (baseTime != 0)
                updateData.UnitData.ModRangedHaste = (float)updates[rangedAttackTime].UInt32Value / baseTime;
        }
    }

    private static uint FieldOrZero(Dictionary<int, UpdateField> updates, UnitField field)
    {
        int index = LegacyVersion.GetUpdateField(field);
        return index >= 0 && updates.TryGetValue(index, out var value) ? value.UInt32Value : 0;
    }

    /// <summary>
    /// The base attack time of the weapon in an equipment slot, 0 while its delay is not known.
    /// </summary>
    private uint WeaponAttackTime(Dictionary<int, UpdateField> updates, int invSlotHead, byte slot)
    {
        GameSessionData state = GetSession().GameState;
        WowGuid128 item = GetSlotGuidValue(updates, invSlotHead + slot * 2);
        if (item.IsEmpty() || IsBroken(state.GetCachedObjectFieldsLegacy(item)))
            return AttackHaste.UnarmedAttackTime;
        if (!GameData.TryGetItemDelay(state.GetItemId(item), out uint delay))
            return 0;
        return delay != 0 ? delay : AttackHaste.UnarmedAttackTime;
    }

    private static bool IsBroken(Dictionary<int, UpdateField>? item)
    {
        int durability = LegacyVersion.GetUpdateField(ItemField.ITEM_FIELD_DURABILITY);
        int maxDurability = LegacyVersion.GetUpdateField(ItemField.ITEM_FIELD_MAXDURABILITY);
        return item != null && durability >= 0 && maxDurability >= 0
            && item.TryGetValue(durability, out var current) && current.UInt32Value == 0
            && item.TryGetValue(maxDurability, out var max) && max.UInt32Value != 0;
    }

    public QuestLog? ReadQuestLogEntry(int i, BitArray? updateMaskArray, Dictionary<int, UpdateField> updates, bool isActivePlayer)
    {
        int PLAYER_QUEST_LOG_1_1 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_QUEST_LOG_1_1);
        // Quest log slot stride is backend-version dependent (verified against the
        // proxy's own per-version PlayerField enums by enum-offset arithmetic):
        //   Vanilla     (pre-V2_4_0): 3 fields — QuestID, StateFlags(+progress packed), Timer.
        //   BC          (V2_4_0..V3_0_2): 4 fields — QuestID, StateFlags, Progress(packed 4× uint8), Timer.
        //                              See V2_4_3_8606/UpdateFields.cs:152-156, _2_1 - _1_1 = 4.
        //   WotLK+      (V3_0_2_9056+): 5 fields — QuestID, StateFlags, ProgressLo (obj 0,1 as uint16),
        //                              ProgressHi (obj 2,3 as uint16), Timer.
        //                              See V3_3_5a_12340/UpdateFields.cs:196-200, _2_1 - _1_1 = 5.
        // Pre-fix (commit 0e1f311) used 5 unconditionally for V2_4_0+, which mis-strides the
        // V2_4_3 backend by 1 field — slot N's QuestID gets read into slot N-1's EndTime.
        bool isVanillaLayout = LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_4_0_8089);
        bool isWotLKLayout   = LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056);
        int sizePerEntry     = isVanillaLayout ? 3 : (isWotLKLayout ? 5 : 4);
        int stateOffset      = 1;
        int progressOffset   = isVanillaLayout ? -1 : 2;                      // BC: single packed-byte uint32; WotLK: progress lo
        int progressOffsetHi = isWotLKLayout ? 3 : -1;                        // WotLK only: progress hi (obj 2,3 as uint16)
        int timerOffset      = isVanillaLayout ? 2 : (isWotLKLayout ? 4 : 3); // sits in last slot field
        QuestLog? questLog = null;

        int index = PLAYER_QUEST_LOG_1_1 + i * sizePerEntry;
        // Everything the session keeps per slot below (the QuestID cache, the remembered
        // counters, the bag recount) is the active player's. A party member's quest log reaches
        // us too, all 25 slots of it when they join, and writing it into those caches put their
        // quest into our own slot at the next update that left the id out. Another player's slot
        // is read whole from that player's own field cache instead, which holds every field the
        // server has sent for it.
        if (!isActivePlayer)
        {
            if (updateMaskArray != null)
            {
                bool touched = false;
                for (int field = index; field < index + sizePerEntry && !touched; field++)
                    touched = updateMaskArray[field];
                if (!touched)
                    return null;
            }
            updateMaskArray = null;
        }
        if ((updateMaskArray != null && updateMaskArray[index]) ||
            (updateMaskArray == null && updates.ContainsKey(index)))
        {
            if (questLog == null)
                questLog = new QuestLog();

            questLog.QuestID = updates[index].Int32Value;
            // Cache the QuestID for this slot so partial state-only updates can
            // recover it. Mirrors the fork's behavior at WorldClient.cs:10857.
            //
            // A partial update can carry this field as 0 for a slot that still holds a
            // quest — seen one second before a turn-in flips StateFlags. Treat 0 as "no
            // information": overwriting the slot id with it, or reading it as "a different
            // quest moved in", drops the cached counters the very next update needs and
            // the client is told every objective is 0.
            int previousId = GetSession().GameState.QuestLogQuestIDs[i];
            if (isActivePlayer && questLog.QuestID.Value != 0)
            {
                GetSession().GameState.QuestLogQuestIDs[i] = questLog.QuestID.Value;
                if (previousId != questLog.QuestID.Value)
                {
                    GetSession().GameState.ForgetQuestState((uint)previousId);
                    GetSession().GameState.ClearQuestLogProgress(i);
                }
            }
        }
        if ((updateMaskArray != null && updateMaskArray[index + stateOffset]) ||
            (updateMaskArray == null && updates.ContainsKey(index + stateOffset)))
        {
            if (questLog == null)
                questLog = new QuestLog();

            if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_4_0_8089))
            {
                // Vanilla: first 3 bytes are objective progress, each counter is 6 bits long, total 4 counters
                uint rawValue = updates[index + stateOffset].UInt32Value;
                questLog.ObjectiveProgress[0] = (short)(rawValue & 0x3F);
                questLog.ObjectiveProgress[1] = (short)((rawValue & (0x3F << 6)) >> 6);
                questLog.ObjectiveProgress[2] = (short)((rawValue & (0x3F << 12)) >> 12);
                questLog.ObjectiveProgress[3] = (short)((rawValue & (0x3F << 18)) >> 18);
                questLog.StateFlags = ((rawValue >> 24) & 0xFF);
            }
            else
                questLog.StateFlags = updates[index + stateOffset].UInt32Value;
        }
        // BC (single uint32, 4× uint8) and WotLK (uint32, 2× uint16) progress decode.
        // Field +2 holds:
        //   BC:    (obj0 b0) | (obj1 b1) | (obj2 b2) | (obj3 b3)        — 4 counters per field
        //   WotLK: (obj0 lo16) | (obj1 hi16)                            — 2 counters per field, hi pair lives at +3
        if (progressOffset != -1 &&
           ((updateMaskArray != null && updateMaskArray[index + progressOffset]) ||
           (updateMaskArray == null && updates.ContainsKey(index + progressOffset))))
        {
            if (questLog == null)
                questLog = new QuestLog();

            uint progress = updates[index + progressOffset].UInt32Value;
            if (isWotLKLayout)
            {
                questLog.ObjectiveProgress[0] = (short)(progress & 0xFFFF);
                questLog.ObjectiveProgress[1] = (short)((progress >> 16) & 0xFFFF);
            }
            else
            {
                questLog.ObjectiveProgress[0] = (short)(progress & 0xFF);
                questLog.ObjectiveProgress[1] = (short)((progress >> 8) & 0xFF);
                questLog.ObjectiveProgress[2] = (short)((progress >> 16) & 0xFF);
                questLog.ObjectiveProgress[3] = (short)((progress >> 24) & 0xFF);
            }
        }
        if (progressOffsetHi != -1 &&
           ((updateMaskArray != null && updateMaskArray[index + progressOffsetHi]) ||
           (updateMaskArray == null && updates.ContainsKey(index + progressOffsetHi))))
        {
            if (questLog == null)
                questLog = new QuestLog();

            uint progressHi = updates[index + progressOffsetHi].UInt32Value;
            questLog.ObjectiveProgress[2] = (short)(progressHi & 0xFFFF);
            questLog.ObjectiveProgress[3] = (short)((progressHi >> 16) & 0xFFFF);
        }
        if ((updateMaskArray != null && updateMaskArray[index + timerOffset]) ||
            (updateMaskArray == null && updates.ContainsKey(index + timerOffset)))
        {
            if (questLog == null)
                questLog = new QuestLog();

            questLog.EndTime = updates[index + timerOffset].UInt32Value;
        }

        if (!isActivePlayer)
            return questLog;

        // Cache fallback: if this update touched the slot but QuestID wasn't
        // marked dirty (TC commonly sends state/progress-only updates), populate
        // QuestID from the cached value. Otherwise the slot would surface as
        // QuestID=0 and the writer treats it as empty → quest "disappears" from
        // the V3_4_3 client log even though it's still in the player's log.
        if (questLog != null && !questLog.QuestID.HasValue)
        {
            int cachedId = GetSession().GameState.QuestLogQuestIDs[i];
            if (cachedId != 0)
                questLog.QuestID = cachedId;
        }

        // QuestID explicitly cleared (quest abandoned/completed) → clear cache.
        if (questLog != null && questLog.QuestID.HasValue && questLog.QuestID.Value == 0)
        {
            GetSession().GameState.ForgetQuestState((uint)GetSession().GameState.QuestLogQuestIDs[i]);
            GetSession().GameState.QuestLogQuestIDs[i] = 0;
        }

        if (questLog?.QuestID != null && questLog.QuestID.Value != 0)
        {
            var state = GetSession().GameState;
            // Unconditional: the restore only fills counters this update left null, i.e. ones
            // the server did not send. Gating it on "did the update carry the progress field"
            // was wrong twice over — the presence test did not match the decode's own guard
            // (which honours updateMaskArray), so at login and at the turn-in flip it reported
            // progress present while nothing had been decoded, and every counter went out as 0.
            // V3_4_3 only: its writer emits all 24 counters with `?? 0`, so a counter this
            // update did not carry would go out as 0. V1_14 / V2_5 write the quest log
            // sparsely (SetUpdateField per index), where a null is skipped and the client
            // keeps its own value — restoring there would write over it for no reason.
            if (ModernVersion.IsWotLKClassicOrLater)
            {
                int recovered = state.RestoreQuestLogProgress(i, questLog);
                if (recovered > 0)
                    WorldClientLogMessages.QuestProgressRestored(
                        _melLog, _sourceFile, _netDirRecv, (uint)questLog.QuestID.Value, i);
            }

            QuestTemplate? template = GameData.GetQuestTemplate((uint)questLog.QuestID.Value);
            if (template != null)
            {
                foreach (QuestObjective objective in template.Objectives)
                {
                    if (objective.Type != QuestObjectiveType.Item)
                        continue;
                    if (objective.StorageIndex < 0 || objective.StorageIndex >= questLog.ObjectiveProgress.Length)
                        continue;
                    // Legacy 3.3.5a keeps no item progress in the quest-log fields, so the
                    // bag count is authoritative in both directions — 0 included, or a
                    // sold stack would leave the tracker stuck at its old value.
                    uint have = GetSession().GameState.GetItemCountInInventory((uint)objective.ObjectID);
                    questLog.ObjectiveProgress[objective.StorageIndex] = (short)Math.Min(have, (uint)Math.Max(objective.Amount, 1));
                }
            }
            state.RememberQuestLogProgress(i, questLog);
        }

        // The per-slot [QuestLogRead] trace was removed here. It fired for every populated
        // slot of every player values-update -- 13,318 lines in a four-minute session -- and
        // could not answer the question it looked like it answered: `updates` is the merged
        // field cache (GetCachedObjectFieldsLegacy at the ReadValuesUpdateBlock call site),
        // so its hasQID / hasState / hasTimer probes reported "this field is known for this
        // object", not "this update changed it", and were true on every line. The stride bug
        // it was written for is settled (vanilla 3 / BC 4 / WotLK 5, decoded above) and the
        // counter wipe it also watched was fixed in #204. If quest-log decoding needs
        // instrumenting again, gate it on ReadValuesUpdateBlock's actuallyChangedValuesMaskArray
        // rather than on key presence, or it will be this noisy and this uninformative again.
        return questLog;
    }

    // Build a fully-populated SMSG_AURA_UPDATE_ALL for the player, sourcing aura state
    // from the GameSessionData.KnownAuras tracker (populated incrementally by
    // SpellHandler.HandleAuraUpdate). Used by the post-CreateObject deferred-flush —
    // the V3_4_3 client drops aura updates for objects it hasn't created yet, so the
    // proxy's pre-Create per-aura forwards are ignored client-side. We re-emit a
    // complete sync AFTER the player CreateObject to restore buff-bar state that would
    // otherwise be wiped by an empty UpdateAll marker.
    //
    // Reading from KnownAuras (not from legacy UNIT_FIELD_AURA cached fields) is
    // required because TC delivers shapeshift / debuff state via SMSG_AURA_UPDATE only,
    // not via the UpdateFields cache — so the cached UpdateFields lookup returned
    // unrelated data (e.g. UNIT_FIELD_BOUNDINGRADIUS read as a spell ID = 1065353216
    // = float 1.0f) and produced garbage AuraInfo entries.
    //
    // Returns an empty UpdateAll sync if the player has no tracked auras yet — safe
    // for fresh / unbuffed characters.
    public AuraUpdate BuildPlayerAuraSync(WowGuid128 playerGuid)
    {
        var sync = new AuraUpdate(playerGuid, true);
        var knownAuras = GetSession().GameState.KnownAuras;
        if (!knownAuras.TryGetValue(playerGuid, out var slotMap))
            return sync;

        foreach (var kvp in slotMap)
            sync.Auras.Add(kvp.Value);

        return sync;
    }

    public AuraDataInfo? ReadAuraSlot(byte i, WowGuid128 guid, Dictionary<int, UpdateField> updates)
    {
        int UNIT_FIELD_AURA = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_AURA);
        int UNIT_FIELD_AURAFLAGS = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_AURAFLAGS);
        int UNIT_FIELD_AURALEVELS = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_AURALEVELS);
        int UNIT_FIELD_AURAAPPLICATIONS = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_AURAAPPLICATIONS);

        if (!updates.ContainsKey(UNIT_FIELD_AURA + i))
            return null;

        uint spellId = updates[UNIT_FIELD_AURA + i].UInt32Value;
        if (spellId == 0)
            return null;

        // Translate SoM-renumbered spell ids (e.g. Diamond Flask 24427 → 363880) so the modern
        // client recognizes the aura and shows the buff icon.
        uint modernSpellId = GameData.GetModernSpellId(spellId);

        AuraDataInfo data = new AuraDataInfo();
        data.CastID = WowGuid128.Create(HighGuidType703.Cast, World.Enums.SpellCastSource.Aura, (uint)GetSession().GameState.CurrentMapId!, modernSpellId, guid.GetCounter());
        data.SpellID = modernSpellId;
        data.SpellXSpellVisualID = GameData.GetSpellVisual(modernSpellId);

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
        {
            int flagsIndex = UNIT_FIELD_AURAFLAGS + i / 4;
            if (updates.ContainsKey(flagsIndex))
            {
                ushort flags = (ushort)((updates[flagsIndex].UInt32Value >> ((i % 4) * 8)) & 0xFF);
                ModernVersion.ConvertAuraFlags(flags, i, out var convertedFlags, out var convertedActiveFlags);
                data.Flags = convertedFlags;
                data.ActiveFlags = convertedActiveFlags;
            }
        }
        else
        {
            int flagsIndex = UNIT_FIELD_AURAFLAGS + i / 8;
            if (updates.ContainsKey(flagsIndex))
            {
                ushort flags = (ushort)((updates[flagsIndex].UInt32Value >> ((i % 8) * 4)) & 0xF);
                ModernVersion.ConvertAuraFlags(flags, i, out var convertedFlags, out var convertedActiveFlags);
                data.Flags = convertedFlags;
                data.ActiveFlags = convertedActiveFlags;
            }
        }

        int levelsIndex = UNIT_FIELD_AURALEVELS + i / 4;
        if (updates.ContainsKey(levelsIndex))
            data.CastLevel = (ushort)((updates[levelsIndex].UInt32Value >> ((i % 4) * 8)) & 0xFF);
        else
            data.CastLevel = 0;

        int stacksIndex = UNIT_FIELD_AURAAPPLICATIONS + i / 4;
        if (updates.ContainsKey(stacksIndex))
            data.Applications = (byte)((updates[stacksIndex].UInt32Value >> ((i % 4) * 8)) & 0xFF);
        else
            data.Applications = 0;

        if (GameData.StackableAuras.Contains(spellId))
            data.Applications++;

        if (GameData.SpellEffectPoints.TryGetValue(spellId, out var basePoints))
            data.Points = basePoints;  // ImmutableArray<float> from GameData (cached, allocation-free reuse)

        return data;
    }

    public byte ReadPvPFlags(Dictionary<int, UpdateField> updates)
    {
        byte flags = 0;

        int UNIT_FIELD_FLAGS = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_FLAGS);
        if (UNIT_FIELD_FLAGS >= 0 && updates.ContainsKey(UNIT_FIELD_FLAGS))
        {
            if (updates[UNIT_FIELD_FLAGS].UInt32Value.HasAnyFlag((uint)UnitFlags.Pvp))
                flags |= (byte)PvPFlags.PvP;
        }

        int PLAYER_FLAGS = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FLAGS);
        if (PLAYER_FLAGS >= 0 && updates.ContainsKey(PLAYER_FLAGS))
        {
            if (updates[PLAYER_FLAGS].UInt32Value.HasAnyFlag((uint)PlayerFlagsLegacy.FreeForAllPvP))
                flags |= (byte)PvPFlags.FFAPvp;
            if (updates[PLAYER_FLAGS].UInt32Value.HasAnyFlag((uint)PlayerFlagsLegacy.Sanctuary))
                flags |= (byte)PvPFlags.Sanctuary;
        }

        return flags;
    }

    public void StoreObjectUpdate(ref WowGuid128 guid, ObjectType objectType, BitArray updateMaskArray, Dictionary<int, UpdateField> updates, AuraUpdate auraUpdate, PowerUpdate? powerUpdate, bool isCreate, ObjectUpdate updateData, BitArray actuallyChangedValuesMaskArray, bool hasCompleteLegacyState)
    {
        StoreObjectUpdateInternal(ref guid, objectType, updateMaskArray, updates, auraUpdate, powerUpdate, isCreate, updateData, hasCompleteLegacyState);
        AfterStoreObjectUpdateHook(guid, objectType, updateMaskArray, updates, auraUpdate, powerUpdate, isCreate, updateData, actuallyChangedValuesMaskArray);
    }

    private static readonly HoldOptions CollisionHeightHold = new(
        Timeout: TimeSpan.FromSeconds(5), OnTimeout: OutboxTimeoutAction.Release);

    /// <summary>
    /// Another player's collision height, for a V3_4_3 client (#338). The client takes
    /// <c>SMSG_MOVE_SET_COLLISION_HEIGHT</c> as a change to a mover it controls and acknowledges it,
    /// so a native server sends that to the player alone and tells the players around with
    /// <c>SMSG_MOVE_UPDATE_COLLISION_HEIGHT</c>. That one carries the unit's movement status, which
    /// the client applies as a movement of the unit, and a 3.3.5a server tells the others nothing.
    /// So the height waits for the next movement the server reports for that player and goes out
    /// with its status (<see cref="SendHeldCollisionHeight"/>).
    /// </summary>
    private sealed record HeldCollisionHeight(float Height, float Scale)
    {
        public static HoldKey Key(WowGuid128 guid) => new(HoldKeyKind.RemoteCollisionHeight, guid.Low, guid.High);

        // A player standing still reports no movement; there is no status to send the height with.
        public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);
    }

    private void HoldRemoteCollisionHeight(WowGuid128 guid, float height, float scale)
    {
        var toClient = GetSession().ToClient;
        var key = HeldCollisionHeight.Key(guid);
        if (toClient.HasPending)
            toClient.Cancel(key);
        toClient.Delay(HeldCollisionHeight.Timeout, new HeldCollisionHeight(height, scale), static _ => { },
            new HoldOptions(Key: key, RunOnTimer: true));
    }

    /// <summary>
    /// Sends the collision height held for <paramref name="mover"/>, with the status of the movement
    /// the server has just reported for it.
    /// </summary>
    private void SendHeldCollisionHeight(WowGuid128 mover, in MovementInfo moveInfo)
    {
        if (!ModernVersion.IsWotLKClassicOrLater || !mover.IsPlayer())
            return;

        var toClient = GetSession().ToClient;
        if (!toClient.HasPending)
            return;

        var key = HeldCollisionHeight.Key(mover);
        if (toClient.Peek<HeldCollisionHeight>(key) is not { } held || !toClient.Claim(key, held))
            return;

        SendPacketToClient(new MoveUpdateCollisionHeight
        {
            MoverGUID = mover,
            MoveInfo = moveInfo,
            Height = held.Height,
            Scale = held.Scale,
        });
    }

    /// <summary>
    /// Whether this block carried a new value for <paramref name="field"/>.
    /// </summary>
    /// <remarks>
    /// Unlike the update mask, the changed-values mask is only as long as the mask words the packet
    /// actually carried — the write-back that fills it skips anything past that length, so a read
    /// past it has to agree rather than throw. TrinityCore, AzerothCore and cMaNGOS all size a
    /// Values block's mask to the whole object (<c>UpdateMask::SetCount(m_valuesCount)</c>), which
    /// is why the indexes below have always been in range; a backend that stopped at the highest
    /// changed word instead would have taken an ArgumentOutOfRangeException out of
    /// <see cref="HandleUpdateObject"/> and lost every block in the packet, not just this one.
    /// A field the mask does not reach cannot have changed in this block.
    /// </remarks>
    private static bool Changed(BitArray changedValuesMask, int field)
        => field >= 0 && field < changedValuesMask.Count && changedValuesMask.Get(field);

    private void AfterStoreObjectUpdateHook(WowGuid128 guid, ObjectType objectType, BitArray updateMaskArray, Dictionary<int, UpdateField> updates, AuraUpdate auraUpdate, PowerUpdate? powerUpdate, bool isCreate, ObjectUpdate updateData, BitArray changedValuesMask)
    {
        // A 4.3.4 server sends the collision height itself (SMSG_MOVE_SET_COLLISION_HEIGHT, and
        // SMSG_MOVE_UPDATE_COLLISION_HEIGHT once the client acks); one made here would come twice.
        if ((objectType == ObjectType.Player || objectType == ObjectType.ActivePlayer) && !IsCataLegacy)
        {
            int UNIT_FIELD_NATIVEDISPLAYID = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_NATIVEDISPLAYID);
            int UNIT_FIELD_MOUNTDISPLAYID = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_MOUNTDISPLAYID);
            int OBJECT_FIELD_SCALE_X = LegacyVersion.GetUpdateField(ObjectField.OBJECT_FIELD_SCALE_X);
            if (UNIT_FIELD_NATIVEDISPLAYID >= 0 && UNIT_FIELD_MOUNTDISPLAYID >= 0 && OBJECT_FIELD_SCALE_X >= 0)
            {
                if (!Changed(changedValuesMask, UNIT_FIELD_NATIVEDISPLAYID) &&
                    !Changed(changedValuesMask, UNIT_FIELD_MOUNTDISPLAYID) &&
                    !Changed(changedValuesMask, OBJECT_FIELD_SCALE_X))
                    return; // No need for an update

                int nativeDisplayId = Session.GameState.GetLegacyFieldValueInt32(guid, UnitField.UNIT_FIELD_DISPLAYID);
                int mountDisplayId = Session.GameState.GetLegacyFieldValueInt32(guid, UnitField.UNIT_FIELD_MOUNTDISPLAYID);
                float rawScaleX = Session.GameState.GetLegacyFieldValueFloat(guid, ObjectField.OBJECT_FIELD_SCALE_X);

                if (rawScaleX == 0.0f)
                    return;

                var regularNativeDisplaySize = GameData.GetUnitCompleteDisplayScale((uint)nativeDisplayId);
                var scale = rawScaleX / regularNativeDisplaySize;

                var ourDisplayInfo = GameData.GetDisplayInfo((uint)nativeDisplayId);
                var ourModel = GameData.GetModelData(ourDisplayInfo.ModelId);

                float calculatedBaseHeight;
                if (mountDisplayId != 0 && LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
                { // in vanilla there were no mount collisions
                    var mountDisplayInfo = GameData.GetDisplayInfo((uint)mountDisplayId);
                    var mountModel = GameData.GetModelData(mountDisplayInfo.ModelId);
                    calculatedBaseHeight = mountModel.MountHeight * mountDisplayInfo.DisplayScale + (ourModel.Height * ourModel.ModelScale * ourDisplayInfo.DisplayScale * 0.5f);
                }
                else
                {
                    calculatedBaseHeight = ourDisplayInfo.DisplayScale * ourModel.Height * ourModel.ModelScale;
                }

                if (calculatedBaseHeight == 0)
                    calculatedBaseHeight = mountDisplayId != 0 ? PlayerHeight.Mounted : PlayerHeight.Normal;

                var heightScale = Math.Max(scale, regularNativeDisplaySize); // you HitBox cannot be smaller than displaySize in legacy clients
                var scaledHeight = heightScale * calculatedBaseHeight;

                var displayScale = regularNativeDisplaySize * scale;

                if (ModernVersion.IsWotLKClassicOrLater && guid != Session.GameState.CurrentPlayerGuid)
                {
                    HoldRemoteCollisionHeight(guid, scaledHeight, displayScale);
                    return;
                }

                var reason = Changed(changedValuesMask, UNIT_FIELD_MOUNTDISPLAYID)
                    ? MoveSetCollisionHeight.UpdateCollisionHeightReason.Mount
                    : MoveSetCollisionHeight.UpdateCollisionHeightReason.Force;

                MoveSetCollisionHeight height = new()
                {
                    MoverGUID = guid,
                    Height = scaledHeight,
                    Scale = displayScale,
                    Reason = reason,
                    MountDisplayID = (uint) mountDisplayId,
                };
                // At login the player's create can itself be deferred for item hotfixes; released
                // ahead of it, this waits on for the player like any packet that needs it.
                GetSession().ToClient.AfterBatch(height, CollisionHeightHold);
            }
        }
    }
    
    // Legacy has no currency packet at all. Honor and arena points live in player fields, and
    // everything else the modern currency tab lists - emblems, battleground marks, Champion's Seals
    // - is an item in the currency-token slots there, so the whole panel has to be synthesised from
    // those two sources. Native does the same conversion through g_ItemToCurrencyStore.
    //
    // The set is republished as a whole rather than as a delta because a currency that drops to
    // zero has to be sent as a zero record: the client keeps the last quantity it was told about,
    // so simply leaving the record out strands a stale total on screen. LastPublishedCurrencies
    // keeps the packet off the wire when nothing actually moved.
    void RefreshCurrencies(Dictionary<int, UpdateField>? freshFields = null)
    {
        var gameState = GetSession().GameState;
        if (ModernVersion.ExpansionVersion <= 1 || gameState.CurrentPlayerGuid.IsEmpty())
            return;

        // A 4.3.4 server sends its currencies itself (HandleSetupCurrency). The list built here,
        // from fields and items that server does not have, comes out empty, and an empty list sent
        // after the server's clears the client's currency tab.
        if (IsCataLegacy)
            return;

        var snapshot = new Dictionary<uint, uint>();

        int honorField = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_HONOR_CURRENCY);
        int arenaField = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_ARENA_CURRENCY);
        if (honorField >= 0)
            snapshot[(uint)Currency.HonorPoints] = ReadPlayerCurrencyField(freshFields, honorField, PlayerField.PLAYER_FIELD_HONOR_CURRENCY);
        if (arenaField >= 0)
            snapshot[(uint)Currency.ArenaPoints] = ReadPlayerCurrencyField(freshFields, arenaField, PlayerField.PLAYER_FIELD_ARENA_CURRENCY);

        if (GameData.CurrencyTypeByItemId.Count != 0)
        {
            foreach (var (itemId, count) in gameState.GetCurrencyTokenCounts())
            {
                if (count != 0 && GameData.CurrencyTypeByItemId.TryGetValue(itemId, out var currency))
                    snapshot[currency.CurrencyId] = count;
            }
        }

        var lastPublished = gameState.LastPublishedCurrencies;
        var published = new Dictionary<uint, uint>(snapshot);
        if (lastPublished != null)
        {
            foreach (uint currencyId in lastPublished.Keys)
                published.TryAdd(currencyId, 0);
        }

        if (!HasCurrencyChanged(lastPublished, published))
            return;

        // SMSG_SETUP_CURRENCY replaces the client's list outright rather than merging into it, so
        // every record goes out on every publish. Sending only the changed ones wiped honor and
        // arena off the panel the moment an emblem arrived.
        SetupCurrency currencies = new SetupCurrency();
        foreach (var (currencyId, quantity) in published)
        {
            // The server's honor is in whole points, the 4.4.2 client's in hundredths.
            uint scale = ModernVersion.CurrenciesInHundredths ? ModernCurrencyScale(currencyId) : 1u;
            var record = new SetupCurrency.Record
            {
                Type = currencyId,
                Quantity = quantity * scale,
            };
            // A zero cap in CurrencyTypes.db2 means uncapped; sending it would show "0" as the
            // ceiling, so the optional field is left out instead.
            if (GameData.CurrencyTypeStore.TryGetValue(currencyId, out var type) && type.MaxQuantity != 0)
                record.MaxQuantity = (int)(type.MaxQuantity * scale);

            currencies.Data.Add(record);
        }

        gameState.LastPublishedCurrencies = published;
        WorldClientLogMessages.CurrencyPublished(_melLog, _sourceFile, _netDirNone, currencies.Data.Count);
        SendPacketToClient(currencies);
    }

    private static bool HasCurrencyChanged(Dictionary<uint, uint>? lastPublished, Dictionary<uint, uint> published)
    {
        if (lastPublished == null || lastPublished.Count != published.Count)
            return true;

        foreach (var (currencyId, quantity) in published)
        {
            if (!lastPublished.TryGetValue(currencyId, out uint previous) || previous != quantity)
                return true;
        }

        return false;
    }

    private uint ReadPlayerCurrencyField(Dictionary<int, UpdateField>? freshFields, int fieldIndex, PlayerField field)
    {
        if (freshFields != null && freshFields.TryGetValue(fieldIndex, out var value))
            return value.UInt32Value;

        return GetSession().GameState.GetLegacyFieldValueUInt32(GetSession().GameState.CurrentPlayerGuid, field);
    }

    // Flags this block did not touch still have to survive an OR: an item that is only being
    // moved sends no ITEM_FIELD_FLAGS, so the last known value comes from the legacy cache.
    private uint GetCurrentItemFlags(WowGuid128 guid, ObjectUpdate updateData, int flagsField)
    {
        if (updateData.ItemData.Flags is uint pending)
            return pending;

        if (flagsField < 0)
            return 0;

        var cached = GetSession().GameState.GetCachedObjectFieldsLegacy(guid);
        return cached != null && cached.TryGetValue(flagsField, out var field) ? field.UInt32Value : 0u;
    }

    private void StoreObjectUpdateInternal(ref WowGuid128 guid, ObjectType objectType, BitArray updateMaskArray, Dictionary<int, UpdateField> updates, AuraUpdate auraUpdate, PowerUpdate? powerUpdate, bool isCreate, ObjectUpdate updateData, bool hasCompleteLegacyState)
    {
        // The create goes out now, with whatever name is known; an unknown one is asked for here
        // and follows as a change (HandleQueryPlayerNameResponse).
        if (isCreate && ModernVersion.PlayerObjectCarriesName && objectType == ObjectType.Player
            && guid != GetSession().GameState.CurrentPlayerGuid
            && GetSession().GameState.GetPlayerName(guid).Length == 0)
        {
            WorldPacket nameQuery = new WorldPacket(Opcode.CMSG_NAME_QUERY);
            nameQuery.WriteGuid(guid.To64());
            SendPacketToServer(nameQuery);
        }

        // Object Fields
        int OBJECT_FIELD_GUID = LegacyVersion.GetUpdateField(ObjectField.OBJECT_FIELD_GUID);
        if (OBJECT_FIELD_GUID >= 0 && updateMaskArray[OBJECT_FIELD_GUID])
        {
            updateData.ObjectData.Guid = GetGuidValue(updates, ObjectField.OBJECT_FIELD_GUID).To128(GetSession().GameState);
        }
        int OBJECT_FIELD_ENTRY = LegacyVersion.GetUpdateField(ObjectField.OBJECT_FIELD_ENTRY);
        if (OBJECT_FIELD_ENTRY >= 0 && updateMaskArray[OBJECT_FIELD_ENTRY])
        {
            updateData.ObjectData.EntryID = updates[OBJECT_FIELD_ENTRY].Int32Value;

            // Pet GUID translation fix: legacy MaNGOS-style backends encode pet_number
            // (a per-character spawn counter) in the Pet GUID's entry slot, while the
            // modern client expects creature_template.entry there. The first time we
            // process a Pet's CreateObject we discover the real entry from
            // OBJECT_FIELD_ENTRY and rewrite the modern GUID. Subsequent legacy→modern
            // conversions hit the registration map and return the corrected GUID.
            // Detection clause is false on TC backends (entry slot already matches),
            // making this a zero-cost no-op there.
            if (objectType == ObjectType.Unit
                && guid.GetHighType() == HighGuidType.Pet
                && updateData.ObjectData.EntryID.HasValue
                && (uint)updateData.ObjectData.EntryID.Value != guid.GetEntry())
            {
                uint realEntry = (uint)updateData.ObjectData.EntryID.Value;
                uint petNumber = guid.GetEntry();
                ulong counter = guid.GetCounter();
                var legacyGuid = new WowGuid64(HighGuidTypeLegacy.Pet, petNumber, (uint)counter);
                var corrected = WowGuid128.Create(HighGuidType703.Pet, 0, realEntry, counter);

                GetSession().GameState.RegisterPet(legacyGuid, corrected, realEntry, petNumber);

                // The spell bar came first and named the pet by its number. Every packet about the
                // pet from here on carries this guid, and each is compared with the current pet.
                if (GetSession().GameState.CurrentPetGuid == guid)
                    GetSession().GameState.CurrentPetGuid = corrected;

                updateData.Guid = corrected;
                updateData.ObjectData.Guid = corrected;
                auraUpdate.UnitGUID = corrected;
                guid = corrected;

                Log.Print(LogType.Trace,
                    $"[PetGuidFix] pet_number={petNumber} realEntry={realEntry} counter={counter} corrected={corrected}");
            }
        }
        int OBJECT_FIELD_SCALE_X = LegacyVersion.GetUpdateField(ObjectField.OBJECT_FIELD_SCALE_X);
        if (OBJECT_FIELD_SCALE_X >= 0 && updateMaskArray[OBJECT_FIELD_SCALE_X])
        {
            updateData.ObjectData.Scale = updates[OBJECT_FIELD_SCALE_X].FloatValue;
        }

        // Item Fields
        if ((objectType == ObjectType.Item) ||
            (objectType == ObjectType.Container))
        {
            int ITEM_FIELD_OWNER = LegacyVersion.GetUpdateField(ItemField.ITEM_FIELD_OWNER);
            if (ITEM_FIELD_OWNER >= 0 && updateMaskArray[ITEM_FIELD_OWNER])
            {
                updateData.ItemData.Owner = GetGuidValue(updates, ItemField.ITEM_FIELD_OWNER).To128(GetSession().GameState);
            }
            int ITEM_FIELD_CONTAINED = LegacyVersion.GetUpdateField(ItemField.ITEM_FIELD_CONTAINED);
            if (ITEM_FIELD_CONTAINED >= 0 && updateMaskArray[ITEM_FIELD_CONTAINED])
            {
                updateData.ItemData.ContainedIn = GetGuidValue(updates, ItemField.ITEM_FIELD_CONTAINED).To128(GetSession().GameState);
            }
            int ITEM_FIELD_CREATOR = LegacyVersion.GetUpdateField(ItemField.ITEM_FIELD_CREATOR);
            if (ITEM_FIELD_CREATOR >= 0 && updateMaskArray[ITEM_FIELD_CREATOR])
            {
                updateData.ItemData.Creator = GetGuidValue(updates, ItemField.ITEM_FIELD_CREATOR).To128(GetSession().GameState);
            }
            int ITEM_FIELD_GIFTCREATOR = LegacyVersion.GetUpdateField(ItemField.ITEM_FIELD_GIFTCREATOR);
            if (ITEM_FIELD_GIFTCREATOR >= 0 && updateMaskArray[ITEM_FIELD_GIFTCREATOR])
            {
                updateData.ItemData.GiftCreator = GetGuidValue(updates, ItemField.ITEM_FIELD_GIFTCREATOR).To128(GetSession().GameState);
            }
            int ITEM_FIELD_STACK_COUNT = LegacyVersion.GetUpdateField(ItemField.ITEM_FIELD_STACK_COUNT);
            if (ITEM_FIELD_STACK_COUNT >= 0 && updateMaskArray[ITEM_FIELD_STACK_COUNT])
            {
                updateData.ItemData.StackCount = updates[ITEM_FIELD_STACK_COUNT].UInt32Value;
            }
            int ITEM_FIELD_DURATION = LegacyVersion.GetUpdateField(ItemField.ITEM_FIELD_DURATION);
            if (ITEM_FIELD_DURATION >= 0 && updateMaskArray[ITEM_FIELD_DURATION])
            {
                updateData.ItemData.Duration = updates[ITEM_FIELD_DURATION].UInt32Value;
            }
            int ITEM_FIELD_SPELL_CHARGES = LegacyVersion.GetUpdateField(ItemField.ITEM_FIELD_SPELL_CHARGES);
            if (ITEM_FIELD_SPELL_CHARGES >= 0)
            {
                for (int i = 0; i < 5; i++)
                {
                    if (updateMaskArray[ITEM_FIELD_SPELL_CHARGES + i])
                    {
                        updateData.ItemData.SpellCharges[i] = updates[ITEM_FIELD_SPELL_CHARGES + i].Int32Value;
                    }
                }
            }
            int ITEM_FIELD_FLAGS = LegacyVersion.GetUpdateField(ItemField.ITEM_FIELD_FLAGS);
            if (ITEM_FIELD_FLAGS >= 0 && updateMaskArray[ITEM_FIELD_FLAGS])
            {
                updateData.ItemData.Flags = updates[ITEM_FIELD_FLAGS].UInt32Value;
            }

            // 3.3.0 moved the letter body onto the item and dropped this field. Before that it
            // is the only key to the server's item_text table, and the modern client has no such
            // field: it asks for a body by item GUID, so QuerySystem needs the pairing. Readable
            // is what makes the client offer the read at all - it is the one flag a 3.4.3 server
            // sets on a letter (TC HandleMailCreateTextItem), and pre-3.3.0 cores set none.
            int ITEM_FIELD_ITEM_TEXT_ID = LegacyVersion.GetUpdateField(ItemField.ITEM_FIELD_ITEM_TEXT_ID);
            if (ITEM_FIELD_ITEM_TEXT_ID >= 0 && updateMaskArray[ITEM_FIELD_ITEM_TEXT_ID])
            {
                uint itemTextId = updates[ITEM_FIELD_ITEM_TEXT_ID].UInt32Value;
                if (itemTextId != 0)
                {
                    GetSession().GameState.ItemTextIds[guid] = itemTextId;
                    updateData.ItemData.Flags = GetCurrentItemFlags(guid, updateData, ITEM_FIELD_FLAGS)
                        | (uint)ItemFieldFlag.Readable;
                }
            }

            if (ModernVersion.ExpansionVersion >= 3)
            {
                int entry = updateData.ObjectData.EntryID
                    ?? (int)GetSession().GameState.GetItemId(guid);
                if (entry != 0 && GameData.Heirlooms.Contains(entry))
                {
                    uint baseFlags = GetCurrentItemFlags(guid, updateData, ITEM_FIELD_FLAGS);
                    updateData.ItemData.Flags = baseFlags | (uint)ItemFieldFlag.Soulbound | (uint)ItemFieldFlag.Child;
                }
            }
            int ITEM_FIELD_ENCHANTMENT = LegacyVersion.GetUpdateField(ItemField.ITEM_FIELD_ENCHANTMENT);
            if (ITEM_FIELD_ENCHANTMENT >= 0)
            {
                int sizePerEntry = 3;

                // A local function, not a delegate: a delegate's closure captured this method's
                // parameters, and captured parameters are hoisted at method entry, so every call -
                // every creature and player block, not just items - allocated it.
                ItemEnchantment? ReadEnchantData(int slot)
                {
                    ItemEnchantment? enchantment = null;
                    int idIndex = ITEM_FIELD_ENCHANTMENT + slot * sizePerEntry;
                    int durationIndex = idIndex + 1;
                    int chargesIndex = durationIndex + 1;
                    if (updateMaskArray[idIndex])
                    {
                        if (enchantment == null)
                            enchantment = new ItemEnchantment();

                        enchantment.ID = updates[idIndex].Int32Value;
                    }
                    if (updateMaskArray[durationIndex])
                    {
                        if (enchantment == null)
                            enchantment = new ItemEnchantment();

                        enchantment.Duration = updates[durationIndex].UInt32Value;
                    }
                    if (updateMaskArray[chargesIndex])
                    {
                        if (enchantment == null)
                            enchantment = new ItemEnchantment();

                        enchantment.Charges = (ushort)updates[chargesIndex].UInt32Value;
                    }
                    return enchantment;
                }

                if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_0_1_6180))
                {
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Perm] = ReadEnchantData(Enums.Vanilla.EnchantmentSlot.Perm);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Temp] = ReadEnchantData(Enums.Vanilla.EnchantmentSlot.Temp);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Prop0] = ReadEnchantData(Enums.Vanilla.EnchantmentSlot.Prop0);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Prop1] = ReadEnchantData(Enums.Vanilla.EnchantmentSlot.Prop1);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Prop2] = ReadEnchantData(Enums.Vanilla.EnchantmentSlot.Prop2);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Prop3] = ReadEnchantData(Enums.Vanilla.EnchantmentSlot.Prop3);
                }
                else if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V3_0_2_9056))
                {
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Perm] = ReadEnchantData(Enums.TBC.EnchantmentSlot.Perm);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Temp] = ReadEnchantData(Enums.TBC.EnchantmentSlot.Temp);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Sock1] = ReadEnchantData(Enums.TBC.EnchantmentSlot.Sock1);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Sock2] = ReadEnchantData(Enums.TBC.EnchantmentSlot.Sock2);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Sock3] = ReadEnchantData(Enums.TBC.EnchantmentSlot.Sock3);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Bonus] = ReadEnchantData(Enums.TBC.EnchantmentSlot.Bonus);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Prop0] = ReadEnchantData(Enums.TBC.EnchantmentSlot.Prop0);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Prop1] = ReadEnchantData(Enums.TBC.EnchantmentSlot.Prop1);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Prop2] = ReadEnchantData(Enums.TBC.EnchantmentSlot.Prop2);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Prop3] = ReadEnchantData(Enums.TBC.EnchantmentSlot.Prop3);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Prop4] = ReadEnchantData(Enums.TBC.EnchantmentSlot.Prop4);

                }
                else if (IsCataLegacy)
                {
                    // Read the WotLK way, a 4.3.4 item's engineering, reforge and transmogrification
                    // landed in the random-property slots and its random properties after them.
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Perm] = ReadEnchantData(Enums.Cata.EnchantmentSlot.Perm);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Temp] = ReadEnchantData(Enums.Cata.EnchantmentSlot.Temp);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Sock1] = ReadEnchantData(Enums.Cata.EnchantmentSlot.Sock1);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Sock2] = ReadEnchantData(Enums.Cata.EnchantmentSlot.Sock2);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Sock3] = ReadEnchantData(Enums.Cata.EnchantmentSlot.Sock3);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Bonus] = ReadEnchantData(Enums.Cata.EnchantmentSlot.Bonus);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Prismatic] = ReadEnchantData(Enums.Cata.EnchantmentSlot.Prismatic);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Use] = ReadEnchantData(Enums.Cata.EnchantmentSlot.Engineering);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Prop0] = ReadEnchantData(Enums.Cata.EnchantmentSlot.Prop0);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Prop1] = ReadEnchantData(Enums.Cata.EnchantmentSlot.Prop1);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Prop2] = ReadEnchantData(Enums.Cata.EnchantmentSlot.Prop2);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Prop3] = ReadEnchantData(Enums.Cata.EnchantmentSlot.Prop3);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Prop4] = ReadEnchantData(Enums.Cata.EnchantmentSlot.Prop4);
                    // The reforge and the transmogrification are no enchantments on the 4.4.2 client
                    // but item modifiers.
                    if (ReadEnchantData(Enums.Cata.EnchantmentSlot.Reforge) is { ID: int reforge })
                        updateData.ItemData.Reforge = (uint)reforge;
                    if (ReadEnchantData(Enums.Cata.EnchantmentSlot.Transmogrify) is { ID: int transmog })
                        updateData.ItemData.TransmogEntry = (uint)transmog;
                }
                else
                {
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Perm] = ReadEnchantData(Enums.WotLK.EnchantmentSlot.Perm);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Temp] = ReadEnchantData(Enums.WotLK.EnchantmentSlot.Temp);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Sock1] = ReadEnchantData(Enums.WotLK.EnchantmentSlot.Sock1);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Sock2] = ReadEnchantData(Enums.WotLK.EnchantmentSlot.Sock2);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Sock3] = ReadEnchantData(Enums.WotLK.EnchantmentSlot.Sock3);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Bonus] = ReadEnchantData(Enums.WotLK.EnchantmentSlot.Bonus);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Prismatic] = ReadEnchantData(Enums.WotLK.EnchantmentSlot.Prismatic);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Prop0] = ReadEnchantData(Enums.WotLK.EnchantmentSlot.Prop0);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Prop1] = ReadEnchantData(Enums.WotLK.EnchantmentSlot.Prop1);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Prop2] = ReadEnchantData(Enums.WotLK.EnchantmentSlot.Prop2);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Prop3] = ReadEnchantData(Enums.WotLK.EnchantmentSlot.Prop3);
                    updateData.ItemData.Enchantment[Enums.Classic.EnchantmentSlot.Prop4] = ReadEnchantData(Enums.WotLK.EnchantmentSlot.Prop4);
                }

                Span<uint?> gems = stackalloc uint?[ItemConst.MaxGemSockets];
                for (int i = 0; i < ItemConst.MaxGemSockets; i++)
                {
                    int slot = Enums.Classic.EnchantmentSlot.Sock1 + i;
                    if (updateData.ItemData.Enchantment[slot] != null && updateData.ItemData.Enchantment[slot]!.ID != null)
                    {
                        uint itemId = GameData.GetGemFromEnchantId((uint)updateData.ItemData.Enchantment[slot]!.ID!);
                        if (itemId != 0 || updateData.ItemData.Enchantment[slot]!.ID == 0)
                        {
                            gems[i] = itemId;
                            updateData.ItemData.HasGemsUpdate = true;
                        }
                    }
                }
                if (updateData.ItemData.HasGemsUpdate)
                    GetSession().GameState.SaveGemsForItem(guid, gems);

                // This update names the guid and slot a parked SMSG_ENCHANTMENTLOG was
                // missing; send the completed modern packet now.
                ResolvePendingEnchantmentLog(guid, updateData.ItemData);
            }
            int ITEM_FIELD_PROPERTY_SEED = LegacyVersion.GetUpdateField(ItemField.ITEM_FIELD_PROPERTY_SEED);
            if (ITEM_FIELD_PROPERTY_SEED >= 0 && updateMaskArray[ITEM_FIELD_PROPERTY_SEED])
            {
                updateData.ItemData.PropertySeed = updates[ITEM_FIELD_PROPERTY_SEED].UInt32Value;
            }
            int ITEM_FIELD_RANDOM_PROPERTIES_ID = LegacyVersion.GetUpdateField(ItemField.ITEM_FIELD_RANDOM_PROPERTIES_ID);
            if (ITEM_FIELD_RANDOM_PROPERTIES_ID >= 0 && updateMaskArray[ITEM_FIELD_RANDOM_PROPERTIES_ID])
            {
                updateData.ItemData.RandomProperty = updates[ITEM_FIELD_RANDOM_PROPERTIES_ID].UInt32Value;
            }
            int ITEM_FIELD_DURABILITY = LegacyVersion.GetUpdateField(ItemField.ITEM_FIELD_DURABILITY);
            if (ITEM_FIELD_DURABILITY >= 0 && updateMaskArray[ITEM_FIELD_DURABILITY])
            {
                updateData.ItemData.Durability = updates[ITEM_FIELD_DURABILITY].UInt32Value;
            }
            int ITEM_FIELD_MAXDURABILITY = LegacyVersion.GetUpdateField(ItemField.ITEM_FIELD_MAXDURABILITY);
            if (ITEM_FIELD_MAXDURABILITY >= 0 && updateMaskArray[ITEM_FIELD_MAXDURABILITY])
            {
                updateData.ItemData.MaxDurability = updates[ITEM_FIELD_MAXDURABILITY].UInt32Value;
            }
            // the character's played time when the item was made: what a refund's two hours are counted from
            int ITEM_FIELD_CREATE_PLAYED_TIME = LegacyVersion.GetUpdateField(ItemField.ITEM_FIELD_CREATE_PLAYED_TIME);
            if (ITEM_FIELD_CREATE_PLAYED_TIME >= 0 && updateMaskArray[ITEM_FIELD_CREATE_PLAYED_TIME])
            {
                updateData.ItemData.CreatePlayedTime = updates[ITEM_FIELD_CREATE_PLAYED_TIME].UInt32Value;
            }
        }

        // Container Fields
        if (objectType == ObjectType.Container)
        {
            int CONTAINER_FIELD_NUM_SLOTS = LegacyVersion.GetUpdateField(ContainerField.CONTAINER_FIELD_NUM_SLOTS);
            if (CONTAINER_FIELD_NUM_SLOTS >= 0 && updateMaskArray[CONTAINER_FIELD_NUM_SLOTS])
            {
                updateData.EnsureContainerData().NumSlots = updates[CONTAINER_FIELD_NUM_SLOTS].UInt32Value;
            }
            int CONTAINER_FIELD_SLOT_1 = LegacyVersion.GetUpdateField(ContainerField.CONTAINER_FIELD_SLOT_1);
            if (CONTAINER_FIELD_SLOT_1 >= 0)
            {
                for (int i = 0; i < 36; i++)
                {
                    if (updateMaskArray[CONTAINER_FIELD_SLOT_1 + i * 2])
                    {
                        updateData.EnsureContainerData().Slots[i] = GetGuidValue(updates, CONTAINER_FIELD_SLOT_1 + i * 2).To128(GetSession().GameState);
                    }
                }
            }
        }

        // Unit Fields
        if ((objectType == ObjectType.Unit) ||
            (objectType == ObjectType.Player) ||
            (objectType == ObjectType.ActivePlayer))
        {
            int UNIT_FIELD_CHARM = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_CHARM);
            if (UNIT_FIELD_CHARM >= 0 && updateMaskArray[UNIT_FIELD_CHARM])
            {
                updateData.UnitData.Charm = GetGuidValue(updates, UnitField.UNIT_FIELD_CHARM).To128(GetSession().GameState);
            }
            int UNIT_FIELD_SUMMON = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_SUMMON);
            if (UNIT_FIELD_SUMMON >= 0 && updateMaskArray[UNIT_FIELD_SUMMON])
            {
                updateData.UnitData.Summon = GetGuidValue(updates, UnitField.UNIT_FIELD_SUMMON).To128(GetSession().GameState);
            }
            int UNIT_FIELD_CRITTER = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_CRITTER);
            if (UNIT_FIELD_CRITTER >= 0 && updateMaskArray[UNIT_FIELD_CRITTER]
                && guid == GetSession().GameState.CurrentPlayerGuid)
            {
                var critter64 = GetGuidValue64(updates, UnitField.UNIT_FIELD_CRITTER);
                updateData.UnitData.Critter = critter64.To128(GetSession().GameState);
                if (!critter64.IsEmpty())
                    GetSession().GameState.SummonedCompanionLegacyGuid = critter64;
                else if (GetSession().GameState.SummonedCompanionCreatureGuid.IsEmpty()
                    && !GetSession().GameState.SummonedBattlePetGuid.IsEmpty())
                {
                    GetSession().GameState.SummonedBattlePetGuid = WowGuid128.Empty;
                    GetSession().GameState.CurrentPlayerStorage?.Settings?.SetLastSummonedPetSpecies(0);
                    HermesProxy.World.Server.CollectionSync.SendSummonedBattlePet(GetSession());
                }
            }
            int UNIT_FIELD_CHARMEDBY = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_CHARMEDBY);
            if (UNIT_FIELD_CHARMEDBY >= 0 && updateMaskArray[UNIT_FIELD_CHARMEDBY])
            {
                updateData.UnitData.CharmedBy = GetGuidValue(updates, UnitField.UNIT_FIELD_CHARMEDBY).To128(GetSession().GameState);
            }
            int UNIT_FIELD_SUMMONEDBY = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_SUMMONEDBY);
            if (UNIT_FIELD_SUMMONEDBY >= 0 && updateMaskArray[UNIT_FIELD_SUMMONEDBY])
            {
                updateData.UnitData.SummonedBy = GetGuidValue(updates, UnitField.UNIT_FIELD_SUMMONEDBY).To128(GetSession().GameState);
            }
            int UNIT_FIELD_CREATEDBY = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_CREATEDBY);
            if (UNIT_FIELD_CREATEDBY >= 0 && updateMaskArray[UNIT_FIELD_CREATEDBY])
            {
                updateData.UnitData.CreatedBy = GetGuidValue(updates, UnitField.UNIT_FIELD_CREATEDBY).To128(GetSession().GameState);
            }
            int UNIT_FIELD_TARGET = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_TARGET);
            if (UNIT_FIELD_TARGET >= 0 && updateMaskArray[UNIT_FIELD_TARGET])
            {
                updateData.UnitData.Target = GetGuidValue(updates, UnitField.UNIT_FIELD_TARGET).To128(GetSession().GameState);
            }
            int UNIT_FIELD_CHANNEL_OBJECT = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_CHANNEL_OBJECT);
            if (UNIT_FIELD_CHANNEL_OBJECT >= 0 && updateMaskArray[UNIT_FIELD_CHANNEL_OBJECT])
            {
                updateData.UnitData.ChannelObject = GetGuidValue(updates, UnitField.UNIT_FIELD_CHANNEL_OBJECT).To128(GetSession().GameState);
            }
            int UNIT_FIELD_HEALTH = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_HEALTH);
            if (UNIT_FIELD_HEALTH >= 0 && updateMaskArray[UNIT_FIELD_HEALTH])
            {
                updateData.UnitData.Health = updates[UNIT_FIELD_HEALTH].Int32Value;
            }
            int UNIT_FIELD_MAXHEALTH = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_MAXHEALTH);
            if (UNIT_FIELD_MAXHEALTH >= 0 && updateMaskArray[UNIT_FIELD_MAXHEALTH])
            {
                updateData.UnitData.MaxHealth = updates[UNIT_FIELD_MAXHEALTH].Int32Value;
            }
            int UNIT_FIELD_LEVEL = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_LEVEL);
            if (UNIT_FIELD_LEVEL >= 0 && updateMaskArray[UNIT_FIELD_LEVEL])
            {
                updateData.UnitData.Level = updates[UNIT_FIELD_LEVEL].Int32Value;
            }
            int UNIT_FIELD_FACTIONTEMPLATE = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_FACTIONTEMPLATE);
            if (UNIT_FIELD_FACTIONTEMPLATE >= 0 && updateMaskArray[UNIT_FIELD_FACTIONTEMPLATE])
            {
                updateData.UnitData.FactionTemplate = updates[UNIT_FIELD_FACTIONTEMPLATE].Int32Value;
            }

            int UNIT_FIELD_BYTES_0 = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_BYTES_0);
            if (UNIT_FIELD_BYTES_0 >= 0 && updateMaskArray[UNIT_FIELD_BYTES_0])
            {
                updateData.UnitData.RaceId = (byte)(updates[UNIT_FIELD_BYTES_0].UInt32Value & 0xFF);
                updateData.UnitData.ClassId = (byte)((updates[UNIT_FIELD_BYTES_0].UInt32Value >> 8) & 0xFF);
                updateData.UnitData.SexId = (byte)((updates[UNIT_FIELD_BYTES_0].UInt32Value >> 16) & 0xFF);
                updateData.UnitData.DisplayPower = (byte)((updates[UNIT_FIELD_BYTES_0].UInt32Value >> 24) & 0xFF);

                if (objectType == ObjectType.Player)
                {
                    GetSession().GameState.UpdatePlayerCache(guid, new PlayerCache
                    {
                        RaceId = (Race)updateData.UnitData.RaceId,
                        ClassId = (Class)updateData.UnitData.ClassId,
                        SexId = (Gender)updateData.UnitData.SexId
                    });
                }

                if (guid.GetHighType() == HighGuidType.Pet && updateData.UnitData.DisplayPower == (uint)PowerType.Focus)
                    GetSession().GameState.HunterPetGuids.Add(guid);

                if (objectType == ObjectType.Unit)
                    GetSession().GameState.StoreCreatureClass(guid, (Class)updateData.UnitData.ClassId);
                else if (!LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
                {
                    // Pre-WotLK carries no arena team on the wire, so fall back to race.
                    // From WotLK on it comes from PLAYER_BYTES_3 byte 3 and guessing here
                    // would overwrite the real value with "everyone is on my team".
                    updateData.EnsurePlayerData().ArenaFaction = (byte)(GameData.IsAllianceRace((Race)updateData.UnitData.RaceId) ? 1 : 0);
                }

                if (ModernVersion.IsWotLKClassicOrLater &&
                    guid == GetSession().GameState.CurrentPlayerGuid)
                {
                    Log.Print(LogType.Debug,
                        $"[V343Trace][PlayerClass] class={(Class)updateData.UnitData.ClassId} race={(Race)updateData.UnitData.RaceId} displayPower={(PowerType)updateData.UnitData.DisplayPower}");
                }
            }

            // A creature's new power type puts another power in its slot 0, and that power's own
            // field need not change with it (a druid's form, a vehicle's power display).
            PowerType creaturePower = CreatureDisplayPower(guid, objectType, updates);
            bool creaturePowerChanged = creaturePower != PowerType.Invalid && UNIT_FIELD_BYTES_0 >= 0 && updateMaskArray[UNIT_FIELD_BYTES_0];
            int UNIT_FIELD_POWER1 = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_POWER1);
            if (UNIT_FIELD_POWER1 >= 0)
            {
                for (int i = 0; i < LegacyVersion.GetPowersCount(); i++)
                {
                    if (updateMaskArray[UNIT_FIELD_POWER1 + i] || (creaturePowerChanged && (PowerType)i == creaturePower))
                    {
                        PowerType power = IsCataLegacy ? LegacyPowerTypeAt(guid, updateData, i) : (PowerType)i;
                        if (power == PowerType.Invalid)
                            continue;

                        // A create leaves out a field that is 0.
                        int value = updates.TryGetValue(UNIT_FIELD_POWER1 + i, out var field) ? field.Int32Value : 0;
                        if (powerUpdate != null &&
                           (guid == GetSession().GameState.CurrentPlayerGuid || guid == GetSession().GameState.CurrentPetGuid))
                        {
                            byte modernPower = (byte)ClassPowerTypes.ToModernPowerType(power);
                            if (!RepeatsForwardedPowerUpdate(guid, modernPower, value))
                                powerUpdate.Powers.Add(new PowerUpdatePower(value, modernPower));
                        }

                        sbyte powerSlot;
                        if (creaturePower != PowerType.Invalid)
                            powerSlot = power == creaturePower ? (sbyte)0 : (sbyte)-1;
                        else if (GetSession().GameState.HunterPetGuids.Contains(guid))
                            powerSlot = ClassPowerTypes.GetPowerSlotForPet(power);
                        else
                        {
                            Class classId;
                            if (updateData.UnitData.ClassId != null)
                                classId = (Class)updateData.UnitData.ClassId;
                            else
                                classId = GetSession().GameState.GetUnitClass(guid.To128(GetSession().GameState));
                            powerSlot = ClassPowerTypes.GetPowerSlotForClass(classId, power);
                        }
                            
                        if (powerSlot >= 0)
                            updateData.UnitData.EnsurePower()[powerSlot] = value;
                    }
                }
            }
            int UNIT_FIELD_MAXPOWER1 = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_MAXPOWER1);
            if (UNIT_FIELD_MAXPOWER1 >= 0)
            {
                for (int i = 0; i < LegacyVersion.GetPowersCount(); i++)
                {
                    if (updateMaskArray[UNIT_FIELD_MAXPOWER1 + i] || (creaturePowerChanged && (PowerType)i == creaturePower))
                    {
                        PowerType power = IsCataLegacy ? LegacyPowerTypeAt(guid, updateData, i) : (PowerType)i;
                        if (power == PowerType.Invalid)
                            continue;

                        int value = updates.TryGetValue(UNIT_FIELD_MAXPOWER1 + i, out var field) ? field.Int32Value : 0;
                        Class classId;
                        if (updateData.UnitData.ClassId != null)
                            classId = (Class)updateData.UnitData.ClassId;
                        else
                            classId = GetSession().GameState.GetUnitClass(guid.To128(GetSession().GameState));

                        sbyte powerSlot;
                        if (creaturePower != PowerType.Invalid)
                            powerSlot = power == creaturePower ? (sbyte)0 : (sbyte)-1;
                        else if (GetSession().GameState.HunterPetGuids.Contains(guid))
                            powerSlot = ClassPowerTypes.GetPowerSlotForPet(power);
                        else
                            powerSlot = ClassPowerTypes.GetPowerSlotForClass(classId, power);

                        if (powerSlot >= 0)
                            updateData.UnitData.EnsureMaxPower()[powerSlot] = value;

                        if (power == PowerType.Energy)
                        {
                            powerSlot = creaturePower != PowerType.Invalid
                                ? ClassPowerTypes.CreatureComboPointsSlot
                                : ClassPowerTypes.GetPowerSlotForClass(classId, PowerType.ComboPoints);
                            if (powerSlot >= 0)
                                updateData.UnitData.EnsureMaxPower()[powerSlot] = 5;
                        }
                    }
                }
            }
            if (ModernVersion.IsWotLKClassicOrLater)
                CopyPowerRegenModifiers(guid, updateData, updateMaskArray, updates);
            int UNIT_VIRTUAL_ITEM_SLOT_DISPLAY = LegacyVersion.GetUpdateField(UnitField.UNIT_VIRTUAL_ITEM_SLOT_DISPLAY);
            if (UNIT_VIRTUAL_ITEM_SLOT_DISPLAY >= 0)
            {
                for (int i = 0; i < 3; i++)
                {
                    if (updateMaskArray[UNIT_VIRTUAL_ITEM_SLOT_DISPLAY + i])
                    {
                        uint itemDisplayId = updates[UNIT_VIRTUAL_ITEM_SLOT_DISPLAY + i].UInt32Value;
                        uint itemId = GameData.GetItemIdWithDisplayId(itemDisplayId);
                        if (itemId != 0)
                        {
                            updateData.UnitData.EnsureVirtualItems()[i] = new VisibleItem((int)itemId, 0, 0);
                        }
                    }
                }
            }
            int UNIT_VIRTUAL_ITEM_SLOT_ID = LegacyVersion.GetUpdateField(UnitField.UNIT_VIRTUAL_ITEM_SLOT_ID);
            if (UNIT_VIRTUAL_ITEM_SLOT_ID >= 0)
            {
                for (int i = 0; i < 3; i++)
                {
                    if (updateMaskArray[UNIT_VIRTUAL_ITEM_SLOT_ID + i])
                    {
                        updateData.UnitData.EnsureVirtualItems()[i] = new VisibleItem(updates[UNIT_VIRTUAL_ITEM_SLOT_ID + i].Int32Value, 0, 0);
                    }
                }
            }
            int UNIT_FIELD_FLAGS = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_FLAGS);
            if (UNIT_FIELD_FLAGS >= 0 && updateMaskArray[UNIT_FIELD_FLAGS])
            {
                if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_0_1_6180))
                {
                    UnitFlagsVanilla vanillaFlags = (UnitFlagsVanilla)updates[UNIT_FIELD_FLAGS].UInt32Value;
                    updateData.UnitData.Flags = (uint)(vanillaFlags.CastFlags<UnitFlagsVanilla, UnitFlags>());

                    if (vanillaFlags.HasAnyFlag(UnitFlagsVanilla.PetRename))
                    {
                        if (updateData.UnitData.PetFlags == null)
                            updateData.UnitData.PetFlags = (byte)PetFlags.CanBeRenamed;
                        else
                            updateData.UnitData.PetFlags = (byte)(updateData.UnitData.PetFlags.Value | (byte)PetFlags.CanBeRenamed);
                    }
                    if (vanillaFlags.HasAnyFlag(UnitFlagsVanilla.PetAbandon))
                    {
                        if (updateData.UnitData.PetFlags == null)
                            updateData.UnitData.PetFlags = (byte)PetFlags.CanBeAbandoned;
                        else
                            updateData.UnitData.PetFlags = (byte)(updateData.UnitData.PetFlags.Value | (byte)PetFlags.CanBeAbandoned);
                    }
                }
                else
                {
                    updateData.UnitData.Flags = updates[UNIT_FIELD_FLAGS].UInt32Value;
                }

                // Here because of this bullshit in cmangos:
                // https://github.com/cmangos/mangos-tbc/blob/fd093b33071b546545cc5973608304bccc5a041b/src/game/Entities/Object.cpp#L544
                if (updateData.UnitData.Flags.GetValueOrDefault().HasAnyFlag((uint)UnitFlags.ServerControlled) && isCreate &&
                    guid == GetSession().GameState.CurrentPlayerGuid && updateData.CreateData.MoveSpline == null)
                    updateData.UnitData.Flags &= ~(uint)UnitFlags.ServerControlled;

                if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V3_0_2_9056) &&
                    updateData.UnitData.PvpFlags == null)
                    updateData.UnitData.PvpFlags = ReadPvPFlags(updates);

                // Issue #73: Kronos signals flight-end ONLY by clearing UNIT_FLAG_TAXI_FLIGHT
                // (0x00100000) in this UPDATE_OBJECT Values delta — it never sends
                // MSG_MOVE_TELEPORT_ACK / MSG_MOVE_TELEPORT / MSG_MOVE_UNROOT at landing. Without
                // reacting to the bit clearing, IsInTaxiFlight stays set and no SMSG_CONTROL_UPDATE
                // is sent, so the client is held in server-controlled flight state until relog.
                // Mirror HandleMoveTeleportAck here. Version-gated to pre-WotLK (vanilla/TBC) legacy
                // backends — WotLK (V3_0_2+) ends flight via the proper MSG_MOVE_TELEPORT_ACK path,
                // so V3_4_3 must not run this hook. Also self-gating: cMaNGOS/TC clear IsInTaxiFlight
                // via MSG_MOVE_TELEPORT_ACK before this update arrives, so the guard is already false.
                if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V3_0_2_9056) &&
                    guid == GetSession().GameState.CurrentPlayerGuid &&
                    GetSession().GameState.IsInTaxiFlight &&
                    !updateData.UnitData.Flags.GetValueOrDefault().HasAnyFlag((uint)UnitFlags.TaxiFlight))
                {
                    ControlUpdate control = new ControlUpdate();
                    control.Guid = guid;
                    control.HasControl = true;
                    SendPacketToClient(control);
                    GetSession().GameState.IsInTaxiFlight = false;
                    GetSession().GameState.IsWaitingForTaxiStart = false;
                }
            }
            int UNIT_FIELD_FLAGS_2 = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_FLAGS_2);
            if (UNIT_FIELD_FLAGS_2 >= 0 && updateMaskArray[UNIT_FIELD_FLAGS_2])
            {
                updateData.UnitData.Flags2 = updates[UNIT_FIELD_FLAGS_2].UInt32Value;
            }
            int UNIT_FIELD_AURASTATE = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_AURASTATE);
            if (UNIT_FIELD_AURASTATE >= 0 && updateMaskArray[UNIT_FIELD_AURASTATE])
            {
                updateData.UnitData.AuraState = updates[UNIT_FIELD_AURASTATE].UInt32Value;
            }
            int UNIT_FIELD_BASEATTACKTIME = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_BASEATTACKTIME);
            if (UNIT_FIELD_BASEATTACKTIME >= 0)
            {
                for (int i = 0; i < 2; i++)
                {
                    if (updateMaskArray[UNIT_FIELD_BASEATTACKTIME + i])
                        updateData.UnitData.EnsureAttackRoundBaseTime()[i] = updates[UNIT_FIELD_BASEATTACKTIME + i].UInt32Value;
                }
            }
            int UNIT_FIELD_RANGEDATTACKTIME = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_RANGEDATTACKTIME);
            if (UNIT_FIELD_RANGEDATTACKTIME >= 0 && updateMaskArray[UNIT_FIELD_RANGEDATTACKTIME])
            {
                updateData.UnitData.RangedAttackRoundBaseTime = updates[UNIT_FIELD_RANGEDATTACKTIME].UInt32Value;
            }
            int UNIT_FIELD_BOUNDINGRADIUS = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_BOUNDINGRADIUS);
            if (UNIT_FIELD_BOUNDINGRADIUS >= 0 && updateMaskArray[UNIT_FIELD_BOUNDINGRADIUS])
            {
                updateData.UnitData.BoundingRadius = updates[UNIT_FIELD_BOUNDINGRADIUS].FloatValue;
            }
            int UNIT_FIELD_COMBATREACH = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_COMBATREACH);
            if (UNIT_FIELD_COMBATREACH >= 0 && updateMaskArray[UNIT_FIELD_COMBATREACH])
            {
                updateData.UnitData.CombatReach = updates[UNIT_FIELD_COMBATREACH].FloatValue;
            }
            int UNIT_FIELD_DISPLAYID = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_DISPLAYID);
            if (UNIT_FIELD_DISPLAYID >= 0 && updateMaskArray[UNIT_FIELD_DISPLAYID])
            {
                updateData.UnitData.DisplayID = updates[UNIT_FIELD_DISPLAYID].Int32Value;

                // in post vanilla versions, the client automatically multiplies the scale
                // the server sends it by the default scale for this display id in the dbc
                // this is not the case in 1.12, so we have to adjust the unit scale here
                if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_0_1_6180))
                    updateData.UnitData.DisplayScale = 1.0f / GameData.GetUnitCompleteDisplayScale((uint)updateData.UnitData.DisplayID);
            }
            int UNIT_FIELD_NATIVEDISPLAYID = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_NATIVEDISPLAYID);
            if (UNIT_FIELD_NATIVEDISPLAYID >= 0 && updateMaskArray[UNIT_FIELD_NATIVEDISPLAYID])
            {
                updateData.UnitData.NativeDisplayID = updates[UNIT_FIELD_NATIVEDISPLAYID].Int32Value;
            }
            int UNIT_FIELD_MOUNTDISPLAYID = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_MOUNTDISPLAYID);
            if (UNIT_FIELD_MOUNTDISPLAYID >= 0 && updateMaskArray[UNIT_FIELD_MOUNTDISPLAYID])
            {
                updateData.UnitData.MountDisplayID = updates[UNIT_FIELD_MOUNTDISPLAYID].Int32Value;
            }
            int UNIT_FIELD_MINDAMAGE = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_MINDAMAGE);
            if (UNIT_FIELD_MINDAMAGE >= 0 && updateMaskArray[UNIT_FIELD_MINDAMAGE])
            {
                updateData.UnitData.MinDamage = updates[UNIT_FIELD_MINDAMAGE].FloatValue;
            }
            int UNIT_FIELD_MAXDAMAGE = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_MAXDAMAGE);
            if (UNIT_FIELD_MAXDAMAGE >= 0 && updateMaskArray[UNIT_FIELD_MAXDAMAGE])
            {
                updateData.UnitData.MaxDamage = updates[UNIT_FIELD_MAXDAMAGE].FloatValue;
            }
            int UNIT_FIELD_MINOFFHANDDAMAGE = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_MINOFFHANDDAMAGE);
            if (UNIT_FIELD_MINOFFHANDDAMAGE >= 0 && updateMaskArray[UNIT_FIELD_MINOFFHANDDAMAGE])
            {
                updateData.UnitData.MinOffHandDamage = updates[UNIT_FIELD_MINOFFHANDDAMAGE].FloatValue;
            }
            int UNIT_FIELD_MAXOFFHANDDAMAGE = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_MAXOFFHANDDAMAGE);
            if (UNIT_FIELD_MAXOFFHANDDAMAGE >= 0 && updateMaskArray[UNIT_FIELD_MAXOFFHANDDAMAGE])
            {
                updateData.UnitData.MaxOffHandDamage = updates[UNIT_FIELD_MAXOFFHANDDAMAGE].FloatValue;
            }
            int UNIT_FIELD_BYTES_1 = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_BYTES_1);
            if (UNIT_FIELD_BYTES_1 >= 0 && updateMaskArray[UNIT_FIELD_BYTES_1])
            {
                updateData.UnitData.StandState = (byte)(updates[UNIT_FIELD_BYTES_1].UInt32Value & 0xFF);

                byte petLoyaltyIndex = (byte)((updates[UNIT_FIELD_BYTES_1].UInt32Value >> 8) & 0xFF);
                if (petLoyaltyIndex != 238)
                    updateData.UnitData.PetLoyaltyIndex = petLoyaltyIndex;

                if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_4_0_8089))
                {
                    updateData.UnitData.VisFlags = (byte)((updates[UNIT_FIELD_BYTES_1].UInt32Value >> 16) & 0xFF);
                    updateData.UnitData.AnimTier = (byte)((updates[UNIT_FIELD_BYTES_1].UInt32Value >> 24) & 0xFF);
                }
                else
                {
                    updateData.UnitData.ShapeshiftForm = (byte)((updates[UNIT_FIELD_BYTES_1].UInt32Value >> 16) & 0xFF);
                    updateData.UnitData.VisFlags = (byte)((updates[UNIT_FIELD_BYTES_1].UInt32Value >> 24) & 0xFF);
                }
            }
            int UNIT_FIELD_PETNUMBER = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_PETNUMBER);
            if (UNIT_FIELD_PETNUMBER >= 0 && updateMaskArray[UNIT_FIELD_PETNUMBER])
            {
                updateData.UnitData.PetNumber = updates[UNIT_FIELD_PETNUMBER].UInt32Value;
            }
            int UNIT_FIELD_PET_NAME_TIMESTAMP = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_PET_NAME_TIMESTAMP);
            if (UNIT_FIELD_PET_NAME_TIMESTAMP >= 0 && updateMaskArray[UNIT_FIELD_PET_NAME_TIMESTAMP])
            {
                updateData.UnitData.PetNameTimestamp = updates[UNIT_FIELD_PET_NAME_TIMESTAMP].UInt32Value;
            }
            int UNIT_FIELD_PETEXPERIENCE = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_PETEXPERIENCE);
            if (UNIT_FIELD_PETEXPERIENCE >= 0 && updateMaskArray[UNIT_FIELD_PETEXPERIENCE])
            {
                updateData.UnitData.PetExperience = updates[UNIT_FIELD_PETEXPERIENCE].UInt32Value;
            }
            int UNIT_FIELD_PETNEXTLEVELEXP = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_PETNEXTLEVELEXP);
            if (UNIT_FIELD_PETNEXTLEVELEXP >= 0 && updateMaskArray[UNIT_FIELD_PETNEXTLEVELEXP])
            {
                updateData.UnitData.PetNextLevelExperience = updates[UNIT_FIELD_PETNEXTLEVELEXP].UInt32Value;
            }
            int UNIT_DYNAMIC_FLAGS = LegacyVersion.GetUpdateField(UnitField.UNIT_DYNAMIC_FLAGS);
            if (UNIT_DYNAMIC_FLAGS >= 0 && updateMaskArray[UNIT_DYNAMIC_FLAGS])
            {
                UnitDynamicFlagsLegacy flags = (UnitDynamicFlagsLegacy)(updates[UNIT_DYNAMIC_FLAGS].UInt32Value);
                if (flags.HasFlag(UnitDynamicFlagsLegacy.Tapped) && flags.HasFlag(UnitDynamicFlagsLegacy.TappedByPlayer))
                    flags &= ~(UnitDynamicFlagsLegacy.Tapped | UnitDynamicFlagsLegacy.TappedByPlayer);
                updateData.ObjectData.DynamicFlags = (uint)flags.CastFlags<UnitDynamicFlagsLegacy, UnitDynamicFlagsModern>();

                if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_0_1_6180))
                {
                    if (updateData.UnitData.Flags2 == null)
                        updateData.UnitData.Flags2 = (uint)UnitFlags2.RegeneratePower;
                    if (flags.HasAnyFlag(UnitDynamicFlagsLegacy.AppearDead))
                        updateData.UnitData.Flags2 |= (uint)UnitFlags2.FeignDeath;
                }
            }
            int UNIT_CHANNEL_SPELL = LegacyVersion.GetUpdateField(UnitField.UNIT_CHANNEL_SPELL);
            if (UNIT_CHANNEL_SPELL >= 0 && updateMaskArray[UNIT_CHANNEL_SPELL])
            {
                int spellId = updates[UNIT_CHANNEL_SPELL].Int32Value;
                updateData.UnitData.ChannelData = new UnitChannel(spellId, (int)GameData.GetSpellVisual((uint)spellId));
            }
            int UNIT_MOD_CAST_SPEED = LegacyVersion.GetUpdateField(UnitField.UNIT_MOD_CAST_SPEED);
            if (UNIT_MOD_CAST_SPEED >= 0 && updateMaskArray[UNIT_MOD_CAST_SPEED])
            {
                updateData.UnitData.ModCastSpeed = updates[UNIT_MOD_CAST_SPEED].FloatValue;
                // A server before 4.x has this one cast-time multiplier, and shortens the global
                // cooldown of spells with it. The 3.4.3 client shortens its own global cooldown with
                // a second one, which TrinityCore 3.4.3 moves together with the cast speed
                // (ApplyCastTimePercentMod); left at 1, the client held a hasted caster to 1.5 s.
                if (!IsCataLegacy && ModernVersion.IsWotLKClassicOrLater)
                    updateData.UnitData.ModCastHaste = updates[UNIT_MOD_CAST_SPEED].FloatValue;
            }
            // 4.3.4's spell haste multiplier; the 4.4.2 client's spell haste percentage comes from it.
            int UNIT_MOD_CAST_HASTE = IsCataLegacy ? LegacyVersion.GetUpdateField(UnitField.UNIT_MOD_CAST_HASTE) : -1;
            if (UNIT_MOD_CAST_HASTE >= 0 && updateMaskArray[UNIT_MOD_CAST_HASTE])
            {
                updateData.UnitData.ModCastHaste = updates[UNIT_MOD_CAST_HASTE].FloatValue;
            }
            int UNIT_CREATED_BY_SPELL = LegacyVersion.GetUpdateField(UnitField.UNIT_CREATED_BY_SPELL);
            if (UNIT_CREATED_BY_SPELL >= 0 && updateMaskArray[UNIT_CREATED_BY_SPELL])
            {
                updateData.UnitData.CreatedBySpell = updates[UNIT_CREATED_BY_SPELL].Int32Value;

                if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_0_1_6180) &&
                    isCreate && updateData.UnitData.CreatedBy != null && updateData.UnitData.CreatedBy.Value == GetSession().GameState.CurrentPlayerGuid)
                {
                    int totemSlot = GameData.GetTotemSlotForSpell((uint)updateData.UnitData.CreatedBySpell);
                    if (totemSlot >= 0)
                    {
                        TotemCreated totem = new();
                        totem.Slot = (byte)totemSlot;
                        totem.Totem = guid;
                        totem.Duration = 120000;
                        totem.SpellId = (uint)updateData.UnitData.CreatedBySpell;
                        totem.CannotDismiss = true;
                        SendPacketToClient(totem);
                    }
                }
            }
            int UNIT_NPC_FLAGS = LegacyVersion.GetUpdateField(UnitField.UNIT_NPC_FLAGS);
            if (UNIT_NPC_FLAGS >= 0 && updateMaskArray[UNIT_NPC_FLAGS])
            {
                if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_0_1_6180))
                {
                    NPCFlagsVanilla vanillaFlags = (NPCFlagsVanilla)updates[UNIT_NPC_FLAGS].UInt32Value;
                    updateData.UnitData.EnsureNpcFlags()[0] = (uint)(vanillaFlags.CastFlags<NPCFlagsVanilla, NPCFlags>());
                }
                else
                {
                    uint npcFlags = updates[UNIT_NPC_FLAGS].UInt32Value;
                    // TrinityCore 4.3.4 UNIT_NPC_FLAG_REFORGER. The 4.4.2 client reads the bit as another
                    // flag and opens the forge only when told to, after a gossip hello (NpcSystem).
                    if (IsCataLegacy && (npcFlags & CataNpcFlagReforger) != 0)
                    {
                        npcFlags = (npcFlags & ~CataNpcFlagReforger) | (uint)NPCFlags.Gossip;
                        GetSession().GameState.GossipInteractions[guid] = PlayerInteractionType.ForgeMaster;
                    }
                    // The transmogrifier's bit means the same to both, but the 4.4.2 client opens its
                    // wardrobe the same way, from a gossip hello answered with the window.
                    else if (IsCataLegacy && (npcFlags & CataNpcFlagTransmogrifier) != 0)
                    {
                        npcFlags |= (uint)NPCFlags.Gossip;
                        GetSession().GameState.GossipInteractions[guid] = PlayerInteractionType.Transmogrifier;
                    }
                    updateData.UnitData.EnsureNpcFlags()[0] = npcFlags;
                }
            }
            int UNIT_NPC_EMOTESTATE = LegacyVersion.GetUpdateField(UnitField.UNIT_NPC_EMOTESTATE);
            if (UNIT_NPC_EMOTESTATE >= 0 && updateMaskArray[UNIT_NPC_EMOTESTATE])
            {
                updateData.UnitData.EmoteState = updates[UNIT_NPC_EMOTESTATE].Int32Value;
            }
            int UNIT_TRAINING_POINTS = LegacyVersion.GetUpdateField(UnitField.UNIT_TRAINING_POINTS);
            if (UNIT_TRAINING_POINTS >= 0 && updateMaskArray[UNIT_TRAINING_POINTS])
            {
                updateData.UnitData.TrainingPointsUsed = (ushort)(updates[UNIT_TRAINING_POINTS].UInt32Value & 0xFFFF);
                updateData.UnitData.TrainingPointsTotal = (ushort)((updates[UNIT_TRAINING_POINTS].UInt32Value >> 16) & 0xFFFF);
            }
            int UNIT_FIELD_STAT0 = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_STAT0);
            if (UNIT_FIELD_STAT0 >= 0)
            {
                for (int i = 0; i < 5; i++)
                {
                    if (updateMaskArray[UNIT_FIELD_STAT0 + i])
                        updateData.UnitData.EnsureStats()[i] = updates[UNIT_FIELD_STAT0 + i].Int32Value;
                }
            }
            int UNIT_FIELD_POSSTAT0 = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_POSSTAT0);
            if (UNIT_FIELD_POSSTAT0 >= 0)
            {
                for (int i = 0; i < 5; i++)
                {
                    if (updateMaskArray[UNIT_FIELD_POSSTAT0 + i])
                        updateData.UnitData.EnsureStatPosBuff()[i] = updates[UNIT_FIELD_POSSTAT0 + i].Int32Value;
                }
            }
            int UNIT_FIELD_NEGSTAT0 = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_NEGSTAT0);
            if (UNIT_FIELD_NEGSTAT0 >= 0)
            {
                for (int i = 0; i < 5; i++)
                {
                    if (updateMaskArray[UNIT_FIELD_NEGSTAT0 + i])
                        updateData.UnitData.EnsureStatNegBuff()[i] = updates[UNIT_FIELD_NEGSTAT0 + i].Int32Value;
                }
            }
            // V3_3_5a (cMangos / TrinityCore wotlk_classic) emits the resistance arrays
            // as per-element enums (UNIT_FIELD_RESISTANCES_ARMOR/_HOLY/_FIRE/...) instead
            // of the parent UNIT_FIELD_RESISTANCES used by V1_12 / V1_14 / V2_x / V3_4_3.
            // Wire offsets are contiguous and identical, so slot 0 of the array sits at
            // _ARMOR. Without this fallback Armor (Resistances[0]) and the BuffMods
            // arrays stay zero on the V3_4_3 client — visible in the character panel as
            // Armor=0 and a broken Stamina-tooltip Health-bonus calculation.
            int UNIT_FIELD_RESISTANCES = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_RESISTANCES);
            if (UNIT_FIELD_RESISTANCES < 0)
                UNIT_FIELD_RESISTANCES = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_RESISTANCES_ARMOR);
            if (UNIT_FIELD_RESISTANCES >= 0)
            {
                for (int i = 0; i < 7; i++)
                {
                    if (updateMaskArray[UNIT_FIELD_RESISTANCES + i])
                        updateData.UnitData.EnsureResistances()[i] = updates[UNIT_FIELD_RESISTANCES + i].Int32Value;
                }
            }
            int UNIT_FIELD_RESISTANCEBUFFMODSPOSITIVE = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_RESISTANCEBUFFMODSPOSITIVE);
            if (UNIT_FIELD_RESISTANCEBUFFMODSPOSITIVE < 0)
                UNIT_FIELD_RESISTANCEBUFFMODSPOSITIVE = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_RESISTANCEBUFFMODSPOSITIVE_ARMOR);
            if (UNIT_FIELD_RESISTANCEBUFFMODSPOSITIVE >= 0)
            {
                for (int i = 0; i < 7; i++)
                {
                    if (updateMaskArray[UNIT_FIELD_RESISTANCEBUFFMODSPOSITIVE + i])
                        updateData.UnitData.EnsureResistanceBuffModsPositive()[i] = updates[UNIT_FIELD_RESISTANCEBUFFMODSPOSITIVE + i].Int32Value;
                }
            }
            int UNIT_FIELD_RESISTANCEBUFFMODSNEGATIVE = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_RESISTANCEBUFFMODSNEGATIVE);
            if (UNIT_FIELD_RESISTANCEBUFFMODSNEGATIVE < 0)
                UNIT_FIELD_RESISTANCEBUFFMODSNEGATIVE = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_RESISTANCEBUFFMODSNEGATIVE_ARMOR);
            if (UNIT_FIELD_RESISTANCEBUFFMODSNEGATIVE >= 0)
            {
                for (int i = 0; i < 7; i++)
                {
                    if (updateMaskArray[UNIT_FIELD_RESISTANCEBUFFMODSNEGATIVE + i])
                        updateData.UnitData.EnsureResistanceBuffModsNegative()[i] = updates[UNIT_FIELD_RESISTANCEBUFFMODSNEGATIVE + i].Int32Value;
                }
            }
            int UNIT_FIELD_BASE_MANA = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_BASE_MANA);
            if (UNIT_FIELD_BASE_MANA >= 0 && updateMaskArray[UNIT_FIELD_BASE_MANA])
            {
                updateData.UnitData.BaseMana = updates[UNIT_FIELD_BASE_MANA].Int32Value;
            }
            int UNIT_FIELD_BASE_HEALTH = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_BASE_HEALTH);
            if (UNIT_FIELD_BASE_HEALTH >= 0 && updateMaskArray[UNIT_FIELD_BASE_HEALTH])
            {
                updateData.UnitData.BaseHealth = updates[UNIT_FIELD_BASE_HEALTH].Int32Value;
            }
            int UNIT_FIELD_BYTES_2 = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_BYTES_2);
            if (UNIT_FIELD_BYTES_2 >= 0 && updateMaskArray[UNIT_FIELD_BYTES_2])
            {
                updateData.UnitData.SheatheState = (byte)(updates[UNIT_FIELD_BYTES_2].UInt32Value & 0xFF);

                if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
                    updateData.UnitData.PvpFlags = (byte)((updates[UNIT_FIELD_BYTES_2].UInt32Value >> 8) & 0xFF);

                if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
                    updateData.UnitData.PetFlags = (byte)((updates[UNIT_FIELD_BYTES_2].UInt32Value >> 16) & 0xFF);

                if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_4_0_8089))
                    updateData.UnitData.ShapeshiftForm = (byte)((updates[UNIT_FIELD_BYTES_2].UInt32Value >> 24) & 0xFF);
            }
            int UNIT_FIELD_ATTACK_POWER = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_ATTACK_POWER);
            if (UNIT_FIELD_ATTACK_POWER >= 0 && updateMaskArray[UNIT_FIELD_ATTACK_POWER])
            {
                updateData.UnitData.AttackPower = updates[UNIT_FIELD_ATTACK_POWER].Int32Value;
            }
            int UNIT_FIELD_ATTACK_POWER_MODS = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_ATTACK_POWER_MODS);
            if (UNIT_FIELD_ATTACK_POWER_MODS >= 0 && updateMaskArray[UNIT_FIELD_ATTACK_POWER_MODS])
            {
                // Packed two int16: low word = POSITIVE mod, high word = NEGATIVE mod
                // (mangos/TC SetInt16Value idx0=pos, idx1=neg). Modern total = AttackPower +
                // ModPos + ModNeg, so Neg is stored SIGNED (negative). Was swapped (low→Neg,
                // high→Pos) AND zero-extended (lost sign) → flat +AP items never showed green.
                int apMods = updates[UNIT_FIELD_ATTACK_POWER_MODS].Int32Value;
                updateData.UnitData.AttackPowerModPos = (short)apMods;
                updateData.UnitData.AttackPowerModNeg = (short)(apMods >> 16);
            }
            int UNIT_FIELD_RANGED_ATTACK_POWER = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_RANGED_ATTACK_POWER);
            if (UNIT_FIELD_RANGED_ATTACK_POWER >= 0 && updateMaskArray[UNIT_FIELD_RANGED_ATTACK_POWER])
            {
                updateData.UnitData.RangedAttackPower = updates[UNIT_FIELD_RANGED_ATTACK_POWER].Int32Value;
            }
            int UNIT_FIELD_RANGED_ATTACK_POWER_MODS = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_RANGED_ATTACK_POWER_MODS);
            if (UNIT_FIELD_RANGED_ATTACK_POWER_MODS >= 0 && updateMaskArray[UNIT_FIELD_RANGED_ATTACK_POWER_MODS])
            {
                // Same packing as melee: low word = POSITIVE, high word = NEGATIVE (signed).
                int rapMods = updates[UNIT_FIELD_RANGED_ATTACK_POWER_MODS].Int32Value;
                updateData.UnitData.RangedAttackPowerModPos = (short)rapMods;
                updateData.UnitData.RangedAttackPowerModNeg = (short)(rapMods >> 16);
            }
            if (IsCataLegacy)
            {
                // 4.3.4 has a field each for what buffs add and debuffs take, the latter as a
                // positive amount (TrinityCore 4.3.4 UpdateAttackPowerAndDamage). The 4.4.2 client
                // adds both mods to the base, so that one goes in negative.
                int AP_MOD_POS = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_ATTACK_POWER_MOD_POS);
                if (AP_MOD_POS >= 0 && updateMaskArray[AP_MOD_POS])
                    updateData.UnitData.AttackPowerModPos = updates[AP_MOD_POS].Int32Value;
                int AP_MOD_NEG = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_ATTACK_POWER_MOD_NEG);
                if (AP_MOD_NEG >= 0 && updateMaskArray[AP_MOD_NEG])
                    updateData.UnitData.AttackPowerModNeg = -updates[AP_MOD_NEG].Int32Value;
                int AP_MULTIPLIER = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_ATTACK_POWER_MULTIPLIER);
                if (AP_MULTIPLIER >= 0 && updateMaskArray[AP_MULTIPLIER])
                    updateData.UnitData.AttackPowerMultiplier = updates[AP_MULTIPLIER].FloatValue;
                int RAP_MOD_POS = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_RANGED_ATTACK_POWER_MOD_POS);
                if (RAP_MOD_POS >= 0 && updateMaskArray[RAP_MOD_POS])
                    updateData.UnitData.RangedAttackPowerModPos = updates[RAP_MOD_POS].Int32Value;
                int RAP_MOD_NEG = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_RANGED_ATTACK_POWER_MOD_NEG);
                if (RAP_MOD_NEG >= 0 && updateMaskArray[RAP_MOD_NEG])
                    updateData.UnitData.RangedAttackPowerModNeg = -updates[RAP_MOD_NEG].Int32Value;
            }
            int UNIT_FIELD_RANGED_ATTACK_POWER_MULTIPLIER = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_RANGED_ATTACK_POWER_MULTIPLIER);
            if (UNIT_FIELD_RANGED_ATTACK_POWER_MULTIPLIER >= 0 && updateMaskArray[UNIT_FIELD_RANGED_ATTACK_POWER_MULTIPLIER])
            {
                updateData.UnitData.RangedAttackPowerMultiplier = updates[UNIT_FIELD_RANGED_ATTACK_POWER_MULTIPLIER].FloatValue;
            }
            int UNIT_FIELD_MINRANGEDDAMAGE = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_MINRANGEDDAMAGE);
            if (UNIT_FIELD_MINRANGEDDAMAGE >= 0 && updateMaskArray[UNIT_FIELD_MINRANGEDDAMAGE])
            {
                updateData.UnitData.MinRangedDamage = updates[UNIT_FIELD_MINRANGEDDAMAGE].FloatValue;
            }
            int UNIT_FIELD_MAXRANGEDDAMAGE = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_MAXRANGEDDAMAGE);
            if (UNIT_FIELD_MAXRANGEDDAMAGE >= 0 && updateMaskArray[UNIT_FIELD_MAXRANGEDDAMAGE])
            {
                updateData.UnitData.MaxRangedDamage = updates[UNIT_FIELD_MAXRANGEDDAMAGE].FloatValue;
            }
            int UNIT_FIELD_POWER_COST_MODIFIER = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_POWER_COST_MODIFIER);
            if (UNIT_FIELD_POWER_COST_MODIFIER >= 0)
            {
                for (int i = 0; i < 7; i++)
                {
                    if (updateMaskArray[UNIT_FIELD_POWER_COST_MODIFIER + i])
                        updateData.UnitData.EnsurePowerCostModifier()[i] = updates[UNIT_FIELD_POWER_COST_MODIFIER + i].Int32Value;
                }
            }
            int UNIT_FIELD_POWER_COST_MULTIPLIER = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_POWER_COST_MULTIPLIER);
            if (UNIT_FIELD_POWER_COST_MULTIPLIER >= 0)
            {
                for (int i = 0; i < 7; i++)
                {
                    if (updateMaskArray[UNIT_FIELD_POWER_COST_MULTIPLIER + i])
                        updateData.UnitData.EnsurePowerCostMultiplier()[i] = updates[UNIT_FIELD_POWER_COST_MULTIPLIER + i].FloatValue;
                }
            }
            int UNIT_FIELD_MAXHEALTHMODIFIER = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_MAXHEALTHMODIFIER);
            if (UNIT_FIELD_MAXHEALTHMODIFIER >= 0 && updateMaskArray[UNIT_FIELD_MAXHEALTHMODIFIER])
            {
                updateData.UnitData.MaxHealthModifier = updates[UNIT_FIELD_MAXHEALTHMODIFIER].FloatValue;
            }
            int UNIT_FIELD_AURA = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_AURA);
            int UNIT_FIELD_AURAFLAGS = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_AURAFLAGS);
            int UNIT_FIELD_AURALEVELS = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_AURALEVELS);
            int UNIT_FIELD_AURAAPPLICATIONS = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_AURAAPPLICATIONS);
            if (UNIT_FIELD_AURA > 0 && UNIT_FIELD_AURAFLAGS > 0 && UNIT_FIELD_AURALEVELS > 0 && UNIT_FIELD_AURAAPPLICATIONS > 0)
            {
                int aurasCount = LegacyVersion.GetAuraSlotsCount();
                for (byte i = 0; i < aurasCount; i++)
                {
                    if (updateMaskArray[UNIT_FIELD_AURA + i] ||
                        updateMaskArray[UNIT_FIELD_AURALEVELS + i / 4] ||
                        updateMaskArray[UNIT_FIELD_AURAAPPLICATIONS + i / 4])
                    {
                        AuraInfo aura = new AuraInfo();
                        aura.Slot = i;
                        aura.AuraData = ReadAuraSlot(i, guid, updates)!;
                        if (aura.AuraData != null)
                        {
                            AuraDurationRefresh.Apply(aura.AuraData, guid, i, GetSession().GameState);
                            aura.AuraData.CastUnit = GetSession().GameState.GetAuraCaster(guid, i, aura.AuraData.SpellID);
                        }
                        else if (updateMaskArray[UNIT_FIELD_AURA + i])
                        {
                            GetSession().GameState.ClearAuraDuration(guid, i);
                            GetSession().GameState.ClearAuraCaster(guid, i);
                        }
                        if (aura.AuraData != null || updateMaskArray[UNIT_FIELD_AURA + i])
                            auraUpdate.Auras.Add(aura);
                    }
                }
            }
        }

        // Player Fields
        if ((objectType == ObjectType.Player) ||
            (objectType == ObjectType.ActivePlayer))
        {
            int PLAYER_DUEL_ARBITER = LegacyVersion.GetUpdateField(PlayerField.PLAYER_DUEL_ARBITER);
            if (PLAYER_DUEL_ARBITER >= 0 && updateMaskArray[PLAYER_DUEL_ARBITER])
            {
                updateData.EnsurePlayerData().DuelArbiter = GetGuidValue(updates, PlayerField.PLAYER_DUEL_ARBITER).To128(GetSession().GameState);
            }
            int PLAYER_FLAGS = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FLAGS);
            if (PLAYER_FLAGS >= 0 && updateMaskArray[PLAYER_FLAGS])
            {
                PlayerFlagsLegacy legacyFlags = (PlayerFlagsLegacy)updates[PLAYER_FLAGS].UInt32Value;
                var flags = legacyFlags.CastFlags<PlayerFlagsLegacy, PlayerFlags>();
                if (updateData.Guid == GetSession().GameState.CurrentPlayerGuid)
                    GetSession().GameState.CurrentPlayerStorage.Settings.PatchFlags(ref flags); // Some patches like auto guild inv decline
                updateData.EnsurePlayerData().PlayerFlags = (uint) flags;

                if (updateData.EnsurePlayerData().PlayerFlagsEx == null)
                    updateData.EnsurePlayerData().PlayerFlagsEx = 0;
                if (legacyFlags.HasAnyFlag(PlayerFlagsLegacy.HideHelm))
                    updateData.EnsurePlayerData().PlayerFlagsEx |= (uint)PlayerFlagsEx.HideHelm;
                if (legacyFlags.HasAnyFlag(PlayerFlagsLegacy.HideCloak))
                    updateData.EnsurePlayerData().PlayerFlagsEx |= (uint)PlayerFlagsEx.HideCloak;

                if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V3_0_2_9056) &&
                    updateData.UnitData.PvpFlags == null)
                    updateData.UnitData.PvpFlags = ReadPvPFlags(updates);
            }
            else if (updateData.Guid == GetSession().GameState.CurrentPlayerGuid && (GetSession().GameState.CurrentPlayerStorage.Settings?.NeedToForcePatchFlags ?? false))
            { // If we did not patch the PlayerFlags the first time, we need to force include the field
                PlayerFlags flags = GetSession().GameState.CurrentPlayerStorage.Settings.CreateNewFlags();
                updateData.EnsurePlayerData().PlayerFlags = (uint) flags;
            }

            if (updateData.Guid == GetSession().GameState.CurrentPlayerGuid)
                HermesProxy.World.Server.CollectionSync.StampSummonedBattlePet(updateData, GetSession().GameState);

            bool guildSent = false;
            int PLAYER_GUILDID = LegacyVersion.GetUpdateField(PlayerField.PLAYER_GUILDID);
            if (PLAYER_GUILDID >= 0 && updateMaskArray[PLAYER_GUILDID])
            {
                GetSession().GameState.StorePlayerGuildId(guid, updates[PLAYER_GUILDID].UInt32Value);
                updateData.UnitData.GuildGUID = WowGuid128.CreateGuildOrEmpty(updates[PLAYER_GUILDID].UInt32Value);
                guildSent = true;
            }
            // 4.3.4 has no PLAYER_GUILDID. A player's guild is the object's DATA field, a whole
            // guild GUID whose low half is the guild id (TrinityCore 4.3.4 Player::SetInGuild),
            // and the guild's level is a field of its own.
            if (IsCataLegacy)
            {
                int OBJECT_FIELD_DATA = LegacyVersion.GetUpdateField(ObjectField.OBJECT_FIELD_DATA);
                if (OBJECT_FIELD_DATA >= 0 && updateMaskArray[OBJECT_FIELD_DATA])
                {
                    uint guildId = updates[OBJECT_FIELD_DATA].UInt32Value;
                    GetSession().GameState.StorePlayerGuildId(guid, guildId);
                    updateData.UnitData.GuildGUID = WowGuid128.CreateGuildOrEmpty(guildId);
                    guildSent = true;
                }
                int PLAYER_GUILDLEVEL = LegacyVersion.GetUpdateField(PlayerField.PLAYER_GUILDLEVEL);
                if (PLAYER_GUILDLEVEL >= 0 && updateMaskArray[PLAYER_GUILDLEVEL])
                    updateData.EnsurePlayerData().GuildLevel = updates[PLAYER_GUILDLEVEL].Int32Value;
            }
            // Joining, leaving or a guild being disbanded reaches the player's guild club here.
            if (guildSent && guid == GetSession().GameState.CurrentPlayerGuid)
                GetSession().GameState.GuildClub.Sync();
            int PLAYER_GUILDRANK = LegacyVersion.GetUpdateField(PlayerField.PLAYER_GUILDRANK);
            if (PLAYER_GUILDRANK >= 0 && updateMaskArray[PLAYER_GUILDRANK])
            {
                // the older servers have no guild levels; 4.3.4 sends the real one above
                if (!IsCataLegacy)
                    updateData.EnsurePlayerData().GuildLevel = 25;
                updateData.EnsurePlayerData().GuildRankID = updates[PLAYER_GUILDRANK].UInt32Value;
                if (guid == GetSession().GameState.CurrentPlayerGuid)
                    GetSession().GameState.GuildClub.OwnRankReceived((int)updates[PLAYER_GUILDRANK].UInt32Value);
            }
            int PLAYER_GUILD_TIMESTAMP = LegacyVersion.GetUpdateField(PlayerField.PLAYER_GUILD_TIMESTAMP);
            if (PLAYER_GUILD_TIMESTAMP >= 0 && updateMaskArray[PLAYER_GUILD_TIMESTAMP])
            {
                updateData.EnsurePlayerData().GuildTimeStamp = updates[PLAYER_GUILD_TIMESTAMP].Int32Value;
            }
            int PLAYER_QUEST_LOG_1_1 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_QUEST_LOG_1_1);
            if (PLAYER_QUEST_LOG_1_1 >= 0)
            {
                // The [QuestLogReadLoop] summary trace was removed here along with the
                // per-slot [QuestLogRead] in ReadQuestLogEntry. Its StringBuilder was
                // allocated on every player values-update and appended an interpolated
                // string per populated slot, with no level check anywhere -- 1,248 builders
                // and 13,318 strings in a four-minute session, all of it discarded when
                // Trace was off.
                int questsCount = LegacyVersion.GetQuestLogSize();
                bool isActivePlayer = guid == GetSession().GameState.CurrentPlayerGuid;
                for (int i = 0; i < questsCount; i++)
                {
                    // Only a slot the update carries materialises the array. Storing null into a
                    // fresh one changed nothing a reader can see, but it allocated the whole log
                    // for every player update in view, quest fields or not.
                    QuestLog? entry = ReadQuestLogEntry(i, updateMaskArray, updates, isActivePlayer);
                    if (entry != null)
                        updateData.EnsurePlayerData().EnsureQuestLog()[i] = entry;
                }
            }
            int PLAYER_CHOSEN_TITLE = LegacyVersion.GetUpdateField(PlayerField.PLAYER_CHOSEN_TITLE);
            if (PLAYER_CHOSEN_TITLE >= 0 && updateMaskArray[PLAYER_CHOSEN_TITLE])
            {
                updateData.EnsurePlayerData().ChosenTitle = updates[PLAYER_CHOSEN_TITLE].Int32Value;
            }
            int PLAYER_VISIBLE_ITEM_1_0 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_VISIBLE_ITEM_1_0);
            if (PLAYER_VISIBLE_ITEM_1_0 >= 0) // vanilla and tbc
            {
                int offset = LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180) ? 16 : 12;
                for (int i = 0; i < 19; i++)
                {
                    int itemIdIndex = PLAYER_VISIBLE_ITEM_1_0 + i * offset;
                    int permEnchantIndex = PLAYER_VISIBLE_ITEM_1_0 + 1 + i * offset;
                    int tempEnchantIndex = PLAYER_VISIBLE_ITEM_1_0 + 2 + i * offset;
                    if (updateMaskArray[itemIdIndex] || updateMaskArray[permEnchantIndex] || updateMaskArray[tempEnchantIndex])
                    {
                        int itemId = updates.ContainsKey(itemIdIndex) ? updates[itemIdIndex].Int32Value : 0;
                        // Temporary enchants (shaman imbues, poisons) take visual priority over permanent
                        ushort itemVisual = 0;
                        if (updates.ContainsKey(tempEnchantIndex))
                            itemVisual = (ushort)GameData.GetItemEnchantVisual(updates[tempEnchantIndex].UInt32Value);
                        if (itemVisual == 0 && updates.ContainsKey(permEnchantIndex))
                            itemVisual = (ushort)GameData.GetItemEnchantVisual(updates[permEnchantIndex].UInt32Value);
                        updateData.EnsurePlayerData().EnsureVisibleItems()[i] = new VisibleItem(itemId, 0, itemVisual);
                    }
                }
            }
            int PLAYER_VISIBLE_ITEM_1_ENTRYID = LegacyVersion.GetUpdateField(PlayerField.PLAYER_VISIBLE_ITEM_1_ENTRYID);
            if (PLAYER_VISIBLE_ITEM_1_ENTRYID >= 0) // wotlk
            {
                int offset = 2;
                for (int i = 0; i < 19; i++)
                {
                    int itemIdIndex = PLAYER_VISIBLE_ITEM_1_ENTRYID + i * offset;
                    int enchantIndex = itemIdIndex + 1;
                    if (updateMaskArray[itemIdIndex] || updateMaskArray[enchantIndex])
                    {
                        int itemId = updates.ContainsKey(itemIdIndex) ? updates[itemIdIndex].Int32Value : 0;
                        // Both enchants share the field. Read whole, a shaman imbue or a poison named no
                        // enchant and the weapon showed nothing.
                        ushort itemVisual = updates.TryGetValue(enchantIndex, out UpdateField enchantField)
                            ? (ushort)GameData.GetVisibleItemEnchantVisual(enchantField.UInt32Value)
                            : (ushort)0;
                        updateData.EnsurePlayerData().EnsureVisibleItems()[i] = new VisibleItem(itemId, 0, itemVisual);
                    }
                }
            }
            int PLAYER_FIELD_INV_SLOT_HEAD = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_INV_SLOT_HEAD);
            if (PLAYER_FIELD_INV_SLOT_HEAD >= 0)
            {
                bool tracePlayer = ModernVersion.IsWotLKClassicOrLater &&
                                   guid == GetSession().GameState.CurrentPlayerGuid;
                for (int i = 0; i < 23; i++)
                {
                    if (updateMaskArray[PLAYER_FIELD_INV_SLOT_HEAD + i * 2])
                    {
                        var slotGuid = GetSlotGuidValue(updates, PLAYER_FIELD_INV_SLOT_HEAD + i * 2);
                        updateData.EnsureActivePlayerData().EnsureInvSlots()[i] = slotGuid;
                        GetSession().GameState.InventoryChangedSinceQuestResync = true;
                        if (tracePlayer)
                            UpdateHandlerLogMessages.OwnerInvSlot(
                                _melUpdateValues, i, slotGuid.Low, slotGuid.High);
                    }
                }
                if (ModernVersion.PlayerObjectCarriesAverageItemLevel &&
                    guid == GetSession().GameState.CurrentPlayerGuid &&
                    (isCreate || AnyEquipmentSlotChanged(updateMaskArray, PLAYER_FIELD_INV_SLOT_HEAD)))
                    SetAverageItemLevel(guid, updates, PLAYER_FIELD_INV_SLOT_HEAD, updateData);
            }
            int PLAYER_FIELD_PACK_SLOT_1 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_PACK_SLOT_1);
            if (PLAYER_FIELD_PACK_SLOT_1 >= 0)
            {
                for (int i = 0; i < 16; i++)
                {
                    if (updateMaskArray[PLAYER_FIELD_PACK_SLOT_1 + i * 2])
                    {
                        updateData.EnsureActivePlayerData().EnsurePackSlots()[i] = GetSlotGuidValue(updates, PLAYER_FIELD_PACK_SLOT_1 + i * 2);
                        GetSession().GameState.InventoryChangedSinceQuestResync = true;
                    }
                }
            }
            // The modern client has no equivalent of the WotLK currency-token slots, so nothing is
            // copied across - but spending the last emblem clears one of these and nothing else,
            // and without re-arming here the currency panel keeps showing the old amount forever.
            int PLAYER_FIELD_CURRENCYTOKEN_SLOT_1 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_CURRENCYTOKEN_SLOT_1);
            if (PLAYER_FIELD_CURRENCYTOKEN_SLOT_1 >= 0)
            {
                for (int i = 0; i < 32; i++)
                {
                    if (updateMaskArray[PLAYER_FIELD_CURRENCYTOKEN_SLOT_1 + i * 2])
                    {
                        GetSession().GameState.InventoryChangedSinceQuestResync = true;
                        break;
                    }
                }
            }
            int PLAYER_FIELD_BANK_SLOT_1 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_BANK_SLOT_1);
            if (PLAYER_FIELD_BANK_SLOT_1 >= 0)
            {
                int bankSlots = LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180) ? 28 : 24; // 2.0.0.5965 Alpha
                for (int i = 0; i < bankSlots; i++)
                {
                    if (updateMaskArray[PLAYER_FIELD_BANK_SLOT_1 + i * 2])
                        updateData.EnsureActivePlayerData().EnsureBankSlots()[i] = GetSlotGuidValue(updates, PLAYER_FIELD_BANK_SLOT_1 + i * 2);
                }
            }
            int PLAYER_FIELD_BANKBAG_SLOT_1 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_BANKBAG_SLOT_1);
            if (PLAYER_FIELD_BANKBAG_SLOT_1 >= 0)
            {
                int bankBagSlots = LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180) ? 7 : 6; // 2.0.0.5965 Alpha
                for (int i = 0; i < bankBagSlots; i++)
                {
                    if (updateMaskArray[PLAYER_FIELD_BANKBAG_SLOT_1 + i * 2])
                        updateData.EnsureActivePlayerData().EnsureBankBagSlots()[i] = GetSlotGuidValue(updates, PLAYER_FIELD_BANKBAG_SLOT_1 + i * 2);
                }
            }
            int PLAYER_FIELD_VENDORBUYBACK_SLOT_1 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_VENDORBUYBACK_SLOT_1);
            if (PLAYER_FIELD_VENDORBUYBACK_SLOT_1 >= 0)
            {
                for (int i = 0; i < 12; i++)
                {
                    if (updateMaskArray[PLAYER_FIELD_VENDORBUYBACK_SLOT_1 + i * 2])
                        updateData.EnsureActivePlayerData().EnsureBuyBackSlots()[i] = GetSlotGuidValue(updates, PLAYER_FIELD_VENDORBUYBACK_SLOT_1 + i * 2);
                }
            }
            int PLAYER_FIELD_KEYRING_SLOT_1 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_KEYRING_SLOT_1);
            if (PLAYER_FIELD_KEYRING_SLOT_1 >= 0)
            {
                for (int i = 0; i < 32; i++)
                {
                    if (updateMaskArray[PLAYER_FIELD_KEYRING_SLOT_1 + i * 2])
                        updateData.EnsureActivePlayerData().EnsureKeyringSlots()[i] = GetSlotGuidValue(updates, PLAYER_FIELD_KEYRING_SLOT_1 + i * 2);
                }
            }

            byte? skin = null;
            byte? face = null;
            byte? hairStyle = null;
            byte? hairColor = null;
            byte? facialHair = null;

            int PLAYER_BYTES = LegacyVersion.GetUpdateField(PlayerField.PLAYER_BYTES);
            if (PLAYER_BYTES >= 0 && updateMaskArray[PLAYER_BYTES])
            {
                skin = (byte)(updates[PLAYER_BYTES].UInt32Value & 0xFF);
                face = (byte)((updates[PLAYER_BYTES].UInt32Value >> 8) & 0xFF);
                hairStyle = (byte)((updates[PLAYER_BYTES].UInt32Value >> 16) & 0xFF);
                hairColor = (byte)((updates[PLAYER_BYTES].UInt32Value >> 24) & 0xFF);
            }

            RestInfo? restInfo = isCreate && guid == GetSession().GameState.CurrentPlayerGuid ? new RestInfo() : null;
            if (restInfo != null)
                restInfo.StateID = (uint)RestState.Normal;

            int PLAYER_BYTES_2 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_BYTES_2);
            if (PLAYER_BYTES_2 >= 0 && updateMaskArray[PLAYER_BYTES_2])
            {
                facialHair = (byte)(updates[PLAYER_BYTES_2].UInt32Value & 0xFF);
                updateData.EnsurePlayerData().NumBankSlots = (byte)((updates[PLAYER_BYTES_2].UInt32Value >> 16) & 0xFF);

                if (restInfo == null && guid == GetSession().GameState.CurrentPlayerGuid)
                    restInfo = new RestInfo();
                if (restInfo != null)
                    restInfo.StateID = (byte)((updates[PLAYER_BYTES_2].UInt32Value >> 24) & 0xFF);
            }

            // A barber change dirties PLAYER_BYTES and PLAYER_BYTES_2 independently — the legacy
            // server only marks the one whose bytes actually moved. Both halves are needed to
            // rebuild the modern choice list, so fill whichever is absent from the cached fields.
            if ((skin != null) != (facialHair != null))
            {
                var cached = GetSession().GameState.GetCachedObjectFieldsLegacy(guid.To128(GetSession().GameState));
                if (cached != null)
                {
                    // A field that is 0 was never sent, so it is not in the cache either: a character
                    // with the first skin, face and hair of its race has no PLAYER_BYTES at all.
                    if (skin == null && PLAYER_BYTES >= 0)
                    {
                        uint bytes = cached.TryGetValue(PLAYER_BYTES, out var bytesField) ? bytesField.UInt32Value : 0;
                        skin = (byte)(bytes & 0xFF);
                        face = (byte)((bytes >> 8) & 0xFF);
                        hairStyle = (byte)((bytes >> 16) & 0xFF);
                        hairColor = (byte)((bytes >> 24) & 0xFF);
                    }
                    else if (facialHair == null && PLAYER_BYTES_2 >= 0)
                    {
                        facialHair = (byte)((cached.TryGetValue(PLAYER_BYTES_2, out var bytes2Field) ? bytes2Field.UInt32Value : 0) & 0xFF);
                    }
                }
            }

            if (skin != null && face != null && hairStyle != null && hairColor != null && facialHair != null)
            {
                Race raceId = Race.None;
                Gender sexId = Gender.None;

                if (updateData.UnitData.RaceId != null)
                    raceId = (Race)updateData.UnitData.RaceId;
                if (updateData.UnitData.SexId != null)
                    sexId = (Gender)updateData.UnitData.SexId;

                if (raceId == Race.None || sexId == Gender.None)
                {
                    PlayerCache? cache;
                    if (GetSession().GameState.CachedPlayers.TryGetValue(guid.To128(GetSession().GameState), out cache))
                    {
                        raceId = cache.RaceId;
                        sexId = cache.SexId;
                    }
                }
                
                if (raceId != Race.None && sexId != Gender.None)
                {
                    var customizations = CharacterCustomizations.ConvertLegacyCustomizationsToModern(raceId, sexId, (byte)skin, (byte)face, (byte)hairStyle, (byte)hairColor, (byte)facialHair);
                    for (int i = 0; i < 5; i++)
                    {
                        updateData.EnsurePlayerData().EnsureCustomizations()[i] = customizations[i];
                    }

                    // Create writes customizations unconditionally; a Values delta only carries
                    // them when they changed, so flag it here for the dynamic-field writer.
                    if (!isCreate)
                        updateData.EnsurePlayerData().HasCustomizationsUpdate = true;
                }
            }

            int PLAYER_REST_STATE_EXPERIENCE = LegacyVersion.GetUpdateField(PlayerField.PLAYER_REST_STATE_EXPERIENCE);
            if (PLAYER_REST_STATE_EXPERIENCE >= 0 && updateMaskArray[PLAYER_REST_STATE_EXPERIENCE])
            {
                if (restInfo == null && guid == GetSession().GameState.CurrentPlayerGuid)
                    restInfo = new RestInfo();
                if (restInfo != null)
                    restInfo.Threshold = updates[PLAYER_REST_STATE_EXPERIENCE].UInt32Value;
            }

            if (restInfo != null)
                updateData.EnsureActivePlayerData().RestInfo[(byte)RestType.XP] = restInfo;

            int PLAYER_BYTES_3 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_BYTES_3);
            if (PLAYER_BYTES_3 >= 0 && updateMaskArray[PLAYER_BYTES_3])
            {
                ushort genderAndInebriation = (ushort)(updates[PLAYER_BYTES_3].UInt32Value & 0xFFFF);
                updateData.EnsurePlayerData().NativeSex = (byte)(genderAndInebriation & 0x1);
                // WotLK stores the drunkenness percentage in byte 1; vanilla/TBC
                // pack a 16-bit drunk value together with the gender bit.
                updateData.EnsurePlayerData().Inebriation = LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056)
                    ? (byte)(genderAndInebriation >> 8)
                    : LegacyDrunkValueToInebriation(genderAndInebriation);
                updateData.EnsurePlayerData().PvpTitle = (byte)((updates[PLAYER_BYTES_3].UInt32Value >> 16) & 0xFF); // city protector
                byte playerBytes3High = (byte)((updates[PLAYER_BYTES_3].UInt32Value >> 24) & 0xFF);
                // Byte 3 changed meaning when PvP ranks were removed. Vanilla/TBC keep the
                // honor rank there; WotLK reuses it as the arena team (TC
                // PLAYER_BYTES_3_OFFSET_ARENA_FACTION = 3). Reading it as a rank on WotLK
                // both corrupts PvPRank and leaves ArenaFaction guessed from race, so every
                // player in a skirmish renders on the same team.
                if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
                    updateData.EnsurePlayerData().ArenaFaction = playerBytes3High;
                else
                    updateData.EnsurePlayerData().PvPRank = playerBytes3High; // honor rank
            }
            int PLAYER_DUEL_TEAM = LegacyVersion.GetUpdateField(PlayerField.PLAYER_DUEL_TEAM);
            if (PLAYER_DUEL_TEAM >= 0 && updateMaskArray[PLAYER_DUEL_TEAM])
            {
                updateData.EnsurePlayerData().DuelTeam = updates[PLAYER_DUEL_TEAM].UInt32Value;
            }
            int PLAYER_FARSIGHT = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FARSIGHT);
            if (PLAYER_FARSIGHT >= 0 && updateMaskArray[PLAYER_FARSIGHT])
            {
                updateData.EnsureActivePlayerData().FarsightObject = GetGuidValue(updates, PlayerField.PLAYER_FARSIGHT).To128(GetSession().GameState);
            }
            int PLAYER_FIELD_COMBO_TARGET = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_COMBO_TARGET);
            if (PLAYER_FIELD_COMBO_TARGET >= 0 && updateMaskArray[PLAYER_FIELD_COMBO_TARGET])
            {
                var comboTarget = GetGuidValue(updates, PlayerField.PLAYER_FIELD_COMBO_TARGET).To128(GetSession().GameState);
                // Only the V1_14/V2_5 builders read ComboTarget from ActivePlayerData; V3_4_3
                // writes it from UnitData, so don't materialise ActivePlayerData just for it.
                if (!ModernVersion.IsWotLKClassicOrLater)
                    updateData.EnsureActivePlayerData().ComboTarget = comboTarget;
                updateData.UnitData.ComboTarget = comboTarget;
            }
            int PLAYER_FIELD_KNOWN_TITLES = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_KNOWN_TITLES);
            if (PLAYER_FIELD_KNOWN_TITLES >= 0)
            {
                // TBC: one LONG (2 uint32). WotLK: TITLES + TITLES1 + TITLES2 (6 uint32 / 3 uint64).
                int count = LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056) ? 6 : 2;
                for (int i = 0; i < count; i++)
                {
                    if (updateMaskArray[PLAYER_FIELD_KNOWN_TITLES + i])
                        updateData.EnsureActivePlayerData().KnownTitles[i] = updates[PLAYER_FIELD_KNOWN_TITLES + i].UInt32Value;
                }
            }
            int PLAYER_XP = LegacyVersion.GetUpdateField(PlayerField.PLAYER_XP);
            if (PLAYER_XP >= 0 && updateMaskArray[PLAYER_XP])
            {
                updateData.EnsureActivePlayerData().XP = updates[PLAYER_XP].Int32Value;
            }
            int PLAYER_NEXT_LEVEL_XP = LegacyVersion.GetUpdateField(PlayerField.PLAYER_NEXT_LEVEL_XP);
            if (PLAYER_NEXT_LEVEL_XP >= 0 && updateMaskArray[PLAYER_NEXT_LEVEL_XP])
            {
                updateData.EnsureActivePlayerData().NextLevelXP = updates[PLAYER_NEXT_LEVEL_XP].Int32Value;
            }
            int PLAYER_SKILL_INFO_1_1 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_SKILL_INFO_1_1);
            if (PLAYER_SKILL_INFO_1_1 >= 0)
            {
                for (int i = 0; i < 128; i++)
                {
                    int idIndex = PLAYER_SKILL_INFO_1_1 + i * 3;
                    if (updateMaskArray[idIndex])
                    {
                        updateData.EnsureActivePlayerData().EnsureSkill().SkillLineID[i] = (ushort)(updates[idIndex].UInt32Value & 0xFFFF);
                        updateData.EnsureActivePlayerData().EnsureSkill().SkillStep[i] = (ushort)((updates[idIndex].UInt32Value >> 16) & 0xFFFF);
            }
                    int valueIndex = idIndex + 1;
                    if (updateMaskArray[valueIndex])
                    {
                        updateData.EnsureActivePlayerData().EnsureSkill().SkillRank[i] = (ushort)(updates[valueIndex].UInt32Value & 0xFFFF);
                        updateData.EnsureActivePlayerData().EnsureSkill().SkillMaxRank[i] = (ushort)((updates[valueIndex].UInt32Value >> 16) & 0xFFFF);
                    }
                    int bonusIndex = valueIndex + 1;
                    if (updateMaskArray[bonusIndex])
                    {
                        updateData.EnsureActivePlayerData().EnsureSkill().SkillTempBonus[i] = (short)(updates[bonusIndex].Int32Value & 0xFFFF);
                        updateData.EnsureActivePlayerData().EnsureSkill().SkillPermBonus[i] = (ushort)((updates[bonusIndex].UInt32Value >> 16) & 0xFFFF);
                    }
                }
            }
            // TrinityCore 4.3.4 keeps a skill in six arrays, two 16-bit slots to a field
            // (Player::SetSkill), where earlier servers keep three fields per skill. Left unread,
            // the 4.4.2 client had a profession's spells and no skill to go with them, and its
            // GetProfessionInfo indexed the skill list with the "not found" it got back: a crash
            // on opening the spellbook, and at every login once the character had a profession.
            int PLAYER_SKILL_LINEID_0 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_SKILL_LINEID_0);
            if (PLAYER_SKILL_LINEID_0 >= 0)
            {
                int PLAYER_SKILL_STEP_0 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_SKILL_STEP_0);
                int PLAYER_SKILL_RANK_0 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_SKILL_RANK_0);
                int PLAYER_SKILL_MAX_RANK_0 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_SKILL_MAX_RANK_0);
                int PLAYER_SKILL_MODIFIER_0 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_SKILL_MODIFIER_0);
                int PLAYER_SKILL_TALENT_0 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_SKILL_TALENT_0);

                for (int field = 0; field < 64; field++)
                {
                    int slot = field * 2;
                    if (updateMaskArray[PLAYER_SKILL_LINEID_0 + field])
                    {
                        uint value = updates[PLAYER_SKILL_LINEID_0 + field].UInt32Value;
                        SkillInfo skill = updateData.EnsureActivePlayerData().EnsureSkill();
                        skill.SkillLineID[slot] = (ushort)(value & 0xFFFF);
                        skill.SkillLineID[slot + 1] = (ushort)(value >> 16);
                    }
                    if (updateMaskArray[PLAYER_SKILL_STEP_0 + field])
                    {
                        uint value = updates[PLAYER_SKILL_STEP_0 + field].UInt32Value;
                        SkillInfo skill = updateData.EnsureActivePlayerData().EnsureSkill();
                        skill.SkillStep[slot] = (ushort)(value & 0xFFFF);
                        skill.SkillStep[slot + 1] = (ushort)(value >> 16);
                    }
                    if (updateMaskArray[PLAYER_SKILL_RANK_0 + field])
                    {
                        uint value = updates[PLAYER_SKILL_RANK_0 + field].UInt32Value;
                        SkillInfo skill = updateData.EnsureActivePlayerData().EnsureSkill();
                        skill.SkillRank[slot] = (ushort)(value & 0xFFFF);
                        skill.SkillRank[slot + 1] = (ushort)(value >> 16);
                    }
                    if (updateMaskArray[PLAYER_SKILL_MAX_RANK_0 + field])
                    {
                        uint value = updates[PLAYER_SKILL_MAX_RANK_0 + field].UInt32Value;
                        SkillInfo skill = updateData.EnsureActivePlayerData().EnsureSkill();
                        skill.SkillMaxRank[slot] = (ushort)(value & 0xFFFF);
                        skill.SkillMaxRank[slot + 1] = (ushort)(value >> 16);
                    }
                    if (updateMaskArray[PLAYER_SKILL_MODIFIER_0 + field])
                    {
                        uint value = updates[PLAYER_SKILL_MODIFIER_0 + field].UInt32Value;
                        SkillInfo skill = updateData.EnsureActivePlayerData().EnsureSkill();
                        skill.SkillTempBonus[slot] = (short)(value & 0xFFFF);
                        skill.SkillTempBonus[slot + 1] = (short)(value >> 16);
                    }
                    if (updateMaskArray[PLAYER_SKILL_TALENT_0 + field])
                    {
                        uint value = updates[PLAYER_SKILL_TALENT_0 + field].UInt32Value;
                        SkillInfo skill = updateData.EnsureActivePlayerData().EnsureSkill();
                        skill.SkillPermBonus[slot] = (ushort)(value & 0xFFFF);
                        skill.SkillPermBonus[slot + 1] = (ushort)(value >> 16);
                    }
                }
            }
            // The two primary professions, by skill line. Only 4.x servers have the field.
            int PLAYER_PROFESSION_SKILL_LINE_1 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_PROFESSION_SKILL_LINE_1);
            if (PLAYER_PROFESSION_SKILL_LINE_1 >= 0)
            {
                for (int i = 0; i < 2; i++)
                {
                    if (updateMaskArray[PLAYER_PROFESSION_SKILL_LINE_1 + i])
                        updateData.EnsureActivePlayerData().ProfessionSkillLine[i] = updates[PLAYER_PROFESSION_SKILL_LINE_1 + i].Int32Value;
                }
            }
            int PLAYER_CHARACTER_POINTS1 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_CHARACTER_POINTS1);
            if (PLAYER_CHARACTER_POINTS1 >= 0 && updateMaskArray[PLAYER_CHARACTER_POINTS1])
            {
                updateData.EnsureActivePlayerData().CharacterPoints = updates[PLAYER_CHARACTER_POINTS1].Int32Value;
            }
            // Glyph slot unlock bitmask. Bit N = slot N is unlocked. Legacy 3.3.5a server
            // sets bits as the player levels through 15/30/50/70/80 (final two slots both
            // at 80). Without forwarding this, GameSessionData.GlyphsEnabled stays 0 and
            // V3_4_3 client locks every slot ("requires level 15 to unlock").
            int PLAYER_GLYPHS_ENABLED = LegacyVersion.GetUpdateField(PlayerField.PLAYER_GLYPHS_ENABLED);
            if (PLAYER_GLYPHS_ENABLED >= 0 && updateMaskArray[PLAYER_GLYPHS_ENABLED])
            {
                // nine bits from a 4.x server (0x100: the third prime slot, at 75)
                ushort mask = (ushort)(updates[PLAYER_GLYPHS_ENABLED].UInt32Value & 0xFFFF);
                GetSession().GameState.GlyphsEnabled = mask;
                updateData.EnsureActivePlayerData().GlyphsEnabled = (byte)mask;
                updateData.EnsureActivePlayerData().GlyphsEnabledWide = mask;
                Log.Print(LogType.Network, $"[Glyphs] PLAYER_GLYPHS_ENABLED bitmask=0x{mask:X2}");
            }
            if (IsCataLegacy)
            {
                // 4.3.4 names the nine slots' fields as two arrays, PLAYER_FIELD_GLYPH_SLOTS_1 and
                // PLAYER_FIELD_GLYPHS_1, both in the order of the GlyphSlot rows (21-26, then the
                // prime ones 41-43), as the 4.4.2 client has them. Of the WotLK names below only
                // the first of each exists on 4.3.4, the slot read here already.
                int GLYPH_SLOTS = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_GLYPH_SLOTS_1);
                int GLYPHS = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_GLYPHS_1);
                var state = GetSession().GameState;
                for (int gi = 0; gi < state.ActiveGlyphs.Length; gi++)
                {
                    if (GLYPHS >= 0 && updateMaskArray[GLYPHS + gi])
                    {
                        ushort glyphId = (ushort)(updates[GLYPHS + gi].UInt32Value & 0xFFFF);
                        if (state.ActiveGlyphs[gi] != glyphId)
                        {
                            state.ActiveGlyphs[gi] = glyphId;
                            state.ActiveGlyphsDirty = true;
                        }
                    }
                    if (GLYPH_SLOTS >= 0 && updateMaskArray[GLYPH_SLOTS + gi])
                    {
                        uint slotId = updates[GLYPH_SLOTS + gi].UInt32Value;
                        if (state.ActiveGlyphSlotIds[gi] != slotId)
                        {
                            state.ActiveGlyphSlotIds[gi] = slotId;
                            state.ActiveGlyphsDirty = true;
                        }
                    }
                }
            }
            // PLAYER_FIELD_GLYPHS_1..6 (uint32 each). Legacy server sends these as Values
            // updates on glyph apply/remove and on dual-spec switch. Without reading them,
            // GameState.ActiveGlyphs stays at the value last set by TalentHandler — which
            // is correct for spec switch (TalentHandler updates it) but misses standalone
            // glyph removal. Mirror into the cache and mark dirty so the next player
            // Values update re-emits GlyphSlots in the modern descriptor (iter-14).
            PlayerField[] glyphFields = {
                PlayerField.PLAYER_FIELD_GLYPHS_1, PlayerField.PLAYER_FIELD_GLYPHS_2,
                PlayerField.PLAYER_FIELD_GLYPHS_3, PlayerField.PLAYER_FIELD_GLYPHS_4,
                PlayerField.PLAYER_FIELD_GLYPHS_5, PlayerField.PLAYER_FIELD_GLYPHS_6,
            };
            for (int gi = 0; gi < PlayerConst.MaxGlyphSlots; gi++)
            {
                int gIdx = LegacyVersion.GetUpdateField(glyphFields[gi]);
                if (gIdx >= 0 && updateMaskArray[gIdx])
                {
                    ushort glyphId = (ushort)(updates[gIdx].UInt32Value & 0xFFFF);
                    if (GetSession().GameState.ActiveGlyphs[gi] != glyphId)
                    {
                        GetSession().GameState.ActiveGlyphs[gi] = glyphId;
                        GetSession().GameState.ActiveGlyphsDirty = true;
                        Log.Print(LogType.Network, $"[Glyphs] PLAYER_FIELD_GLYPHS_{gi + 1} GlyphID={glyphId} (slot {gi})");
                    }
                }
            }
            // PLAYER_FIELD_GLYPH_SLOTS_1..6 (uint32 each). Per-class GlyphSlot.dbc record IDs
            // pushed by Player::InitGlyphsForLevel on the legacy side. Each index determines
            // (a) which UI position the V3_4_3 client renders, and (b) the Type (Major/Minor)
            // it checks when applying a glyph. Previously HermesProxy fabricated {21..26},
            // which sometimes mismatched what the legacy server actually has — leading the
            // V3_4_3 client to route drag-drops to a wrong array index (e.g. dropping on a
            // visibly empty Major slot sent Misc[0]=0, an already-filled slot).
            PlayerField[] glyphSlotFields = {
                PlayerField.PLAYER_FIELD_GLYPH_SLOTS_1, PlayerField.PLAYER_FIELD_GLYPH_SLOTS_2,
                PlayerField.PLAYER_FIELD_GLYPH_SLOTS_3, PlayerField.PLAYER_FIELD_GLYPH_SLOTS_4,
                PlayerField.PLAYER_FIELD_GLYPH_SLOTS_5, PlayerField.PLAYER_FIELD_GLYPH_SLOTS_6,
            };
            for (int gi = 0; gi < PlayerConst.MaxGlyphSlots; gi++)
            {
                int gIdx = LegacyVersion.GetUpdateField(glyphSlotFields[gi]);
                if (gIdx >= 0 && updateMaskArray[gIdx])
                {
                    uint slotId = updates[gIdx].UInt32Value;
                    if (GetSession().GameState.ActiveGlyphSlotIds[gi] != slotId)
                    {
                        GetSession().GameState.ActiveGlyphSlotIds[gi] = slotId;
                        GetSession().GameState.ActiveGlyphsDirty = true;
                        Log.Print(LogType.Network, $"[Glyphs] PLAYER_FIELD_GLYPH_SLOTS_{gi + 1} SlotID={slotId} (index {gi})");
                    }
                }
            }
            if (IsCataLegacy)
            {
                // 4.3.4 keeps melee, ranged and regeneration haste and the mastery in player fields;
                // the 4.4.2 client has the haste multipliers in UnitData and the mastery in
                // ActivePlayerData, and works its haste percentages out of them.
                int MOD_HASTE = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_MOD_HASTE);
                if (MOD_HASTE >= 0 && updateMaskArray[MOD_HASTE])
                    updateData.UnitData.ModHaste = updates[MOD_HASTE].FloatValue;
                int MOD_RANGED_HASTE = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_MOD_RANGED_HASTE);
                if (MOD_RANGED_HASTE >= 0 && updateMaskArray[MOD_RANGED_HASTE])
                    updateData.UnitData.ModRangedHaste = updates[MOD_RANGED_HASTE].FloatValue;
                int MOD_HASTE_REGEN = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_MOD_HASTE_REGEN);
                if (MOD_HASTE_REGEN >= 0 && updateMaskArray[MOD_HASTE_REGEN])
                    updateData.UnitData.ModHasteRegen = updates[MOD_HASTE_REGEN].FloatValue;
            }
            else if (ModernVersion.IsWotLKClassicOrLater && guid == GetSession().GameState.CurrentPlayerGuid)
                SetHasteFromAttackTimes(updateMaskArray, updates, updateData);

            // A rune's recharge rate, the share of its cooldown it regains a second: 3.3.5 and
            // 4.3.4 keep one per rune type (0.1 at the base rate; 4.3.4 counts haste in, 3.3.5
            // Improved Unholy Presence). The 3.4.3 and 4.4.2 clients add the regeneration
            // modifiers of the rune kind's power slot to their PowerType table's 0.1, so the rate
            // goes there without that base. Without it a rune used in Unholy Presence showed ten
            // seconds of cooldown where the server took 9.1 (4.3.4) or 9 (3.3.5).
            int RUNE_REGEN_1 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_RUNE_REGEN_1);
            if (RUNE_REGEN_1 >= 0)
            {
                const float RuneBaseRegen = 0.1f;
                ReadOnlySpan<PowerType> runeKinds = [PowerType.RuneBlood, PowerType.RuneUnholy, PowerType.RuneFrost];
                for (int r = 0; r < runeKinds.Length; r++)
                {
                    if (!updateMaskArray[RUNE_REGEN_1 + r])
                        continue;
                    Class runeClass = updateData.UnitData.ClassId != null
                        ? (Class)updateData.UnitData.ClassId
                        : GetSession().GameState.GetUnitClass(guid.To128(GetSession().GameState));
                    sbyte slot = ClassPowerTypes.GetPowerSlotForClass(runeClass, runeKinds[r]);
                    if (slot < 0)
                        continue;
                    float modifier = updates[RUNE_REGEN_1 + r].FloatValue - RuneBaseRegen;
                    updateData.UnitData.EnsurePowerRegenFlatModifier()[slot] = modifier;
                    updateData.UnitData.EnsurePowerRegenInterruptedFlatModifier()[slot] = modifier;
                }
            }

            if (IsCataLegacy)
            {
                int MASTERY = LegacyVersion.GetUpdateField(PlayerField.PLAYER_MASTERY);
                if (MASTERY >= 0 && updateMaskArray[MASTERY])
                    updateData.EnsureActivePlayerData().Mastery = updates[MASTERY].FloatValue;

                // archaeology: the 4.4.2 client keeps both lists as arrays of their own
                ReadTwoShortsInto(PlayerField.PLAYER_FIELD_RESEARCHING_1, GetSession().GameState.ResearchProjects);
                ReadTwoShortsInto(PlayerField.PLAYER_FIELD_RESERACH_SITE_1, GetSession().GameState.ResearchSites);

                void ReadTwoShortsInto(PlayerField field, ushort[] into)
                {
                    int first = LegacyVersion.GetUpdateField(field);
                    if (first < 0)
                        return;
                    for (int f = 0; f < into.Length / 2; f++)
                    {
                        if (!updateMaskArray[first + f])
                            continue;
                        uint value = updates[first + f].UInt32Value;
                        ushort low = (ushort)(value & 0xFFFF);
                        ushort high = (ushort)(value >> 16);
                        if (into[f * 2] != low || into[f * 2 + 1] != high)
                        {
                            into[f * 2] = low;
                            into[f * 2 + 1] = high;
                            GetSession().GameState.ResearchDirty = true;
                        }
                    }
                }
            }
            int PLAYER_TRACK_CREATURES = LegacyVersion.GetUpdateField(PlayerField.PLAYER_TRACK_CREATURES);
            if (PLAYER_TRACK_CREATURES >= 0 && updateMaskArray[PLAYER_TRACK_CREATURES])
            {
                updateData.EnsureActivePlayerData().TrackCreatureMask = updates[PLAYER_TRACK_CREATURES].UInt32Value;
            }
            int PLAYER_TRACK_RESOURCES = LegacyVersion.GetUpdateField(PlayerField.PLAYER_TRACK_RESOURCES);
            if (PLAYER_TRACK_RESOURCES >= 0 && updateMaskArray[PLAYER_TRACK_RESOURCES])
            {
                updateData.EnsureActivePlayerData().TrackResourceMask[0] = updates[PLAYER_TRACK_RESOURCES].UInt32Value;
            }
            int PLAYER_BLOCK_PERCENTAGE = LegacyVersion.GetUpdateField(PlayerField.PLAYER_BLOCK_PERCENTAGE);
            if (PLAYER_BLOCK_PERCENTAGE >= 0 && updateMaskArray[PLAYER_BLOCK_PERCENTAGE])
            {
                updateData.EnsureActivePlayerData().BlockPercentage = updates[PLAYER_BLOCK_PERCENTAGE].FloatValue;
            }
            int PLAYER_DODGE_PERCENTAGE = LegacyVersion.GetUpdateField(PlayerField.PLAYER_DODGE_PERCENTAGE);
            if (PLAYER_DODGE_PERCENTAGE >= 0 && updateMaskArray[PLAYER_DODGE_PERCENTAGE])
            {
                updateData.EnsureActivePlayerData().DodgePercentage = updates[PLAYER_DODGE_PERCENTAGE].FloatValue;
            }
            int PLAYER_PARRY_PERCENTAGE = LegacyVersion.GetUpdateField(PlayerField.PLAYER_PARRY_PERCENTAGE);
            if (PLAYER_PARRY_PERCENTAGE >= 0 && updateMaskArray[PLAYER_PARRY_PERCENTAGE])
            {
                updateData.EnsureActivePlayerData().ParryPercentage = updates[PLAYER_PARRY_PERCENTAGE].FloatValue;
            }
            int PLAYER_EXPERTISE = LegacyVersion.GetUpdateField(PlayerField.PLAYER_EXPERTISE);
            if (PLAYER_EXPERTISE >= 0 && updateMaskArray[PLAYER_EXPERTISE])
            {
                updateData.EnsureActivePlayerData().MainhandExpertise = updates[PLAYER_EXPERTISE].Int32Value;
            }
            int PLAYER_OFFHAND_EXPERTISE = LegacyVersion.GetUpdateField(PlayerField.PLAYER_OFFHAND_EXPERTISE);
            if (PLAYER_OFFHAND_EXPERTISE >= 0 && updateMaskArray[PLAYER_OFFHAND_EXPERTISE])
            {
                updateData.EnsureActivePlayerData().OffhandExpertise = updates[PLAYER_OFFHAND_EXPERTISE].Int32Value;
            }
            int PLAYER_CRIT_PERCENTAGE = LegacyVersion.GetUpdateField(PlayerField.PLAYER_CRIT_PERCENTAGE);
            if (PLAYER_CRIT_PERCENTAGE >= 0 && updateMaskArray[PLAYER_CRIT_PERCENTAGE])
            {
                updateData.EnsureActivePlayerData().CritPercentage = updates[PLAYER_CRIT_PERCENTAGE].FloatValue;
            }
            int PLAYER_RANGED_CRIT_PERCENTAGE = LegacyVersion.GetUpdateField(PlayerField.PLAYER_RANGED_CRIT_PERCENTAGE);
            if (PLAYER_RANGED_CRIT_PERCENTAGE >= 0 && updateMaskArray[PLAYER_RANGED_CRIT_PERCENTAGE])
            {
                updateData.EnsureActivePlayerData().RangedCritPercentage = updates[PLAYER_RANGED_CRIT_PERCENTAGE].FloatValue;
            }
            int PLAYER_OFFHAND_CRIT_PERCENTAGE = LegacyVersion.GetUpdateField(PlayerField.PLAYER_OFFHAND_CRIT_PERCENTAGE);
            if (PLAYER_OFFHAND_CRIT_PERCENTAGE >= 0 && updateMaskArray[PLAYER_OFFHAND_CRIT_PERCENTAGE])
            {
                updateData.EnsureActivePlayerData().OffhandCritPercentage = updates[PLAYER_OFFHAND_CRIT_PERCENTAGE].FloatValue;
            }
            int PLAYER_SPELL_CRIT_PERCENTAGE1 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_SPELL_CRIT_PERCENTAGE1);
            if (PLAYER_SPELL_CRIT_PERCENTAGE1 >= 0)
            {
                for (int i = 0; i < 7; i++)
                {
                    if (updateMaskArray[PLAYER_SPELL_CRIT_PERCENTAGE1 + i])
                        updateData.EnsureActivePlayerData().SpellCritPercentage[i] = updates[PLAYER_SPELL_CRIT_PERCENTAGE1 + i].FloatValue;
                }
            }
            int PLAYER_SHIELD_BLOCK = LegacyVersion.GetUpdateField(PlayerField.PLAYER_SHIELD_BLOCK);
            if (PLAYER_SHIELD_BLOCK >= 0 && updateMaskArray[PLAYER_SHIELD_BLOCK])
            {
                updateData.EnsureActivePlayerData().ShieldBlock = updates[PLAYER_SHIELD_BLOCK].Int32Value;
            }
            int PLAYER_EXPLORED_ZONES_1 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_EXPLORED_ZONES_1);
            if (PLAYER_EXPLORED_ZONES_1 >= 0 && IsCataLegacy)
            {
                // 4.3.4 has 156 fields. Each word is built from both of its halves, as the
                // object holds them now: one half changing alone would otherwise zero the other.
                for (int word = 0; word < CataExploredZoneFields / 2; word++)
                {
                    int low = PLAYER_EXPLORED_ZONES_1 + word * 2;
                    if (!updateMaskArray[low] && !updateMaskArray[low + 1])
                        continue;
                    ulong lowBits = updates.TryGetValue(low, out var lowField) ? lowField.UInt32Value : 0u;
                    ulong highBits = updates.TryGetValue(low + 1, out var highField) ? highField.UInt32Value : 0u;
                    updateData.EnsureActivePlayerData().EnsureExploredZones()[word] = lowBits | (highBits << 32);
                }
            }
            else if (PLAYER_EXPLORED_ZONES_1 >= 0 &&
                ExploredZoneRemap.Applies &&
                guid == GetSession().GameState.CurrentPlayerGuid)
            {
                // A Values delta without a cached legacy create carries only the fields it
                // changed, so rebuilding the whole mask from it would zero every other explored
                // area. Leave the modern words untouched unless the shadow has full state.
                if (hasCompleteLegacyState)
                {
                    ExploredZoneState? state = GetSession().GameState.ExploredZoneState;
                    if (state == null)
                        GetSession().GameState.ExploredZoneState = state = ExploredZoneRemap.CreateState();
                    if (state != null)
                    {
                        if (isCreate)
                            state.Reset();
                        state.Apply(updateMaskArray, PLAYER_EXPLORED_ZONES_1, updates);
                        if (state.ChangedWordCount != 0)
                        {
                            ulong?[] exploredZones = updateData.EnsureActivePlayerData().EnsureExploredZones();
                            ReadOnlySpan<int> changedWords = state.ChangedWords;
                            for (int i = 0; i < changedWords.Length; i++)
                            {
                                int word = changedWords[i];
                                exploredZones[word] = state.GetModernWord(word);
                            }
                        }
                    }
                }
            }
            else if (PLAYER_EXPLORED_ZONES_1 >= 0)
            {
                int maxZones = LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180) ? 128 : 64;
                for (int i = 0; i < maxZones; i++)
                {
                    if (updateMaskArray[PLAYER_EXPLORED_ZONES_1 + i])
                    {
                        if ((i & 1) != 0)
                        {
                            ulong oldValue = updateData.EnsureActivePlayerData().EnsureExploredZones()[i / 2] != null ? (ulong)updateData.EnsureActivePlayerData().EnsureExploredZones()[i / 2]! : 0;
                            updateData.EnsureActivePlayerData().EnsureExploredZones()[i / 2] = oldValue | ((ulong)updates[PLAYER_EXPLORED_ZONES_1 + i].UInt32Value << 32);
                        }
                        else
                            updateData.EnsureActivePlayerData().EnsureExploredZones()[i / 2] = updates[PLAYER_EXPLORED_ZONES_1 + i].UInt32Value;
                    }
                }
            }
            int PLAYER_FIELD_COINAGE = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_COINAGE);
            if (PLAYER_FIELD_COINAGE >= 0 && updateMaskArray[PLAYER_FIELD_COINAGE])
            {
                updateData.EnsureActivePlayerData().Coinage = updates[PLAYER_FIELD_COINAGE].UInt32Value;
                if (ModernVersion.IsWotLKClassicOrLater &&
                    guid == GetSession().GameState.CurrentPlayerGuid)
                {
                    Log.Print(LogType.Debug,
                        $"[V343Trace][Coinage] player coinage={updates[PLAYER_FIELD_COINAGE].UInt32Value}");
                }
            }
            int PLAYER_FIELD_POSSTAT0 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_POSSTAT0);
            if (PLAYER_FIELD_POSSTAT0 >= 0)
            {
                for (int i = 0; i < 5; i++)
                {
                    if (updateMaskArray[PLAYER_FIELD_POSSTAT0 + i])
                    {
                        updateData.UnitData.EnsureStatPosBuff()[i] = updates[PLAYER_FIELD_POSSTAT0 + i].Int32Value;
                    }
                }
            }
            int PLAYER_FIELD_NEGSTAT0 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_NEGSTAT0);
            if (PLAYER_FIELD_NEGSTAT0 >= 0)
            {
                for (int i = 0; i < 5; i++)
                {
                    if (updateMaskArray[PLAYER_FIELD_NEGSTAT0 + i])
                    {
                        updateData.UnitData.EnsureStatNegBuff()[i] = updates[PLAYER_FIELD_NEGSTAT0 + i].Int32Value;
                    }
                }
            }
            int PLAYER_FIELD_RESISTANCEBUFFMODSPOSITIVE = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_RESISTANCEBUFFMODSPOSITIVE);
            if (PLAYER_FIELD_RESISTANCEBUFFMODSPOSITIVE >= 0)
            {
                for (int i = 0; i < 7; i++)
                {
                    if (updateMaskArray[PLAYER_FIELD_RESISTANCEBUFFMODSPOSITIVE + i])
                    {
                        updateData.UnitData.EnsureResistanceBuffModsPositive()[i] = updates[PLAYER_FIELD_RESISTANCEBUFFMODSPOSITIVE + i].Int32Value;
                    }
                }
            }
            int PLAYER_FIELD_RESISTANCEBUFFMODSNEGATIVE = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_RESISTANCEBUFFMODSNEGATIVE);
            if (PLAYER_FIELD_RESISTANCEBUFFMODSNEGATIVE >= 0)
            {
                for (int i = 0; i < 7; i++)
                {
                    if (updateMaskArray[PLAYER_FIELD_RESISTANCEBUFFMODSNEGATIVE + i])
                    {
                        updateData.UnitData.EnsureResistanceBuffModsNegative()[i] = updates[PLAYER_FIELD_RESISTANCEBUFFMODSNEGATIVE + i].Int32Value;
                    }
                }
            }
            int PLAYER_FIELD_MOD_DAMAGE_DONE_POS = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_MOD_DAMAGE_DONE_POS);
            if (PLAYER_FIELD_MOD_DAMAGE_DONE_POS >= 0)
            {
                for (int i = 0; i < 7; i++)
                {
                    if (updateMaskArray[PLAYER_FIELD_MOD_DAMAGE_DONE_POS + i])
                    {
                        updateData.EnsureActivePlayerData().ModDamageDonePos[i] = updates[PLAYER_FIELD_MOD_DAMAGE_DONE_POS + i].Int32Value;
                    }
                }
            }
            int PLAYER_FIELD_MOD_DAMAGE_DONE_NEG = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_MOD_DAMAGE_DONE_NEG);
            if (PLAYER_FIELD_MOD_DAMAGE_DONE_NEG >= 0)
            {
                for (int i = 0; i < 7; i++)
                {
                    if (updateMaskArray[PLAYER_FIELD_MOD_DAMAGE_DONE_NEG + i])
                    {
                        updateData.EnsureActivePlayerData().ModDamageDoneNeg[i] = updates[PLAYER_FIELD_MOD_DAMAGE_DONE_NEG + i].Int32Value;
                    }
                }
            }
            int PLAYER_FIELD_MOD_DAMAGE_DONE_PCT = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_MOD_DAMAGE_DONE_PCT);
            if (PLAYER_FIELD_MOD_DAMAGE_DONE_PCT >= 0)
            {
                for (int i = 0; i < 7; i++)
                {
                    if (updateMaskArray[PLAYER_FIELD_MOD_DAMAGE_DONE_PCT + i])
                    {
                        updateData.EnsureActivePlayerData().ModDamageDonePercent[i] = updates[PLAYER_FIELD_MOD_DAMAGE_DONE_PCT + i].FloatValue;
                    }
                }
            }
            int PLAYER_FIELD_MOD_HEALING_DONE_POS = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_MOD_HEALING_DONE_POS);
            if (PLAYER_FIELD_MOD_HEALING_DONE_POS >= 0 && updateMaskArray[PLAYER_FIELD_MOD_HEALING_DONE_POS])
            {
                updateData.EnsureActivePlayerData().ModHealingDonePos = updates[PLAYER_FIELD_MOD_HEALING_DONE_POS].Int32Value;
            }
            int PLAYER_FIELD_MOD_TARGET_RESISTANCE = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_MOD_TARGET_RESISTANCE);
            if (PLAYER_FIELD_MOD_TARGET_RESISTANCE >= 0 && updateMaskArray[PLAYER_FIELD_MOD_TARGET_RESISTANCE])
            {
                updateData.EnsureActivePlayerData().ModTargetResistance = updates[PLAYER_FIELD_MOD_TARGET_RESISTANCE].Int32Value;
            }
            int PLAYER_FIELD_MOD_TARGET_PHYSICAL_RESISTANCE = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_MOD_TARGET_PHYSICAL_RESISTANCE);
            if (PLAYER_FIELD_MOD_TARGET_PHYSICAL_RESISTANCE >= 0 && updateMaskArray[PLAYER_FIELD_MOD_TARGET_PHYSICAL_RESISTANCE])
            {
                updateData.EnsureActivePlayerData().ModTargetPhysicalResistance = updates[PLAYER_FIELD_MOD_TARGET_PHYSICAL_RESISTANCE].Int32Value;
            }
            int PLAYER_FIELD_BYTES = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_BYTES);
            if (PLAYER_FIELD_BYTES >= 0 && updateMaskArray[PLAYER_FIELD_BYTES])
            {
                updateData.EnsureActivePlayerData().LocalFlags = (byte)(updates[PLAYER_FIELD_BYTES].UInt32Value & 0xFF);

                if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_0_1_6180))
                {
                    byte comboPoints = (byte)((updates[PLAYER_FIELD_BYTES].UInt32Value >> 8) & 0xFF);
                    Class classId = Class.None;
                    if (updateData.UnitData.ClassId != null)
                        classId = (Class)updateData.UnitData.ClassId;
                    else
                        classId = GetSession().GameState.GetUnitClass(guid.To128(GetSession().GameState));
                    sbyte powerSlot = ClassPowerTypes.GetPowerSlotForClass(classId, PowerType.ComboPoints);
                    if (powerSlot >= 0)
                    {
                        if (powerUpdate != null && guid == GetSession().GameState.CurrentPlayerGuid)
                            powerUpdate.Powers.Add(new PowerUpdatePower(comboPoints, (byte)PowerType.ComboPoints));
                        updateData.UnitData.EnsurePower()[powerSlot] = comboPoints;
                    }
                }
                else
                    updateData.EnsureActivePlayerData().GrantableLevels = (byte)((updates[PLAYER_FIELD_BYTES].UInt32Value >> 8) & 0xFF);
                
                updateData.EnsureActivePlayerData().MultiActionBars = (byte)((updates[PLAYER_FIELD_BYTES].UInt32Value >> 16) & 0xFF);
                updateData.EnsureActivePlayerData().LifetimeMaxRank = (byte)((updates[PLAYER_FIELD_BYTES].UInt32Value >> 24) & 0xFF);
            }
            int PLAYER_AMMO_ID = LegacyVersion.GetUpdateField(PlayerField.PLAYER_AMMO_ID);
            if (PLAYER_AMMO_ID >= 0 && updateMaskArray[PLAYER_AMMO_ID])
            {
                updateData.EnsureActivePlayerData().AmmoID = updates[PLAYER_AMMO_ID].UInt32Value;
            }
            int PLAYER_SELF_RES_SPELL = LegacyVersion.GetUpdateField(PlayerField.PLAYER_SELF_RES_SPELL);
            if (PLAYER_SELF_RES_SPELL >= 0 && updateMaskArray[PLAYER_SELF_RES_SPELL])
            {
                uint spellId = updates[PLAYER_SELF_RES_SPELL].UInt32Value;
                updateData.EnsureActivePlayerData().SelfResSpells = new List<uint>();
                updateData.EnsureActivePlayerData().SelfResSpells.Add(spellId);
            }
            int PLAYER_FIELD_PVP_MEDALS = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_PVP_MEDALS);
            if (PLAYER_FIELD_PVP_MEDALS >= 0 && updateMaskArray[PLAYER_FIELD_PVP_MEDALS])
            {
                updateData.EnsureActivePlayerData().PvpMedals = updates[PLAYER_FIELD_PVP_MEDALS].UInt32Value;
            }
            int PLAYER_FIELD_BUYBACK_PRICE_1 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_BUYBACK_PRICE_1);
            if (PLAYER_FIELD_BUYBACK_PRICE_1 >= 0)
            {
                for (int i = 0; i < 12; i++)
                {
                    if (updateMaskArray[PLAYER_FIELD_BUYBACK_PRICE_1 + i])
                    {
                        updateData.EnsureActivePlayerData().BuybackPrice[i] = updates[PLAYER_FIELD_BUYBACK_PRICE_1 + i].UInt32Value;
                    }
                }
            }
            int PLAYER_FIELD_BUYBACK_TIMESTAMP_1 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_BUYBACK_TIMESTAMP_1);
            if (PLAYER_FIELD_BUYBACK_TIMESTAMP_1 >= 0)
            {
                for (int i = 0; i < 12; i++)
                {
                    if (updateMaskArray[PLAYER_FIELD_BUYBACK_TIMESTAMP_1 + i])
                    {
                        updateData.EnsureActivePlayerData().BuybackTimestamp[i] = updates[PLAYER_FIELD_BUYBACK_TIMESTAMP_1 + i].UInt32Value;
                    }
                }
            }
            int PLAYER_FIELD_SESSION_KILLS = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_SESSION_KILLS);
            if (PLAYER_FIELD_SESSION_KILLS >= 0 && updateMaskArray[PLAYER_FIELD_SESSION_KILLS]) // vanilla
            {
                updateData.EnsureActivePlayerData().TodayHonorableKills = (ushort)(updates[PLAYER_FIELD_SESSION_KILLS].UInt32Value & 0xFFFF);
                updateData.EnsureActivePlayerData().TodayDishonorableKills = (ushort)((updates[PLAYER_FIELD_SESSION_KILLS].UInt32Value >> 16) & 0xFFFF);
            }
            int PLAYER_FIELD_KILLS = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_KILLS);
            if (PLAYER_FIELD_KILLS >= 0 && updateMaskArray[PLAYER_FIELD_KILLS]) // tbc
            {
                updateData.EnsureActivePlayerData().TodayHonorableKills = (ushort)(updates[PLAYER_FIELD_KILLS].UInt32Value & 0xFFFF);
                updateData.EnsureActivePlayerData().YesterdayHonorableKills = (ushort)((updates[PLAYER_FIELD_KILLS].UInt32Value >> 16) & 0xFFFF);
            }
            int PLAYER_FIELD_YESTERDAY_KILLS = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_YESTERDAY_KILLS);
            if (PLAYER_FIELD_YESTERDAY_KILLS >= 0 && updateMaskArray[PLAYER_FIELD_YESTERDAY_KILLS]) // vanilla
            {
                updateData.EnsureActivePlayerData().YesterdayHonorableKills = (ushort)(updates[PLAYER_FIELD_YESTERDAY_KILLS].UInt32Value & 0xFFFF);
                updateData.EnsureActivePlayerData().YesterdayDishonorableKills = (ushort)((updates[PLAYER_FIELD_YESTERDAY_KILLS].UInt32Value >> 16) & 0xFFFF);
            }
            int PLAYER_FIELD_LAST_WEEK_KILLS = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_LAST_WEEK_KILLS);
            if (PLAYER_FIELD_LAST_WEEK_KILLS >= 0 && updateMaskArray[PLAYER_FIELD_LAST_WEEK_KILLS]) // vanilla
            {
                updateData.EnsureActivePlayerData().LastWeekHonorableKills = (ushort)(updates[PLAYER_FIELD_LAST_WEEK_KILLS].UInt32Value & 0xFFFF);
                updateData.EnsureActivePlayerData().LastWeekDishonorableKills = (ushort)((updates[PLAYER_FIELD_LAST_WEEK_KILLS].UInt32Value >> 16) & 0xFFFF);
            }
            int PLAYER_FIELD_THIS_WEEK_KILLS = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_THIS_WEEK_KILLS);
            if (PLAYER_FIELD_THIS_WEEK_KILLS >= 0 && updateMaskArray[PLAYER_FIELD_THIS_WEEK_KILLS]) // vanilla
            {
                updateData.EnsureActivePlayerData().ThisWeekHonorableKills = (ushort)(updates[PLAYER_FIELD_THIS_WEEK_KILLS].UInt32Value & 0xFFFF);
                updateData.EnsureActivePlayerData().ThisWeekDishonorableKills = (ushort)((updates[PLAYER_FIELD_THIS_WEEK_KILLS].UInt32Value >> 16) & 0xFFFF);
            }
            int PLAYER_FIELD_THIS_WEEK_CONTRIBUTION = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_THIS_WEEK_CONTRIBUTION); // vanilla
            if (PLAYER_FIELD_THIS_WEEK_CONTRIBUTION < 0)
                PLAYER_FIELD_THIS_WEEK_CONTRIBUTION = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_TODAY_CONTRIBUTION); // tbc
            if (PLAYER_FIELD_THIS_WEEK_CONTRIBUTION >= 0 && updateMaskArray[PLAYER_FIELD_THIS_WEEK_CONTRIBUTION])
            {
                updateData.EnsureActivePlayerData().ThisWeekContribution = updates[PLAYER_FIELD_THIS_WEEK_CONTRIBUTION].UInt32Value;
            }
            int PLAYER_FIELD_LIFETIME_HONORABLE_KILLS = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_LIFETIME_HONORABLE_KILLS);
            if (PLAYER_FIELD_LIFETIME_HONORABLE_KILLS >= 0 && updateMaskArray[PLAYER_FIELD_LIFETIME_HONORABLE_KILLS])
            {
                updateData.EnsureActivePlayerData().LifetimeHonorableKills = updates[PLAYER_FIELD_LIFETIME_HONORABLE_KILLS].UInt32Value;
            }
            int PLAYER_FIELD_LIFETIME_DISHONORABLE_KILLS = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_LIFETIME_DISHONORABLE_KILLS);
            if (PLAYER_FIELD_LIFETIME_DISHONORABLE_KILLS >= 0 && updateMaskArray[PLAYER_FIELD_LIFETIME_DISHONORABLE_KILLS]) // vanilla
            {
                updateData.EnsureActivePlayerData().LifetimeDishonorableKills = updates[PLAYER_FIELD_LIFETIME_DISHONORABLE_KILLS].UInt32Value;
            }
            int PLAYER_FIELD_YESTERDAY_CONTRIBUTION = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_YESTERDAY_CONTRIBUTION);
            if (PLAYER_FIELD_YESTERDAY_CONTRIBUTION >= 0 && updateMaskArray[PLAYER_FIELD_YESTERDAY_CONTRIBUTION])
            {
                updateData.EnsureActivePlayerData().YesterdayContribution = updates[PLAYER_FIELD_YESTERDAY_CONTRIBUTION].UInt32Value;
            }
            int PLAYER_FIELD_LAST_WEEK_CONTRIBUTION = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_LAST_WEEK_CONTRIBUTION);
            if (PLAYER_FIELD_LAST_WEEK_CONTRIBUTION >= 0 && updateMaskArray[PLAYER_FIELD_LAST_WEEK_CONTRIBUTION]) // vanilla
            {
                updateData.EnsureActivePlayerData().LastWeekContribution = updates[PLAYER_FIELD_LAST_WEEK_CONTRIBUTION].UInt32Value;
            }
            int PLAYER_FIELD_LAST_WEEK_RANK = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_LAST_WEEK_RANK);
            if (PLAYER_FIELD_LAST_WEEK_RANK >= 0 && updateMaskArray[PLAYER_FIELD_LAST_WEEK_RANK]) // vanilla
            {
                updateData.EnsureActivePlayerData().LastWeekRank = updates[PLAYER_FIELD_LAST_WEEK_RANK].UInt32Value;
            }
            int PLAYER_FIELD_BYTES2 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_BYTES2);
            if (PLAYER_FIELD_BYTES2 >= 0 && updateMaskArray[PLAYER_FIELD_BYTES2])
            {
                updateData.EnsureActivePlayerData().PvPRankProgress = (byte)(updates[PLAYER_FIELD_BYTES2].UInt32Value & 0xFF);
                updateData.EnsureActivePlayerData().AuraVision = (byte)((updates[PLAYER_FIELD_BYTES2].UInt32Value >> 8) & 0xFF);
            }
            int PLAYER_FIELD_WATCHED_FACTION_INDEX = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_WATCHED_FACTION_INDEX);
            if (PLAYER_FIELD_WATCHED_FACTION_INDEX >= 0 && updateMaskArray[PLAYER_FIELD_WATCHED_FACTION_INDEX])
            {
                updateData.EnsureActivePlayerData().WatchedFactionIndex = updates[PLAYER_FIELD_WATCHED_FACTION_INDEX].Int32Value;
            }
            int PLAYER_FIELD_COMBAT_RATING_1 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_COMBAT_RATING_1);
            if (PLAYER_FIELD_COMBAT_RATING_1 >= 0)
            {
                for (int i = 0; i < 20; i++)
                {
                    if (updateMaskArray[PLAYER_FIELD_COMBAT_RATING_1 + i])
                    {
                        updateData.EnsureActivePlayerData().CombatRatings[i] = updates[PLAYER_FIELD_COMBAT_RATING_1 + i].Int32Value;
                    }
                }
            }
            int PLAYER_FIELD_ARENA_TEAM_INFO_1_1 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_ARENA_TEAM_INFO_1_1);
            if (PLAYER_FIELD_ARENA_TEAM_INFO_1_1 >= 0)
            {
                // From 3.2 each team carries its type after the id: 7 fields, where 2.4.3 has 6.
                // Read with the 2.4.3 stride, a 3.3.5a team's 3v3 slot started one field early and
                // took the 2v2 personal rating as its team id, and every stat came from the wrong field.
                int typeShift = LegacyVersion.AddedInVersion(ClientVersionBuild.V3_2_0_10192) ? 1 : 0;
                int teamIdOffset = 0;
                //int teamMemberOffset = 1 + typeShift;
                int teamGamesWeekOffset = 2 + typeShift;
                int teamGamesSeasonOffset = 3 + typeShift;
                int teamWinsSeasonOffset = 4 + typeShift;
                int teamPersonalRatingOffset = 5 + typeShift;
                int sizePerEntry = 6 + typeShift;
                for (int i = 0; i < 3; i++)
                {
                    int startOffset = PLAYER_FIELD_ARENA_TEAM_INFO_1_1 + i * sizePerEntry;
                    
                    if (updateMaskArray[startOffset + teamIdOffset] &&
                        guid == GetSession().GameState.CurrentPlayerGuid)
                    {
                        uint teamId = GetSession().GameState.CurrentArenaTeamIds[i] = updates[startOffset + teamIdOffset].UInt32Value;

                        if (teamId != 0)
                        {
                            // A bracket the player has a team in exists from the moment the team
                            // does, before a single rated game. Without an element here there is
                            // nothing for the PvpInfo descriptor to send, so the client is never
                            // told the bracket changed and the arena panel's tile never repaints —
                            // a new team's stats are all zero, which is indistinguishable from
                            // "no team" unless the element itself is present.
                            if (updateData.EnsureActivePlayerData().PvpInfo[i] == null)
                                updateData.EnsureActivePlayerData().PvpInfo[i] = new PVPInfo();
                            updateData.EnsureActivePlayerData().PvpInfo[i].Bracket = (sbyte)i;

                            WorldPacket packet = new WorldPacket(Opcode.CMSG_ARENA_TEAM_QUERY);
                            packet.WriteUInt32(teamId);
                            SendPacketToServer(packet);

                            WorldPacket packet2 = new WorldPacket(Opcode.CMSG_ARENA_TEAM_ROSTER);
                            packet2.WriteUInt32(teamId);
                            SendPacketToServer(packet2);
                        }
                        else
                        {
                            ArenaTeamRosterResponse response = new ArenaTeamRosterResponse();
                            response.TeamSize = ModernVersion.GetArenaTeamSizeFromIndex((uint)i);
                            SendPacketToClient(response);
                        }
                    }
                    
                    if (updateMaskArray[startOffset + teamGamesWeekOffset])
                    {
                        if (updateData.EnsureActivePlayerData().PvpInfo[i] == null)
                            updateData.EnsureActivePlayerData().PvpInfo[i] = new PVPInfo();
                        updateData.EnsureActivePlayerData().PvpInfo[i].Bracket = (sbyte)i;

                        updateData.EnsureActivePlayerData().PvpInfo[i].WeeklyPlayed = updates[startOffset + teamGamesWeekOffset].UInt32Value;
                        GetSession().GameState.CurrentArenaBrackets[i].WeeklyPlayed = updates[startOffset + teamGamesWeekOffset].UInt32Value;
                    }
                    if (updateMaskArray[startOffset + teamGamesSeasonOffset])
                    {
                        if (updateData.EnsureActivePlayerData().PvpInfo[i] == null)
                            updateData.EnsureActivePlayerData().PvpInfo[i] = new PVPInfo();
                        updateData.EnsureActivePlayerData().PvpInfo[i].Bracket = (sbyte)i;

                        updateData.EnsureActivePlayerData().PvpInfo[i].SeasonPlayed = updates[startOffset + teamGamesSeasonOffset].UInt32Value;
                        GetSession().GameState.CurrentArenaBrackets[i].SeasonPlayed = updates[startOffset + teamGamesSeasonOffset].UInt32Value;
                    }
                    if (updateMaskArray[startOffset + teamWinsSeasonOffset])
                    {
                        if (updateData.EnsureActivePlayerData().PvpInfo[i] == null)
                            updateData.EnsureActivePlayerData().PvpInfo[i] = new PVPInfo();
                        updateData.EnsureActivePlayerData().PvpInfo[i].Bracket = (sbyte)i;

                        updateData.EnsureActivePlayerData().PvpInfo[i].SeasonWon = updates[startOffset + teamWinsSeasonOffset].UInt32Value;
                        GetSession().GameState.CurrentArenaBrackets[i].SeasonWon = updates[startOffset + teamWinsSeasonOffset].UInt32Value;
                    }
                    if (updateMaskArray[startOffset + teamPersonalRatingOffset])
                    {
                        if (updateData.EnsureActivePlayerData().PvpInfo[i] == null)
                            updateData.EnsureActivePlayerData().PvpInfo[i] = new PVPInfo();
                        updateData.EnsureActivePlayerData().PvpInfo[i].Bracket = (sbyte)i;

                        updateData.EnsureActivePlayerData().PvpInfo[i].Rating = updates[startOffset + teamPersonalRatingOffset].UInt32Value;
                        GetSession().GameState.CurrentArenaBrackets[i].PersonalRating = updates[startOffset + teamPersonalRatingOffset].UInt32Value;
                    }
                }
            }
            if (guid == GetSession().GameState.CurrentPlayerGuid && ModernVersion.ExpansionVersion > 1)
            {
                int PLAYER_FIELD_HONOR_CURRENCY = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_HONOR_CURRENCY);
                int PLAYER_FIELD_ARENA_CURRENCY = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_ARENA_CURRENCY);
                if (PLAYER_FIELD_HONOR_CURRENCY >= 0 && PLAYER_FIELD_ARENA_CURRENCY >= 0 &&
                   (updateMaskArray[PLAYER_FIELD_HONOR_CURRENCY] || updateMaskArray[PLAYER_FIELD_ARENA_CURRENCY]))
                {
                    // On a CreateObject the block is only written to the session cache after this
                    // returns, so hand the freshly parsed fields over rather than reading it back.
                    RefreshCurrencies(updates);
                }
            }
            int PLAYER_FIELD_MOD_MANA_REGEN = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_MOD_MANA_REGEN);
            if (PLAYER_FIELD_MOD_MANA_REGEN >= 0 && updateMaskArray[PLAYER_FIELD_MOD_MANA_REGEN])
            {
                updateData.UnitData.EnsureModPowerRegen()[0] = updates[PLAYER_FIELD_MOD_MANA_REGEN].FloatValue;
            }
            int PLAYER_FIELD_MAX_LEVEL = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_MAX_LEVEL);
            if (PLAYER_FIELD_MAX_LEVEL >= 0 && updateMaskArray[PLAYER_FIELD_MAX_LEVEL])
            {
                updateData.EnsureActivePlayerData().MaxLevel = updates[PLAYER_FIELD_MAX_LEVEL].Int32Value;
            }
            int PLAYER_FIELD_DAILY_QUESTS_1 = LegacyVersion.GetUpdateField(PlayerField.PLAYER_FIELD_DAILY_QUESTS_1);
            if (PLAYER_FIELD_DAILY_QUESTS_1 >= 0 && guid == GetSession().GameState.CurrentPlayerGuid)
            {
                for (int i = 0; i < 25; i++)
                {
                    if (updateMaskArray[PLAYER_FIELD_DAILY_QUESTS_1 + i])
                    {
                        GetSession().GameState.SetDailyQuestSlot((uint)i, updates[PLAYER_FIELD_DAILY_QUESTS_1 + i].UInt32Value);
                        updateData.EnsureActivePlayerData().HasDailyQuestsUpdate = true;
                    }
                }
            }
        }

        // GameObject Fields
        if (objectType == ObjectType.GameObject)
        {
            // Diagnostic: dump every GAMEOBJECT_* field actually set in this incoming
            // values-update mask, so we don't silently miss fields the current handler
            // doesn't read.
            //
            // The whole block is gated. The previous version reasoned about log *volume*
            // ("GO updates are infrequent vs Unit/Player") and left the work ungated, which
            // is the wrong question: Log.Print tests IsEnabled inside itself, so every
            // argument was still evaluated with Trace off. That meant a reflective
            // Enum.GetValues -- a fresh Array allocation, plus a box per element because the
            // non-generic overload enumerates as object -- and a GetUpdateField probe per
            // field, on every GameObject of every SMSG_UPDATE_OBJECT, forever.
            if (_melGoFields.IsEnabled(Microsoft.Extensions.Logging.LogLevel.Trace))
            {
                GameObjectFieldLogMessages.GameObjectIngestEnter(
                    _melGoFields, guid.Low, guid.High,
                    updateData.ObjectData.EntryID ?? -1,
                    updateData.ObjectData.DynamicFlags.HasValue ? updateData.ObjectData.DynamicFlags.Value : -1L,
                    guid.IsTransport());

                foreach (GameObjectField goField in _goFieldsForTrace)
                {
                    if (goField == GameObjectField.GAMEOBJECT_END) continue;
                    int idx = LegacyVersion.GetUpdateField(goField);
                    if (idx < 0 || idx >= updateMaskArray.Length) continue;
                    if (!updateMaskArray[idx]) continue;
                    GameObjectFieldLogMessages.GameObjectFieldIngested(
                        _melGoFields, guid.Low, goField, idx,
                        updates[idx].UInt32Value, updates[idx].Int32Value, updates[idx].FloatValue);
                }
            }

            // V3_4_3 ObjectData::DynamicFlags for non-transport GameObjects is a pure
            // GO_DYNFLAG_LO_* bitmask (low 16 bits, max 0x8000 = STATE_TRANSITION_ANIM_DONE).
            // Anim/Path-progress is NOT in the high 16 bits — TC wotlk_classic's
            // ViewerDependentValue<ObjectData::DynamicFlagsTag> computes a value made up of
            // GO_DYNFLAG_LO_STATE_TRANSITION_ANIM_DONE plus per-viewer LO flags, then
            // returns it directly. Sending high bits (e.g. legacy 3.3.5 AnimProgress=0xFFFF)
            // makes the client interpret them as unknown LO flags and disconnect with
            // reason=7 right after the next SMSG_UPDATE_OBJECT.
            //
            // Pre-V3_4_3 clients (V1_14, V2_5) keep the legacy WotLK convention where
            // GAMEOBJECT_DYN_FLAGS high 16 bits hold AnimProgress, so we still seed
            // 0xFFFF0000 for those builds — the field shape on the wire is unchanged
            // from the legacy 3.3.5 representation. Transports preserve the full 32 bits
            // on every build (TC v3.4.3 keeps the legacy semantics for transport GOs).
            const uint pathProgressMaxHi = 0xFFFF0000u;
            // V3_4_3 was excluded here after high bits were seen to disconnect the client
            // with reason=7. A native 3.4.3 Strand of the Ancients capture contradicts that
            // as a blanket rule: it seeds 0xFFFF0000 on every non-transport GameObject type
            // present — 1, 3, 5, 6, 7, 8, 10, 19, 22, 30, 31, 32, 33 and 35 — and reserves
            // real path-progress values for types 11 and 15 alone. Without the seed the
            // client treats a static GO as a path object stuck at 0% and refuses to draw it,
            // which is why Strand of the Ancients gates render as nothing (issue #184).
            // The create-only and non-transport guards below are what keep this off the
            // packets that caused the original disconnect.
            bool seedHighBits = ModernVersion.ExpansionVersion >= 3
                                && updateData.CreateData != null
                                && !guid.IsTransport();
            if (seedHighBits)
            {
                uint currentDyn = updateData.ObjectData.DynamicFlags ?? 0u;
                if ((currentDyn & pathProgressMaxHi) == 0u)
                    updateData.ObjectData.DynamicFlags = currentDyn | pathProgressMaxHi;
            }

            int GAMEOBJECT_FIELD_CREATED_BY = LegacyVersion.GetUpdateField(GameObjectField.GAMEOBJECT_FIELD_CREATED_BY);
            if (GAMEOBJECT_FIELD_CREATED_BY >= 0 && updateMaskArray[GAMEOBJECT_FIELD_CREATED_BY])
            {
                updateData.GameObjectData.CreatedBy = GetGuidValue(updates, GameObjectField.GAMEOBJECT_FIELD_CREATED_BY).To128(GetSession().GameState);
            }
            int GAMEOBJECT_DISPLAYID = LegacyVersion.GetUpdateField(GameObjectField.GAMEOBJECT_DISPLAYID);
            if (GAMEOBJECT_DISPLAYID >= 0 && updateMaskArray[GAMEOBJECT_DISPLAYID])
            {
                updateData.GameObjectData.DisplayID = updates[GAMEOBJECT_DISPLAYID].Int32Value;
            }
            int GAMEOBJECT_FLAGS = LegacyVersion.GetUpdateField(GameObjectField.GAMEOBJECT_FLAGS);
            if (GAMEOBJECT_FLAGS >= 0 && updateMaskArray[GAMEOBJECT_FLAGS])
            {
                updateData.GameObjectData.Flags = updates[GAMEOBJECT_FLAGS].UInt32Value;
            }
            int GAMEOBJECT_ROTATION = LegacyVersion.GetUpdateField(GameObjectField.GAMEOBJECT_ROTATION);
            // Classic re-release legacy enums (V1_14, V2_5, V3_3_5a) renamed the
            // 4-float rotation field to GAMEOBJECT_PARENTROTATION but the wire
            // offset and semantics are identical. Without this fallback we never
            // read rotation from cmangos / TC335 / AzerothCore — CreateData.Rotation
            // stays at its initialized identity (or worse, default zeros under the
            // pre-Identity default), which the V3_4_3 client treats as an invalid
            // quaternion and rejects with CMSG_OBJECT_UPDATE_FAILED for the whole
            // SMSG_UPDATE_OBJECT (collateral Player rejection from byte misalignment).
            // Which of the two the backend actually sent decides what the four floats mean.
            // V1_12 / V2_4_3 send GAMEOBJECT_ROTATION -- the object's own local quaternion.
            // The Classic re-releases (V1_14, V2_5, V3_3_5a) send GAMEOBJECT_PARENTROTATION,
            // which is the transport *path* rotation: the pivot the client rotates a
            // transport's animation path by. cMaNGOS SetTransportPathRotation writes it from
            // `gameobject.path_rotation` and TrinityCore / AzerothCore from
            // `gameobject_addon.parentRotation`, both defaulting to identity, while the local
            // quaternion rides packed in the movement block instead. The two are unrelated
            // values and must not be mixed.
            bool legacyRotationIsPathRotation = GAMEOBJECT_ROTATION < 0;
            if (legacyRotationIsPathRotation)
                GAMEOBJECT_ROTATION = LegacyVersion.GetUpdateField(GameObjectField.GAMEOBJECT_PARENTROTATION);
            // GameObjectData.TypeID is not populated until the GAMEOBJECT_BYTES_1 unpack
            // much further down, so anything above that point reads null off it and any
            // type test silently takes the wrong branch. Resolve the type straight out of
            // the update fields instead, mirroring the two sources that unpack uses and
            // the precedence it applies: the standalone field wins where a build has one,
            // otherwise byte 1 of the packed field cMaNGOS / TC335 / AzerothCore send.
            sbyte? ResolveLegacyGameObjectTypeId()
            {
                int typeField = LegacyVersion.GetUpdateField(GameObjectField.GAMEOBJECT_TYPE_ID);
                if (typeField >= 0 && updateMaskArray[typeField])
                    return (sbyte)updates[typeField].Int32Value;

                int bytes1Field = LegacyVersion.GetUpdateField(GameObjectField.GAMEOBJECT_BYTES_1);
                if (bytes1Field >= 0 && updateMaskArray[bytes1Field])
                    return (sbyte)((updates[bytes1Field].UInt32Value >> 8) & 0xFF);

                return null;
            }

            // A transport's ParentRotation can arrive one packet after its create, and the
            // client keeps whatever the first create said through every re-create. TrinityCore's
            // Strand of the Ancients ResetObjs adds a boat to the map -- which broadcasts its
            // create to anyone already in range -- and only then calls
            // SetParentRotation(0, 0, 1, ~0) on it (BattlegroundSA.cpp), so that first create
            // carries GameObject::Create's default and the correction follows as a Values with
            // PARENTROTATION z and w. ParentRotation is what the client rotates the transport's
            // path by: left stale, the boat carries its riders off in the wrong direction
            // (reproduced by forcing the stale value on a good boat -- it sailed north instead
            // of south). Unmasked components come from the field cache the read above just
            // refreshed. Tracked transports only; for a destructible building this slot is a
            // model id, not a rotation.
            if (GAMEOBJECT_ROTATION >= 0 && updateData.CreateData == null
                && ModernVersion.IsWotLKClassicOrLater)
            {
                // Mask bits first: almost no Values touches rotation, and the registry
                // lookup behind them is the only cost worth avoiding on the common path.
                bool rotationChanged = false;
                for (int i = 0; i < 4; i++)
                    rotationChanged |= updateMaskArray[GAMEOBJECT_ROTATION + i];
                if (rotationChanged && GetSession().GameState.SynthesizedTransports.ContainsKey(guid))
                {
                    var cached = GetSession().GameState.GetCachedObjectFieldsLegacy(guid);
                    var parentRotation = updateData.GameObjectData.ParentRotation;
                    for (int i = 0; i < 4; i++)
                    {
                        int index = GAMEOBJECT_ROTATION + i;
                        if (updateMaskArray[index])
                            parentRotation[i] = updates[index].FloatValue;
                        else if (cached != null && cached.TryGetValue(index, out var field))
                            parentRotation[i] = field.FloatValue;
                        else
                            parentRotation[i] = i == 3 ? 1f : 0f;
                    }
                    if (_melGoFields.IsEnabled(Microsoft.Extensions.Logging.LogLevel.Trace))
                        TransportLogMessages.ParentRotationForwarded(_melGoFields, guid.Low, guid.GetEntry(),
                            parentRotation[0]!.Value, parentRotation[1]!.Value,
                            parentRotation[2]!.Value, parentRotation[3]!.Value);
                }
            }

            if (GAMEOBJECT_ROTATION >= 0 && updateData.CreateData != null && updateData.CreateData.MoveInfo != null)
            {
                var liveRotation = updateData.CreateData.Rotation;
                int rotationMask = 0;
                for (int i = 0; i < 4; i++)
                {
                    if (updateMaskArray[GAMEOBJECT_ROTATION + i])
                    {
                        updateData.CreateData.Rotation[i] = updates[GAMEOBJECT_ROTATION + i].FloatValue;
                        rotationMask |= 1 << i;
                    }
                }
                // Sanitize: if the server sent all-zero rotation, snap to identity
                // so the client doesn't reject a non-unit quaternion.
                var r = updateData.CreateData.Rotation;
                if (r.X == 0f && r.Y == 0f && r.Z == 0f && r.W == 0f)
                    updateData.CreateData.Rotation = Quaternion.Identity;

                // V3_4_3 split rotation into two distinct fields:
                //   1. GameObjectData.ParentRotation — the stored placement quaternion
                //   2. MovementUpdate HasRotation block — the live world-space rotation
                // CypherCore reference for entry 191747 (Acherus Runeforge) shows these
                // can disagree: ParentRotation=(0,0,0.292,0.956) (cMangos's quaternion)
                // vs live Rotation=(0,0,-0.472,0.882) (derived from orientation 5.3 rad).
                // cMangos's GAMEOBJECT_PARENTROTATION is the right value for ParentRotation;
                // for live Rotation we re-derive from MoveInfo.Position.Orientation so the
                // visible facing matches the orientation field (cMangos's stored quaternion
                // is desynced for some entries — runeforge faces 34° instead of 304°).
                if (ModernVersion.ExpansionVersion >= 3)
                {
                    var rot = updateData.CreateData.Rotation;
                    // Destructible buildings do not carry a rotation here at all — the client
                    // reinterprets this field as a DestructibleModelData id. Their facing rides
                    // in the live rotation block instead. See SetDestructibleParentRotation and
                    // issue #184. Reached only on V3_4_3 (ExpansionVersion >= 3); type 33 does
                    // not exist before WotLK, and V1_14 / V2_5 never enter this block.
                    //
                    // ParentRotation is a pre-allocated float?[4] on GameObjectData — write
                    // through it rather than handing it a fresh array per create.
                    var parentRotation = updateData.GameObjectData.ParentRotation;
                    if (ResolveLegacyGameObjectTypeId() == (sbyte)GameObjectTypeModern.DestructibleBuilding)
                    {
                        SetDestructibleParentRotation(parentRotation,
                            (uint)(updateData.ObjectData.EntryID ?? 0), updateData.GameObjectData.DisplayID);
                    }
                    else if (legacyRotationIsPathRotation)
                    {
                        // Read the path rotation straight out of the update fields rather than
                        // off `rot`. A legacy create block only carries the components the
                        // update mask marks as set, and a component the backend left at zero is
                        // never marked -- so every zero in the path rotation would otherwise
                        // keep whatever the live movement quaternion held in that slot. The
                        // Deeprun Tram cars ship parentRotation (0,0,1,0): only z is masked, and
                        // the unmasked w inherited the live 0.707106, which tilts the pivot and
                        // sends the car through the wall (issue seen on AzerothCore, PR #261).
                        // Same failure the Values path above already guards against for the
                        // Strand of the Ancients gunships.
                        var cached = GetSession().GameState.GetCachedObjectFieldsLegacy(guid);
                        bool allZero = true;
                        for (int i = 0; i < 4; i++)
                        {
                            int index = GAMEOBJECT_ROTATION + i;
                            float value;
                            if (updateMaskArray[index])
                                value = updates[index].FloatValue;
                            else if (cached != null && cached.TryGetValue(index, out var field))
                                value = field.FloatValue;
                            else
                                value = 0f;
                            parentRotation[i] = value;
                            allZero &= value == 0f;
                        }
                        // An all-zero quaternion is not a rotation; both backends default the
                        // path rotation to identity, so that is what an empty field means.
                        if (allZero)
                            parentRotation[3] = 1f;
                    }
                    else
                    {
                        parentRotation[0] = rot.X;
                        parentRotation[1] = rot.Y;
                        parentRotation[2] = rot.Z;
                        parentRotation[3] = rot.W;
                    }

                    if (_melGoFields.IsEnabled(Microsoft.Extensions.Logging.LogLevel.Trace))
                        TransportLogMessages.ParentRotationOnCreate(_melGoFields, guid.Low, guid.GetEntry(), rotationMask,
                            (rotationMask & 1) != 0 ? updates[GAMEOBJECT_ROTATION].FloatValue : 0f,
                            (rotationMask & 2) != 0 ? updates[GAMEOBJECT_ROTATION + 1].FloatValue : 0f,
                            (rotationMask & 4) != 0 ? updates[GAMEOBJECT_ROTATION + 2].FloatValue : 0f,
                            (rotationMask & 8) != 0 ? updates[GAMEOBJECT_ROTATION + 3].FloatValue : 0f,
                            liveRotation.X, liveRotation.Y, liveRotation.Z, liveRotation.W,
                            parentRotation[0] ?? 0f, parentRotation[1] ?? 0f,
                            parentRotation[2] ?? 0f, parentRotation[3] ?? 0f);

                    float ori = updateData.CreateData.MoveInfo.Value.Orientation;
                    updateData.CreateData.Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, ori);
                }

                // Fix for invalid movement of Deeprun Tram, some carts were going through the wall (in the opposite direction)
                //
                // Both switches below are hardcoded corrections reverse-engineered in 2022 from
                // what a cMaNGOS backend sends to a V1_14 client, and they are keyed on entry id
                // -- which makes them wrong wherever a backend's spawn data differs. It does:
                // cMaNGOS spawns 176085 with the reversed orientation, TrinityCore / AzerothCore
                // spawn 176084 that way instead, so the flip list corrects the wrong car there.
                //
                // V3_4_3 does not need either of them. It reads ParentRotation straight off the
                // backend's own path rotation above, and all three 3.3.5a backends ship the same
                // (0, 0, 1, ~0) pivot for all six cars -- the value a native 3.4.3 server sends
                // from its own gameobject_addon, verified against Wrathion. Applying a 180 degree
                // yaw on top of a correct pivot double-corrects, and overwriting the pivot with a
                // literal throws away exactly the data that just arrived. Skip both and the wire
                // matches native; V1_14 / V2_5 keep the behaviour that makes trams work for them.
                // Entry IDs of Trams:
                const int tramSouthEastmost = 176080;
                const int tramNorthMiddle = 176081;
                const int tramSouthMiddle = 176082;
                const int tramSouthWestmost = 176083;
                const int tramNorthWestmost = 176084;
                const int tramNorthEastmost = 176085;
                const int zangarmarshElevator = 183177;

                if (ModernVersion.ExpansionVersion < 3)
                {
                    switch (updateData.ObjectData.EntryID)
                    {
                        case tramSouthEastmost:
                        case tramNorthWestmost:
                        case tramNorthEastmost:
                        {
                            var rot = updateData.CreateData.Rotation.AsEulerAngles();
                            rot.Yaw *= -1; // Rotate the cart content by 180°, so players who stand on the left side of the cart are actually on the left side
                            updateData.CreateData.Rotation = rot.AsQuaternion();
                            break;
                        }
                    }

                    switch (updateData.ObjectData.EntryID)
                    {
                        case tramNorthMiddle:
                        case tramSouthMiddle:
                        case tramSouthWestmost:
                        case tramNorthEastmost:
                        {
                            // Quaternion to rotate the pivot point of the transport movement by 180°
                            SetParentRotation(updateData.GameObjectData.ParentRotation, -4.371139E-08f, 0f, 1f, 0f);
                            break;
                        }
                        case zangarmarshElevator:
                        {
                            // Super weird angle -88°
                            SetParentRotation(updateData.GameObjectData.ParentRotation, 0f, 0f, -0.69465846f, 0.7193397f);
                            break;
                        }
                    }
                }
            }
            // 3.3.5a packs four bytes into the GAMEOBJECT_BYTES_1 uint32:
            //   byte 0 = State, byte 1 = TypeID, byte 2 = ArtKit, byte 3 = AnimProgress
            // cmangos / TC335 / AzerothCore ship the packed field instead of the per-byte
            // individual UpdateFields, so without this unpacker State and TypeID stay null
            // and WriteCreateGameObjectData writes TypeID=0 (= GAMEOBJECT_TYPE_DOOR). The
            // V3_4_3 client then rejects the create with CMSG_OBJECT_UPDATE_FAILED, taking
            // out other objects in the same SMSG_UPDATE_OBJECT (incl. the player) via byte
            // misalignment. Per fork research:
            //   X:\Programming\HermesProxy-WOTLK\research\transport_crash_investigation.md
            // The TC343 GameObjectData renamed byte 3 from AnimProgress -> PercentHealth.
            int GAMEOBJECT_BYTES_1 = LegacyVersion.GetUpdateField(GameObjectField.GAMEOBJECT_BYTES_1);
            if (GAMEOBJECT_BYTES_1 >= 0 && updateMaskArray[GAMEOBJECT_BYTES_1])
            {
                uint packed = updates[GAMEOBJECT_BYTES_1].UInt32Value;
                updateData.GameObjectData.State         = (sbyte)(packed & 0xFF);
                updateData.GameObjectData.TypeID        = (sbyte)((packed >> 8) & 0xFF);
                updateData.GameObjectData.ArtKit        = (byte)((packed >> 16) & 0xFF);
                // V3_4_3.54261 renamed the byte-3 slot from AnimProgress (0..255 anim
                // phase) to PercentHealth (0..100 destructible HP); the legacy server's
                // AnimProgress value (e.g. 255/149/110 for static chests) reads as invalid
                // HP and the V3_4_3 client may treat the GO as damaged/destroyed and
                // refuse interaction. For 3.4.3 we drop the byte entirely and let the
                // writer's `?? 0` fallback emit 0. V1_14 / V2_5 still use the legacy
                // AnimProgress semantics, so propagate byte 3 unchanged for those builds.
                //
                // Destructible buildings (type 33) are the exception: there the legacy byte
                // genuinely is health — TrinityCore writes Health * 255 / MaxHealth, 255 when
                // intact, 0 when destroyed. Dropping it told the client every gate, wall and
                // rack was destroyed, and their destroyed variant draws nothing.
                //
                // Pass the byte through unchanged. The field is 0..255 on this build, not the
                // 0..100 the comment above once assumed: a native 3.4.3 server sends 255 for
                // every intact type-33 object (verified against a Strand of the Ancients
                // capture, 8 of 8). Rescaling to 0..100 would leave an intact gate at 100/255.
                // See issue #184.
                if (!ModernVersion.IsWotLKClassicOrLater
                    || updateData.GameObjectData.TypeID == (sbyte)GameObjectTypeModern.DestructibleBuilding)
                    updateData.GameObjectData.PercentHealth = (byte)((packed >> 24) & 0xFF);
            }
            int GAMEOBJECT_STATE = LegacyVersion.GetUpdateField(GameObjectField.GAMEOBJECT_STATE);
            if (GAMEOBJECT_STATE >= 0 && updateMaskArray[GAMEOBJECT_STATE])
            {
                updateData.GameObjectData.State = (sbyte)updates[GAMEOBJECT_STATE].Int32Value;
            }
            int GAMEOBJECT_DYN_FLAGS = LegacyVersion.GetUpdateField(GameObjectField.GAMEOBJECT_DYN_FLAGS);
            // V3_3_5a (cMangos / TrinityCore wotlk_classic) renamed the field to
            // GAMEOBJECT_DYNAMIC. Wire offset and semantics are identical to
            // V1_12 / V2_4_3 GAMEOBJECT_DYN_FLAGS — without this fallback the
            // legacy server's per-player Activate/Sparkle bits are silently
            // dropped, which makes quest GameObjects (chests, herbs, etc.)
            // appear inert on the V3_4_3 client.
            if (GAMEOBJECT_DYN_FLAGS < 0)
                GAMEOBJECT_DYN_FLAGS = LegacyVersion.GetUpdateField(GameObjectField.GAMEOBJECT_DYNAMIC);
            if (GAMEOBJECT_DYN_FLAGS >= 0 && updateMaskArray[GAMEOBJECT_DYN_FLAGS])
            {
                uint legacyRaw = updates[GAMEOBJECT_DYN_FLAGS].UInt32Value;

                // V3_4_3 non-transport GO ObjectData::DynamicFlags is a low-16-bit
                // GO_DYNFLAG_LO_* bitmask only — high 16 bits in legacy 3.3.5 hold
                // AnimProgress and have no V3_4_3 equivalent in this field. Strip them
                // so the client sees a valid bitmask (otherwise it disconnects with
                // reason=7 right after consuming the SMSG_UPDATE_OBJECT).
                // Type 11 transports from TrinityCore / AzerothCore are intentionally not
                // treated as transports here: their high 16 bits carry a path-progress
                // fraction that free-runs while the server never actually relocates the
                // object (GameObject::Update advances Transport.PathProgress with the
                // GameObjectRelocation call commented out), so forwarding it renders the
                // boat away from where the server places players on it.
                bool isTransport = guid.IsTransport();
                bool stripHighBits = ModernVersion.IsWotLKClassicOrLater
                                     && !isTransport;
                uint effectiveLegacyRaw = stripHighBits ? (legacyRaw & 0x0000FFFFu) : legacyRaw;

                uint oldValue = 0;
                string oldDynSource;
                if (updateData.ObjectData.DynamicFlags != null)
                {
                    oldValue = (uint)updateData.ObjectData.DynamicFlags;
                    oldDynSource = "cache";
                }
                else if (!isTransport)
                {
                    // Every non-transport GameObject carries all-ones in the high 16 bits:
                    // pre-V3_4_3 clients read them as the legacy AnimProgress, and a native
                    // 3.4.3 server sends the same 0xFFFF0000 on every non-transport type it
                    // spawns, reserving real path-progress values for types 11 and 15.
                    //
                    // V3_4_3 used to be excluded here, which only mattered on a Values
                    // update: the create-time seed above is guarded on CreateData, so a
                    // Values update carrying GAMEOBJECT_DYNAMIC took this path with no seed
                    // and published DynamicFlags=0, overwriting the 0xFFFF0000 the create
                    // had established one packet earlier. The client then reads the object
                    // as a path object stuck at 0% and stops drawing it.
                    //
                    // That is what kept Strand of the Ancients and Wintergrasp destructible
                    // buildings invisible (issue #184) long after every field in the create
                    // block had been matched to native byte for byte — the create was
                    // always right and was being undone immediately afterwards. Native
                    // sends no DynamicFlags at all in that Values update.
                    //
                    // The legacy high bits are still stripped above via stripHighBits, so
                    // this restores the constant seed only and never forwards the arbitrary
                    // AnimProgress values behind the original reason=7 disconnect.
                    oldValue = pathProgressMaxHi;
                    oldDynSource = "fallback";
                }
                else
                {
                    oldDynSource = "transport0";
                }

                // CastFlags remaps by enum name, so anything outside the named low-16
                // bitmask is dropped. For a transport the high 16 bits are the path
                // progress fraction the client animates from (AzerothCore
                // GameObject.cpp:2835-2838 writes uint16 dynFlags then int16 pathProgress),
                // so carry them across verbatim instead of losing them to the remap.
                GameObjectDynamicFlagsLegacy flags = (GameObjectDynamicFlagsLegacy)(effectiveLegacyRaw & 0x0000FFFFu);
                uint newLow = (uint)flags.CastFlags<GameObjectDynamicFlagsLegacy, GameObjectDynamicFlagsModern>();
                uint preservedHigh = isTransport ? (effectiveLegacyRaw & 0xFFFF0000u) : 0u;
                updateData.ObjectData.DynamicFlags = (oldValue | preservedHigh | newLow);
                UpdateHandlerLogMessages.GameObjectDynamicFlags(_melUpdateValues, guid.Low, guid.High,
                    updateData.ObjectData.EntryID, legacyRaw, effectiveLegacyRaw, flags, newLow, preservedHigh,
                    oldValue, oldDynSource, updateData.ObjectData.DynamicFlags.Value);
            }
            int GAMEOBJECT_FACTION = LegacyVersion.GetUpdateField(GameObjectField.GAMEOBJECT_FACTION);
            if (GAMEOBJECT_FACTION >= 0 && updateMaskArray[GAMEOBJECT_FACTION])
            {
                updateData.GameObjectData.FactionTemplate = updates[GAMEOBJECT_FACTION].Int32Value;
            }
            int GAMEOBJECT_TYPE_ID = LegacyVersion.GetUpdateField(GameObjectField.GAMEOBJECT_TYPE_ID);
            if (GAMEOBJECT_TYPE_ID >= 0 && updateMaskArray[GAMEOBJECT_TYPE_ID])
            {
                updateData.GameObjectData.TypeID = (sbyte)updates[GAMEOBJECT_TYPE_ID].Int32Value;
            }
            int GAMEOBJECT_LEVEL = LegacyVersion.GetUpdateField(GameObjectField.GAMEOBJECT_LEVEL);
            if (GAMEOBJECT_LEVEL >= 0 && updateMaskArray[GAMEOBJECT_LEVEL])
            {
                updateData.GameObjectData.Level = updates[GAMEOBJECT_LEVEL].Int32Value;
            }
            int GAMEOBJECT_ARTKIT = LegacyVersion.GetUpdateField(GameObjectField.GAMEOBJECT_ARTKIT);
            if (GAMEOBJECT_ARTKIT >= 0 && updateMaskArray[GAMEOBJECT_ARTKIT])
            {
                updateData.GameObjectData.ArtKit = (byte)updates[GAMEOBJECT_ARTKIT].UInt32Value;
            }

            // Every GameObject update, create and Values alike, in one line and one shape so
            // the two can be diffed against each other and against a native capture. The
            // create path already had traces; the Values path did not, which is how a Values
            // delta republishing DynamicFlags=0 one packet after a byte-correct create stayed
            // invisible for the whole of issue #184.
            if (_melGoFields.IsEnabled(Microsoft.Extensions.Logging.LogLevel.Trace))
            {
                var go = updateData.GameObjectData;
                var rot = go.ParentRotation;
                GameObjectFieldLogMessages.GameObjectFieldsPublished(
                    _melGoFields,
                    updateData.CreateData != null ? "Create" : "Values",
                    guid.Low,
                    guid.GetEntry(),
                    go.TypeID ?? -1,
                    updateData.ObjectData.DynamicFlags ?? 0u,
                    go.Flags ?? 0u,
                    go.DisplayID ?? -1,
                    go.State ?? -1,
                    go.PercentHealth ?? -1,
                    rot?[0] ?? 0f, rot?[1] ?? 0f, rot?[2] ?? 0f, rot?[3] ?? 0f,
                    go.FactionTemplate ?? -1,
                    go.Level ?? -1);
            }
        }

        // DynamicObject Fields
        if (objectType == ObjectType.DynamicObject)
        {
            int DYNAMICOBJECT_CASTER = LegacyVersion.GetUpdateField(DynamicObjectField.DYNAMICOBJECT_CASTER);
            if (DYNAMICOBJECT_CASTER >= 0 && updateMaskArray[DYNAMICOBJECT_CASTER])
            {
                updateData.DynamicObjectData.Caster = GetGuidValue(updates, DynamicObjectField.DYNAMICOBJECT_CASTER).To128(GetSession().GameState);
            }
            int DYNAMICOBJECT_SPELLID = LegacyVersion.GetUpdateField(DynamicObjectField.DYNAMICOBJECT_SPELLID);
            if (DYNAMICOBJECT_SPELLID >= 0 && updateMaskArray[DYNAMICOBJECT_SPELLID])
            {
                updateData.DynamicObjectData.SpellID = updates[DYNAMICOBJECT_SPELLID].Int32Value;
                updateData.DynamicObjectData.SpellXSpellVisualID = (int)GameData.GetSpellVisual((uint)updateData.DynamicObjectData.SpellID);
                if (IsCataLegacy && IsRaidMarkerSpell(updateData.DynamicObjectData.SpellID.Value))
                {
                    // The 4.4.2 client draws each world marker itself, from SMSG_RAID_MARKERS_CHANGED;
                    // the object's own visual drew it a second time on the same spot.
                    updateData.DynamicObjectData.SpellXSpellVisualID = 0;
                    if (updateData.CreateData?.MoveInfo is { } markerAt)
                        NoteRaidMarker(updateData.DynamicObjectData.SpellID.Value, markerAt.Position);
                }
            }
            int DYNAMICOBJECT_RADIUS = LegacyVersion.GetUpdateField(DynamicObjectField.DYNAMICOBJECT_RADIUS);
            if (DYNAMICOBJECT_RADIUS >= 0 && updateMaskArray[DYNAMICOBJECT_RADIUS])
            {
                updateData.DynamicObjectData.Radius = updates[DYNAMICOBJECT_RADIUS].FloatValue;
            }
        }

        // Corpse Fields
        if (objectType == ObjectType.Corpse)
        {
            int CORPSE_FIELD_OWNER = LegacyVersion.GetUpdateField(CorpseField.CORPSE_FIELD_OWNER);
            if (CORPSE_FIELD_OWNER >= 0 && updateMaskArray[CORPSE_FIELD_OWNER])
            {
                updateData.CorpseData.Owner = GetGuidValue(updates, CorpseField.CORPSE_FIELD_OWNER).To128(GetSession().GameState);
            }
            int CORPSE_FIELD_DISPLAY_ID = LegacyVersion.GetUpdateField(CorpseField.CORPSE_FIELD_DISPLAY_ID);
            if (CORPSE_FIELD_DISPLAY_ID >= 0 && updateMaskArray[CORPSE_FIELD_DISPLAY_ID])
            {
                updateData.CorpseData.DisplayID = updates[CORPSE_FIELD_DISPLAY_ID].UInt32Value;
            }
            int CORPSE_FIELD_ITEM = LegacyVersion.GetUpdateField(CorpseField.CORPSE_FIELD_ITEM);
            if (CORPSE_FIELD_ITEM >= 0)
            {
                for (int i = 0; i < 19; i++)
                {
                    if (updateMaskArray[CORPSE_FIELD_ITEM + i])
                        updateData.CorpseData.Items[i] = updates[CORPSE_FIELD_ITEM + i].UInt32Value;
                }
            }
            int CORPSE_FIELD_BYTES_1 = LegacyVersion.GetUpdateField(CorpseField.CORPSE_FIELD_BYTES_1);
            if (CORPSE_FIELD_BYTES_1 >= 0 && updateMaskArray[CORPSE_FIELD_BYTES_1])
            {
                updateData.CorpseData.RaceId = (byte)((updates[CORPSE_FIELD_BYTES_1].UInt32Value >> 8) & 0xFF);
                updateData.CorpseData.SexId = (byte)((updates[CORPSE_FIELD_BYTES_1].UInt32Value >> 16) & 0xFF);
                byte skin = (byte)((updates[CORPSE_FIELD_BYTES_1].UInt32Value >> 24) & 0xFF);

                int CORPSE_FIELD_BYTES_2 = LegacyVersion.GetUpdateField(CorpseField.CORPSE_FIELD_BYTES_2);
                if (CORPSE_FIELD_BYTES_2 >= 0 && updateMaskArray[CORPSE_FIELD_BYTES_2])
                {
                    byte face = (byte)(updates[CORPSE_FIELD_BYTES_2].UInt32Value & 0xFF);
                    byte hairStyle = (byte)((updates[CORPSE_FIELD_BYTES_2].UInt32Value >> 8) & 0xFF);
                    byte hairColor = (byte)((updates[CORPSE_FIELD_BYTES_2].UInt32Value >> 16) & 0xFF);
                    byte facialHair = (byte)((updates[CORPSE_FIELD_BYTES_2].UInt32Value >> 24) & 0xFF);

                    var customizations = CharacterCustomizations.ConvertLegacyCustomizationsToModern((Race)updateData.CorpseData.RaceId, (Gender)updateData.CorpseData.SexId, (byte)skin, (byte)face, (byte)hairStyle, (byte)hairColor, (byte)facialHair);
                    for (int i = 0; i < 5; i++)
                    {
                        updateData.CorpseData.Customizations[i] = customizations[i];
                    }
                }
            }
            int CORPSE_FIELD_GUILD = LegacyVersion.GetUpdateField(CorpseField.CORPSE_FIELD_GUILD);
            if (CORPSE_FIELD_GUILD >= 0 && updateMaskArray[CORPSE_FIELD_GUILD])
            {
                updateData.CorpseData.GuildGUID = WowGuid128.CreateGuildOrEmpty(updates[CORPSE_FIELD_GUILD].UInt32Value);
            }
            int CORPSE_FIELD_FLAGS = LegacyVersion.GetUpdateField(CorpseField.CORPSE_FIELD_FLAGS);
            if (CORPSE_FIELD_FLAGS >= 0 && updateMaskArray[CORPSE_FIELD_FLAGS])
            {
                updateData.CorpseData.Flags = updates[CORPSE_FIELD_FLAGS].UInt32Value;

                // These flags have a different meaning in modern client.
                if (updateData.CorpseData.Flags.GetValueOrDefault().HasAnyFlag((uint)CorpseFlags.HideHelm))
                {
                    updateData.CorpseData.Flags &= ~(uint)CorpseFlags.HideHelm;
                    updateData.CorpseData.Items[EquipmentSlot.Head] = null;
                }
                if (updateData.CorpseData.Flags.GetValueOrDefault().HasAnyFlag((uint)CorpseFlags.HideCloak))
                {
                    updateData.CorpseData.Flags &= ~(uint)CorpseFlags.HideCloak;
                    updateData.CorpseData.Items[EquipmentSlot.Cloak] = null;
                }
            }
            int CORPSE_FIELD_DYNAMIC_FLAGS = LegacyVersion.GetUpdateField(CorpseField.CORPSE_FIELD_DYNAMIC_FLAGS);
            if (CORPSE_FIELD_DYNAMIC_FLAGS >= 0 && updateMaskArray[CORPSE_FIELD_DYNAMIC_FLAGS])
            {
                updateData.CorpseData.DynamicFlags = updates[CORPSE_FIELD_DYNAMIC_FLAGS].UInt32Value;
            }
        }
    }

    // Dump the rendering-relevant Values fields for NPCBot creatures so we can debug the
    // "hired bot is invisible until I mount" reports. Triggered for any Creature CreateObject
    // whose legacy entry sits in the NPCBot range (>= 70000) so the trace stays quiet for
    // regular world creatures.
    private static void TraceNpcBotCreateObject(string source, WowGuid64 oldGuid, WowGuid128 guid, ObjectUpdate updateData)
    {
        // Cheap gates first — bail before doing any string work when the trace sink is off
        // or the object isn't in the NPCBot entry range.
        if (!Log.IsTraceEnabled)
            return;

        if (oldGuid.GetHighType() != HighGuidType.Creature)
            return;

        uint entry = oldGuid.GetEntry();
        if (entry < 70000)
            return;

        var u = updateData.UnitData;
        var o = updateData.ObjectData;
        var pos = updateData.CreateData?.MoveInfo?.Position;

        Log.Print(LogType.Trace,
            $"[NpcBotTrace][{source}] guid={guid} entry={entry} " +
            $"DisplayID={u?.DisplayID?.ToString() ?? "null"} " +
            $"NativeDisplayID={u?.NativeDisplayID?.ToString() ?? "null"} " +
            $"MountDisplayID={u?.MountDisplayID?.ToString() ?? "null"} " +
            $"Race={u?.RaceId?.ToString() ?? "null"} " +
            $"Class={u?.ClassId?.ToString() ?? "null"} " +
            $"Sex={u?.SexId?.ToString() ?? "null"} " +
            $"Faction={u?.FactionTemplate?.ToString() ?? "null"} " +
            $"Flags=0x{(u?.Flags ?? 0):X8} " +
            $"Flags2=0x{(u?.Flags2 ?? 0):X8} " +
            $"Bounding={u?.BoundingRadius?.ToString("F3") ?? "null"} " +
            $"CombatReach={u?.CombatReach?.ToString("F3") ?? "null"} " +
            $"Scale={o?.Scale?.ToString("F3") ?? "null"} " +
            $"DynFlags=0x{(o?.DynamicFlags ?? 0):X8} " +
            $"CreatedBy={u?.CreatedBy?.ToString() ?? "null"} " +
            $"SummonedBy={u?.SummonedBy?.ToString() ?? "null"} " +
            $"Charm={u?.Charm?.ToString() ?? "null"} " +
            $"CharmedBy={u?.CharmedBy?.ToString() ?? "null"} " +
            $"Pos=({pos?.X.ToString("F2") ?? "?"},{pos?.Y.ToString("F2") ?? "?"},{pos?.Z.ToString("F2") ?? "?"})");
    }
}
