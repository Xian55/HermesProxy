using Framework;
using Framework.Logging;
using HermesProxy.Enums;
using HermesProxy.World.Dispatch;
using HermesProxy.World.Enums;
using HermesProxy.World.Objects;
using HermesProxy.World.Outbox;
using HermesProxy.World.Server;
using HermesProxy.World.Server.Packets;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.InteropServices;

namespace HermesProxy.World.Client;

public partial class WorldClient
{
    // The client applies cooldown history only after SMSG_SEND_UNLEARN_SPELLS, which the handler
    // below sends itself on vanilla and the legacy server sends on later builds. A backend that
    // never sends it still gets the cooldowns, late.
    private static readonly HoldOptions SpellHistoryHold = new(
        Timeout: TimeSpan.FromSeconds(5), OnTimeout: OutboxTimeoutAction.Release);

    // Handlers for SMSG opcodes coming the legacy world server
    [HandlesSmsg(Opcode.SMSG_SEND_KNOWN_SPELLS)]
    internal void HandleSendKnownSpells(WorldPacket packet)
    {
        SendKnownSpells spells = new SendKnownSpells();
        bool legacyInitialLogin = packet.ReadBool();
        spells.InitialLogin = ModernVersion.IsWotLKClassicOrLater
            ? GetSession().GameState.IsFirstEnterWorld
            : legacyInitialLogin;
        ushort spellCount = packet.ReadUInt16();
        for (ushort i = 0; i < spellCount; i++)
        {
            uint spellId;
            if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_1_0_9767))
                spellId = packet.ReadUInt32();
            else
                spellId = packet.ReadUInt16();
            spells.KnownSpells.Add(spellId);
            packet.ReadInt16();
        }

        var known = GetSession().GameState.KnownSpells;
        known.Clear();
        foreach (uint id in spells.KnownSpells)
            known.Add(id);

        SendPacketToClient(spells);

        if (ModernVersion.IsWotLKClassicOrLater)
        {
            var session = GetSession();
            if (session.GameState.CollectionFavorites == null)
                session.GameState.CollectionFavorites = session.AccountMetaDataMgr.LoadCollectionFavorites();
            SendPacketToClient(BattlePetJournal.FromSession(session.GameState));
            SendPacketToClient(AccountMountUpdate.FromSession(session.GameState));
            SendPacketToClient(AccountToyUpdate.FromSession(session.GameState));
            RestoreSummonedBattlePet(session);
        }

        ushort cooldownCount = packet.ReadUInt16();
        if (cooldownCount != 0)
        {
            // AzerothCore declares this count as m_spellCooldowns.size() up front and then
            // skips entries whose needSendToClient is false without correcting it, so the
            // count can exceed what is actually on the wire. (Its spell block just above
            // back-patches the real count; the cooldown block never does.) Trusting the
            // declared count read past the end and threw, losing every cooldown including
            // the ones that had already parsed. Bound each entry on the real payload instead.
            int entrySize = 2 + 4 + 4; // category + recoveryTime + categoryRecoveryTime
            entrySize += LegacyVersion.AddedInVersion(ClientVersionBuild.V3_1_0_9767) ? 4 : 2;  // spellId
            entrySize += LegacyVersion.AddedInVersion(ClientVersionBuild.V4_2_2_14545) ? 4 : 2; // itemId

            SendSpellHistory histories = new SendSpellHistory();
            for (ushort i = 0; i < cooldownCount; i++)
            {
                if (!packet.CanRead(entrySize))
                {
                    Log.Print(LogType.Warn,
                        $"SMSG_SEND_KNOWN_SPELLS declared {cooldownCount} cooldowns but only {histories.Entries.Count} are present; keeping those.");
                    break;
                }

                SpellHistoryEntry history = new SpellHistoryEntry();

                uint spellId;
                if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_1_0_9767))
                    spellId = packet.ReadUInt32();
                else
                    spellId = packet.ReadUInt16();
                history.SpellID = spellId;

                uint itemId;
                if (LegacyVersion.AddedInVersion(ClientVersionBuild.V4_2_2_14545))
                    itemId = packet.ReadUInt32();
                else
                    itemId = packet.ReadUInt16();
                history.ItemID = itemId;

                history.Category = packet.ReadUInt16();
                history.RecoveryTime = packet.ReadInt32();
                history.CategoryRecoveryTime = packet.ReadInt32();

                histories.Entries.Add(history);
            }
            if (histories.Entries.Count > 0)
                GetSession().ToClient.After(Opcode.SMSG_SEND_UNLEARN_SPELLS, histories, SpellHistoryHold);
        }

        // These packets don't exist in Vanilla.
        if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_0_1_6180))
        {
            SendPacketToClient(new SendUnlearnSpells());
            SendPacketToClient(new SendSpellCharges());
        }
    }

    void RestoreSummonedBattlePet(GlobalSessionData session)
    {
        uint speciesId = session.GameState.CurrentPlayerStorage?.Settings?.LastSummonedPetSpecies ?? 0;
        if (speciesId == 0 || !GameData.TryGetSummonSpellForSpecies(speciesId, out uint spellId))
            return;
        if (!session.GameState.KnownSpells.Contains(spellId))
            return;

        var guid = WowGuid128.Create(HighGuidType703.BattlePet, speciesId);
        session.GameState.SummonedBattlePetGuid = guid;
        session.GameState.BattlePetGuidToSummonSpell[guid] = spellId;

        WorldPacket cast = new WorldPacket(Opcode.CMSG_CAST_SPELL);
        cast.WriteUInt8(0);
        cast.WriteUInt32(spellId);
        if (IsCataLegacy)
            cast.WriteUInt32(0);                // Misc
        cast.WriteUInt8(0);
        cast.WriteUInt32(0);
        SendPacketToServer(cast);
        CollectionSync.SendSummonedBattlePet(session);
    }

    [HandlesSmsg(Opcode.SMSG_SUPERCEDED_SPELLS)]
    internal void HandleSupercededSpells(WorldPacket packet)
    {
        SupercededSpells spells = new SupercededSpells();
        uint spellId;
        uint supercededId;
        if (IsCataLegacy)
        {
            // 4.3.4 names the new spell first, 3.3.5a the old one
            spellId = packet.ReadUInt32();
            supercededId = packet.ReadUInt32();
        }
        else if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
        {
            supercededId = packet.ReadUInt32();
            spellId = packet.ReadUInt32();
        }
        else
        {
            supercededId = packet.ReadUInt16();
            spellId = packet.ReadUInt16();
        }
        spells.SpellID.Add(spellId);
        spells.Superceded.Add(supercededId);
        SendPacketToClient(spells);
    }

    [HandlesSmsg(Opcode.SMSG_LEARNED_SPELL)]
    internal void HandleLearnedSpell(WorldPacket packet)
    {
        LearnedSpells spells = new LearnedSpells();
        uint spellId = packet.ReadUInt32();
        spells.Spells.Add(spellId);
        GetSession().GameState.KnownSpells.Add(spellId);
        SendPacketToClient(spells);

        if (ModernVersion.IsWotLKClassicOrLater)
        {
            if (GameData.TryGetBattlePetSpecies(spellId, out _))
                SendPacketToClient(BattlePetJournal.FromSession(GetSession().GameState));
            else if (GameData.MountSpells.Contains(spellId))
                SendPacketToClient(AccountMountUpdate.FromSession(GetSession().GameState));
            CollectionSync.RefreshUsableToys(GetSession());
        }
    }

    [HandlesSmsg(Opcode.SMSG_SEND_UNLEARN_SPELLS)]
    internal void HandleSendUnlearnSpells(WorldPacket packet)
    {
        SendUnlearnSpells spells = new SendUnlearnSpells();
        uint spellCount = packet.ReadUInt32();
        for (uint i = 0; i < spellCount; i++)
        {
            uint spellId = packet.ReadUInt32();
            spells.Spells.Add(spellId);
        }
        SendPacketToClient(spells);
    }

    [HandlesSmsg(Opcode.SMSG_UNLEARNED_SPELLS)]
    internal void HandleUnlearnedSpells(WorldPacket packet)
    {
        UnlearnedSpells spells = new UnlearnedSpells();
        uint spellId;
        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_1_0_9767))
            spellId = packet.ReadUInt32();
        else
            spellId = packet.ReadUInt16();
        spells.Spells.Add(spellId);
        bool wasCompanion = GetSession().GameState.KnownSpells.Remove(spellId)
            && GameData.TryGetBattlePetSpecies(spellId, out _);
        SendPacketToClient(spells);

        if (wasCompanion && ModernVersion.IsWotLKClassicOrLater)
            SendPacketToClient(BattlePetJournal.FromSession(GetSession().GameState));
    }

    [HandlesSmsg(Opcode.SMSG_CAST_FAILED)]
    internal void HandleCastFailed(WorldPacket packet)
    {
        byte castCount = 0;
        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
            castCount = packet.ReadUInt8();

        uint spellId = packet.ReadUInt32();
        if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_0_1_6180))
        {
            var status = packet.ReadUInt8();
            if (status != 2)
                return;
        }

        uint reason = packet.ReadUInt8();
        if (LegacyVersion.InVersion(ClientVersionBuild.V2_0_1_6180, ClientVersionBuild.V3_0_2_9056))
            packet.ReadUInt8(); // cast count
        int arg1 = 0;
        int arg2 = 0;
        if (packet.CanRead())
            arg1 = packet.ReadInt32();
        if (packet.CanRead())
            arg2 = packet.ReadInt32();

        // Every argument is a local the handler has already read, so this needs no IsEnabled
        // guard of its own.
        World.Logging.SpellLogMessages.LegacyCastFailed(_melSpellLog, spellId, reason, arg1, arg2);

        // Check special casts first - try next melee, then auto repeat
        ClientCastRequest? specialCast = null;
        bool isAutoRepeat = false;

        if (GetSession().GameState.CurrentClientNextMeleeCast != null &&
            GetSession().GameState.CurrentClientNextMeleeCast!.SpellId == spellId)
        {
            specialCast = GetSession().GameState.CurrentClientNextMeleeCast;
        }
        else if (GetSession().GameState.CurrentClientAutoRepeatCast != null &&
                 GetSession().GameState.CurrentClientAutoRepeatCast!.SpellId == spellId)
        {
            specialCast = GetSession().GameState.CurrentClientAutoRepeatCast;
            isAutoRepeat = true;
        }

        if (specialCast != null)
        {
            CastFailed failed = new();
            failed.SpellID = specialCast.SpellId;
            failed.SpellXSpellVisualID = specialCast.SpellXSpellVisualId;
            failed.Reason = LegacyVersion.ConvertSpellCastResult(reason);
            failed.CastID = specialCast.ServerGUID;
            failed.FailedArg1 = arg1;
            failed.FailedArg2 = arg2;
            SendPacketToClient(failed);

            if (isAutoRepeat)
                GetSession().GameState.CurrentClientAutoRepeatCast = null;
            else
                GetSession().GameState.CurrentClientNextMeleeCast = null;
        }
        else if (GetSession().GameState.TryDequeuePendingNormalCast(spellId, castCount, out var pendingCast))
        {
            if (!pendingCast!.HasStarted && !pendingCast.PrepareSent)
            {
                SpellPrepare prepare2 = new SpellPrepare();
                prepare2.ClientCastID = pendingCast.ClientGUID;
                prepare2.ServerCastID = pendingCast.ServerGUID;
                SendPacketToClient(prepare2);
                pendingCast.PrepareSent = true;
            }

            CastFailed failed = new();
            failed.SpellID = pendingCast.SpellId;
            failed.SpellXSpellVisualID = pendingCast.SpellXSpellVisualId;
            failed.Reason = LegacyVersion.ConvertSpellCastResult(reason);
            failed.CastID = pendingCast.ServerGUID;
            failed.FailedArg1 = arg1;
            failed.FailedArg2 = arg2;
            SendPacketToClient(failed);

            // A cast a 3.3.5a or 4.3.4 server refuses in Spell::cast, or stops in Spell::cancel, is
            // followed by SMSG_SPELL_FAILURE and SMSG_SPELL_FAILED_OTHER (SendInterrupted); they
            // name the same cast.
            if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
                GetSession().GameState.LastCompletedNormalCast = pendingCast;

            if (pendingCast.HasStarted)
                FailStoppedCasts();
        }
        // AC EffectDuel (SPELL_FAILED_NO_DUELING) and similar hit-time checks
        // send CAST_FAILED after SPELL_GO already dequeued the pending cast.
        else if (GetSession().GameState.LastCompletedNormalCast is { } completed &&
                 completed.IsAnsweredBy(spellId, castCount))
        {
            CastFailed failed = new();
            failed.SpellID = completed.SpellId;
            failed.SpellXSpellVisualID = completed.SpellXSpellVisualId;
            failed.Reason = LegacyVersion.ConvertSpellCastResult(reason);
            failed.CastID = completed.ServerGUID;
            failed.FailedArg1 = arg1;
            failed.FailedArg2 = arg2;
            SendPacketToClient(failed);
            GetSession().GameState.LastCompletedNormalCast = null;
        }
    }

    [HandlesSmsg(Opcode.SMSG_PET_CAST_FAILED, RemovedIn = ClientVersionBuild.V2_0_1_6180)]
    internal void HandlePetCastFailed(WorldPacket packet)
    {
        uint spellId = packet.ReadUInt32();
        var status = packet.ReadUInt8();
        if (status != 2)
            return;

        // Look up pending pet cast by SpellId (queue-based, FIFO order)
        if (!GetSession().GameState.TryDequeuePendingPetCast(spellId, out var pendingCast))
            return;

        if (!pendingCast!.HasStarted)
        {
            SpellPrepare prepare2 = new SpellPrepare();
            prepare2.ClientCastID = pendingCast.ClientGUID;
            prepare2.ServerCastID = pendingCast.ServerGUID;
            SendPacketToClient(prepare2);
        }

        PetCastFailed spell = new PetCastFailed();
        spell.SpellID = spellId;
        uint reason = packet.ReadUInt8();
        spell.Reason = LegacyVersion.ConvertSpellCastResult(reason);
        spell.CastID = pendingCast.ServerGUID;
        SendPacketToClient(spell);
    }

    [HandlesSmsg(Opcode.SMSG_PET_CAST_FAILED, AddedIn = ClientVersionBuild.V2_0_1_6180)]
    internal void HandlePetCastFailedTBC(WorldPacket packet)
    {
        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
            packet.ReadUInt8(); // cast count

        uint spellId = packet.ReadUInt32();

        // Look up pending pet cast by SpellId (queue-based, FIFO order)
        if (!GetSession().GameState.TryDequeuePendingPetCast(spellId, out var pendingCast))
            return;

        if (!pendingCast!.HasStarted)
        {
            SpellPrepare prepare2 = new SpellPrepare();
            prepare2.ClientCastID = pendingCast.ClientGUID;
            prepare2.ServerCastID = pendingCast.ServerGUID;
            SendPacketToClient(prepare2);
        }

        PetCastFailed failed = new PetCastFailed();
        failed.SpellID = spellId;
        uint reason = packet.ReadUInt8();
        failed.Reason = LegacyVersion.ConvertSpellCastResult(reason);
        failed.CastID = pendingCast.ServerGUID;

        if (packet.CanRead())
            failed.FailedArg1 = packet.ReadInt32();
        if (packet.CanRead())
            failed.FailedArg2 = packet.ReadInt32();

        SendPacketToClient(failed);
    }

    // Both SMSG_SPELL_FAILURE (own cast failed) and SMSG_SPELL_FAILED_OTHER share the
    // same legacy wire layout (PackedGuid caster, [u8 castCount], u32 spellId, u8 reason).
    // From a server that sends only one of them the proxy emits both modern packets, so the
    // client gets the failure for either path — without this, SMSG_SPELL_FAILURE was being
    // silently dropped, leaving the client's cast-state UI hung waiting for a never-arriving
    // success/fail and accumulating in the suspect window for `reason=7` disconnects.
    [HandlesSmsg(Opcode.SMSG_SPELL_FAILURE)]
    [HandlesSmsg(Opcode.SMSG_SPELL_FAILED_OTHER)]
    internal void HandleSpellFailedOther(WorldPacket packet)
    {
        WowGuid128 casterUnit;
        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
            casterUnit = packet.ReadPackedGuid().To128(GetSession().GameState);
        else
            casterUnit = packet.ReadGuid().To128(GetSession().GameState);

        byte castCount = 0;
        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
            castCount = packet.ReadUInt8();

        uint spellId = packet.ReadUInt32();
        byte reason = 61;
        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
            reason = (byte)LegacyVersion.ConvertSpellCastResult(packet.ReadUInt8());

        // 3.3.5a and 4.3.4 servers send both packets themselves (Spell::SendInterrupted); a 1.12
        // server sends SMSG_SPELL_FAILED_OTHER alone.
        bool sentAsPair = LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056);

        WowGuid128 castId;
        uint spellVisual;
        // Try to find pending cast info (peek, don't remove - this is informational).
        if (GetSession().GameState.CurrentPlayerGuid == casterUnit &&
            GetSession().GameState.FindPendingNormalCast(spellId, castCount) is { } pendingNormal)
        {
            castId = pendingNormal.ServerGUID;
            spellVisual = pendingNormal.SpellXSpellVisualId;
            if (pendingNormal.LegacySpellId != 0)
                spellId = pendingNormal.SpellId;
        }
        // A channel stopped early fails after its SPELL_GO took it off the pending queue; the
        // client knows the channel by the cast id it started with.
        else if (sentAsPair && GetSession().GameState.CurrentPlayerGuid == casterUnit &&
                 GetSession().GameState.LastCompletedNormalCast is { } completed &&
                 completed.IsAnsweredBy(spellId, castCount))
        {
            castId = completed.ServerGUID;
            spellVisual = completed.SpellXSpellVisualId;
            if (completed.LegacySpellId != 0)
                spellId = completed.SpellId;
        }
        else if (GetSession().GameState.CurrentPetGuid == casterUnit &&
                 GetSession().GameState.PendingPetCasts.FirstOrDefault(c => c.SpellId == spellId || (c.LegacySpellId != 0 && c.LegacySpellId == spellId)) is { } pendingPet)
        {
            castId = pendingPet.ServerGUID;
            spellVisual = pendingPet.SpellXSpellVisualId;
            if (pendingPet.LegacySpellId != 0)
                spellId = pendingPet.SpellId;
        }
        else
        {
            castId = WowGuid128.Create(HighGuidType703.Cast, SpellCastSource.Normal, (uint)GetSession().GameState.CurrentMapId!, spellId, spellId + casterUnit.GetCounter());
            spellVisual = GameData.GetSpellVisual(spellId);
        }

        // A server that sends both has each one go over once, as a native server sends them.
        Opcode received = packet.GetUniversalOpcode(false);
        if (!sentAsPair || received == Opcode.SMSG_SPELL_FAILURE)
        {
            SpellFailure spell = new SpellFailure();
            spell.CasterUnit = casterUnit;
            spell.CastID = castId;
            spell.SpellID = spellId;
            spell.SpellXSpellVisualID = spellVisual;
            spell.Reason = reason;
            SendPacketToClient(spell);
        }

        if (sentAsPair && received != Opcode.SMSG_SPELL_FAILED_OTHER)
            return;

        SpellFailedOther spell2 = new SpellFailedOther();
        spell2.CasterUnit = casterUnit;
        spell2.CastID = castId;
        spell2.SpellID = spellId;
        spell2.SpellXSpellVisualID = spellVisual;
        spell2.Reason = reason;
        SendPacketToClient(spell2);
    }

    // A server keeps a cast for 400 ms at most; the rest is for a slow line.
    const int UnansweredCastMs = 2000;

    /// <summary>
    /// AzerothCore empties its spell queue when the client stops casting and says nothing of what was
    /// in it; the client keeps that button lit until it hears. A native server and TrinityCore 4.3.4
    /// send this same failure.
    /// </summary>
    void FailStoppedCasts() => FailCasts(GetSession().GameState.TakeStoppedNormalCasts(), dontReport: true);

    void FailCasts(IReadOnlyList<ClientCastRequest> casts, bool dontReport)
    {
        if (casts.Count == 0)
            return;

        var ctx = new SessionContext(GetSession(), GetSession().InstanceSocket, this);
        foreach (var cast in casts)
            Server.Systems.SpellSystem.SendCastRequestFailed(in ctx, cast, false, dontReport);
    }

    [HandlesSmsg(Opcode.SMSG_SPELL_START)]
    internal void HandleSpellStart(WorldPacket packet)
    {
        if (GetSession().GameState.CurrentMapId == null)
            return;

        SpellStart spell = new SpellStart();
        spell.Cast = HandleSpellStartOrGo(packet, false, out byte castCount, out _);

        if (GetSession().GameState.CurrentPlayerGuid == spell.Cast.CasterUnit &&
            (GetSession().GameState.TryMarkPendingNormalCastStarted((uint)spell.Cast.SpellID, castCount, out var pendingCast) ||
             ClaimOverriddenCast(spell.Cast, castCount) && GetSession().GameState.TryMarkPendingNormalCastStarted((uint)spell.Cast.SpellID, castCount, out pendingCast)))
        {
            spell.Cast.CastID = pendingCast!.ServerGUID;
            spell.Cast.SpellXSpellVisualID = pendingCast.SpellXSpellVisualId;
            // SoM-renumbered item: rewrite the legacy spell id back to the modern one the client expects.
            if (pendingCast.LegacySpellId != 0)
                spell.Cast.SpellID = (int)pendingCast.SpellId;

            if (!pendingCast.PrepareSent)
            {
                SendPacketToClient(new SpellPrepare
                {
                    ClientCastID = pendingCast.ClientGUID,
                    ServerCastID = spell.Cast.CastID,
                });
                pendingCast.PrepareSent = true;
            }

            // An older server never answers a cast it drops, so those still waiting fail here. To a
            // newer one, a cast sent along with this one (a trinket macro) is still on its way, and only
            // one that went unanswered for long is given up: TrinityCore 4.3.4 says nothing to an item
            // used early in a cast.
            bool serverQueues = Server.Systems.SpellSystem.ServerCountsCasts;
            if (serverQueues && !pendingCast.StopSent)
                FailStoppedCasts(); // the server read the stop before it read this cast
            FailCasts(GetSession().GameState.ClearNonStartedNormalCasts(serverQueues ? UnansweredCastMs : 0), dontReport: serverQueues);
        }
        else if (GetSession().GameState.CurrentPetGuid == spell.Cast.CasterUnit &&
                 GetSession().GameState.TryMarkPendingPetCastStarted((uint)spell.Cast.SpellID, out var pendingPetCast))
        {
            spell.Cast.CastID = pendingPetCast!.ServerGUID;
            spell.Cast.SpellXSpellVisualID = pendingPetCast.SpellXSpellVisualId;
            if (pendingPetCast.LegacySpellId != 0)
                spell.Cast.SpellID = (int)pendingPetCast.SpellId;

            SpellPrepare prepare = new();
            prepare.ClientCastID = pendingPetCast.ClientGUID;
            prepare.ServerCastID = spell.Cast.CastID;
            SendPacketToClient(prepare);

            // Clear non-started pet casts and send failures for them
            var failedPetCasts = GetSession().GameState.ClearNonStartedPetCasts();
            if (GetSession().InstanceSocket is { } instanceSocket)
            {
                foreach (var failed in failedPetCasts)
                    Server.Systems.SpellSystem.SendCastRequestFailed(in instanceSocket.SessionContext, failed, true);
            }
        }

        if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_0_1_6180))
        {
            // We need spell id for SMSG_SPELL_DISPELL_LOG since its not sent by server
            if (GameData.DispellSpells.Contains((uint)spell.Cast.SpellID))
                GetSession().GameState.LastDispellSpellId = (uint)spell.Cast.SpellID;
        }

        ApplyV343NativeCastPolicy(spell.Cast, isSpellGo: false);
        SendPacketToClient(spell);
    }

    /// <summary>
    /// A 4.3.4 SMSG_SPELL_START no pending cast has the id of: TrinityCore 4.3.4 cast the spell an
    /// aura overrides the requested one with. Only a cast that is not triggered (4.3.4 marks those
    /// CAST_FLAG_PENDING) and is not an auto-repeat or next-melee spell, which are tracked apart.
    /// </summary>
    bool ClaimOverriddenCast(SpellCastData cast, byte castCount)
    {
        uint spellId = (uint)cast.SpellID;
        return IsCataLegacy
            && (cast.CastFlags & (uint)CastFlag.PendingCast) == 0
            && !GameData.AutoRepeatSpells.Contains(spellId)
            && !GameData.NextMeleeSpells.Contains(spellId)
            && GetSession().GameState.TryClaimOverriddenNormalCast(spellId, castCount);
    }

    private static readonly Microsoft.Extensions.Logging.ILogger _melSpellLog =
        Log.CreateMelLogger(Log.CategoryServer);

    /// <summary>
    /// Legacy 3.3.5a never announces item-use cooldowns: on that client the cooldown is
    /// applied locally from the item_template fields delivered by the item query, so the
    /// server has nothing to say and sends no SMSG_ITEM_COOLDOWN / SMSG_SPELL_COOLDOWN.
    /// The modern client applies cooldowns locally too, but from its own SpellCooldowns.db2
    /// keyed on the spell — so an item whose cooldown lives only on the legacy item row
    /// (no SpellCooldowns entry for its on-use spell) renders no sweep anywhere: bag icon,
    /// action bar and Toy Box all read that same store. The backend still enforces the
    /// timer, so the button looks ready and the recast comes back as SMSG_CAST_FAILED.
    ///
    /// Synthesize the cooldown from the legacy template once the cast is confirmed. Only
    /// send a positive value: 3.3.5a writes -1 for "use the spell's own cooldown" (that is
    /// what Hearthstone 6948/8690 carries), and forwarding a zero would clear a cooldown
    /// the client had correctly derived from its own DB2.
    /// </summary>
    void SendSynthesizedItemCooldown(ClientCastRequest pendingCast, uint modernSpellId)
    {
        if (!ModernVersion.IsWotLKClassicOrLater)
            return;
        if (pendingCast.ItemGUID.IsEmpty() || modernSpellId == 0)
            return;

        uint itemId = GetSession().GameState.GetItemId(pendingCast.ItemGUID);
        if (itemId == 0)
            return;

        var template = GameData.GetItemTemplate(itemId);
        if (template == null)
            return;

        // SaveItemEffectSlot indexed the slots by the legacy spell id from the item query.
        uint legacySpellId = pendingCast.LegacySpellId != 0 ? pendingCast.LegacySpellId : pendingCast.SpellId;
        byte slot = GameData.GetItemEffectSlot(itemId, legacySpellId);
        if (slot >= template.TriggeredSpellCooldowns.Length)
            return;

        int cooldownMs = template.TriggeredSpellCooldowns[slot];
        if (cooldownMs <= 0)
            cooldownMs = template.TriggeredSpellCategoryCooldowns[slot];
        if (cooldownMs <= 0)
            return;

        // Both packets are needed. SMSG_SPELL_COOLDOWN drives the spell-keyed store the
        // action bar and Toy Box read; the bag icon is keyed on the item itself, which is
        // what SMSG_ITEM_COOLDOWN addresses. Sending only the spell one leaves the bag
        // slot with no sweep.
        var cooldown = new SpellCooldownPkt { Caster = GetSession().GameState.CurrentPlayerGuid };
        cooldown.SpellCooldowns.Add(new SpellCooldownStruct
        {
            SpellID = modernSpellId,
            ForcedCooldown = (uint)cooldownMs,
        });
        SendPacketToClient(cooldown);

        SendPacketToClient(new ItemCooldown
        {
            ItemGuid = pendingCast.ItemGUID,
            SpellID = modernSpellId,
            Cooldown = (uint)cooldownMs,
        });

        World.Logging.SpellLogMessages.ItemCooldownSynthesized(_melSpellLog, itemId, modernSpellId, cooldownMs);
    }

    [HandlesSmsg(Opcode.SMSG_SPELL_GO)]
    internal void HandleSpellGo(WorldPacket packet)
    {
        if (GetSession().GameState.CurrentMapId == null)
            return;

        SpellGo spell = new SpellGo();
        spell.Cast = HandleSpellStartOrGo(packet, true, out byte castCount, out byte runesMadeReady);

        if (GetSession().GameState.CurrentPlayerGuid == spell.Cast.CasterUnit &&
            GetSession().GameState.TryDequeuePendingNormalCast((uint)spell.Cast.SpellID, castCount, out var pendingCast))
        {
            spell.Cast.CastID = pendingCast!.ServerGUID;
            spell.Cast.SpellXSpellVisualID = pendingCast.SpellXSpellVisualId;
            // SoM-renumbered item: rewrite the legacy spell id back to the modern one the client expects.
            if (pendingCast.LegacySpellId != 0)
                spell.Cast.SpellID = (int)pendingCast.SpellId;

            if (!pendingCast.HasStarted && !pendingCast.PrepareSent)
            {
                SendPacketToClient(new SpellPrepare
                {
                    ClientCastID = pendingCast.ClientGUID,
                    ServerCastID = spell.Cast.CastID,
                });
                pendingCast.PrepareSent = true;
            }

            SendSynthesizedItemCooldown(pendingCast, (uint)spell.Cast.SpellID);

            GetSession().GameState.LastCompletedNormalCast = pendingCast;
        }
        else if (GetSession().GameState.CurrentPlayerGuid == spell.Cast.CasterUnit &&
            GetSession().GameState.CurrentClientNextMeleeCast != null &&
            GetSession().GameState.CurrentClientNextMeleeCast!.SpellId == spell.Cast.SpellID)
        {
            spell.Cast.CastID = GetSession().GameState.CurrentClientNextMeleeCast!.ServerGUID;
            spell.Cast.SpellXSpellVisualID = GetSession().GameState.CurrentClientNextMeleeCast!.SpellXSpellVisualId;
            GetSession().GameState.CurrentClientNextMeleeCast = null;
        }
        else if (GetSession().GameState.CurrentPlayerGuid == spell.Cast.CasterUnit &&
            GetSession().GameState.CurrentClientAutoRepeatCast != null &&
            GetSession().GameState.CurrentClientAutoRepeatCast!.SpellId == spell.Cast.SpellID)
        {
            spell.Cast.CastID = GetSession().GameState.CurrentClientAutoRepeatCast!.ServerGUID;
            spell.Cast.SpellXSpellVisualID = GetSession().GameState.CurrentClientAutoRepeatCast!.SpellXSpellVisualId;
            // Note: Don't clear auto-repeat cast here - it stays active until cancelled
        }
        else if (GetSession().GameState.CurrentPetGuid == spell.Cast.CasterUnit &&
                 GetSession().GameState.TryDequeuePendingPetCast((uint)spell.Cast.SpellID, out var pendingPetCast))
        {
            spell.Cast.CastID = pendingPetCast!.ServerGUID;
            spell.Cast.SpellXSpellVisualID = pendingPetCast.SpellXSpellVisualId;
            if (pendingPetCast.LegacySpellId != 0)
                spell.Cast.SpellID = (int)pendingPetCast.SpellId;

            // For instant pet spells that skip SPELL_START
            if (!pendingPetCast.HasStarted)
            {
                SpellPrepare prepare = new();
                prepare.ClientCastID = pendingPetCast.ClientGUID;
                prepare.ServerCastID = spell.Cast.CastID;
                SendPacketToClient(prepare);
            }
        }
        // A cast of the player's that the client did not ask for is one the server triggered.
        // Another 4.3.4 core does not mark those CAST_FLAG_PENDING, so the client was not told
        // to skip their cooldowns (see HandleSpellStartOrGo): Raise Dead's summon left Raise
        // Dead locked after the server had cleared it.
        else if (IsCataLegacy
                 && GetSession().GameState.CurrentPlayerGuid == spell.Cast.CasterUnit
                 && !GameData.CooldownOnEventSpells.Contains((uint)spell.Cast.SpellID))
        {
            spell.Cast.CastFlagsEx |= (uint)CastFlagEx.IgnoreCooldown;
        }

        if (!spell.Cast.CasterUnit.IsEmpty() && GameData.AuraSpells.Contains((uint)spell.Cast.SpellID))
        {
            uint spellId = (uint)spell.Cast.SpellID;
            foreach (WowGuid128 target in spell.Cast.HitTargets)
            {
                // Check if this is an aura refresh (target already has this aura)
                var updateFields = GetSession().GameState.GetCachedObjectFieldsLegacy(target);
                if (updateFields != null)
                {
                    int existingSlot = FindAuraSlotBySpellId(target, spellId, updateFields);
                    if (existingSlot >= 0)
                    {
                        // Aura refresh detected - send AuraUpdate to refresh the duration timer
                        SendAuraRefreshUpdate(target, spellId, spell.Cast.CasterUnit, (byte)existingSlot, updateFields);
                    }
                }

                GetSession().GameState.StoreLastAuraCasterOnTarget(target, spellId, spell.Cast.CasterUnit);
            }
        }

        ApplyV343NativeCastPolicy(spell.Cast, isSpellGo: true);
        SendPacketToClient(spell);

        // TrinityCore 3.4.3 tells of runes a spell made ready at once (Blood Tap, Empower Rune
        // Weapon) with SMSG_ADD_RUNE_POWER after the cast; the 3.4.3 client goes by that alone.
        if (runesMadeReady != 0)
            SendPacketToClient(new AddRunePower { AddedRunesMask = runesMadeReady });

        if (ModernVersion.IsWotLKClassicOrLater
            && GetSession().GameState.CurrentPlayerGuid == spell.Cast.CasterUnit
            && GameData.TryGetBattlePetSpecies((uint)spell.Cast.SpellID, out _))
            HermesProxy.World.Server.CollectionSync.SendSummonedBattlePet(GetSession());
    }

    // Native 3.4.3 (Xian55 + CypherCore) and AzerothCore share the same flag
    // shape: Start ALWAYS has HasTrajectory (no traj payload), Go NEVER does
    // unless ADJUST_MISSILE. AC never sets ADJUST_MISSILE for DBC-speed
    // missiles (Wrath/Fireball). On V3_4_3 that leaves the missile SpellVisual
    // (3860) looping, so those Start/Go packets drop HasTrajectory. Non-missile
    // visuals (HT 58) keep the native flags and keep SpellXSpellVisual on both
    // packets — zeroing it kills the cast anim and leaves the action bar lit.
    static void ApplyV343NativeCastPolicy(SpellCastData cast, bool isSpellGo)
    {
        if (!ModernVersion.IsWotLKClassicOrLater)
            return;

        if (GameData.IsMissileSpellVisual(cast.SpellXSpellVisualID))
        {
            cast.CastFlags &= ~(uint)CastFlag.HasTrajectory;
            return;
        }

        if (isSpellGo)
            cast.CastFlags &= ~(uint)CastFlag.HasTrajectory;
    }

    SpellCastData HandleSpellStartOrGo(WorldPacket packet, bool isSpellGo, out byte castCount, out byte runesMadeReady)
    {
        castCount = 0;
        runesMadeReady = 0;
        SpellCastData dbdata = new SpellCastData();

        dbdata.CasterGUID = packet.ReadPackedGuid().To128(GetSession().GameState);
        dbdata.CasterUnit = packet.ReadPackedGuid().To128(GetSession().GameState);

        // Queue-based spell tracking replaces the need for artificial delay.
        // The old Thread.Sleep workaround was needed because single-variable tracking
        // would get overwritten when spamming spells, causing CastID mismatches.

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
            castCount = packet.ReadUInt8();

        dbdata.SpellID = packet.ReadInt32();
        dbdata.SpellXSpellVisualID = GameData.GetSpellVisual((uint)dbdata.SpellID);
        dbdata.CastID = WowGuid128.Create(HighGuidType703.Cast, SpellCastSource.Normal, (uint)GetSession().GameState.CurrentMapId!, (uint)dbdata.SpellID, (ulong)dbdata.SpellID + dbdata.CasterUnit.GetCounter());

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180) && LegacyVersion.RemovedInVersion(ClientVersionBuild.V3_0_2_9056) && !isSpellGo)
            packet.ReadUInt8(); // cast count

        uint flags;
        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
            flags = packet.ReadUInt32();
        else
            flags = packet.ReadUInt16();
        dbdata.CastFlags = flags;
        if (IsCataLegacy)
        {
            packet.ReadUInt32();                // CastFlagsEx, which TrinityCore 4.3.4 leaves 0

            // The 4.4.2 client starts the cooldown of a spell the player casts once it is told of
            // it, triggered ones included, unless told not to; TrinityCore cata_classic tells it
            // for the casts that ignore cooldowns, the triggered ones. 4.3.4 marks those with
            // CAST_FLAG_PENDING. Without it Raise Dead's triggered summon (46585) put Raise Dead's
            // category on a cooldown the server never had, which clearing Raise Dead's left.
            // Not for a 3.3.5a server: AzerothCore takes Raise Dead's own cooldown off after the
            // cast and leaves the lock to the client's category cooldown from that summon.
            // Not for a spell whose cooldown starts on an event either: the flag also makes the
            // client drop the server's SMSG_COOLDOWN_EVENT, so the Stealth Vanish casts came back
            // ready when it went, while the server held it for its six seconds.
            if ((flags & (uint)CastFlag.PendingCast) != 0
                && !GameData.CooldownOnEventSpells.Contains((uint)dbdata.SpellID))
                dbdata.CastFlagsEx |= (uint)CastFlagEx.IgnoreCooldown;
        }

        if (!isSpellGo || LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
            dbdata.CastTime = packet.ReadUInt32();

        if (isSpellGo)
        {
            // A short or malformed SMSG_SPELL_GO declares more hit/miss targets than it
            // actually carries, and the loops then read past the end (issue #105). The
            // parser's field layout matches AzerothCore, TrinityCore and cMaNGOS exactly,
            // so the malformed packet comes from the backend, not from us. Bound each entry
            // on the real payload and keep what parsed, which also names the offending
            // spell in the log instead of leaving only a raw hex dump.
            //
            // A packet that ends right here is not malformed: AzerothCore's Pet::LoadPetFromDB
            // fakes the summon spell's cast when a pet is loaded (a Death Knight zoning with
            // Raise Dead 52150), so the client starts its cooldown. It carries caster, spell,
            // flags 0x100 and a zero time and nothing more, and reaches everyone nearby. Read on,
            // the hit count came from past the end of the packet.
            if (!packet.CanRead(1))
                return dbdata;

            var hitCount = packet.ReadUInt8();
            for (var i = 0; i < hitCount; i++)
            {
                if (!packet.CanRead(8)) // raw guid
                {
                    Log.Print(LogType.Warn,
                        $"[SpellGo] spell {dbdata.SpellID} declared {hitCount} hit targets but only {i} are present, truncating parse.");
                    return dbdata;
                }

                WowGuid128 hitTarget = packet.ReadGuid().To128(GetSession().GameState);
                dbdata.HitTargets.Add(hitTarget);
            }

            if (!packet.CanRead(1))
            {
                Log.Print(LogType.Warn, $"[SpellGo] spell {dbdata.SpellID} ended before the miss-target count, truncating parse.");
                return dbdata;
            }

            var missCount = packet.ReadUInt8();
            for (var i = 0; i < missCount; i++)
            {
                if (!packet.CanRead(9)) // raw guid + miss reason
                {
                    Log.Print(LogType.Warn,
                        $"[SpellGo] spell {dbdata.SpellID} declared {missCount} miss targets but only {i} are present, truncating parse.");
                    return dbdata;
                }

                WowGuid128 missTarget = packet.ReadGuid().To128(GetSession().GameState);
                SpellMissInfo missType = (SpellMissInfo)packet.ReadUInt8();
                SpellMissInfo reflectType = SpellMissInfo.None;
                if (missType == SpellMissInfo.Reflect)
                {
                    if (!packet.CanRead(1))
                    {
                        Log.Print(LogType.Warn,
                            $"[SpellGo] spell {dbdata.SpellID} reflect target is missing its status byte, truncating parse.");
                        return dbdata;
                    }

                    reflectType = (SpellMissInfo)packet.ReadUInt8();
                }

                dbdata.MissTargets.Add(missTarget);
                dbdata.MissStatus.Add(new SpellMissStatus(missType, reflectType));
            }
        }

        // The same fake summon cast from a second 4.3.4 core carries the two empty target counts
        // and stops short of the target flags (#407): nothing more to read there either.
        int targetFlagsSize = LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180) ? 4 : 2;
        if (!packet.CanRead(targetFlagsSize))
            return dbdata;

        var targetFlags = LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180) ?
            (SpellCastTargetFlags)packet.ReadUInt32() : (SpellCastTargetFlags)packet.ReadUInt16();
        dbdata.Target.Flags = targetFlags;

        WowGuid128 unitTarget = WowGuid128.Empty;
        if (targetFlags.HasAnyFlag(SpellCastTargetFlags.Unit | SpellCastTargetFlags.CorpseEnemy | SpellCastTargetFlags.GameObject |
            SpellCastTargetFlags.CorpseAlly | SpellCastTargetFlags.UnitMinipet))
            unitTarget = packet.ReadPackedGuid().To128(GetSession().GameState);
        dbdata.Target.Unit = unitTarget;

        WowGuid128 itemTarget = WowGuid128.Empty;
        if (targetFlags.HasAnyFlag(SpellCastTargetFlags.Item | SpellCastTargetFlags.TradeItem))
            itemTarget = packet.ReadPackedGuid().To128(GetSession().GameState);
        dbdata.Target.Item = itemTarget;

        if (targetFlags.HasAnyFlag(SpellCastTargetFlags.SourceLocation))
        {
            dbdata.Target.SrcLocation = new TargetLocation();
            dbdata.Target.SrcLocation.Transport = WowGuid128.Empty;
            if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_2_0_10192))
                dbdata.Target.SrcLocation.Transport = packet.ReadPackedGuid().To128(GetSession().GameState);

            dbdata.Target.SrcLocation.Location = packet.ReadVector3();
        }

        if (targetFlags.HasAnyFlag(SpellCastTargetFlags.DestLocation))
        {
            dbdata.Target.DstLocation = new TargetLocation();
            dbdata.Target.DstLocation.Transport = WowGuid128.Empty;
            if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_8_9464))
                dbdata.Target.DstLocation.Transport = packet.ReadPackedGuid().To128(GetSession().GameState);

            dbdata.Target.DstLocation.Location = packet.ReadVector3();
        }

        if (targetFlags.HasAnyFlag(SpellCastTargetFlags.String))
            dbdata.Target.Name = packet.ReadCString();

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
        {
            if (flags.HasAnyFlag((uint)CastFlag.PredictedPower))
            {
                packet.ReadInt32(); // Rune Cooldown
            }

            if (flags.HasAnyFlag((uint)CastFlag.RuneInfo))
            {
                // Legacy 3.3.5 wire: u8 rechargingMask (= pre-cast usable mask, normally 0x3F),
                // u8 usableMask (= post-cast usable mask), then one u8 cooldown byte per rune
                // consumed by THIS cast (i.e. set in rechargingMask AND cleared in usableMask).
                // Cooldown byte semantics match V3_4_3: 255 = ready, 0 = full cooldown.
                // TrinityCore 4.3.4 writes a byte for every rune instead, in slot order. Read the
                // 3.3.5a way, the runes a cast used took the bytes of the slots in front of them.
                var rechargingMask = packet.ReadUInt8();
                var usableMask = packet.ReadUInt8();

                var runeStateCache = GetSession().GameState.RuneState;
                // Every player in sight gets a death knight's cast, with that player's runes in it.
                if (IsCataLegacy && dbdata.CasterUnit != GetSession().GameState.CurrentPlayerGuid)
                    runeStateCache = null;
                bool everyRune = IsCataLegacy;
                Span<byte> consumed = stackalloc byte[RuneStateData.MaxRunes];
                for (var i = 0; i < RuneStateData.MaxRunes; i++)
                {
                    var bit = 1 << i;
                    if (!everyRune && ((bit & rechargingMask) == 0 || (bit & usableMask) != 0))
                        continue;
                    consumed[i] = packet.ReadUInt8();
                }

                if (everyRune)
                {
                    // Its rune regeneration can leave a cooldown a sliver above zero, which it spends
                    // as ready but never marks ready, so a cast can come with the same mask before
                    // and after. The bytes ((1 - cooldown) * 255) are what it spends by: 254 and up
                    // is ready, 0 is the rune this cast used.
                    usableMask = 0;
                    rechargingMask = 0;
                    for (var i = 0; i < RuneStateData.MaxRunes; i++)
                    {
                        if (consumed[i] >= 254)
                            usableMask |= (byte)(1 << i);
                        else if (consumed[i] == 0)
                            rechargingMask |= (byte)(1 << i);
                    }
                    rechargingMask |= usableMask;
                }

                if (runeStateCache != null)
                {
                    byte knownReady = 0;
                    for (int i = 0; i < RuneStateData.MaxRunes; i++)
                    {
                        if (runeStateCache.Cooldowns[i] == 255)
                            knownReady |= (byte)(1 << i);
                    }

                    // Sync the cached RuneState so the next CREATE (zone change / mount)
                    // reflects the latest state, and emit a V3_4_3-shaped RemainingRunes
                    // (per CypherCore native sniff): Start always 0x3F, Count = post-cast
                    // usable mask, full 6-byte Cooldowns snapshot.
                    for (int i = 0; i < RuneStateData.MaxRunes; i++)
                    {
                        var bit = 1 << i;
                        if (everyRune)
                            runeStateCache.Cooldowns[i] = consumed[i];
                        else if ((bit & usableMask) != 0)
                            runeStateCache.Cooldowns[i] = 255;
                        else if ((bit & rechargingMask) != 0)
                            runeStateCache.Cooldowns[i] = consumed[i];
                        // else: leave alone — already on cooldown from an earlier cast.
                    }

                    var runes = new RuneData
                    {
                        Start = (byte)((1 << RuneStateData.MaxRunes) - 1),
                        Count = usableMask,
                    };

                    // A 3.3.5a server tells of runes a spell made ready at once only by the cast's
                    // masks, and its mask before is no good for which: a triggered cast has none
                    // ready before it, and AzerothCore takes it again at each rune effect, so it
                    // shows only Empower Rune Weapon's last. When a cast shows any, the runes it
                    // made ready are those ready after it that the last cast left recharging.
                    if (!everyRune && dbdata.CasterUnit == GetSession().GameState.CurrentPlayerGuid
                        && (usableMask & ~rechargingMask) != 0)
                        runesMadeReady = (byte)(usableMask & ~knownReady);
                    for (int i = 0; i < RuneStateData.MaxRunes; i++)
                        runes.Cooldowns.Add(runeStateCache.Cooldowns[i]);
                    dbdata.RemainingRunes = runes;

                    // Per CypherCore native sniff: V3_4_3 SpellGo carries RemainingPower
                    // entries for each rune type consumed by the cast (Cost=0, Type=RuneXxx)
                    // PLUS a Type=RunicPower entry with the post-cast runic-power value.
                    // The client appears to use the bundled RemainingPower entries as the
                    // trigger to render the per-rune cooldown swirl; without them the rune
                    // frame stays visually idle even though RemainingRunes carries the cooldown bytes.
                    bool anyRuneEntryAdded = false;
                    for (int i = 0; i < RuneStateData.MaxRunes; i++)
                    {
                        var bit = 1 << i;
                        if ((bit & rechargingMask) == 0 || (bit & usableMask) != 0)
                            continue;
                        // Rune i was consumed by THIS cast. Map base type -> PowerType.
                        var pt = RuneTypeToPowerType(runeStateCache.RuneTypes[i]);
                        if (pt == PowerType.Invalid)
                            continue;
                        dbdata.RemainingPower.Add(new SpellPowerData { Cost = 0, Type = pt });
                        anyRuneEntryAdded = true;
                    }
                    if (anyRuneEntryAdded)
                    {
                        dbdata.RemainingPower.Add(new SpellPowerData
                        {
                            Cost = runeStateCache.LastRunicPower,
                            Type = PowerType.RunicPower,
                        });
                    }
                }
            }

            if (isSpellGo)
            {
                if (flags.HasAnyFlag((uint)CastFlag.AdjustMissile))
                {
                    dbdata.MissileTrajectory.Pitch = packet.ReadFloat(); // Elevation
                    dbdata.MissileTrajectory.TravelTime = packet.ReadUInt32(); // Delay time
                }
            }
        }

        if (flags.HasAnyFlag((uint)CastFlag.Projectile))
        {
            dbdata.AmmoDisplayId = packet.ReadInt32();
            dbdata.AmmoInventoryType = packet.ReadInt32();
        }

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
        {
            if (isSpellGo)
            {
                if (flags.HasAnyFlag((uint)CastFlag.VisualChain))
                {
                    packet.ReadInt32();
                    packet.ReadInt32();
                }

                if (targetFlags.HasAnyFlag(SpellCastTargetFlags.DestLocation))
                    packet.ReadInt8(); // Some count

                if (targetFlags.HasAnyFlag(SpellCastTargetFlags.ExtraTargets))
                {
                    var targetCount = packet.ReadInt32();
                    if (targetCount > 0)
                    {
                        TargetLocation location = new();
                        for (var i = 0; i < targetCount; i++)
                        {
                            location.Location = packet.ReadVector3();
                            location.Transport = packet.ReadGuid().To128(GetSession().GameState);
                        }
                        dbdata.TargetPoints.Add(location);
                    }
                }
            }
            else
            {
                if (flags.HasAnyFlag((uint)CastFlag.Immunity))
                {
                    dbdata.Immunities.School = packet.ReadUInt32();
                    dbdata.Immunities.Value = packet.ReadUInt32();
                }

                if (flags.HasAnyFlag((uint)CastFlag.HealPrediction))
                {
                    packet.ReadInt32(); // Predicted Spell ID

                    if (packet.ReadUInt8() == 2)
                        packet.ReadPackedGuid();
                }
            }
        }

        return dbdata;
    }

    [HandlesSmsg(Opcode.SMSG_CANCEL_AUTO_REPEAT)]
    internal void HandleCancelAutoRepeat(WorldPacket packet)
    {
        // Clear the auto-repeat cast tracking
        GetSession().GameState.CurrentClientAutoRepeatCast = null;

        CancelAutoRepeat cancel = new CancelAutoRepeat();
        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
            cancel.Guid = packet.ReadPackedGuid().To128(GetSession().GameState);
        else
            cancel.Guid = GetSession().GameState.CurrentPlayerGuid;
        SendPacketToClient(cancel);
    }

    [HandlesSmsg(Opcode.SMSG_SPELL_COOLDOWN)]
    internal void HandleSpellCooldown(WorldPacket packet)
    {
        SpellCooldownPkt cooldown = new();
        try
        {
            cooldown.Caster = packet.ReadGuid().To128(GetSession().GameState);
            if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
                cooldown.Flags = packet.ReadUInt8();
            while (packet.CanRead())
            {
                SpellCooldownStruct cd = new();
                cd.SpellID = packet.ReadUInt32();
                cd.ForcedCooldown = packet.ReadUInt32();
                cooldown.SpellCooldowns.Add(cd);
            }
        }
        catch (ArgumentOutOfRangeException)
        {
            // wrong structure from arcemu
            // https://github.com/arcemu/arcemu/blob/2_4_3/src/arcemu-world/Spell.cpp#L1554
            packet.ResetReadPos();
            SpellCooldownStruct cd = new();
            cd.SpellID = packet.ReadUInt32();
            cooldown.Caster = packet.ReadPackedGuid().To128(GetSession().GameState);
            cd.ForcedCooldown = packet.ReadUInt32();
            cooldown.SpellCooldowns.Add(cd);
        }
        SendPacketToClient(cooldown);
    }

    /// <summary>
    /// The answer to a mirror image's question (TrinityCore's SMSG_MIRRORIMAGE_DATA): the caster's
    /// model, race, sex and class, then for a player caster skin, face, hair style, hair colour,
    /// facial hair, the guild and eleven item displays (head, shoulders, shirt, chest, waist, legs,
    /// feet, wrists, hands, back, tabard). A creature caster gets 53 zero bytes in their place. A
    /// 4.3.4 server sends the guild's GUID, so there the length tells the two apart; a 3.3.5a
    /// server sends its id, four bytes, which makes a player's look 53 bytes as well.
    /// </summary>
    [HandlesSmsg(Opcode.SMSG_MIRROR_IMAGE_COMPONENTED_DATA)]
    internal void HandleMirrorImageData(WorldPacket packet)
    {
        int playerLookBytes = 5 + (IsCataLegacy ? 8 : 4) + 11 * 4;

        MirrorImageComponentedData image = new();
        image.UnitGUID = packet.ReadGuid().To128(GetSession().GameState);
        image.DisplayID = packet.ReadInt32();
        image.RaceID = packet.ReadUInt8();
        image.Gender = packet.ReadUInt8();
        image.ClassID = packet.ReadUInt8();
        if (packet.Remaining() >= playerLookBytes)
        {
            byte skin = packet.ReadUInt8();
            byte face = packet.ReadUInt8();
            byte hairStyle = packet.ReadUInt8();
            byte hairColor = packet.ReadUInt8();
            byte facialHair = packet.ReadUInt8();
            image.Customizations = CharacterCustomizations.ConvertLegacyCustomizationsToModern(
                (Race)image.RaceID, (Gender)image.Gender, skin, face, hairStyle, hairColor, facialHair);
            if (IsCataLegacy)
                packet.ReadUInt64(); // guild
            else
                packet.ReadUInt32(); // guild
            for (int i = 0; i < 11; i++)
                image.ItemDisplayIDs.Add(packet.ReadInt32());
        }
        SendPacketToClient(image);
    }

    [HandlesSmsg(Opcode.SMSG_COOLDOWN_EVENT)]
    internal void HandleCooldownEvent(WorldPacket packet)
    {
        CooldownEvent cooldown = new();
        cooldown.SpellID = packet.ReadUInt32();
        WowGuid64 guid = packet.ReadGuid();
        cooldown.IsPet = guid.GetHighType() == HighGuidType.Pet;
        SendPacketToClient(cooldown);
    }

    [HandlesSmsg(Opcode.SMSG_CLEAR_COOLDOWN)]
    internal void HandleClearCooldown(WorldPacket packet)
    {
        ClearCooldown cooldown = new();
        cooldown.SpellID = packet.ReadUInt32();
        WowGuid64 guid = packet.ReadGuid();
        cooldown.IsPet = guid.GetHighType() == HighGuidType.Pet;
        SendPacketToClient(cooldown);
    }

    /// <summary>
    /// A 4.3.4 server moves a running cooldown by a signed number of milliseconds (Whirlwind on
    /// four targets, Restless Blades). Its packet names the unit by GUID where the 4.4.2 one only
    /// says whether it is the pet's.
    /// </summary>
    [HandlesSmsg(Opcode.SMSG_MODIFY_COOLDOWN)]
    internal void HandleModifyCooldown(WorldPacket packet)
    {
        // A 3.3.5a server sends the same packet; no 3.3.5a session has been played with it.
        if (!IsCataLegacy)
            return;

        ModifyCooldown cooldown = new();
        cooldown.SpellID = (int)packet.ReadUInt32();
        WowGuid64 guid = packet.ReadGuid();
        cooldown.IsPet = guid.GetHighType() == HighGuidType.Pet;
        cooldown.DeltaTime = packet.ReadInt32();
        SendPacketToClient(cooldown);
    }

    /// <summary>
    /// 4.3.4 clears a batch of cooldowns in one packet where 3.3.5a sent one SMSG_CLEAR_COOLDOWN
    /// per spell (TrinityCore 4.3.4 ClearCooldowns::Write: a masked GUID with a 24-bit count in
    /// its bit section, the spell ids between its bytes). Each spell goes on as its own clear.
    /// </summary>
    [HandlesSmsg(Opcode.SMSG_CLEAR_COOLDOWNS)]
    internal void HandleClearCooldowns(WorldPacket packet)
    {
        Span<bool> mask = stackalloc bool[8];
        Span<byte> guid = stackalloc byte[8];
        MaskedGuid.ReadMaskBits(packet, mask, [1, 3, 6]);
        uint count = packet.ReadBits<uint>(24);
        MaskedGuid.ReadMaskBits(packet, mask, [7, 5, 2, 4, 0]);
        packet.ResetBitPos();
        MaskedGuid.ReadBytes(packet, mask, guid, [7, 2, 4, 5, 1, 3]);

        uint[] spells = new uint[Math.Min(count, (uint)packet.GetRemainingSpan().Length / sizeof(uint))];
        for (int i = 0; i < spells.Length; i++)
            spells[i] = packet.ReadUInt32();
        MaskedGuid.ReadBytes(packet, mask, guid, [0, 6]);

        bool isPet = new WowGuid64(MaskedGuid.ToUInt64(guid)).GetHighType() == HighGuidType.Pet;
        foreach (uint spell in spells)
            SendPacketToClient(new ClearCooldown { SpellID = spell, IsPet = isPet });
    }

    [HandlesSmsg(Opcode.SMSG_COOLDOWN_CHEAT)]
    internal void HandleCooldownCheat(WorldPacket packet)
    {
        CooldownCheat cooldown = new();
        cooldown.Guid = packet.ReadGuid().To128(GetSession().GameState);
        SendPacketToClient(cooldown);
    }

    [HandlesSmsg(Opcode.SMSG_SPELL_NON_MELEE_DAMAGE_LOG)]
    internal void HandleSpellNonMeleeDamageLog(WorldPacket packet)
    {
        SpellNonMeleeDamageLog spell = new();
        spell.TargetGUID = packet.ReadPackedGuid().To128(GetSession().GameState);
        spell.CasterGUID = packet.ReadPackedGuid().To128(GetSession().GameState);
        spell.SpellID = packet.ReadUInt32();
        spell.SpellXSpellVisualID = GameData.GetSpellVisual(spell.SpellID);
        spell.CastID = WowGuid128.Create(HighGuidType703.Cast, SpellCastSource.Normal, (uint)GetSession().GameState.CurrentMapId!, spell.SpellID, spell.SpellID + spell.CasterGUID.GetCounter());
        spell.Damage = packet.ReadInt32();
        spell.OriginalDamage = spell.Damage;

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_3_9183))
            spell.Overkill = packet.ReadInt32();
        else
            spell.Overkill = -1;

        byte school = packet.ReadUInt8();
        if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_0_1_6180))
            school = (byte)(1u << school);

        spell.SchoolMask = school;
        spell.Absorbed = packet.ReadInt32();
        spell.Resisted = packet.ReadInt32();
        spell.Periodic = packet.ReadBool();
        packet.ReadUInt8(); // unused
        spell.ShieldBlock = packet.ReadInt32();
        spell.Flags = (SpellHitType)packet.ReadUInt32();

        bool debugOutput = packet.ReadBool();
        if (debugOutput)
        {
            // The debug-float block (flags-gated diagnostic fields, not consumed by the
            // modern client) is wrapped because TC 3.4.3 sometimes ships debugOutput=1
            // without the matching trailing floats — read overshoots end-of-buffer and
            // throws ArgumentOutOfRangeException out of ByteBuffer.ReadFloat, killing
            // the WorldClient receive loop and disconnecting the user mid-combat
            // (observed in hermes-20260510_220015.log:84606 after ~21 min of combat).
            // Swallowing the truncation is strictly better than dropping the connection;
            // the spell.Damage / SchoolMask / etc. fields we already read are sufficient
            // for the modern client to render the combat log entry.
            try
            {
                if (!spell.Flags.HasAnyFlag(SpellHitType.Split))
                {
                    if (spell.Flags.HasAnyFlag(SpellHitType.CritDebug))
                    {
                        packet.ReadFloat(); // roll
                        packet.ReadFloat(); // needed
                    }

                    if (spell.Flags.HasAnyFlag(SpellHitType.HitDebug))
                    {
                        packet.ReadFloat(); // roll
                        packet.ReadFloat(); // needed
                    }

                    if (spell.Flags.HasAnyFlag(SpellHitType.AttackTableDebug))
                    {
                        packet.ReadFloat(); // miss chance
                        packet.ReadFloat(); // dodge chance
                        packet.ReadFloat(); // parry chance
                        packet.ReadFloat(); // block chance
                        packet.ReadFloat(); // glance chance
                        packet.ReadFloat(); // crush chance
                    }
                }
            }
            catch (Exception ex) when (ex is ArgumentOutOfRangeException || ex is System.IO.EndOfStreamException)
            {
                Log.Print(LogType.Warn,
                    $"[SpellNonMeleeDamageLog] truncated debug block — flags=0x{(uint)spell.Flags:X} damage={spell.Damage} (recovered, packet shipped to client): {ex.Message}");
            }
        }

        SendPacketToClient(spell);
    }

    [HandlesSmsg(Opcode.SMSG_SPELL_HEAL_LOG)]
    internal void HandleSpellHealLog(WorldPacket packet)
    {
        SpellHealLog spell = new();
        spell.TargetGUID = packet.ReadPackedGuid().To128(GetSession().GameState);
        spell.CasterGUID = packet.ReadPackedGuid().To128(GetSession().GameState);
        spell.SpellID = packet.ReadUInt32();
        spell.HealAmount = packet.ReadInt32();
        spell.OriginalHealAmount = spell.HealAmount;

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_3_9183))
            spell.OverHeal = packet.ReadUInt32();

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_2_0_10192))
            spell.Absorbed = packet.ReadUInt32();

        spell.Crit = packet.ReadBool();

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
        {
            bool debugOutput = packet.ReadBool();
            if (debugOutput)
            {
                spell.CritRollMade = packet.ReadFloat();
                spell.CritRollNeeded = packet.ReadFloat();
            }
        }

        SendPacketToClient(spell);
    }

    [HandlesSmsg(Opcode.SMSG_SPELL_PERIODIC_AURA_LOG)]
    internal void HandleSpellPeriodicAuraLog(WorldPacket packet)
    {
        SpellPeriodicAuraLog spell = new();
        spell.TargetGUID = packet.ReadPackedGuid().To128(GetSession().GameState);
        spell.CasterGUID = packet.ReadPackedGuid().To128(GetSession().GameState);
        spell.SpellID = packet.ReadUInt32();

        var count = packet.ReadInt32();
        for (var i = 0; i < count; i++)
        {
            var aura = (AuraType)packet.ReadUInt32();
            switch (aura)
            {
                case AuraType.PeriodicDamage:
                case AuraType.PeriodicDamagePercent:
                {
                    SpellPeriodicAuraLog.SpellLogEffect effect = new();
                    effect.Effect = (uint)aura;
                    effect.Amount = packet.ReadInt32();
                    effect.OriginalDamage = effect.Amount;

                    if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
                        effect.OverHealOrKill = packet.ReadUInt32();

                    uint school = packet.ReadUInt32();
                    if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_0_1_6180))
                        school = (1u << (byte)school);

                    effect.SchoolMaskOrPower = school;
                    effect.AbsorbedOrAmplitude = packet.ReadUInt32();
                    effect.Resisted = packet.ReadUInt32();

                    if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_1_2_9901))
                        effect.Crit = packet.ReadBool();

                    spell.Effects.Add(effect);
                    break;
                }
                case AuraType.PeriodicHeal:
                case AuraType.ObsModHealth:
                {
                    SpellPeriodicAuraLog.SpellLogEffect effect = new();
                    effect.Effect = (uint)aura;
                    effect.Amount = packet.ReadInt32();
                    effect.OriginalDamage = effect.Amount;

                    if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
                        effect.OverHealOrKill = packet.ReadUInt32();

                    if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_3_0_10958))
                        // no idea when this was added exactly
                        effect.AbsorbedOrAmplitude = packet.ReadUInt32();

                    if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_1_2_9901))
                        effect.Crit = packet.ReadBool();

                    spell.Effects.Add(effect);
                    break;
                }
                case AuraType.ObsModPower:
                case AuraType.PeriodicEnergize:
                {
                    SpellPeriodicAuraLog.SpellLogEffect effect = new();
                    effect.Effect = (uint)aura;
                    effect.SchoolMaskOrPower = packet.ReadUInt32();
                    effect.Amount = packet.ReadInt32();
                    spell.Effects.Add(effect);
                    break;
                }
                case AuraType.PeriodicManaLeech:
                {
                    SpellPeriodicAuraLog.SpellLogEffect effect = new();
                    effect.Effect = (uint)aura;
                    effect.SchoolMaskOrPower = packet.ReadUInt32();
                    effect.Amount = packet.ReadInt32();
                    packet.ReadFloat(); // Gain multiplier
                    spell.Effects.Add(effect);
                    break;
                }
            }
        }
        SendPacketToClient(spell);
    }

    [HandlesSmsg(Opcode.SMSG_SPELL_ENERGIZE_LOG)]
    internal void HandleSpellEnergizeLog(WorldPacket packet)
    {
        SpellEnergizeLog spell = new();
        spell.TargetGUID = packet.ReadPackedGuid().To128(GetSession().GameState);
        spell.CasterGUID = packet.ReadPackedGuid().To128(GetSession().GameState);
        spell.SpellID = packet.ReadUInt32();
        spell.Type = ClassPowerTypes.ToModernPowerType((PowerType)packet.ReadUInt32());
        spell.Amount = packet.ReadInt32();
        SendPacketToClient(spell);
    }

    [HandlesSmsg(Opcode.SMSG_SPELL_DELAYED)]
    internal void HandleSpellDelayed(WorldPacket packet)
    {
        SpellDelayed delay = new();
        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
            delay.CasterGUID = packet.ReadPackedGuid().To128(GetSession().GameState);
        else
            delay.CasterGUID = packet.ReadGuid().To128(GetSession().GameState);
        delay.Delay = packet.ReadInt32();
        SendPacketToClient(delay);
    }

    [HandlesSmsg(Opcode.MSG_CHANNEL_START)]
    internal void HandleSpellChannelStart(WorldPacket packet)
    {
        SpellChannelStart channel = new();
        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
            channel.CasterGUID = packet.ReadPackedGuid().To128(GetSession().GameState);
        else
            channel.CasterGUID = GetSession().GameState.CurrentPlayerGuid;
        channel.SpellID = packet.ReadUInt32();
        channel.SpellXSpellVisualID = GameData.GetSpellVisual(channel.SpellID);
        channel.Duration = packet.ReadUInt32();
        SendPacketToClient(channel);
    }

    [HandlesSmsg(Opcode.MSG_CHANNEL_UPDATE)]
    internal void HandleSpellChannelUpdate(WorldPacket packet)
    {
        SpellChannelUpdate channel = new();
        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
            channel.CasterGUID = packet.ReadPackedGuid().To128(GetSession().GameState);
        else
            channel.CasterGUID = GetSession().GameState.CurrentPlayerGuid;
        channel.TimeRemaining = packet.ReadInt32();
        SendPacketToClient(channel);
    }

    [HandlesSmsg(Opcode.SMSG_SPELL_DAMAGE_SHIELD)]
    internal void HandleSpellDamageShield(WorldPacket packet)
    {
        SpellDamageShield spell = new();
        spell.VictimGUID = packet.ReadGuid().To128(GetSession().GameState);
        spell.CasterGUID = packet.ReadGuid().To128(GetSession().GameState);

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
            spell.SpellID = packet.ReadUInt32();
        else
            spell.SpellID = 7294; // Retribution Aura

        spell.Damage = packet.ReadInt32();
        spell.OriginalDamage = spell.Damage;

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
            spell.OverKill = packet.ReadUInt32();

        uint school = packet.ReadUInt32();
        if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_0_1_6180))
            school = (1u << (byte)school);

        spell.SchoolMask = school;

        // 4.x added what an absorb took off the damage (TrinityCore 4.3.4 SpellDamageShield::Write).
        if (IsCataLegacy)
            spell.LogAbsorbed = packet.ReadUInt32();
        SendPacketToClient(spell);
    }

    [HandlesSmsg(Opcode.SMSG_ENVIRONMENTAL_DAMAGE_LOG)]
    internal void HandleEnvironmentalDamageLog(WorldPacket packet)
    {
        EnvironmentalDamageLog damage = new();
        damage.Victim = packet.ReadGuid().To128(GetSession().GameState);
        damage.Type = (EnvironmentalDamage)packet.ReadUInt8();
        damage.Amount = packet.ReadInt32();
        damage.Absorbed = packet.ReadInt32();
        damage.Resisted = packet.ReadInt32();
        SendPacketToClient(damage);
    }

    [HandlesSmsg(Opcode.SMSG_SPELL_INSTAKILL_LOG)]
    internal void HandleSpellInstakillLog(WorldPacket packet)
    {
        SpellInstakillLog spell = new();
        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
        {
            spell.CasterGUID = packet.ReadGuid().To128(GetSession().GameState);
            spell.TargetGUID = packet.ReadGuid().To128(GetSession().GameState);
        }
        else
            spell.CasterGUID = spell.TargetGUID = packet.ReadGuid().To128(GetSession().GameState);
        spell.SpellID = packet.ReadUInt32();
        SendPacketToClient(spell);
    }

    /// <summary>
    /// A cast cut short by another spell, for the combat log. TrinityCore 4.3.4 never sends it; a
    /// second 4.3.4 core does, in the retail order WowPacketParser read from sniffs: both GUIDs
    /// masked, their bits and bytes interleaved, the interrupting spell among the victim's bytes
    /// and the interrupted one after the caster's.
    /// </summary>
    [HandlesSmsg(Opcode.SMSG_SPELL_INTERRUPT_LOG)]
    internal void HandleSpellInterruptLog(WorldPacket packet)
    {
        Span<bool> casterMask = stackalloc bool[8];
        Span<bool> victimMask = stackalloc bool[8];
        Span<byte> caster = stackalloc byte[8];
        Span<byte> victim = stackalloc byte[8];

        MaskedGuid.ReadMaskBits(packet, victimMask, [4]);
        MaskedGuid.ReadMaskBits(packet, casterMask, [5, 6, 1, 3, 0]);
        MaskedGuid.ReadMaskBits(packet, victimMask, [3, 5, 1]);
        MaskedGuid.ReadMaskBits(packet, casterMask, [4, 7]);
        MaskedGuid.ReadMaskBits(packet, victimMask, [7, 6]);
        MaskedGuid.ReadMaskBits(packet, casterMask, [2]);
        MaskedGuid.ReadMaskBits(packet, victimMask, [2, 0]);

        MaskedGuid.ReadBytes(packet, casterMask, caster, [7, 6, 3, 2]);
        MaskedGuid.ReadBytes(packet, victimMask, victim, [3, 6, 2, 4, 7, 0]);
        MaskedGuid.ReadBytes(packet, casterMask, caster, [4]);
        int spellId = packet.ReadInt32();
        MaskedGuid.ReadBytes(packet, victimMask, victim, [1]);
        MaskedGuid.ReadBytes(packet, casterMask, caster, [0, 5, 1]);
        int interruptedSpellId = packet.ReadInt32();
        MaskedGuid.ReadBytes(packet, victimMask, victim, [5]);

        var gameState = GetSession().GameState;
        SpellInterruptLog log = new SpellInterruptLog
        {
            Caster = new WowGuid64(MaskedGuid.ToUInt64(caster)).To128(gameState),
            Victim = new WowGuid64(MaskedGuid.ToUInt64(victim)).To128(gameState),
            InterruptedSpellID = interruptedSpellId,
            SpellID = spellId,
        };
        SendPacketToClient(log);
    }

    [HandlesSmsg(Opcode.SMSG_SPELL_DISPELL_LOG)]
    internal void HandleSpellDispellLog(WorldPacket packet)
    {
        SpellDispellLog spell = new();
        spell.TargetGUID = packet.ReadPackedGuid().To128(GetSession().GameState);
        spell.CasterGUID = packet.ReadPackedGuid().To128(GetSession().GameState);

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
        {
            // TBC+: dispel spell id + debug flag + count, per-entry Harmful, optional debug tail.
            spell.DispelledBySpellID = packet.ReadUInt32();
            bool hasDebug = packet.ReadBool();

            int count = packet.ReadInt32();
            for (int i = 0; i < count; i++)
            {
                SpellDispellData dispel = new SpellDispellData();
                dispel.SpellID = packet.ReadUInt32();
                dispel.Harmful = packet.ReadBool();
                spell.DispellData.Add(dispel);
            }

            if (hasDebug)
            {
                packet.ReadInt32(); // unk
                packet.ReadInt32(); // unk
            }
        }
        else
        {
            // Vanilla 1.12 SMSG_SPELLDISPELLOG has two wire layouts in the wild (issue #79):
            //   mangos/VMaNGOS: uint32 count, uint32[count] spellId
            //   Kronos:         uint32 dispelBySpellId, { uint32 spellId, uint8 charges }*
            // Tell them apart with pure byte-math, no realm/config heuristic: for mangos the
            // leading uint32 IS the count, so the bytes left equal (count + 1) spell-id slots.
            // Kronos's leading uint32 is a real spell id (~1152) that can never line up that way.
            const int SpellIdSize = sizeof(uint);                 // count field and each spell id
            const int KronosEntrySize = sizeof(uint) + sizeof(byte); // spell id + charges byte

            int bytesAfterGuids = packet.Remaining();
            uint countOrDispelledSpellId = packet.ReadUInt32();
            if (bytesAfterGuids == SpellIdSize * ((int)countOrDispelledSpellId + 1))
            {
                // mangos / VMaNGOS — count-based, dispel spell id not carried on the wire.
                spell.DispelledBySpellID = GetSession().GameState.LastDispellSpellId;
                for (uint i = 0; i < countOrDispelledSpellId; i++)
                    spell.DispellData.Add(new SpellDispellData { SpellID = packet.ReadUInt32() });
            }
            else
            {
                // Kronos — leading field is the dispelling spell id; entries are length-driven.
                spell.DispelledBySpellID = countOrDispelledSpellId;
                while (packet.Remaining() >= KronosEntrySize)
                {
                    SpellDispellData dispel = new SpellDispellData();
                    dispel.SpellID = packet.ReadUInt32();
                    packet.ReadUInt8(); // charges / flag — no slot in the modern struct
                    spell.DispellData.Add(dispel);
                }
            }
        }

        SendPacketToClient(spell);
    }

    [HandlesSmsg(Opcode.SMSG_PLAY_SPELL_VISUAL)]
    [HandlesSmsg(Opcode.SMSG_PLAY_SPELL_IMPACT)]
    internal void HandlePlaySpellVisualKit(WorldPacket packet)
    {
        // On 4.3.4 this opcode is the missile visual between two units, a different packet;
        // the kit on a unit that 3.3.5a sends here has its own opcode there (below).
        if (IsCataLegacy)
            return;

        PlaySpellVisualKit spell = new();
        spell.Unit = packet.ReadGuid().To128(GetSession().GameState);
        spell.KitRecID = packet.ReadUInt32();
        SendPacketToClient(spell);
    }

    /// <summary>TrinityCore 4.3.4 PlaySpellVisualKit::Write: three ints, then the masked unit GUID.</summary>
    [HandlesSmsg(Opcode.SMSG_PLAY_SPELL_VISUAL_KIT)]
    internal void HandlePlaySpellVisualKitCata(WorldPacket packet)
    {
        PlaySpellVisualKit spell = new();
        spell.Duration = packet.ReadUInt32();
        spell.KitRecID = packet.ReadUInt32();
        spell.KitType = packet.ReadUInt32();

        Span<bool> mask = stackalloc bool[8];
        Span<byte> guid = stackalloc byte[8];
        MaskedGuid.ReadMaskBits(packet, mask, [4, 7, 5, 3, 1, 2, 0, 6]);
        MaskedGuid.ReadBytes(packet, mask, guid, [0, 4, 1, 6, 7, 2, 3, 5]);
        spell.Unit = new WowGuid64(MaskedGuid.ToUInt64(guid)).To128(GetSession().GameState);
        SendPacketToClient(spell);
    }

    [HandlesSmsg(Opcode.SMSG_UPDATE_AURA_DURATION)]
    internal void HandleUpdateAuraDuration(WorldPacket packet)
    {
        byte slot = packet.ReadUInt8();
        int duration = packet.ReadInt32();

        WowGuid128 guid = GetSession().GameState.CurrentPlayerGuid;
        if (guid == default)
            return;

        GetSession().GameState.StoreAuraDurationLeft(guid, slot, duration, (int)packet.GetReceivedTime());
        GetSession().GameState.StoreAuraDurationFull(guid, slot, duration);
        if (duration <= 0)
            return;

        var updateFields = GetSession().GameState.GetCachedObjectFieldsLegacy(guid);
        if (updateFields == null)
            return;

        AuraInfo aura = new AuraInfo();
        aura.Slot = slot;
        aura.AuraData = ReadAuraSlot(slot, guid, updateFields)!;
        if (aura.AuraData == null)
            return;

        aura.AuraData.Flags |= AuraFlagsModern.Duration;
        aura.AuraData.Duration = duration;
        aura.AuraData.Remaining = duration;

        AuraUpdate update = new AuraUpdate(guid, false);
        update.Auras.Add(aura);
        SendPacketToClient(update);
    }

    [HandlesSmsg(Opcode.SMSG_SET_EXTRA_AURA_INFO)]
    [HandlesSmsg(Opcode.SMSG_SET_EXTRA_AURA_INFO_NEED_UPDATE)]
    internal void HandleSetExtraAuraInfo(WorldPacket packet)
    {
        WowGuid128 guid = packet.ReadPackedGuid().To128(GetSession().GameState);
        if (!packet.CanRead())
            return;

        ReadExtraAuraInfo(packet, guid, castByPlayer: packet.GetUniversalOpcode(false) == Opcode.SMSG_SET_EXTRA_AURA_INFO_NEED_UPDATE);
    }

    /// <summary>
    /// 2.4.3: the same record as <see cref="HandleSetExtraAuraInfo"/>, once for every timed aura a
    /// unit has, sent at login. The list is empty when it has none.
    /// </summary>
    [HandlesSmsg(Opcode.SMSG_INIT_EXTRA_AURA_INFO)]
    internal void HandleInitExtraAuraInfo(WorldPacket packet)
    {
        WowGuid128 guid = packet.ReadPackedGuid().To128(GetSession().GameState);
        while (packet.CanRead())
            ReadExtraAuraInfo(packet, guid, castByPlayer: false);
    }

    private void ReadExtraAuraInfo(WorldPacket packet, WowGuid128 guid, bool castByPlayer)
    {
        byte slot = packet.ReadUInt8();
        uint spellId = packet.ReadUInt32();
        int durationFull = packet.ReadInt32();
        int durationLeft = packet.ReadInt32();

        GetSession().GameState.StoreAuraDurationFull(guid, slot, durationFull);
        GetSession().GameState.StoreAuraDurationLeft(guid, slot, durationLeft, (int)packet.GetReceivedTime());

        if (castByPlayer)
            GetSession().GameState.StoreAuraCaster(guid, slot, GetSession().GameState.CurrentPlayerGuid);

        if (durationFull <= 0 && durationLeft <= 0)
            return;

        var updateFields = GetSession().GameState.GetCachedObjectFieldsLegacy(guid);
        if (updateFields == null)
            return;

        AuraInfo aura = new AuraInfo();
        aura.Slot = slot;
        aura.AuraData = ReadAuraSlot(slot, guid, updateFields)!;
        if (aura.AuraData == null)
            return;
        if (aura.AuraData.SpellID != spellId)
            return;

        aura.AuraData.CastUnit = GetSession().GameState.GetAuraCaster(guid, slot, spellId);
        aura.AuraData.Flags |= AuraFlagsModern.Duration;
        aura.AuraData.Duration = durationFull;
        aura.AuraData.Remaining = durationLeft;

        AuraUpdate update = new AuraUpdate(guid, false);
        update.Auras.Add(aura);
        SendPacketToClient(update);
    }

    [HandlesSmsg(Opcode.SMSG_CLEAR_EXTRA_AURA_INFO)]
    internal void HandleClearExtraAuraInfo(WorldPacket packet)
    {
        // This TBC opcode clears aura duration info for a target.
        // The modern client doesn't use this mechanism - it uses update fields instead.
        // Simply acknowledge the packet without forwarding to the client.
        packet.ReadPackedGuid(); // target guid
    }

    // FIXME(phase5a-auras): stub. Forwards an empty modern AuraUpdate ONLY for the
    // player's own GUID — that single packet is what V3_4_3's loading screen waits
    // for after the player CreateObject. Legacy 3.3.5a sends one of these for every
    // nearby unit on world-entry; forwarding all of them floods the client and
    // triggers an auto-disconnect, so we drop the rest until full translation lands.
    // Existing buffs/debuffs on the player are also invisible until the full parse.
    // Replace with a slot-by-slot parse:
    //   while (packet.CanRead()) {
    //       slot = packet.ReadUInt8();
    //       flags = packet.ReadUInt8();
    //       if (flags == 0) emit empty aura at slot;
    //       else { spellId, level, charges, optional caster guid, optional duration } -> AuraInfo
    //   }
    // SMSG_AURA_UPDATE_ALL (one shot for all auras on a unit) — loop ReadSingleAura
    // until the packet is exhausted. SMSG_AURA_UPDATE (single update) — one read.
    // Ported from HermesProxy-WOTLK fork's WorldClient.HandleAuraUpdate*. The prior
    // stub-handler discarded all aura entries; the V3_4_3 client tolerates an empty
    // single-update but a multi-update with combat auras stripped causes a state
    // divergence (SMSG_ATTACK_START + empty AURA_UPDATE_ALL on the player) that
    // produces an immediate `CMSG_LOG_DISCONNECT reason=7` — observed in
    // hermes-20260501_004716.log line 1395.
    [HandlesSmsg(Opcode.SMSG_AURA_UPDATE)]
    [HandlesSmsg(Opcode.SMSG_AURA_UPDATE_ALL)]
    internal void HandleAuraUpdate(WorldPacket packet)
    {
        bool isAll = packet.GetUniversalOpcode(false) == Opcode.SMSG_AURA_UPDATE_ALL;
        uint incomingBytes = packet.GetSize();
        WowGuid128 guid = packet.ReadPackedGuid().To128(GetSession().GameState);
        bool isPlayer = guid == GetSession().GameState.CurrentPlayerGuid;

        AuraUpdate update = new AuraUpdate(guid, isAll);

        if (isAll)
        {
            while (packet.CanRead())
                ReadSingleAura(packet, guid, update);
        }
        else
        {
            ReadSingleAura(packet, guid, update);
        }

        // Track live aura state per unit so the post-CreateObject deferred-flush can
        // re-emit the player's actual auras (V3_4_3 client drops aura updates that
        // arrive before its CreateObject for the unit). For UpdateAll=True we replace
        // the unit's slot table; for UpdateAll=False we patch individual slots.
        var knownAuras = GetSession().GameState.KnownAuras;
        if (!knownAuras.TryGetValue(guid, out var slotMap))
        {
            slotMap = new Dictionary<byte, AuraInfo>();
            knownAuras[guid] = slotMap;
        }

        // Dedup: skip the outbound send when an isAll resync is byte-identical to what
        // the client already has (modulo monotonic duration ticks, which the client
        // counts down locally). In dense scripted events (e.g. DK quest 12800 Light's
        // Hope battle) the legacy server bursts ~9 SMSG_AURA_UPDATE_ALL/sec per nearby
        // unit, almost all of which are no-op refreshes. Forwarding every one
        // accumulates client-side allocations and contributes to mid-session
        // CMSG_LOG_DISCONNECT(reason=7). KnownAuras is still kept in sync below — we
        // only suppress the wire send.
        bool dedupHit = isAll && update.Auras.Count == slotMap.Count
                              && update.Auras.Count > 0
                              && AllAurasEquivalent(update.Auras, slotMap);

        if (isAll)
            slotMap.Clear();
        foreach (ref var aura in CollectionsMarshal.AsSpan(update.Auras))
        {
            if (aura.AuraData == null)
            {
                slotMap.Remove(aura.Slot);
                continue;
            }

            bool refreshed = !isAll && slotMap.TryGetValue(aura.Slot, out var previous)
                                    && IsAuraRefresh(previous, aura);
            slotMap[aura.Slot] = aura;

            // Only on the way out: a resync built from KnownAuras must not log a refresh again.
            if (refreshed)
                aura.AuraData = aura.AuraData with { Flags = aura.AuraData.Flags | AuraFlagsModern.Refresh };
        }

        World.Logging.SpellLogMessages.AuraUpdate(
            _melSpellLog, guid.Low, guid.High, isAll, isPlayer,
            incomingBytes, update.Auras.Count, slotMap.Count, dedupHit);

        if (dedupHit)
        {
            World.Logging.SpellLogMessages.AuraDedupSkipped(_melSpellLog, guid.Low, update.Auras.Count);
            return;
        }

        if (update.Auras.Count > 0)
            SendPacketToClient(update);
    }

    // A 3.3.5a or 4.3.4 server refreshes an aura by sending it again in its slot with a new
    // duration; nothing in the packet says so. The modern client logs SPELL_AURA_REFRESH only for
    // a partial update carrying AuraFlags.Refresh, so the proxy sets it when the slot keeps its
    // spell and stack count and the aura now ends later than it did. A stack change already logs
    // APPLIED_DOSE or REMOVED_DOSE. The margin keeps the latency between two legacy packets from
    // reading as a refresh; a refresh within it of the aura's last update goes unlogged.
    internal const int AuraRefreshMinGainMs = 500;

    internal static bool IsAuraRefresh(in AuraInfo previous, in AuraInfo current)
        => previous.AuraData != null
           && previous.ExpiresAt != 0 && current.ExpiresAt != 0
           && previous.AuraData.SpellID == current.AuraData.SpellID
           && previous.AuraData.Applications == current.AuraData.Applications
           && current.ExpiresAt - previous.ExpiresAt > AuraRefreshMinGainMs;

    // Whole-list equality for AURA_UPDATE_ALL dedup. Returns true iff every incoming
    // slot has a cached counterpart that is equal under AuraDataInfo's compiler-
    // synthesized record-class Equals (which deliberately excludes Duration / Remaining /
    // TimeMod tick fields — those are plain instance fields, not auto-properties, and
    // records skip non-property fields). Slot sets must match exactly (caller checks
    // count first).
    private static bool AllAurasEquivalent(List<AuraInfo> incoming, Dictionary<byte, AuraInfo> cached)
    {
        foreach (var aura in incoming)
        {
            if (!cached.TryGetValue(aura.Slot, out var prev))
                return false;
            if (aura.AuraData != prev.AuraData)  // record-class auto-Equals
                return false;
        }
        return true;
    }

    void ReadSingleAura(WorldPacket packet, WowGuid128 guid, AuraUpdate update)
    {
        byte slot = packet.ReadUInt8();
        uint spellId = packet.ReadUInt32();

        AuraInfo aura = new AuraInfo { Slot = slot };

        if (spellId == 0)
        {
            // Aura removed — modern packet ships AuraData=null in this slot.
            aura.AuraData = null!;
            update.Auras.Add(aura);
            return;
        }

        // Before the visual lookup below, so the client also gets the remapped spell's visual.
        spellId = AuraSpellRemap.ToModern(spellId);

        AuraDataInfo data = new AuraDataInfo
        {
            SpellID = spellId,
            CastID = WowGuid128.Create(HighGuidType703.Cast, SpellCastSource.Aura,
                                       (uint)(GetSession().GameState.CurrentMapId ?? 0u),
                                       spellId, guid.GetCounter()),
            SpellXSpellVisualID = GameData.GetSpellVisual(spellId),
        };

        // 4.3.4 widened the flags to 16 bits; the 3.3.5a ones keep their values.
        var legacyFlags = (AuraFlagsWotLK)(IsCataLegacy ? packet.ReadUInt16() : packet.ReadUInt8());
        data.CastLevel = packet.ReadUInt8();
        data.Applications = packet.ReadUInt8();

        data.Flags = AuraFlagsModern.None;
        data.ActiveFlags = 0u;

        // Polarity comes from the Negative bit alone. AzerothCore clears Positive on a paladin
        // aura received from another caster (AuraApplication::BuildUpdatePacket), so that aura
        // arrives with neither bit, and the modern client lists an aura without Positive among
        // the debuffs. TrinityCore and cMaNGOS always set exactly one of the two.
        // Negative (harmful) bit must be forwarded: the modern client categorizes the aura
        // as a debuff from this flag and applies the stat-penalty visual (red character-sheet
        // numbers, e.g. Resurrection Sickness -%stat). Without it the icon shows (debuff
        // border comes from spell DB2) but the stat reduction never renders red. Native 3.4.3
        // ships Flags=21 (NoCaster|Duration|Negative) for 15007; dropping Negative gave 5.
        bool isNegative = legacyFlags.HasAnyFlag(AuraFlagsWotLK.Negative);
        data.Flags |= isNegative ? AuraFlagsModern.Negative : AuraFlagsModern.Positive;
        if (legacyFlags.HasAnyFlag(AuraFlagsWotLK.Duration)) data.Flags |= AuraFlagsModern.Duration;
        if (legacyFlags.HasAnyFlag(AuraFlagsWotLK.NoCaster)) data.Flags |= AuraFlagsModern.NoCaster;
        if (legacyFlags.HasAnyFlag(AuraFlagsWotLK.EffectIndex0)) data.ActiveFlags |= 1u;
        if (legacyFlags.HasAnyFlag(AuraFlagsWotLK.EffectIndex1)) data.ActiveFlags |= 2u;
        if (legacyFlags.HasAnyFlag(AuraFlagsWotLK.EffectIndex2)) data.ActiveFlags |= 4u;

        data.CastUnit = legacyFlags.HasAnyFlag(AuraFlagsWotLK.NoCaster)
            ? guid
            : packet.ReadPackedGuid().To128(GetSession().GameState);

        // Cancelable: V3_4_3 client requires this flag for right-click-buff and the
        // CancelShapeshiftForm() Lua path (i.e. `/cancelform`, stance-bar toggle, and
        // direct buff right-click) to emit CMSG_CANCEL_AURA. Legacy 3.3.5a doesn't carry
        // a Cancelable bit on the wire — the client decides locally from spell attributes.
        // TC wotlk_classic gates AFLAG_CANCELABLE on caster==target (self-cast only), but
        // that's narrower than legacy 3.3.5a semantics: the player can right-click cancel
        // any positive non-passive buff on themselves regardless of who cast it (PWS from
        // a priest, Mark of the Wild from a druid, etc.). Gate purely on "positive aura
        // landing on the local player" — broader than TC, matches legacy client behavior.
        // This reads the legacy Positive bit, not the polarity above: the one aura AzerothCore
        // sends without it is another paladin's, which the player cannot cancel, and
        // TC wotlk_classic leaves Cancelable off an aura whose owner is not the target.
        bool isOnLocalPlayer = guid == GetSession().GameState.CurrentPlayerGuid;
        if (legacyFlags.HasAnyFlag(AuraFlagsWotLK.Positive) && isOnLocalPlayer)
            data.Flags |= AuraFlagsModern.Cancelable;

        if (legacyFlags.HasAnyFlag(AuraFlagsWotLK.Duration))
        {
            data.Duration = packet.ReadInt32();
            data.Remaining = packet.ReadInt32();
            if (data.Remaining > 0)
                aura.ExpiresAt = packet.GetReceivedTime() + data.Remaining.Value;
        }

        if (legacyFlags.HasAnyFlag(AuraFlagsWotLK.Scalable))
        {
            var points = ImmutableArray.CreateBuilder<float>(3);
            if (legacyFlags.HasAnyFlag(AuraFlagsWotLK.EffectIndex0)) points.Add(ReadAuraPoints(packet));
            if (legacyFlags.HasAnyFlag(AuraFlagsWotLK.EffectIndex1)) points.Add(ReadAuraPoints(packet));
            if (legacyFlags.HasAnyFlag(AuraFlagsWotLK.EffectIndex2)) points.Add(ReadAuraPoints(packet));
            data.Points = points.ToImmutable();
        }

        aura.AuraData = data;
        update.Auras.Add(aura);
    }

    // 4.3.4 sends an effect's amount as an int32.
    private static float ReadAuraPoints(WorldPacket packet) => IsCataLegacy ? packet.ReadInt32() : packet.ReadFloat();

    // Legacy 3.3.5a SMSG_HEALTH_UPDATE wire format: PackedGuid + uint32 health.
    // Modern V3_4_3 expects: PackedGuid128 + int64 health.
    [HandlesSmsg(Opcode.SMSG_HEALTH_UPDATE)]
    internal void HandleHealthUpdate(WorldPacket packet)
    {
        WowGuid128 guid = packet.ReadPackedGuid().To128(GetSession().GameState);
        uint health = packet.ReadUInt32();

        HealthUpdate update = new HealthUpdate(guid)
        {
            Health = health,
        };
        SendPacketToClient(update);
        World.Logging.SpellLogMessages.HealthUpdate(_melSpellLog, guid.Low, health);
    }

    // 3.3.5 SetPower sends SMSG_POWER_UPDATE at once and the same value again in the next
    // SMSG_UPDATE_OBJECT, whose Values block builds a POWER_UPDATE of its own for the player and
    // the pet, so the client got each of these changes twice. A value forwarded here waits for
    // the next Values entry of its power, which drops it if it only repeats the value. A power the
    // server changes in the field alone (regeneration, rage decay) still goes out from there.
    private readonly Dictionary<(WowGuid128 Guid, byte PowerType), int> _forwardedPowerUpdates = [];

    // Either way the forwarded value is used up: only the next entry for that power repeats it.
    private bool RepeatsForwardedPowerUpdate(WowGuid128 guid, byte powerType, int value) =>
        _forwardedPowerUpdates.Remove((guid, powerType), out int forwarded) && forwarded == value;

    // Legacy 3.3.5a SMSG_POWER_UPDATE wire format: PackedGuid + uint8 powerType + uint32 power.
    // Modern V3_4_3 expects: PackedGuid128 + int32 count + (int32 power, uint8 type)*.
    // The `type` byte is forwarded as-is — the V3_4_3 client interprets it as the
    // global PowerType enum, same as legacy (verified in HermesProxy-WOTLK fork
    // WorldClient.cs:5500-5510 which works for warrior rage).
    [HandlesSmsg(Opcode.SMSG_POWER_UPDATE)]
    internal void HandlePowerUpdate(WorldPacket packet)
    {
        WowGuid128 guid = packet.ReadPackedGuid().To128(GetSession().GameState);
        if (IsCataLegacy)
        {
            HandlePowerUpdateCata(packet, guid);
            return;
        }

        byte powerType = packet.ReadUInt8();
        int power = (int)packet.ReadUInt32();

        PowerUpdate update = new PowerUpdate(guid);
        update.Powers.Add(new PowerUpdatePower(power, powerType));
        SendPacketToClient(update);
        World.Logging.SpellLogMessages.PowerUpdate(_melSpellLog, guid.Low, (PowerType)powerType, power);

        var gameState = GetSession().GameState;
        if (guid == gameState.CurrentPlayerGuid || guid == gameState.CurrentPetGuid)
            _forwardedPowerUpdates[(guid, powerType)] = power;

        // Cache RunicPower for the local player so SpellGo can embed a RemainingPower
        // entry with the post-cast value (V3_4_3 wire shape — see CastFlag.RuneInfo branch).
        var runeState = GetSession().GameState.RuneState;
        if (runeState != null && (PowerType)powerType == PowerType.RunicPower &&
            guid == GetSession().GameState.CurrentPlayerGuid)
        {
            runeState.LastRunicPower = power;
        }
    }

    // 4.3.4 sends a count and a list of (type, value) pairs (TrinityCore 4.3.4 PowerUpdate),
    // which is the modern shape. Read the 3.3.5a way, the count's low byte came out as the power
    // type, so every unit's update named Rage with a garbage value. Its SetPower writes the power
    // field too, as 3.3.5a's does, so a forwarded value waits for that field the same way.
    void HandlePowerUpdateCata(WorldPacket packet, WowGuid128 guid)
    {
        PowerUpdate update = new PowerUpdate(guid);
        var gameState = GetSession().GameState;
        var runeState = guid == gameState.CurrentPlayerGuid ? gameState.RuneState : null;
        bool ownUnit = guid == gameState.CurrentPlayerGuid || guid == gameState.CurrentPetGuid;
        uint count = packet.ReadUInt32();
        for (uint i = 0; i < count; i++)
        {
            var powerType = ClassPowerTypes.ToModernPowerType((PowerType)packet.ReadUInt8());
            int power = packet.ReadInt32();
            update.Powers.Add(new PowerUpdatePower(power, (byte)powerType));
            if (ownUnit)
                _forwardedPowerUpdates[(guid, (byte)powerType)] = power;
            // The death knight's next rune cast tells the client this runic power in its
            // SMSG_SPELL_GO. Left at 0, every rune spell emptied the client's runic power, which
            // only the next change put back: at full, Frost Strike showed nothing to spend.
            if (runeState != null && powerType == PowerType.RunicPower)
                runeState.LastRunicPower = power;
        }
        SendPacketToClient(update);
    }

    // V3_4_3 DK rune-state legacy handlers. Older modern targets (V1_14 / V2_5) pre-date
    // Death Knights and never allocate RuneState, so the null-guard makes these no-ops.
    // RESYNC_RUNES and ADD_RUNE_POWER don't go on to the V3_4_3 client — TC fires the rune
    // opcodes thousands of times per session (especially RESYNC_RUNES with constantly-decaying
    // cooldown values), and forwarding overwhelmed the client (observed: WoW #132
    // ACCESS_VIOLATION crash). SpellGo's embedded RemainingRunes carries the per-cast snapshot,
    // and the V3_4_3 client manages the visual cooldown swirl from that snapshot — that's the
    // dominant path. The cached RuneState feeds the next CREATE block on zone change / mount.
    // CONVERT_RUNE comes only when a rune changes kind and is the client's only word of a death
    // rune, so it goes on to the 3.4.3 client too. Runes a spell made ready at once come from a
    // 3.3.5a server only in the cast's SPELL_GO, and HandleSpellGo sends ADD_RUNE_POWER for them.
    // TrinityCore 4.3.4 sends RESYNC_RUNES only at login, and the other two only when a spell or
    // an aura changes a rune, as TrinityCore cata_classic does; those two go on to the 4.4.2
    // client, which has no other way to learn of a death rune or of runes made ready at once.

    [HandlesSmsg(Opcode.SMSG_RESYNC_RUNES)]
    internal void HandleResyncRunes(WorldPacket packet)
    {
        var runeState = GetSession().GameState.RuneState;
        if (runeState == null)
            return;

        // TC 3.3.5 wire: u32 count (always MAX_RUNES, payload is junk on some builds);
        // for i in 0..count { u8 type; u8 cooldown }.
        packet.ReadUInt32();
        for (int i = 0; i < RuneStateData.MaxRunes; i++)
        {
            runeState.RuneTypes[i] = packet.ReadUInt8();
            runeState.Cooldowns[i] = packet.ReadUInt8();
        }
    }

    [HandlesSmsg(Opcode.SMSG_CONVERT_RUNE)]
    internal void HandleConvertRune(WorldPacket packet)
    {
        var runeState = GetSession().GameState.RuneState;
        if (runeState == null)
            return;

        byte index = packet.ReadUInt8();
        byte newType = packet.ReadUInt8();
        if (index >= RuneStateData.MaxRunes)
            return;

        runeState.RuneTypes[index] = newType;
        SendPacketToClient(new ConvertRune { Index = index, Rune = RuneTypeToClient(newType) });
    }

    [HandlesSmsg(Opcode.SMSG_ADD_RUNE_POWER)]
    internal void HandleAddRunePower(WorldPacket packet)
    {
        var runeState = GetSession().GameState.RuneState;
        if (runeState == null)
            return;

        // u32 mask of rune slots that just refreshed (cooldown -> ready, byte 255).
        uint mask = packet.ReadUInt32();
        for (int i = 0; i < RuneStateData.MaxRunes; i++)
        {
            if ((mask & (1u << i)) != 0)
                runeState.Cooldowns[i] = 255;
        }
        if (IsCataLegacy)
            SendPacketToClient(new AddRunePower { AddedRunesMask = mask });
    }

    // Map TC's per-slot rune type byte (Blood=0, Unholy=1, Frost=2, Death=3) to
    // the V3_4_3 per-rune-type power slot the client uses for cooldown animation.
    // Death runes are temporary conversions; the client tracks them by slot, so we
    // fall back to PowerType.Invalid (caller skips emitting an entry — the rune
    // visual will lag for one cycle until the slot reverts to its base type).
    private static PowerType RuneTypeToPowerType(byte runeType)
    {
        return runeType switch
        {
            0 => PowerType.RuneBlood,
            1 => PowerType.RuneUnholy,
            2 => PowerType.RuneFrost,
            _ => PowerType.Invalid,
        };
    }

    // The 3.4.3 and 4.4.2 clients number rune types Blood 0, Frost 1, Unholy 2, Death 3
    // (GetRuneType gives one more, RuneFrame.lua): sent TrinityCore's numbers, a Frost rune
    // turned back from death showed Unholy.
    private static uint RuneTypeToClient(byte runeType)
    {
        return runeType switch
        {
            1 => 2,
            2 => 1,
            _ => runeType,
        };
    }


    [HandlesSmsg(Opcode.SMSG_RESURRECT_REQUEST)]
    internal void HandleResurrectRequest(WorldPacket packet)
    {
        ResurrectRequest revive = new();
        revive.CasterGUID = packet.ReadGuid().To128(GetSession().GameState);
        revive.CasterVirtualRealmAddress = GetSession().RealmId.GetAddress();
        packet.ReadUInt32(); // Name Length
        revive.Name = packet.ReadCString();
        revive.Sickness = packet.ReadBool();
        revive.UseTimer = packet.ReadBool();
        SendPacketToClient(revive);
    }

    [HandlesSmsg(Opcode.SMSG_TOTEM_CREATED)]
    internal void HandleTotemCreated(WorldPacket packet)
    {
        TotemCreated totem = new();
        totem.Slot = packet.ReadUInt8();
        WowGuid64 legacyTotem = packet.ReadGuid();
        if (totem.Slot < GetSession().GameState.TotemGuids.Length)
            GetSession().GameState.TotemGuids[totem.Slot] = legacyTotem;
        totem.Totem = legacyTotem.To128(GetSession().GameState);
        totem.Duration = packet.ReadUInt32();
        totem.SpellId = packet.ReadUInt32();
        SendPacketToClient(totem);
    }

    [HandlesSmsg(Opcode.SMSG_SET_FLAT_SPELL_MODIFIER)]
    [HandlesSmsg(Opcode.SMSG_SET_PCT_SPELL_MODIFIER)]
    internal void HandleSetSpellModifier(WorldPacket packet)
    {
        if (IsCataLegacy)
        {
            HandleSetSpellModifierCata(packet);
            return;
        }

        byte classIndex = packet.ReadUInt8();
        byte modIndex = packet.ReadUInt8();
        int modValue = packet.ReadInt32();

        if (GetSession().GameState.CurrentPlayerCreateTime != 0)
        {
            SetSpellModifier spell = new SetSpellModifier(packet.GetUniversalOpcode(false));
            SpellModifierInfo mod = new SpellModifierInfo();
            SpellModifierData data = new SpellModifierData();
            data.ClassIndex = classIndex;
            mod.ModIndex = modIndex;
            data.ModifierValue = modValue;
            mod.ModifierData.Add(data);
            spell.Modifiers.Add(mod);
            SendPacketToClient(spell);
        }

        if (packet.GetUniversalOpcode(false) == Opcode.SMSG_SET_FLAT_SPELL_MODIFIER)
            GetSession().GameState.SetFlatSpellMod(modIndex, classIndex, modValue);
        else
            GetSession().GameState.SetPctSpellMod(modIndex, classIndex, modValue);
    }

    /// <summary>
    /// TrinityCore 4.3.4 SetSpellModifier::Write: every modifier of a kind in one packet, grouped
    /// by modifier index, each value a float. That is the modern packet's own shape; 3.3.5a
    /// sends one (class index, modifier index, int32) per packet.
    /// </summary>
    void HandleSetSpellModifierCata(WorldPacket packet)
    {
        Opcode opcode = packet.GetUniversalOpcode(false);
        bool flat = opcode == Opcode.SMSG_SET_FLAT_SPELL_MODIFIER;
        SetSpellModifier spell = new SetSpellModifier(opcode);

        uint modifierCount = packet.ReadUInt32();
        for (uint i = 0; i < modifierCount; i++)
        {
            uint dataCount = packet.ReadUInt32();
            SpellModifierInfo mod = new SpellModifierInfo { ModIndex = packet.ReadUInt8() };
            for (uint j = 0; j < dataCount; j++)
            {
                SpellModifierData data = new SpellModifierData();
                data.ClassIndex = packet.ReadUInt8();
                data.ModifierValue = (int)packet.ReadFloat();
                mod.ModifierData.Add(data);

                if (flat)
                    GetSession().GameState.SetFlatSpellMod(mod.ModIndex, data.ClassIndex, data.ModifierValue);
                else
                    GetSession().GameState.SetPctSpellMod(mod.ModIndex, data.ClassIndex, data.ModifierValue);
            }
            spell.Modifiers.Add(mod);
        }

        if (GetSession().GameState.CurrentPlayerCreateTime != 0)
            SendPacketToClient(spell);
    }

    /// <summary>
    /// Finds the aura slot containing the specified spell on a target.
    /// Returns -1 if the spell is not found in any aura slot.
    /// </summary>
    private int FindAuraSlotBySpellId(WowGuid128 target, uint spellId, Dictionary<int, UpdateField> updateFields)
    {
        int UNIT_FIELD_AURA = LegacyVersion.GetUpdateField(UnitField.UNIT_FIELD_AURA);
        if (UNIT_FIELD_AURA < 0)
            return -1;

        int aurasCount = LegacyVersion.GetAuraSlotsCount();
        for (int i = 0; i < aurasCount; i++)
        {
            if (updateFields.TryGetValue(UNIT_FIELD_AURA + i, out var field) && field.UInt32Value == spellId)
                return i;
        }

        return -1;
    }

    /// <summary>
    /// Sends an AuraUpdate packet to refresh the duration of an existing aura on a target.
    /// Called when an aura spell is recast on a target that already has the aura.
    /// </summary>
    private void SendAuraRefreshUpdate(WowGuid128 target, uint spellId, WowGuid128 caster, byte slot, Dictionary<int, UpdateField> updateFields)
    {
        AuraDataInfo? auraData = ReadAuraSlot(slot, target, updateFields);
        if (auraData == null || auraData.SpellID != spellId)
        {
            return;
        }

        auraData.CastUnit = caster;

        // For the current player, SMSG_UPDATE_AURA_DURATION will follow with the
        // correct server-authoritative duration (accounting for combo points, talents
        // like Improved Slice and Dice, etc.). Don't include a stale cached duration
        // in this proactive refresh update — it would show the wrong value briefly
        // and compound errors on subsequent refreshes.
        bool isCurrentPlayer = (target == GetSession().GameState.CurrentPlayerGuid);

        if (!isCurrentPlayer)
        {
            // For other targets (enemy debuffs, party buffs), use best-guess duration
            // since they don't receive SMSG_UPDATE_AURA_DURATION.
            GetSession().GameState.GetAuraDuration(target, slot, out int durationLeft, out int durationFull);

            if (durationFull <= 0)
            {
                durationFull = GameData.GetAuraSpellDuration(spellId);
            }

            if (durationFull > 0)
            {
                auraData.Flags |= AuraFlagsModern.Duration;
                auraData.Duration = durationFull;
                auraData.Remaining = durationFull;

                GetSession().GameState.StoreAuraDurationLeft(target, slot, durationFull, Environment.TickCount);
                GetSession().GameState.StoreAuraDurationFull(target, slot, durationFull);
            }
        }

        AuraInfo aura = new AuraInfo();
        aura.Slot = slot;
        aura.AuraData = auraData;

        AuraUpdate update = new AuraUpdate(target, false);
        update.Auras.Add(aura);
        SendPacketToClient(update);
    }

    [HandlesSmsg(Opcode.SMSG_SPELL_EXECUTE_LOG)]
    internal void HandleSpellExecuteLog(WorldPacket packet)
    {
        var session = GetSession().GameState;
        SpellExecuteLog log = new();
        log.Caster = packet.ReadPackedGuid().To128(session);
        log.SpellID = (int)packet.ReadUInt32();

        uint effectCount = packet.ReadUInt32();
        for (uint i = 0; i < effectCount; i++)
        {
            int effect = (int)packet.ReadUInt32();
            uint targetCount = packet.ReadUInt32();
            var entry = new SpellExecuteLogEffect { Effect = effect };

            switch (effect)
            {
                case 8:  // POWER_DRAIN
                case 62: // POWER_BURN
                    for (uint t = 0; t < targetCount; t++)
                    {
                        entry.PowerDrainTargets.Add(new SpellLogEffectPowerDrain
                        {
                            Victim = packet.ReadPackedGuid().To128(session),
                            Points = packet.ReadUInt32(),
                            PowerType = packet.ReadUInt32(),
                            Amplitude = packet.ReadFloat()
                        });
                    }
                    break;
                case 19: // ADD_EXTRA_ATTACKS
                    for (uint t = 0; t < targetCount; t++)
                    {
                        entry.ExtraAttacksTargets.Add(new SpellLogEffectExtraAttacks
                        {
                            Victim = packet.ReadPackedGuid().To128(session),
                            NumAttacks = packet.ReadUInt32()
                        });
                    }
                    break;
                case 68: // INTERRUPT_CAST — extra spell id has no 3.4.3 execute-log slot
                    for (uint t = 0; t < targetCount; t++)
                    {
                        entry.GenericVictimTargets.Add(packet.ReadPackedGuid().To128(session));
                        packet.ReadUInt32();
                    }
                    break;
                case 111: // DURABILITY_DAMAGE
                case 115: // DURABILITY_DAMAGE_PCT
                    for (uint t = 0; t < targetCount; t++)
                    {
                        entry.DurabilityDamageTargets.Add(new SpellLogEffectDurabilityDamage
                        {
                            Victim = packet.ReadPackedGuid().To128(session),
                            ItemID = packet.ReadInt32(),
                            Amount = packet.ReadInt32()
                        });
                    }
                    break;
                case 24:  // CREATE_ITEM
                case 157: // CREATE_ITEM_2
                    for (uint t = 0; t < targetCount; t++)
                        entry.TradeSkillTargets.Add((int)packet.ReadUInt32());
                    break;
                case 101: // FEED_PET
                    for (uint t = 0; t < targetCount; t++)
                        entry.FeedPetTargets.Add((int)packet.ReadUInt32());
                    break;
                case 18:  // RESURRECT
                case 28:  // SUMMON
                case 33:  // OPEN_LOCK
                case 50:  // TRANS_DOOR
                case 56:  // SUMMON_PET
                case 59:  // OPEN_LOCK_ITEM
                case 76:  // SUMMON_OBJECT_WILD
                case 81:  // CREATE_HOUSE
                case 83:  // DUEL
                case 102: // DISMISS_PET
                case 104: // SUMMON_OBJECT_SLOT1
                case 105:
                case 106:
                case 107: // SUMMON_OBJECT_SLOT4
                case 113: // RESURRECT_NEW
                    for (uint t = 0; t < targetCount; t++)
                        entry.GenericVictimTargets.Add(packet.ReadPackedGuid().To128(session));
                    break;
                default:
                    return;
            }

            log.Effects.Add(entry);
        }

        SendPacketToClient(log);
    }

    [HandlesSmsg(Opcode.SMSG_SPELL_MISS_LOG)]
    internal void HandleSpellMissLog(WorldPacket packet)
    {
        var session = GetSession().GameState;
        SpellMissLog log = new();
        log.SpellID = (int)packet.ReadUInt32();
        log.Caster = packet.ReadGuid().To128(session);
        bool hasDebug = packet.ReadUInt8() != 0;
        uint count = packet.ReadUInt32();
        for (uint i = 0; i < count; i++)
        {
            var entry = new SpellMissLogEntry
            {
                Victim = packet.ReadGuid().To128(session),
                MissReason = packet.ReadUInt8()
            };
            if (hasDebug)
            {
                packet.ReadFloat();
                packet.ReadFloat();
            }
            log.Entries.Add(entry);
        }
        SendPacketToClient(log);
    }

    [HandlesSmsg(Opcode.SMSG_DISPEL_FAILED)]
    internal void HandleDispelFailed(WorldPacket packet)
    {
        var session = GetSession().GameState;
        DispelFailed failed = new();
        failed.CasterGUID = packet.ReadGuid().To128(session);
        failed.VictimGUID = packet.ReadGuid().To128(session);
        failed.SpellID = packet.ReadUInt32();
        while (packet.Remaining() >= 4)
            failed.FailedSpells.Add((int)packet.ReadUInt32());
        SendPacketToClient(failed);
    }

    [HandlesSmsg(Opcode.SMSG_SPELL_STEAL_LOG)]
    internal void HandleSpellStealLog(WorldPacket packet)
    {
        var session = GetSession().GameState;
        SpellDispellLog spell = new();
        spell.IsSteal = true;
        spell.TargetGUID = packet.ReadPackedGuid().To128(session);
        spell.CasterGUID = packet.ReadPackedGuid().To128(session);
        spell.DispelledBySpellID = packet.ReadUInt32();
        packet.ReadUInt8();
        int count = packet.ReadInt32();
        for (int i = 0; i < count; i++)
        {
            spell.DispellData.Add(new SpellDispellData { SpellID = packet.ReadUInt32() });
            packet.ReadUInt8();
        }
        SendPacketToClient(spell);
    }
    [HandlesSmsg(Opcode.SMSG_MOUNT_RESULT)]
    internal void HandleMountResult(WorldPacket packet)
    {
        if (IsCataLegacy)
            HandleMountResultCata(packet);
    }

    internal void HandleMountResultCata(WorldPacket packet)
    {
        MountResult mount = new();
        mount.Result = packet.ReadUInt32();
        SendPacketToClient(mount);
    }
}
