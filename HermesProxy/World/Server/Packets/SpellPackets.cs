/*
 * Copyright (C) 2012-2020 CypherCore <http://github.com/CypherCore>
 * 
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with this program.  If not, see <http://www.gnu.org/licenses/>.
 */


using Framework.Constants;
using Framework.GameMath;
using Framework.IO;
using HermesProxy.Enums;
using HermesProxy.World.Dispatch;
using HermesProxy.World.Enums;
using HermesProxy.World.Objects;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Text;

namespace HermesProxy.World.Server.Packets;

/// <summary>
/// Helper methods for writing combat-related structures to SpanPacketWriter.
/// </summary>
internal static class SpellPacketHelpers
{
    /// <summary>
    /// Writes SpellCastLogData to a SpanPacketWriter.
    /// Returns false if PowerData exceeds maxPowerEntries (triggers fallback).
    /// </summary>
    public static bool WriteSpellCastLogData(ref SpanPacketWriter writer, SpellCastLogData logData, int maxPowerEntries)
    {
        if (logData.PowerData.Count > maxPowerEntries)
            return false;

        writer.WriteInt64(logData.Health);
        writer.WriteInt32(logData.AttackPower);
        writer.WriteInt32(logData.SpellPower);
        writer.WriteUInt32(logData.Armor);
        writer.WriteBits((uint)logData.PowerData.Count, 9);
        writer.FlushBits();

        foreach (var powerData in logData.PowerData)
        {
            writer.WriteInt32(powerData.PowerType);
            writer.WriteInt32(powerData.Amount);
            writer.WriteInt32(powerData.Cost);
        }

        return true;
    }

    /// <summary>
    /// Writes ContentTuningParams to a SpanPacketWriter.
    /// </summary>
    public static void WriteContentTuningParams(ref SpanPacketWriter writer, ContentTuningParams tuning)
    {
        writer.WriteFloat(tuning.PlayerItemLevel);
        writer.WriteFloat(tuning.TargetItemLevel);
        writer.WriteInt16(tuning.PlayerLevelDelta);
        writer.WriteUInt16(tuning.ScalingHealthItemLevelCurveID);
        writer.WriteUInt8(tuning.TargetLevel);
        writer.WriteUInt8(tuning.Expansion);
        writer.WriteUInt8(tuning.TargetMinScalingLevel);
        writer.WriteUInt8(tuning.TargetMaxScalingLevel);
        writer.WriteInt8(tuning.TargetScalingLevelDelta);
        writer.WriteUInt32((uint)tuning.Flags);
        writer.WriteBits((uint)tuning.TuningType, 4);
        writer.FlushBits();
    }

    // Size constants for MaxSize calculations
    public const int SpellCastLogDataFixedSize = 22; // 8 + 4 + 4 + 4 + 2 (bits flushed)
    public const int SpellLogPowerDataSize = 12;     // 3 ints
    public const int ContentTuningParamsSize = 22;   // 8 + 2 + 2 + 5 + 4 + 1 (bits flushed)
}

public class SendKnownSpells : ServerPacket, ISpanWritable
{
    public SendKnownSpells() : base(Opcode.SMSG_SEND_KNOWN_SPELLS, ConnectionType.Instance) { }

    public override void Write()
    {
        _worldPacket.WriteBit(InitialLogin);
        _worldPacket.WriteInt32(KnownSpells.Count);
        _worldPacket.WriteInt32(FavoriteSpells.Count);

        foreach (var spellId in KnownSpells)
            _worldPacket.WriteUInt32(spellId);

        foreach (var spellId in FavoriteSpells)
            _worldPacket.WriteUInt32(spellId);
    }

    // MaxSize: bit(1) + 2 counts(8) + spells + favorites
    // Reduced from 1024/128 to 256/16 based on typical usage (161-165 bytes = ~40 spells)
    private const int MaxKnownSpells = 256;
    private const int MaxFavoriteSpells = 16;
    public int MaxSize => 1 + 8 + MaxKnownSpells * 4 + MaxFavoriteSpells * 4;

    public int WriteToSpan(Span<byte> buffer)
    {
        if (KnownSpells.Count > MaxKnownSpells || FavoriteSpells.Count > MaxFavoriteSpells)
            return -1;

        var writer = new SpanPacketWriter(buffer);
        writer.WriteBit(InitialLogin);
        writer.WriteInt32(KnownSpells.Count);
        writer.WriteInt32(FavoriteSpells.Count);

        foreach (var spellId in KnownSpells)
            writer.WriteUInt32(spellId);

        foreach (var spellId in FavoriteSpells)
            writer.WriteUInt32(spellId);

        return writer.Position;
    }

    public bool InitialLogin;
    public List<uint> KnownSpells = new();
    public List<uint> FavoriteSpells = new(); // tradeskill recipes
}

public class SupercededSpells : ServerPacket, ISpanWritable
{
    public SupercededSpells() : base(Opcode.SMSG_SUPERCEDED_SPELLS, ConnectionType.Instance) { }

    public override void Write()
    {
        // V3_4_3 uses the same per-spell LearnedSpellInfo bit-cascade as
        // SMSG_LEARNED_SPELLS (see CypherCore SpellPackets.cs:302-315 + 1905-1931).
        // SpellID and Superceded are paired one-for-one by HandleSupercededSpells.
        if (ModernVersion.IsWotLKClassicOrLater)
        {
            int pairCount = Math.Min(SpellID.Count, Superceded.Count);
            _worldPacket.WriteInt32(pairCount);
            for (int i = 0; i < pairCount; ++i)
            {
                _worldPacket.WriteInt32((int)SpellID[i]);    // new spell
                _worldPacket.WriteBit(false);                // IsFavorite
                _worldPacket.WriteBit(false);                // field_8.HasValue
                _worldPacket.WriteBit(true);                 // Superceded.HasValue
                _worldPacket.WriteBit(false);                // TraitDefinitionID.HasValue
                _worldPacket.FlushBits();
                _worldPacket.WriteInt32((int)Superceded[i]); // old spell
            }
            return;
        }

        _worldPacket.WriteInt32(SpellID.Count);
        _worldPacket.WriteInt32(Superceded.Count);
        _worldPacket.WriteInt32(FavoriteSpellID.Count);

        foreach (var spellId in SpellID)
            _worldPacket.WriteUInt32(spellId);

        foreach (var spellId in Superceded)
            _worldPacket.WriteUInt32(spellId);

        foreach (var spellId in FavoriteSpellID)
            _worldPacket.WriteInt32(spellId);
    }

    // Cap for spell lists - usually 1 spell superceded at a time
    private const int MaxSpellsPerList = 8;
    // 3 counts(12) + 3 lists of spells(96)
    public int MaxSize => 12 + MaxSpellsPerList * 4 * 3;

    public int WriteToSpan(Span<byte> buffer)
    {
        if (ModernVersion.IsWotLKClassicOrLater)
        {
            int pairCount = Math.Min(SpellID.Count, Superceded.Count);
            if (pairCount > MaxSpellsPerList)
                return -1;

            var v343 = new SpanPacketWriter(buffer);
            v343.WriteInt32(pairCount);
            for (int i = 0; i < pairCount; ++i)
            {
                v343.WriteInt32((int)SpellID[i]);    // new spell
                v343.WriteBit(false);                // IsFavorite
                v343.WriteBit(false);                // field_8.HasValue
                v343.WriteBit(true);                 // Superceded.HasValue
                v343.WriteBit(false);                // TraitDefinitionID.HasValue
                v343.FlushBits();
                v343.WriteInt32((int)Superceded[i]); // old spell
            }
            return v343.Position;
        }

        if (SpellID.Count > MaxSpellsPerList ||
            Superceded.Count > MaxSpellsPerList ||
            FavoriteSpellID.Count > MaxSpellsPerList)
            return -1;

        var writer = new SpanPacketWriter(buffer);
        writer.WriteInt32(SpellID.Count);
        writer.WriteInt32(Superceded.Count);
        writer.WriteInt32(FavoriteSpellID.Count);

        foreach (var spellId in SpellID)
            writer.WriteUInt32(spellId);

        foreach (var spellId in Superceded)
            writer.WriteUInt32(spellId);

        foreach (var spellId in FavoriteSpellID)
            writer.WriteInt32(spellId);

        return writer.Position;
    }

    public List<uint> SpellID = new();
    public List<uint> Superceded = new();
    public List<int> FavoriteSpellID = new();
}

public sealed class LearnedSpells : ServerPacket, ISpanWritable
{
    // Practical cap - usually 1 spell per trainer click, hunter pet quest ~5
    private const int MaxSpells = 8;

    internal static readonly ServerPacketLayouts<ServerPacketLayout<LearnedSpells>> Layouts = new(
        (ClientVersionBuild.Zero, ClientVersionBuild.V3_4_3_54261, new FlatLayout()),
        (ClientVersionBuild.V3_4_3_54261, ClientVersionBuild.Zero, new PerSpellBitsLayout()));

    private static readonly ServerPacketLayout<LearnedSpells> Layout = Layouts.ForRunningClient();

    public LearnedSpells() : base(Opcode.SMSG_LEARNED_SPELLS, ConnectionType.Instance) { }

    public override void Write() => Layout.Write(this, _worldPacket);

    // MaxSize: 3 int32 (12) + 2 lists capped at 8 (64) + 1 bit byte = 77
    public int MaxSize => 12 + MaxSpells * 4 * 2 + 1;

    public int WriteToSpan(Span<byte> buffer)
    {
        if (Spells.Count > MaxSpells || FavoriteSpellID.Count > MaxSpells)
            return -1;

        return Layout.WriteToSpan(this, buffer);
    }

    /// <summary>Up to 2.5: the spells, then the favourites, then the bit.</summary>
    internal sealed class FlatLayout : ServerPacketLayout<LearnedSpells>
    {
        public override int MaxSize => 12 + MaxSpells * 4 * 2 + 1;

        public override void Write(LearnedSpells packet, WorldPacket data)
        {
            data.WriteInt32(packet.Spells.Count);
            data.WriteInt32(packet.FavoriteSpellID.Count);
            data.WriteUInt32(packet.SpecializationID);

            foreach (uint spell in packet.Spells)
                data.WriteUInt32(spell);

            foreach (int spell in packet.FavoriteSpellID)
                data.WriteInt32(spell);

            data.WriteBit(packet.SuppressMessaging);
            data.FlushBits();
        }

        public override int WriteToSpan(LearnedSpells packet, Span<byte> buffer)
        {
            var writer = new SpanPacketWriter(buffer);
            writer.WriteInt32(packet.Spells.Count);
            writer.WriteInt32(packet.FavoriteSpellID.Count);
            writer.WriteUInt32(packet.SpecializationID);

            foreach (uint spell in packet.Spells)
                writer.WriteUInt32(spell);

            foreach (int spell in packet.FavoriteSpellID)
                writer.WriteInt32(spell);

            writer.WriteBit(packet.SuppressMessaging);
            writer.FlushBits();
            return writer.Position;
        }
    }

    /// <summary>
    /// 3.4.3 on: int32 Count, uint32 SpecializationID, the SuppressMessaging bit, then per spell an
    /// int32 and four bits (IsFavorite, reserved, HasSuperceded, HasTraitDefinitionID). Without the
    /// per-spell bits the client mis-parses every entry and the spellbook ignores trainer spells
    /// until the next login. The span writer used to return -1 here, sending every learned spell
    /// down the boxed path with an "exceeded MaxSize" warning (#407).
    /// </summary>
    internal sealed class PerSpellBitsLayout : ServerPacketLayout<LearnedSpells>
    {
        // count and specialization, the bit's byte, then per spell an int32 and its bits' byte
        public override int MaxSize => 8 + 1 + MaxSpells * 5;

        public override void Write(LearnedSpells packet, WorldPacket data)
        {
            data.WriteInt32(packet.Spells.Count);
            data.WriteUInt32(packet.SpecializationID);
            data.WriteBit(packet.SuppressMessaging);
            data.FlushBits();
            foreach (uint spell in packet.Spells)
            {
                data.WriteInt32((int)spell);
                data.WriteBit(packet.FavoriteSpellID.Contains((int)spell));
                data.WriteBit(false);
                data.WriteBit(false);
                data.WriteBit(false);
                data.FlushBits();
            }
        }

        public override int WriteToSpan(LearnedSpells packet, Span<byte> buffer)
        {
            var writer = new SpanPacketWriter(buffer);
            writer.WriteInt32(packet.Spells.Count);
            writer.WriteUInt32(packet.SpecializationID);
            writer.WriteBit(packet.SuppressMessaging);
            writer.FlushBits();
            foreach (uint spell in packet.Spells)
            {
                writer.WriteInt32((int)spell);
                writer.WriteBit(packet.FavoriteSpellID.Contains((int)spell));
                writer.WriteBit(false);
                writer.WriteBit(false);
                writer.WriteBit(false);
                writer.FlushBits();
            }
            return writer.Position;
        }
    }

    public List<uint> Spells = new();
    public List<int> FavoriteSpellID = new();
    public uint SpecializationID;
    public bool SuppressMessaging;
}

public class SendUnlearnSpells : ServerPacket, ISpanWritable
{
    private const int MaxSpells = 8;

    public SendUnlearnSpells() : base(Opcode.SMSG_SEND_UNLEARN_SPELLS, ConnectionType.Instance) { }

    public override void Write()
    {
        _worldPacket.WriteInt32(Spells.Count);
        foreach (var spell in Spells)
            _worldPacket.WriteUInt32(spell);
    }

    // MaxSize: int32 count (4) + 8 spells (32) = 36
    public int MaxSize => 4 + MaxSpells * 4;

    public int WriteToSpan(Span<byte> buffer)
    {
        if (Spells.Count > MaxSpells)
            return -1;

        var writer = new SpanPacketWriter(buffer);
        writer.WriteInt32(Spells.Count);
        foreach (var spell in Spells)
            writer.WriteUInt32(spell);
        return writer.Position;
    }

    public List<uint> Spells = new();
}

public class UnlearnedSpells : ServerPacket, ISpanWritable
{
    private const int MaxSpells = 8;

    public UnlearnedSpells() : base(Opcode.SMSG_UNLEARNED_SPELLS, ConnectionType.Instance) { }

    public override void Write()
    {
        _worldPacket.WriteInt32(Spells.Count);
        foreach (uint spellId in Spells)
            _worldPacket.WriteUInt32(spellId);

        _worldPacket.WriteBit(SuppressMessaging);
        _worldPacket.FlushBits();
    }

    // MaxSize: int32 count (4) + 8 spells (32) + 1 bit byte = 37
    public int MaxSize => 4 + MaxSpells * 4 + 1;

    public int WriteToSpan(Span<byte> buffer)
    {
        if (Spells.Count > MaxSpells)
            return -1;

        var writer = new SpanPacketWriter(buffer);
        writer.WriteInt32(Spells.Count);
        foreach (uint spellId in Spells)
            writer.WriteUInt32(spellId);
        writer.WriteBit(SuppressMessaging);
        writer.FlushBits();
        return writer.Position;
    }

    public List<uint> Spells = new();
    public bool SuppressMessaging;
}

public class SendSpellHistory : ServerPacket, ISpanWritable
{
    // Practical cap for spell history at login
    private const int MaxEntries = 64;
    // Each entry: 6 fixed fields (24) + bits (1) = 25 bytes (unused optionals)
    private const int MaxEntrySize = 25;

    public SendSpellHistory() : base(Opcode.SMSG_SEND_SPELL_HISTORY, ConnectionType.Instance) { }

    public override void Write()
    {
        _worldPacket.WriteInt32(Entries.Count);
        Entries.ForEach(p => p.Write(_worldPacket));
    }

    // MaxSize: count (4) + 64 entries (25 each) = 1604
    public int MaxSize => 4 + MaxEntries * MaxEntrySize;

    public int WriteToSpan(Span<byte> buffer)
    {
        if (Entries.Count > MaxEntries)
            return -1;

        var writer = new SpanPacketWriter(buffer);
        writer.WriteInt32(Entries.Count);
        foreach (var entry in Entries)
        {
            writer.WriteUInt32(entry.SpellID);
            writer.WriteUInt32(entry.ItemID);
            writer.WriteUInt32(entry.Category);
            writer.WriteInt32(entry.RecoveryTime);
            writer.WriteInt32(entry.CategoryRecoveryTime);
            writer.WriteFloat(entry.ModRate);
            writer.WriteBit(false); // unused622_1
            writer.WriteBit(false); // unused622_2
            writer.WriteBit(entry.OnHold);
            writer.FlushBits();
            // unused622_1 and unused622_2 are never set
        }
        return writer.Position;
    }

    public List<SpellHistoryEntry> Entries = new();
}

public class SpellHistoryEntry
{
    public void Write(WorldPacket data)
    {
        data.WriteUInt32(SpellID);
        data.WriteUInt32(ItemID);
        data.WriteUInt32(Category);
        data.WriteInt32(RecoveryTime);
        data.WriteInt32(CategoryRecoveryTime);
        data.WriteFloat(ModRate);
        data.WriteBit(unused622_1.HasValue);
        data.WriteBit(unused622_2.HasValue);
        data.WriteBit(OnHold);
        data.FlushBits();

        if (unused622_1.HasValue)
            data.WriteUInt32(unused622_1.Value);
        if (unused622_2.HasValue)
            data.WriteUInt32(unused622_2.Value);
    }

    public uint SpellID;
    public uint ItemID;
    public uint Category;
    public int RecoveryTime;
    public int CategoryRecoveryTime;
    public float ModRate = 1.0f;
    public bool OnHold;
    uint? unused622_1 = null;   // This field is not used for anything in the client in 6.2.2.20444
    uint? unused622_2 = null;   // This field is not used for anything in the client in 6.2.2.20444
}

public class SendSpellCharges : ServerPacket, ISpanWritable
{
    // Practical cap for spell charges - limited charge categories
    private const int MaxEntries = 16;
    // Each entry: uint + uint + float + byte = 13 bytes
    private const int EntrySize = 13;

    public SendSpellCharges() : base(Opcode.SMSG_SEND_SPELL_CHARGES, ConnectionType.Instance) { }

    public override void Write()
    {
        _worldPacket.WriteInt32(Entries.Count);
        Entries.ForEach(p => p.Write(_worldPacket));
    }

    // MaxSize: count (4) + 16 entries (13 each) = 212
    public int MaxSize => 4 + MaxEntries * EntrySize;

    public int WriteToSpan(Span<byte> buffer)
    {
        if (Entries.Count > MaxEntries)
            return -1;

        var writer = new SpanPacketWriter(buffer);
        writer.WriteInt32(Entries.Count);
        foreach (var entry in Entries)
        {
            writer.WriteUInt32(entry.Category);
            writer.WriteUInt32(entry.NextRecoveryTime);
            writer.WriteFloat(entry.ChargeModRate);
            writer.WriteUInt8(entry.ConsumedCharges);
        }
        return writer.Position;
    }

    public List<SpellChargeEntry> Entries = new();
}

public class SpellChargeEntry
{
    public void Write(WorldPacket data)
    {
        data.WriteUInt32(Category);
        data.WriteUInt32(NextRecoveryTime);
        data.WriteFloat(ChargeModRate);
        data.WriteUInt8(ConsumedCharges);
    }

    public uint Category;
    public uint NextRecoveryTime;
    public float ChargeModRate = 1.0f;
    public byte ConsumedCharges;
}

public readonly record struct CancelAura(uint SpellID, WowGuid128 CasterGUID);

/// <summary>Data only — parsing lives in <c>GetMirrorImageDataCodec</c>, behaviour in <c>SpellSystem</c>.</summary>
public readonly record struct GetMirrorImageData(WowGuid128 UnitGUID, uint DisplayID);

public class CancelAutoRepeat : ServerPacket, ISpanWritable
{
    public CancelAutoRepeat() : base(Opcode.SMSG_CANCEL_AUTO_REPEAT) { }

    public override void Write()
    {
        _worldPacket.WritePackedGuid128(Guid);
    }

    public int MaxSize => PackedGuidHelper.MaxPackedGuid128Size;

    public int WriteToSpan(Span<byte> buffer)
    {
        var writer = new SpanPacketWriter(buffer);
        writer.WritePackedGuid128(Guid.Low, Guid.High);
        return writer.Position;
    }

    public WowGuid128 Guid;
}

public class AuraUpdate : ServerPacket
{
    private static readonly Microsoft.Extensions.Logging.ILogger _melAuraWriteLog =
        Framework.Logging.Log.CreateMelLogger(Framework.Logging.Log.CategoryServer);

    public AuraUpdate(WowGuid128 guid, bool all) : base(Opcode.SMSG_AURA_UPDATE, ConnectionType.Instance) 
    {
        UnitGUID = guid;
        UpdateAll = all;
    }

    public override void Write()
    {
        _worldPacket.WriteBit(UpdateAll);
        _worldPacket.WriteBits(Auras.Count, 9);
        foreach (AuraInfo aura in Auras)
            aura.Write(_worldPacket);

        _worldPacket.WritePackedGuid128(UnitGUID);

        World.Logging.SpellLogMessages.AuraUpdateWritten(
            _melAuraWriteLog, UnitGUID.Low, UnitGUID.High, UpdateAll, Auras.Count, _worldPacket.GetSize());
    }

    public bool UpdateAll;
    public List<AuraInfo> Auras = new();
    public WowGuid128 UnitGUID;
}

public struct AuraInfo
{
    public void Write(WorldPacket data)
    {
        data.WriteUInt8(Slot);
        data.WriteBit(AuraData != null);
        data.FlushBits();

        if (AuraData != null)
            AuraData.Write(data);
    }

    public byte Slot;
    public AuraDataInfo AuraData;

    // Not on the wire. When the aura runs out on the proxy's clock (the legacy packet's receive
    // time plus the time it had left), 0 for an aura without a duration. A refresh is told from
    // any other update of the same aura by this moving later.
    public int ExpiresAt;
}

// Record class so the compiler synthesizes Equals/GetHashCode over the auto-properties
// below. The dedup in HandleAuraUpdate (SpellHandler.cs) compares incoming vs cached
// AuraDataInfo via the record's auto-Equals to skip no-op SMSG_AURA_UPDATE_ALL resyncs.
//
// Tick fields (Duration / Remaining / TimeMod) are kept as plain instance fields below,
// NOT as auto-properties — records' synthesized equality only considers properties, so
// fields are excluded automatically. This is intentional: those values tick monotonically
// every server refresh; including them would prevent dedup from ever matching.
//
// Points / EstimatedPoints use ImmutableArray<float> so the record's auto-Equals can do
// structural element-by-element comparison (List<T>'s default comparer is reference-only).
public record class AuraDataInfo
{
    public void Write(WorldPacket data)
    {
        data.WritePackedGuid128(CastID);
        data.WriteUInt32(SpellID);
        data.WriteUInt32(SpellXSpellVisualID);
        data.WriteUInt16((ushort)Flags);
        data.WriteUInt32(ActiveFlags);
        data.WriteUInt16(CastLevel);
        data.WriteUInt8(Applications);
        data.WriteInt32(ContentTuningID);
        // NoCaster modern flag (bit 0x01) tells the V3_4_3 client the caster GUID is
        // implicit (self-cast / environmental) — do NOT transmit a CastUnit GUID. CypherCore
        // omits it for self-cast shapeshift forms; if we transmit it anyway the V3_4_3
        // stance-bar / right-click-buff / `/cancelform` paths refuse to bind, leaving the
        // player visually shapeshifted with no in-client cancel route.
        bool writeCastUnit = CastUnit != default && (Flags & AuraFlagsModern.NoCaster) == 0;
        data.WriteBit(writeCastUnit);
        data.WriteBit(Duration.HasValue);
        data.WriteBit(Remaining.HasValue);
        data.WriteBit(TimeMod.HasValue);
        data.WriteBits(Points.Length, 6);
        data.WriteBits(EstimatedPoints.Length, 6);
        data.WriteBit(ContentTuning != null);

        if (ContentTuning != null)
            ContentTuning.Write(data);

        if (writeCastUnit)
            data.WritePackedGuid128(CastUnit);

        if (Duration.HasValue)
            data.WriteInt32(Duration.Value);

        if (Remaining.HasValue)
            data.WriteInt32(Remaining.Value);

        if (TimeMod.HasValue)
            data.WriteFloat(TimeMod.Value);

        foreach (var point in Points)
            data.WriteFloat(point);

        foreach (var point in EstimatedPoints)
            data.WriteFloat(point);
    }

    // Auto-properties — included in the record's compiler-generated Equals.
    public WowGuid128 CastID { get; set; }
    public uint SpellID { get; set; }
    public uint SpellXSpellVisualID { get; set; }
    public AuraFlagsModern Flags { get; set; }
    public uint ActiveFlags { get; set; }
    public ushort CastLevel { get; set; } = 1;
    public byte Applications { get; set; } = 1;
    public int ContentTuningID { get; set; }
    public ContentTuningParams? ContentTuning { get; set; }
    public WowGuid128 CastUnit { get; set; }
    public ImmutableArray<float> Points { get; set; } = ImmutableArray<float>.Empty;
    public ImmutableArray<float> EstimatedPoints { get; set; } = ImmutableArray<float>.Empty;

    // Plain instance fields — EXCLUDED from the record's compiler-generated Equals.
    // Server resyncs that differ only in these tick values are dropped by the dedup;
    // the V3_4_3 client decrements its local Duration copy between refreshes anyway.
    public int? Duration;
    public int? Remaining;
    public float? TimeMod;
}

public class ContentTuningParams
{
    public void Write(WorldPacket data)
    {
        data.WriteFloat(PlayerItemLevel);
        data.WriteFloat(TargetItemLevel);
        data.WriteInt16(PlayerLevelDelta);
        data.WriteUInt16(ScalingHealthItemLevelCurveID);
        data.WriteUInt8(TargetLevel);
        data.WriteUInt8(Expansion);
        data.WriteUInt8(TargetMinScalingLevel);
        data.WriteUInt8(TargetMaxScalingLevel);
        data.WriteInt8(TargetScalingLevelDelta);
        data.WriteUInt32((uint)Flags);
        data.WriteBits(TuningType, 4);
        data.FlushBits();
    }

    public ContentTuningType TuningType;
    public short PlayerLevelDelta;
    public float PlayerItemLevel;
    public float TargetItemLevel = 0.0f;
    public ushort ScalingHealthItemLevelCurveID;
    public byte TargetLevel;
    public byte Expansion;
    public byte TargetMinScalingLevel;
    public byte TargetMaxScalingLevel;
    public sbyte TargetScalingLevelDelta;
    public ContentTuningFlags Flags = ContentTuningFlags.NoLevelScaling | ContentTuningFlags.NoItemLevelScaling;

    public enum ContentTuningType
    {
        CreatureToPlayerDamage = 1,
        PlayerToCreatureDamage = 2,
        CreatureToCreatureDamage = 4,
        PlayerToSandboxScaling = 7, // NYI
        PlayerToPlayerExpectedStat = 8
    }

    public enum ContentTuningFlags
    {
        NoLevelScaling = 0x1,
        NoItemLevelScaling = 0x2
    }
}

/// <param name="Cast">
/// Stays a class. It nests the target block, two optional-cost lists and a weight list, which
/// the reader fills in as it goes. One allocation per cast survives.
/// </param>
public readonly record struct CastSpell(SpellCastRequest Cast);

public readonly record struct PetCastSpell(WowGuid128 PetGUID, SpellCastRequest Cast);

public readonly record struct UseItem(byte PackSlot, byte Slot, WowGuid128 CastItem, SpellCastRequest Cast);

/// <summary>Which client's <see cref="SpellCastRequest"/> is on the wire; the codec picks it.</summary>
public enum SpellCastRequestShape
{
    /// <summary>V1_14 / V2_5: two counts, no crafting order bit.</summary>
    Classic,
    /// <summary>3.4.3: a third count (removed modifications) and a crafting order bit.</summary>
    WotLKClassic,
    /// <summary>
    /// 4.4.2: a CraftingFlags byte after the three counts (TrinityCore cata_classic, and the
    /// client's writer). Read as 3.4.3, every bit after it came out one byte early: the target
    /// flags read as 0, so a cast lost its target and the server fell back to the selection.
    /// </summary>
    CataClassic,
}

public class SpellCastRequest
{
    public static SpellCastRequestShape RunningClientShape =>
        ModernVersion.IsWotLKClassicOrLater ? SpellCastRequestShape.WotLKClassic : SpellCastRequestShape.Classic;

    public void Read(WorldPacket data) => Read(data, RunningClientShape);

    public void Read(WorldPacket data, SpellCastRequestShape shape)
    {
        CastID = data.ReadPackedGuid128();
        Misc[0] = data.ReadUInt32();
        Misc[1] = data.ReadUInt32();
        SpellID = data.ReadUInt32();

        SpellXSpellVisualID = data.ReadUInt32();

        MissileTrajectory.Read(data);
        CraftingNPC = data.ReadPackedGuid128();

        // V3_4_3.54261 wire quirks: `removedModificationsCount` is a count-only uint32
        // (no per-entry payload), and `hasCraftingOrderID` is bit-only (no UInt64
        // follow-up). Newer V3_4_4+ ships per-entry payloads for both — adding those
        // reads on 54261 throws IndexOutOfRange.
        var optionalReagentsCount = data.ReadUInt32();
        var optionalCurrenciesCount = data.ReadUInt32();
        // V3_4_1+ wire field; not present in V1_14 / V2_5 SpellCastRequest layout.
        if (shape >= SpellCastRequestShape.WotLKClassic)
            _ = data.ReadUInt32(); // removedModificationsCount — count only, no per-entry payload in 54261
        if (shape >= SpellCastRequestShape.CataClassic)
            _ = data.ReadUInt8(); // CraftingFlags

        for (var i = 0; i < optionalReagentsCount; ++i)
        {
            var reagent = new SpellOptionalReagent();
            reagent.Read(data);
            OptionalReagents.Add(reagent);
        }

        for (var i = 0; i < optionalCurrenciesCount; ++i)
        {
            var currency = new SpellExtraCurrencyCost();
            currency.Read(data);
            OptionalCurrencies.Add(currency);
        }

        SendCastFlags = data.ReadBits<uint>(5);
        bool hasMoveUpdate = data.HasBit();
        var weightCount = data.ReadBits<uint>(2);
        // V3_4_1+ bit; not present in V1_14 / V2_5 SpellCastRequest layout.
        if (shape >= SpellCastRequestShape.WotLKClassic)
            _ = data.HasBit(); // hasCraftingOrderID — bit only, no UInt64 follow-up in 54261
        Target.Read(data, shape);

        if (hasMoveUpdate)
        {
            MoverGUID = data.ReadPackedGuid128();
            ModernMovementCodec.Read(data, out MovementInfo moveUpdate);
            MoveUpdate = moveUpdate;
        }

        for (var i = 0; i < weightCount; ++i)
        {
            data.ResetBitPos();
            SpellWeight weight;
            weight.Type = data.ReadBits<uint>(2);
            weight.ID = data.ReadInt32();
            weight.Quantity = data.ReadUInt32();
            Weight.Add(weight);
        }
    }

    /// <inheritdoc cref="Read(WorldPacket)"/>
    public void Read(ref SpanPacketReader data) => Read(ref data, RunningClientShape);

    /// <inheritdoc cref="Read(WorldPacket, SpellCastRequestShape)"/>
    public void Read(ref SpanPacketReader data, SpellCastRequestShape shape)
    {
        CastID = data.ReadPackedGuid128();
        Misc[0] = data.ReadUInt32();
        Misc[1] = data.ReadUInt32();
        SpellID = data.ReadUInt32();

        SpellXSpellVisualID = data.ReadUInt32();

        MissileTrajectory.Read(ref data);
        CraftingNPC = data.ReadPackedGuid128();

        // V3_4_3.54261 wire quirks: `removedModificationsCount` is a count-only uint32
        // (no per-entry payload), and `hasCraftingOrderID` is bit-only (no UInt64
        // follow-up). Newer V3_4_4+ ships per-entry payloads for both — adding those
        // reads on 54261 throws IndexOutOfRange.
        var optionalReagentsCount = data.ReadUInt32();
        var optionalCurrenciesCount = data.ReadUInt32();
        // V3_4_1+ wire field; not present in V1_14 / V2_5 SpellCastRequest layout.
        if (shape >= SpellCastRequestShape.WotLKClassic)
            _ = data.ReadUInt32(); // removedModificationsCount — count only, no per-entry payload in 54261
        if (shape >= SpellCastRequestShape.CataClassic)
            _ = data.ReadUInt8(); // CraftingFlags

        for (var i = 0; i < optionalReagentsCount; ++i)
        {
            var reagent = new SpellOptionalReagent();
            reagent.Read(ref data);
            OptionalReagents.Add(reagent);
        }

        for (var i = 0; i < optionalCurrenciesCount; ++i)
        {
            var currency = new SpellExtraCurrencyCost();
            currency.Read(ref data);
            OptionalCurrencies.Add(currency);
        }

        SendCastFlags = data.ReadBits<uint>(5);
        bool hasMoveUpdate = data.HasBit();
        var weightCount = data.ReadBits<uint>(2);
        // V3_4_1+ bit; not present in V1_14 / V2_5 SpellCastRequest layout.
        if (shape >= SpellCastRequestShape.WotLKClassic)
            _ = data.HasBit(); // hasCraftingOrderID — bit only, no UInt64 follow-up in 54261
        Target.Read(ref data, shape);

        if (hasMoveUpdate)
        {
            MoverGUID = data.ReadPackedGuid128();
            ModernMovementCodec.Read(ref data, out MovementInfo moveUpdate);
            MoveUpdate = moveUpdate;
        }

        for (var i = 0; i < weightCount; ++i)
        {
            data.ResetBitPos();
            SpellWeight weight;
            weight.Type = data.ReadBits<uint>(2);
            weight.ID = data.ReadInt32();
            weight.Quantity = data.ReadUInt32();
            Weight.Add(weight);
        }
    }

    public WowGuid128 CastID;
    public uint SpellID;
    public uint SpellXSpellVisualID;
    public uint SendCastFlags;
    public SpellTargetData Target = new();
    public MissileTrajectoryRequest MissileTrajectory;
    public WowGuid128 MoverGUID;
    public MovementInfo? MoveUpdate;
    public List<SpellWeight> Weight = new();
    public List<SpellOptionalReagent> OptionalReagents = new(3);
    public List<SpellExtraCurrencyCost> OptionalCurrencies = new(5 /*MAX_ITEM_EXT_COST_CURRENCIES*/);
    public WowGuid128 CraftingNPC;
    public uint[] Misc = new uint[2];
}

public struct MissileTrajectoryRequest
{
    public void Read(WorldPacket data)
    {
        Pitch = data.ReadFloat();
        Speed = data.ReadFloat();
    }

    /// <inheritdoc cref="Read(WorldPacket)"/>
    /// <remarks>Generated from the WorldPacket reader; SpellCastRequestReaderEquivalenceTests keeps the pair in step.</remarks>
    public void Read(ref SpanPacketReader data)
    {
        Pitch = data.ReadFloat();
        Speed = data.ReadFloat();
    }

    public float Pitch;
    public float Speed;
}

public struct SpellWeight
{
    public uint Type;
    public int ID;
    public uint Quantity;
}

public struct SpellOptionalReagent
{
    public void Read(WorldPacket data)
    {
        ItemID = data.ReadInt32();
        Slot = data.ReadInt32();
        Count = data.ReadInt32();
    }

    /// <inheritdoc cref="Read(WorldPacket)"/>
    /// <remarks>Generated from the WorldPacket reader; SpellCastRequestReaderEquivalenceTests keeps the pair in step.</remarks>
    public void Read(ref SpanPacketReader data)
    {
        ItemID = data.ReadInt32();
        Slot = data.ReadInt32();
        Count = data.ReadInt32();
    }

    public int ItemID;
    public int Slot;
    public int Count;
}

public struct SpellExtraCurrencyCost
{
    public void Read(WorldPacket data)
    {
        CurrencyID = data.ReadInt32();
        Slot = data.ReadInt32();
        Count = data.ReadInt32();
    }

    /// <inheritdoc cref="Read(WorldPacket)"/>
    /// <remarks>Generated from the WorldPacket reader; SpellCastRequestReaderEquivalenceTests keeps the pair in step.</remarks>
    public void Read(ref SpanPacketReader data)
    {
        CurrencyID = data.ReadInt32();
        Slot = data.ReadInt32();
        Count = data.ReadInt32();
    }

    public int CurrencyID;
    public int Slot;
    public int Count;
}

public readonly record struct CancelCast(WowGuid128 CastID, uint SpellID);

/// <param name="Reason">
/// 40 = /run SpellStopCasting(), 16 = movement/AURA_INTERRUPT_FLAG_MOVE,
/// 41 = turning/AURA_INTERRUPT_FLAG_TURNING. Does not match SpellCastResult.
/// </param>
public readonly record struct CancelChannelling(int SpellID, int Reason);

class SpellPrepare : ServerPacket, ISpanWritable
{
    public SpellPrepare() : base(Opcode.SMSG_SPELL_PREPARE, ConnectionType.Instance) { }

    public override void Write()
    {
        _worldPacket.WritePackedGuid128(ClientCastID);
        _worldPacket.WritePackedGuid128(ServerCastID);
    }

    public int MaxSize => PackedGuidHelper.MaxPackedGuid128Size * 2; // 2 packed GUIDs

    public int WriteToSpan(Span<byte> buffer)
    {
        var writer = new SpanPacketWriter(buffer);
        writer.WritePackedGuid128(ClientCastID.Low, ClientCastID.High);
        writer.WritePackedGuid128(ServerCastID.Low, ServerCastID.High);
        return writer.Position;
    }

    public WowGuid128 ClientCastID;
    public WowGuid128 ServerCastID;
}

class CastFailed : ServerPacket, ISpanWritable
{
    public CastFailed() : base(Opcode.SMSG_CAST_FAILED, ConnectionType.Instance) { }

    public override void Write()
    {
        _worldPacket.WritePackedGuid128(CastID);
        _worldPacket.WriteUInt32(SpellID);
        _worldPacket.WriteUInt32(SpellXSpellVisualID);
        _worldPacket.WriteUInt32(Reason);
        _worldPacket.WriteInt32(FailedArg1);
        _worldPacket.WriteInt32(FailedArg2);
    }

    public int MaxSize => PackedGuidHelper.MaxPackedGuid128Size + 4 * 4 + 4 * 2; // GUID + 4 uint32 + 2 int32

    public int WriteToSpan(Span<byte> buffer)
    {
        var writer = new SpanPacketWriter(buffer);
        writer.WritePackedGuid128(CastID.Low, CastID.High);
        writer.WriteUInt32(SpellID);
        writer.WriteUInt32(SpellXSpellVisualID);
        writer.WriteUInt32(Reason);
        writer.WriteInt32(FailedArg1);
        writer.WriteInt32(FailedArg2);
        return writer.Position;
    }

    public WowGuid128 CastID;
    public uint SpellID;
    public uint Reason;
    public int FailedArg1 = -1;
    public int FailedArg2 = -1;
    public uint SpellXSpellVisualID;
}

class PetCastFailed : ServerPacket, ISpanWritable
{
    public PetCastFailed() : base(Opcode.SMSG_PET_CAST_FAILED, ConnectionType.Instance) { }

    public override void Write()
    {
        _worldPacket.WritePackedGuid128(CastID);
        _worldPacket.WriteUInt32(SpellID);
        _worldPacket.WriteUInt32(Reason);
        _worldPacket.WriteInt32(FailedArg1);
        _worldPacket.WriteInt32(FailedArg2);
    }

    public int MaxSize => PackedGuidHelper.MaxPackedGuid128Size + 4 * 3 + 4 * 2; // GUID + 3 uint32 + 2 int32

    public int WriteToSpan(Span<byte> buffer)
    {
        var writer = new SpanPacketWriter(buffer);
        writer.WritePackedGuid128(CastID.Low, CastID.High);
        writer.WriteUInt32(SpellID);
        writer.WriteUInt32(Reason);
        writer.WriteInt32(FailedArg1);
        writer.WriteInt32(FailedArg2);
        return writer.Position;
    }

    public WowGuid128 CastID;
    public uint SpellID;
    public uint Reason;
    public int FailedArg1 = -1;
    public int FailedArg2 = -1;
}

public class SpellFailure : ServerPacket, ISpanWritable
{
    public SpellFailure() : base(Opcode.SMSG_SPELL_FAILURE, ConnectionType.Instance) { }

    public override void Write()
    {
        _worldPacket.WritePackedGuid128(CasterUnit);
        _worldPacket.WritePackedGuid128(CastID);
        _worldPacket.WriteUInt32(SpellID);
        _worldPacket.WriteUInt32(SpellXSpellVisualID);
        _worldPacket.WriteUInt16(Reason);
    }

    public int MaxSize => PackedGuidHelper.MaxPackedGuid128Size * 2 + 4 * 2 + 2; // 2 GUIDs + 2 uint32 + ushort

    public int WriteToSpan(Span<byte> buffer)
    {
        var writer = new SpanPacketWriter(buffer);
        writer.WritePackedGuid128(CasterUnit.Low, CasterUnit.High);
        writer.WritePackedGuid128(CastID.Low, CastID.High);
        writer.WriteUInt32(SpellID);
        writer.WriteUInt32(SpellXSpellVisualID);
        writer.WriteUInt16(Reason);
        return writer.Position;
    }

    public WowGuid128 CasterUnit;
    public override bool NeedsObject(WowGuid128 guid) => guid == CasterUnit;
    public WowGuid128 CastID;
    public uint SpellID;
    public uint SpellXSpellVisualID;
    public ushort Reason;
}

public class SpellFailedOther : ServerPacket, ISpanWritable
{
    public SpellFailedOther() : base(Opcode.SMSG_SPELL_FAILED_OTHER, ConnectionType.Instance) { }

    public override void Write()
    {
        _worldPacket.WritePackedGuid128(CasterUnit);
        _worldPacket.WritePackedGuid128(CastID);
        _worldPacket.WriteUInt32(SpellID);
        _worldPacket.WriteUInt32(SpellXSpellVisualID);
        _worldPacket.WriteUInt8(Reason);
    }

    public int MaxSize => PackedGuidHelper.MaxPackedGuid128Size * 2 + 4 * 2 + 1; // 2 GUIDs + 2 uint32 + byte

    public int WriteToSpan(Span<byte> buffer)
    {
        var writer = new SpanPacketWriter(buffer);
        writer.WritePackedGuid128(CasterUnit.Low, CasterUnit.High);
        writer.WritePackedGuid128(CastID.Low, CastID.High);
        writer.WriteUInt32(SpellID);
        writer.WriteUInt32(SpellXSpellVisualID);
        writer.WriteUInt8(Reason);
        return writer.Position;
    }

    public WowGuid128 CasterUnit;
    public override bool NeedsObject(WowGuid128 guid) => guid == CasterUnit;
    public WowGuid128 CastID;
    public uint SpellID;
    public uint SpellXSpellVisualID;
    public byte Reason;
}

public sealed class SpellStart : ServerPacket
{
    internal static readonly ServerPacketLayouts<ServerPacketLayout<SpellStart>> Layouts = new(
        (ClientVersionBuild.Zero, ClientVersionBuild.V3_4_3_54261, new ClassicEraLayout()),
        (ClientVersionBuild.V3_4_3_54261, ClientVersionBuild.V4_4_2_60895, new WotLKClassicLayout()),
        (ClientVersionBuild.V4_4_2_60895, ClientVersionBuild.Zero, new CataClassicLayout()));

    private static readonly ServerPacketLayout<SpellStart> Layout = Layouts.ForRunningClient();

    /// <summary>1.14 and 2.5.</summary>
    internal sealed class ClassicEraLayout : ServerPacketLayout<SpellStart>
    {
        public override void Write(SpellStart packet, WorldPacket data)
        {
            packet.Cast.WriteClassicEra(data);
        }
    }

    /// <summary>3.4.3.</summary>
    internal sealed class WotLKClassicLayout : ServerPacketLayout<SpellStart>
    {
        public override void Write(SpellStart packet, WorldPacket data)
        {
            packet.Cast.WriteWotLKClassic(data);
        }
    }

    /// <summary>4.4.2.</summary>
    internal sealed class CataClassicLayout : ServerPacketLayout<SpellStart>
    {
        public override void Write(SpellStart packet, WorldPacket data)
        {
            packet.Cast.WriteCataClassic(data);
        }
    }

    /// <summary>
    /// Set by whoever builds the packet, which is every caller. Building one here as well cost a
    /// second <see cref="SpellCastData"/> — five lists, a target and a heal prediction — that was
    /// thrown away on the next line.
    /// </summary>
    public SpellCastData Cast = null!;

    public SpellStart() : base(Opcode.SMSG_SPELL_START, ConnectionType.Instance)
    {
    }

    public override bool NeedsObject(WowGuid128 guid) => guid == Cast.CasterUnit;

    public override void Write() => Layout.Write(this, _worldPacket);
}

sealed class SpellGo : ServerPacket
{
    internal static readonly ServerPacketLayouts<ServerPacketLayout<SpellGo>> Layouts = new(
        (ClientVersionBuild.Zero, ClientVersionBuild.V3_4_3_54261, new ClassicEraLayout()),
        (ClientVersionBuild.V3_4_3_54261, ClientVersionBuild.V4_4_2_60895, new WotLKClassicLayout()),
        (ClientVersionBuild.V4_4_2_60895, ClientVersionBuild.Zero, new CataClassicLayout()));

    private static readonly ServerPacketLayout<SpellGo> Layout = Layouts.ForRunningClient();

    /// <summary>1.14 and 2.5.</summary>
    internal sealed class ClassicEraLayout : ServerPacketLayout<SpellGo>
    {
        public override void Write(SpellGo packet, WorldPacket data)
        {
            packet.Cast.WriteClassicEra(data);
            packet.WriteLogData(data);
        }
    }

    /// <summary>3.4.3.</summary>
    internal sealed class WotLKClassicLayout : ServerPacketLayout<SpellGo>
    {
        public override void Write(SpellGo packet, WorldPacket data)
        {
            packet.Cast.WriteWotLKClassic(data);
            packet.WriteLogData(data);
        }
    }

    /// <summary>4.4.2.</summary>
    internal sealed class CataClassicLayout : ServerPacketLayout<SpellGo>
    {
        public override void Write(SpellGo packet, WorldPacket data)
        {
            packet.Cast.WriteCataClassic(data);
            packet.WriteLogData(data);
        }
    }

    public SpellGo() : base(Opcode.SMSG_SPELL_GO, ConnectionType.Instance) { }

    public override bool NeedsObject(WowGuid128 guid) => guid == Cast.CasterUnit;

    public override void Write() => Layout.Write(this, _worldPacket);

    private void WriteLogData(WorldPacket data)
    {
        data.WriteBit(LogData != null);
        if (LogData != null)
            LogData.Write(data);
        data.FlushBits();
    }

    /// <summary>Set by whoever builds the packet — see <see cref="SpellStart.Cast"/>.</summary>
    public SpellCastData Cast = null!;
    public SpellCastLogData LogData = null!;
}

public class SpellCastData
{
    private void WriteHead(WorldPacket data)
    {
        data.WritePackedGuid128(CasterGUID);
        data.WritePackedGuid128(CasterUnit);
        data.WritePackedGuid128(CastID);
        data.WritePackedGuid128(OriginalCastID);
        data.WriteInt32(SpellID);
        data.WriteUInt32(SpellXSpellVisualID);
        data.WriteUInt32(CastFlags);
        data.WriteUInt32(CastFlagsEx);
        data.WriteUInt32(CastTime);

        MissileTrajectory.Write(data);

        data.WriteUInt8(DestLocSpellCastIndex);

        Immunities.Write(data);
        Predict.Write(data);

        data.WriteBits(HitTargets.Count, 16);
        data.WriteBits(MissTargets.Count, 16);
        data.WriteBits(MissStatus.Count, 16);
        data.WriteBits(RemainingPower.Count, 9);
        data.WriteBit(RemainingRunes != null);
        data.WriteBits(TargetPoints.Count, 16);
        data.WriteBit(AmmoDisplayId != null);
        data.WriteBit(AmmoInventoryType != null);
        data.FlushBits();
    }

    /// <summary>1.14 and 2.5: MissStatus before Target.</summary>
    public void WriteClassicEra(WorldPacket data)
    {
        WriteHead(data);

        foreach (SpellMissStatus missStatus in MissStatus)
            missStatus.Write(data);

        Target.Write(data);

        foreach (WowGuid128 hitTarget in HitTargets)
            data.WritePackedGuid128(hitTarget);

        foreach (WowGuid128 missTarget in MissTargets)
            data.WritePackedGuid128(missTarget);

        foreach (SpellPowerData power in RemainingPower)
            power.Write(data);

        if (RemainingRunes != null)
            RemainingRunes.Write(data);

        WriteTail(data);
    }

    // Field order changed at V3_4_3.51505 (per WPP V3_4_0_45166 ReadSpellCastData
    // lines 126-140): pre-3.4.3.51505 reads MissStatus first, then Target;
    // 3.4.3.51505+ reads Target / HitTargets / MissTargets / MissStatus.
    // Mis-ordering scrambles the bit-stream for any spell with misses
    // (Death Grip on an immune target observed crashing the V3_4_3 client) and
    // misaligns the embedded RuneData.
    public void WriteWotLKClassic(WorldPacket data)
    {
        WriteHead(data);

        Target.Write(data);

        foreach (WowGuid128 hitTarget in HitTargets)
            data.WritePackedGuid128(hitTarget);

        foreach (WowGuid128 missTarget in MissTargets)
            data.WritePackedGuid128(missTarget);

        foreach (SpellMissStatus missStatus in MissStatus)
            missStatus.Write(data);

        foreach (SpellPowerData power in RemainingPower)
            power.Write(data);

        if (RemainingRunes != null)
            RemainingRunes.Write(data);

        WriteTail(data);
    }

    /// <summary>
    /// 4.4.2 (TrinityCore cata_classic, and the client's reader): the 3.4.3 order, with each
    /// remaining-power entry as (Type, Cost) instead of (Cost, Type).
    /// </summary>
    public void WriteCataClassic(WorldPacket data)
    {
        WriteHead(data);

        Target.Write(data);

        foreach (WowGuid128 hitTarget in HitTargets)
            data.WritePackedGuid128(hitTarget);

        foreach (WowGuid128 missTarget in MissTargets)
            data.WritePackedGuid128(missTarget);

        foreach (SpellMissStatus missStatus in MissStatus)
            missStatus.Write(data);

        foreach (SpellPowerData power in RemainingPower)
            power.WriteTypeFirst(data);

        if (RemainingRunes != null)
            RemainingRunes.Write(data);

        WriteTail(data);
    }

    private void WriteTail(WorldPacket data)
    {
        foreach (TargetLocation targetLoc in TargetPoints)
            targetLoc.Write(data);

        if (AmmoDisplayId != null)
            data.WriteInt32((int)AmmoDisplayId);

        if (AmmoInventoryType != null)
            data.WriteInt32((int)AmmoInventoryType);
    }

    public WowGuid128 CasterGUID;
    public WowGuid128 CasterUnit;
    public WowGuid128 CastID = WowGuid128.Empty;
    public WowGuid128 OriginalCastID = WowGuid128.Empty;
    public int SpellID;
    public uint SpellXSpellVisualID;
    public uint CastFlags;
    public uint CastFlagsEx;
    public uint CastTime;
    public List<WowGuid128> HitTargets = new();
    public List<WowGuid128> MissTargets = new();
    public List<SpellMissStatus> MissStatus = new();
    public SpellTargetData Target = new();
    public List<SpellPowerData> RemainingPower = new();
    public RuneData RemainingRunes = null!;
    public MissileTrajectoryResult MissileTrajectory;
    public int? AmmoDisplayId;
    public int? AmmoInventoryType;
    public byte DestLocSpellCastIndex;
    public List<TargetLocation> TargetPoints = new();
    public CreatureImmunities Immunities;
    public SpellHealPrediction Predict = new();
}

public struct SpellMissStatus
{
    public SpellMissStatus(SpellMissInfo reason, SpellMissInfo reflectStatus)
    {
        Reason = reason;
        ReflectStatus = reflectStatus;
    }

    public void Write(WorldPacket data)
    {
        // V3_4_3.51505+ uses byte-aligned Reason / ReflectStatus (per WPP V3_4_0_45166
        // ReadSpellMissStatus at line 35-40). Earlier modern builds packed them as 4-bit
        // fields. Sending the 4-bit form to the V3_4_3 client produces a high-nibble byte
        // (e.g. Reason=7 -> wire byte 0x70 = 112) which the client interprets as an
        // invalid miss reason and aborts spell handling — observed as a #132 ACCESS_VIOLATION
        // on Death Grip cast against an immune target (MissStatusCount=1, Reason=Immune1).
        if (ModernVersion.IsWotLKClassicOrLater)
        {
            data.WriteUInt8((byte)Reason);
            if (Reason == SpellMissInfo.Reflect)
                data.WriteUInt8((byte)ReflectStatus);
            return;
        }

        data.WriteBits((byte)Reason, 4);
        if (Reason == SpellMissInfo.Reflect)
            data.WriteBits(ReflectStatus, 4);

        data.FlushBits();
    }

    public SpellMissInfo Reason;
    public SpellMissInfo ReflectStatus;
}

public class TargetLocation
{
    public void Read(WorldPacket data)
    {
        Transport = data.ReadPackedGuid128();
        Location = data.ReadVector3();
    }

    /// <inheritdoc cref="Read(WorldPacket)"/>
    /// <remarks>Generated from the WorldPacket reader; SpellCastRequestReaderEquivalenceTests keeps the pair in step.</remarks>
    public void Read(ref SpanPacketReader data)
    {
        Transport = data.ReadPackedGuid128();
        Location = data.ReadVector3();
    }

    public void Write(WorldPacket data)
    {
        data.WritePackedGuid128(Transport);
        data.WriteVector3(Location);
    }

    public WowGuid128 Transport = WowGuid128.Empty;
    public Vector3 Location;
}

public class SpellTargetData
{
    public void Read(WorldPacket data, SpellCastRequestShape shape)
    {
        // WPP V8_0_1 ReadSpellTargetData calls packet.ResetBitReader() FIRST, discarding
        // any unread bits in the cached partial byte left over from the prior section.
        // Without this, the V3_4_3 SpellCastRequest's 9 bit-fields (5+1+2+1) leave 7 bits
        // cached; Target's 39 bits (28 Flags + 4 has-bits + 7 nameLength) consume those
        // 7 cached bits first and end up reading 1 byte fewer from the stream than the
        // wire contains — pushing Unit's PackedGuid128 mask byte 1 byte earlier than it
        // should be, which makes ReadPackedUInt64 try to read past end-of-packet and
        // throws IndexOutOfRange (observed on every CMSG_CAST_SPELL after the V3_4_1+
        // hasCraftingOrderID bit was added to SpellCastRequest.Read).
        // Gated to V3_4_3_54261: V1_14 / V2_5 SpellCastRequest doesn't leave dangling
        // cached bits, so a reset there would not corrupt anything but is unnecessary.
        if (shape >= SpellCastRequestShape.WotLKClassic)
            data.ResetBitReader();

        // V3_4_3 client uses 28-bit target flags (WPP V3_4_0 module gates 28 at V3_4_1+).
        int flagBits = shape >= SpellCastRequestShape.WotLKClassic ? 28 : 26;
        Flags = (SpellCastTargetFlags)data.ReadBits<uint>(flagBits);
        if (data.HasBit())
            SrcLocation = new();
        if (data.HasBit())
            DstLocation = new();
        if (data.HasBit())
            Orientation = new();
        if (data.HasBit())
            MapID = new();
        uint nameLength = data.ReadBits<uint>(7);

        Unit = data.ReadPackedGuid128();
        Item = data.ReadPackedGuid128();

        if (SrcLocation != null)
            SrcLocation.Read(data);

        if (DstLocation != null)
            DstLocation.Read(data);

        if (Orientation != null)
            Orientation = data.ReadFloat();

        if (MapID != null)
            MapID = data.ReadInt32();

        Name = data.ReadString(nameLength);
    }

    /// <inheritdoc cref="Read(WorldPacket, SpellCastRequestShape)"/>
    public void Read(ref SpanPacketReader data, SpellCastRequestShape shape)
    {
        // WPP V8_0_1 ReadSpellTargetData calls packet.ResetBitReader() FIRST, discarding
        // any unread bits in the cached partial byte left over from the prior section.
        // Without this, the V3_4_3 SpellCastRequest's 9 bit-fields (5+1+2+1) leave 7 bits
        // cached; Target's 39 bits (28 Flags + 4 has-bits + 7 nameLength) consume those
        // 7 cached bits first and end up reading 1 byte fewer from the stream than the
        // wire contains — pushing Unit's PackedGuid128 mask byte 1 byte earlier than it
        // should be, which makes ReadPackedUInt64 try to read past end-of-packet and
        // throws IndexOutOfRange (observed on every CMSG_CAST_SPELL after the V3_4_1+
        // hasCraftingOrderID bit was added to SpellCastRequest.Read).
        // Gated to V3_4_3_54261: V1_14 / V2_5 SpellCastRequest doesn't leave dangling
        // cached bits, so a reset there would not corrupt anything but is unnecessary.
        if (shape >= SpellCastRequestShape.WotLKClassic)
            data.ResetBitReader();

        // V3_4_3 client uses 28-bit target flags (WPP V3_4_0 module gates 28 at V3_4_1+).
        int flagBits = shape >= SpellCastRequestShape.WotLKClassic ? 28 : 26;
        Flags = (SpellCastTargetFlags)data.ReadBits<uint>(flagBits);
        if (data.HasBit())
            SrcLocation = new();
        if (data.HasBit())
            DstLocation = new();
        if (data.HasBit())
            Orientation = new();
        if (data.HasBit())
            MapID = new();
        uint nameLength = data.ReadBits<uint>(7);

        Unit = data.ReadPackedGuid128();
        Item = data.ReadPackedGuid128();

        if (SrcLocation != null)
            SrcLocation.Read(ref data);

        if (DstLocation != null)
            DstLocation.Read(ref data);

        if (Orientation != null)
            Orientation = data.ReadFloat();

        if (MapID != null)
            MapID = data.ReadInt32();

        Name = data.ReadString(nameLength);
    }

    public void Write(WorldPacket data)
    {
        // V3_4_3 client uses 28-bit target flags (WPP V3_4_0 module gates 28 at V3_4_1+).
        int flagBits = ModernVersion.IsWotLKClassicOrLater ? 28 : 26;
        data.WriteBits((uint)Flags, flagBits);
        data.WriteBit(SrcLocation != null);
        data.WriteBit(DstLocation != null);
        data.WriteBit(Orientation.HasValue);
        data.WriteBit(MapID.HasValue);
        data.WriteBits(Name.GetByteCount(), 7);
        data.FlushBits();

        data.WritePackedGuid128(Unit);
        data.WritePackedGuid128(Item);

        if (SrcLocation != null)
            SrcLocation.Write(data);

        if (DstLocation != null)
            DstLocation.Write(data);

        if (Orientation.HasValue)
            data.WriteFloat(Orientation.Value);

        if (MapID.HasValue)
            data.WriteInt32(MapID.Value);

        data.WriteString(Name);
    }

    public SpellCastTargetFlags Flags;
    public WowGuid128 Unit;
    public WowGuid128 Item;
    public TargetLocation SrcLocation = null!;
    public TargetLocation DstLocation = null!;
    public float? Orientation;
    public int? MapID;
    public string Name = "";
}

public struct SpellPowerData
{
    public void Write(WorldPacket data)
    {
        data.WriteInt32(Cost);
        data.WriteInt8((sbyte)Type);
    }

    // 4.4.2 swapped the two fields.
    public void WriteTypeFirst(WorldPacket data)
    {
        data.WriteInt8((sbyte)Type);
        data.WriteInt32(Cost);
    }

    public int Cost;
    public PowerType Type;
}

public class RuneData
{
    public void Write(WorldPacket data)
    {
        data.WriteUInt8(Start);
        data.WriteUInt8(Count);
        data.WriteInt32(Cooldowns.Count);

        foreach (byte cd in Cooldowns)
            data.WriteUInt8(cd);
    }

    public byte Start;
    public byte Count;
    public List<byte> Cooldowns = new();
}

/// <summary>
/// A death knight's rune turned into another type, a death rune or back to its own (4.4.2 client).
/// TrinityCore cata_classic leaves the rune list in front empty.
/// </summary>
public sealed class ConvertRune : ServerPacket, ISpanWritable
{
    public ConvertRune() : base(Opcode.SMSG_CONVERT_RUNE) { }

    public override void Write()
    {
        _worldPacket.WriteUInt8(0);  // Start
        _worldPacket.WriteUInt8(0);  // Count
        _worldPacket.WriteInt32(0);  // cooldowns
        _worldPacket.WriteUInt32(Index);
        _worldPacket.WriteUInt32(Rune);
    }

    public int MaxSize => 14;

    public int WriteToSpan(Span<byte> buffer)
    {
        var writer = new SpanPacketWriter(buffer);
        writer.WriteUInt8(0);
        writer.WriteUInt8(0);
        writer.WriteInt32(0);
        writer.WriteUInt32(Index);
        writer.WriteUInt32(Rune);
        return writer.Position;
    }

    public uint Index;
    public uint Rune;  // Blood 0, Frost 1, Unholy 2, Death 3
}

/// <summary>
/// The runes a spell made ready at once (Blood Tap, Empower Rune Weapon), as a mask of rune slots.
/// </summary>
public sealed class AddRunePower : ServerPacket, ISpanWritable
{
    public AddRunePower() : base(Opcode.SMSG_ADD_RUNE_POWER, ConnectionType.Instance) { }

    public override void Write() => _worldPacket.WriteUInt32(AddedRunesMask);

    public int MaxSize => 4;

    public int WriteToSpan(Span<byte> buffer)
    {
        var writer = new SpanPacketWriter(buffer);
        writer.WriteUInt32(AddedRunesMask);
        return writer.Position;
    }

    public uint AddedRunesMask;
}



public struct MissileTrajectoryResult
{
    public void Write(WorldPacket data)
    {
        data.WriteUInt32(TravelTime);
        data.WriteFloat(Pitch);
    }

    public uint TravelTime;
    public float Pitch;
}

public struct CreatureImmunities
{
    public void Write(WorldPacket data)
    {
        data.WriteUInt32(School);
        data.WriteUInt32(Value);
    }

    public uint School;
    public uint Value;
}

public class SpellHealPrediction
{
    public void Write(WorldPacket data)
    {
        data.WriteUInt32(Points);
        data.WriteUInt8(Type);
        data.WritePackedGuid128(BeaconGUID);
    }

    public WowGuid128 BeaconGUID = WowGuid128.Empty;
    public uint Points;
    public byte Type;
}

public readonly record struct LearnTalent(uint TalentID, ushort Rank);

/// <summary>Spell categories with a changed cooldown: a count and that many pairs. Always none.</summary>
public sealed class CategoryCooldown : ServerPacket
{
    public CategoryCooldown() : base(Opcode.SMSG_CATEGORY_COOLDOWN, ConnectionType.Instance) { }

    public override void Write() => _worldPacket.WriteUInt32(0);
}

public class SpellCooldownPkt : ServerPacket, ISpanWritable
{
    // Practical cap for cooldowns at login
    private const int MaxCooldowns = 64;

    public SpellCooldownPkt() : base(Opcode.SMSG_SPELL_COOLDOWN, ConnectionType.Instance) { }

    public override void Write()
    {
        _worldPacket.WritePackedGuid128(Caster);
        _worldPacket.WriteUInt8(Flags);
        _worldPacket.WriteInt32(SpellCooldowns.Count);
        foreach (var cd in SpellCooldowns)
            cd.Write(_worldPacket);
    }

    // MaxSize: GUID (18) + byte (1) + count (4) + 64 cooldowns (12 each) = 791
    public int MaxSize => PackedGuidHelper.MaxPackedGuid128Size + 1 + 4 + MaxCooldowns * 12;

    public int WriteToSpan(Span<byte> buffer)
    {
        if (SpellCooldowns.Count > MaxCooldowns)
            return -1;

        var writer = new SpanPacketWriter(buffer);
        writer.WritePackedGuid128(Caster.Low, Caster.High);
        writer.WriteUInt8(Flags);
        writer.WriteInt32(SpellCooldowns.Count);
        foreach (var cd in SpellCooldowns)
        {
            writer.WriteUInt32(cd.SpellID);
            writer.WriteUInt32(cd.ForcedCooldown);
            writer.WriteFloat(cd.ModRate);
        }
        return writer.Position;
    }

    public List<SpellCooldownStruct> SpellCooldowns = new();
    public WowGuid128 Caster;
    public byte Flags;
}

public class SpellCooldownStruct
{
    public void Write(WorldPacket data)
    {
        data.WriteUInt32(SpellID);
        data.WriteUInt32(ForcedCooldown);
        data.WriteFloat(ModRate);
    }

    public uint SpellID;
    public uint ForcedCooldown;
    public float ModRate = 1.0f;
}

public class CooldownEvent : ServerPacket, ISpanWritable
{
    public CooldownEvent() : base(Opcode.SMSG_COOLDOWN_EVENT, ConnectionType.Instance) { }

    public override void Write()
    {
        _worldPacket.WriteUInt32(SpellID);
        _worldPacket.WriteBit(IsPet);
        _worldPacket.FlushBits();
    }

    public int MaxSize => 5; // uint + 1 byte for bit

    public int WriteToSpan(Span<byte> buffer)
    {
        var writer = new SpanPacketWriter(buffer);
        writer.WriteUInt32(SpellID);
        writer.WriteBit(IsPet);
        writer.FlushBits();
        return writer.Position;
    }

    public bool IsPet;
    public uint SpellID;
}

/// <summary>
/// What a mirror image looks like: the caster's model, race, sex and class, their appearance as
/// customization choices and the display of each visible item.
/// </summary>
public sealed class MirrorImageComponentedData : ServerPacket
{
    public MirrorImageComponentedData() : base(Opcode.SMSG_MIRROR_IMAGE_COMPONENTED_DATA) { }

    public override void Write()
    {
        _worldPacket.WritePackedGuid128(UnitGUID);
        _worldPacket.WriteInt32(DisplayID);
        _worldPacket.WriteUInt8(RaceID);
        _worldPacket.WriteUInt8(Gender);
        _worldPacket.WriteUInt8(ClassID);
        _worldPacket.WriteInt32(Customizations.Count);
        _worldPacket.WritePackedGuid128(GuildGUID);
        _worldPacket.WriteInt32(ItemDisplayIDs.Count);
        foreach (ChrCustomizationChoice customization in Customizations)
        {
            _worldPacket.WriteUInt32(customization.ChrCustomizationOptionID);
            _worldPacket.WriteUInt32(customization.ChrCustomizationChoiceID);
        }
        foreach (int itemDisplayId in ItemDisplayIDs)
            _worldPacket.WriteInt32(itemDisplayId);
    }

    public WowGuid128 UnitGUID;
    public int DisplayID;
    public byte RaceID;
    public byte Gender;
    public byte ClassID;
    public List<ChrCustomizationChoice> Customizations = [];
    public WowGuid128 GuildGUID = WowGuid128.Empty;
    public List<int> ItemDisplayIDs = [];
}

public class ClearCooldown : ServerPacket, ISpanWritable
{
    public ClearCooldown() : base(Opcode.SMSG_CLEAR_COOLDOWN, ConnectionType.Instance) { }

    public override void Write()
    {
        _worldPacket.WriteUInt32(SpellID);
        _worldPacket.WriteBit(ClearOnHold);
        _worldPacket.WriteBit(IsPet);
        _worldPacket.FlushBits();
    }

    public int MaxSize => 5; // uint + 1 byte for 2 bits

    public int WriteToSpan(Span<byte> buffer)
    {
        var writer = new SpanPacketWriter(buffer);
        writer.WriteUInt32(SpellID);
        writer.WriteBit(ClearOnHold);
        writer.WriteBit(IsPet);
        writer.FlushBits();
        return writer.Position;
    }

    public bool IsPet;
    public uint SpellID;
    public bool ClearOnHold;
}

public sealed class ModifyCooldown : ServerPacket, ISpanWritable
{
    public ModifyCooldown() : base(Opcode.SMSG_MODIFY_COOLDOWN, ConnectionType.Instance) { }

    public override void Write()
    {
        _worldPacket.WriteInt32(SpellID);
        _worldPacket.WriteInt32(DeltaTime);
        _worldPacket.WriteBit(IsPet);
        _worldPacket.WriteBit(WithoutCategoryCooldown);
        _worldPacket.FlushBits();
    }

    public int MaxSize => 9; // two ints + 1 byte for 2 bits

    public int WriteToSpan(Span<byte> buffer)
    {
        var writer = new SpanPacketWriter(buffer);
        writer.WriteInt32(SpellID);
        writer.WriteInt32(DeltaTime);
        writer.WriteBit(IsPet);
        writer.WriteBit(WithoutCategoryCooldown);
        writer.FlushBits();
        return writer.Position;
    }

    public int SpellID;
    public int DeltaTime;
    public bool IsPet;
    public bool WithoutCategoryCooldown;
}

public class CooldownCheat : ServerPacket, ISpanWritable
{
    public CooldownCheat() : base(Opcode.SMSG_COOLDOWN_CHEAT, ConnectionType.Instance) { }

    public override void Write()
    {
        _worldPacket.WritePackedGuid128(Guid);
    }

    public int MaxSize => PackedGuidHelper.MaxPackedGuid128Size;

    public int WriteToSpan(Span<byte> buffer)
    {
        var writer = new SpanPacketWriter(buffer);
        writer.WritePackedGuid128(Guid.Low, Guid.High);
        return writer.Position;
    }

    public WowGuid128 Guid;
}

class SpellNonMeleeDamageLog : ServerPacket, ISpanWritable
{
    private const int MaxPowerDataEntries = 10;

    public SpellNonMeleeDamageLog() : base(Opcode.SMSG_SPELL_NON_MELEE_DAMAGE_LOG, ConnectionType.Instance) { }

    public override void Write()
    {
        _worldPacket.WritePackedGuid128(TargetGUID);
        _worldPacket.WritePackedGuid128(CasterGUID);
        _worldPacket.WritePackedGuid128(CastID);
        _worldPacket.WriteUInt32(SpellID);
        _worldPacket.WriteUInt32(SpellXSpellVisualID);
        _worldPacket.WriteInt32(Damage);
        _worldPacket.WriteInt32(OriginalDamage);
        _worldPacket.WriteInt32(Overkill);
        _worldPacket.WriteUInt8(SchoolMask);
        _worldPacket.WriteInt32(Absorbed);
        _worldPacket.WriteInt32(Resisted);
        _worldPacket.WriteInt32(ShieldBlock);

        _worldPacket.WriteBit(Periodic);
        _worldPacket.WriteBits((uint)Flags, 7);
        _worldPacket.WriteBit(false); // Debug info

        _worldPacket.WriteBit(LogData != null);
        _worldPacket.WriteBit(ContentTuning != null);
        _worldPacket.FlushBits();

        if (LogData != null)
            LogData.Write(_worldPacket);

        if (ContentTuning != null)
            ContentTuning.Write(_worldPacket);
    }

    // MaxSize: 3 GUIDs (54) + fixed values (33) + bits (2) + SpellCastLogData (142) + ContentTuning (22) = 253
    public int MaxSize => PackedGuidHelper.MaxPackedGuid128Size * 3 + 33 + 2 +
        SpellPacketHelpers.SpellCastLogDataFixedSize + MaxPowerDataEntries * SpellPacketHelpers.SpellLogPowerDataSize +
        SpellPacketHelpers.ContentTuningParamsSize;

    public int WriteToSpan(Span<byte> buffer)
    {
        var writer = new SpanPacketWriter(buffer);
        writer.WritePackedGuid128(TargetGUID.Low, TargetGUID.High);
        writer.WritePackedGuid128(CasterGUID.Low, CasterGUID.High);
        writer.WritePackedGuid128(CastID.Low, CastID.High);
        writer.WriteUInt32(SpellID);
        writer.WriteUInt32(SpellXSpellVisualID);
        writer.WriteInt32(Damage);
        writer.WriteInt32(OriginalDamage);
        writer.WriteInt32(Overkill);
        writer.WriteUInt8(SchoolMask);
        writer.WriteInt32(Absorbed);
        writer.WriteInt32(Resisted);
        writer.WriteInt32(ShieldBlock);

        writer.WriteBit(Periodic);
        writer.WriteBits((uint)Flags, 7);
        writer.WriteBit(false); // Debug info
        writer.WriteBit(LogData != null);
        writer.WriteBit(ContentTuning != null);
        writer.FlushBits();

        if (LogData != null)
        {
            if (!SpellPacketHelpers.WriteSpellCastLogData(ref writer, LogData, MaxPowerDataEntries))
                return -1;
        }

        if (ContentTuning != null)
            SpellPacketHelpers.WriteContentTuningParams(ref writer, ContentTuning);

        return writer.Position;
    }

    public WowGuid128 TargetGUID;
    public WowGuid128 CasterGUID;
    public WowGuid128 CastID;
    public uint SpellID;
    public uint SpellXSpellVisualID;
    public int Damage;
    public int OriginalDamage;
    public int Overkill = -1;
    public byte SchoolMask;
    public int ShieldBlock;
    public int Resisted;
    public bool Periodic;
    public int Absorbed;
    public SpellHitType Flags;
    public SpellCastLogData LogData = null!;
    public ContentTuningParams ContentTuning = null!;
}

class SpellHealLog : ServerPacket, ISpanWritable
{
    private const int MaxPowerDataEntries = 10;

    public SpellHealLog() : base(Opcode.SMSG_SPELL_HEAL_LOG, ConnectionType.Instance) { }

    public override void Write()
    {
        _worldPacket.WritePackedGuid128(TargetGUID);
        _worldPacket.WritePackedGuid128(CasterGUID);

        _worldPacket.WriteUInt32(SpellID);
        _worldPacket.WriteInt32(HealAmount);
        _worldPacket.WriteInt32(OriginalHealAmount);
        _worldPacket.WriteUInt32(OverHeal);
        _worldPacket.WriteUInt32(Absorbed);

        _worldPacket.WriteBit(Crit);

        _worldPacket.WriteBit(CritRollMade.HasValue);
        _worldPacket.WriteBit(CritRollNeeded.HasValue);
        _worldPacket.WriteBit(LogData != null);
        _worldPacket.WriteBit(ContentTuning != null);
        _worldPacket.FlushBits();

        if (LogData != null)
            LogData.Write(_worldPacket);

        if (CritRollMade.HasValue)
            _worldPacket.WriteFloat(CritRollMade.Value);

        if (CritRollNeeded.HasValue)
            _worldPacket.WriteFloat(CritRollNeeded.Value);

        if (ContentTuning != null)
            ContentTuning.Write(_worldPacket);
    }

    // MaxSize: 2 GUIDs (36) + 5 values (20) + bits (1) + SpellCastLogData (142) + 2 floats (8) + ContentTuning (22) = 229
    public int MaxSize => PackedGuidHelper.MaxPackedGuid128Size * 2 + 20 + 1 +
        SpellPacketHelpers.SpellCastLogDataFixedSize + MaxPowerDataEntries * SpellPacketHelpers.SpellLogPowerDataSize +
        8 + SpellPacketHelpers.ContentTuningParamsSize;

    public int WriteToSpan(Span<byte> buffer)
    {
        var writer = new SpanPacketWriter(buffer);
        writer.WritePackedGuid128(TargetGUID.Low, TargetGUID.High);
        writer.WritePackedGuid128(CasterGUID.Low, CasterGUID.High);
        writer.WriteUInt32(SpellID);
        writer.WriteInt32(HealAmount);
        writer.WriteInt32(OriginalHealAmount);
        writer.WriteUInt32(OverHeal);
        writer.WriteUInt32(Absorbed);

        writer.WriteBit(Crit);
        writer.WriteBit(CritRollMade.HasValue);
        writer.WriteBit(CritRollNeeded.HasValue);
        writer.WriteBit(LogData != null);
        writer.WriteBit(ContentTuning != null);
        writer.FlushBits();

        if (LogData != null)
        {
            if (!SpellPacketHelpers.WriteSpellCastLogData(ref writer, LogData, MaxPowerDataEntries))
                return -1;
        }

        if (CritRollMade.HasValue)
            writer.WriteFloat(CritRollMade.Value);

        if (CritRollNeeded.HasValue)
            writer.WriteFloat(CritRollNeeded.Value);

        if (ContentTuning != null)
            SpellPacketHelpers.WriteContentTuningParams(ref writer, ContentTuning);

        return writer.Position;
    }

    public WowGuid128 CasterGUID;
    public WowGuid128 TargetGUID;
    public uint SpellID;
    public int HealAmount;
    public int OriginalHealAmount;
    public uint OverHeal;
    public uint Absorbed;
    public bool Crit;
    public float? CritRollMade;
    public float? CritRollNeeded;
    public SpellCastLogData LogData = null!;
    public ContentTuningParams ContentTuning = null!;
}

public class SpellDelayed : ServerPacket, ISpanWritable
{
    public SpellDelayed() : base(Opcode.SMSG_SPELL_DELAYED, ConnectionType.Instance) { }

    public override void Write()
    {
        _worldPacket.WritePackedGuid128(CasterGUID);
        _worldPacket.WriteInt32(Delay);
    }

    public int MaxSize => PackedGuidHelper.MaxPackedGuid128Size + 4; // GUID + int

    public int WriteToSpan(Span<byte> buffer)
    {
        var writer = new SpanPacketWriter(buffer);
        writer.WritePackedGuid128(CasterGUID.Low, CasterGUID.High);
        writer.WriteInt32(Delay);
        return writer.Position;
    }

    public WowGuid128 CasterGUID;
    public override bool NeedsObject(WowGuid128 guid) => guid == CasterGUID;
    public int Delay;
}

public class SpellChannelStart : ServerPacket, ISpanWritable
{
    public SpellChannelStart() : base(Opcode.SMSG_SPELL_CHANNEL_START, ConnectionType.Instance) { }

    public override void Write()
    {
        _worldPacket.WritePackedGuid128(CasterGUID);
        _worldPacket.WriteUInt32(SpellID);
        _worldPacket.WriteUInt32(SpellXSpellVisualID);
        _worldPacket.WriteUInt32(Duration);
        _worldPacket.WriteBit(InterruptImmunities != null);
        _worldPacket.WriteBit(HealPrediction != null);
        _worldPacket.FlushBits();

        if (InterruptImmunities != null)
            InterruptImmunities.Write(_worldPacket);

        if (HealPrediction != null)
            HealPrediction.Write(_worldPacket);
    }

    // MaxSize: GUID (18) + 3 uints (12) + bits (1) + InterruptImmunities (8) + HealPrediction (41) = 80
    // HealPrediction: TargetGUID (18) + Points (4) + Type (1) + BeaconGUID (18) = 41
    public int MaxSize => PackedGuidHelper.MaxPackedGuid128Size + 12 + 1 + 8 + 41;

    public int WriteToSpan(Span<byte> buffer)
    {
        var writer = new SpanPacketWriter(buffer);
        writer.WritePackedGuid128(CasterGUID.Low, CasterGUID.High);
        writer.WriteUInt32(SpellID);
        writer.WriteUInt32(SpellXSpellVisualID);
        writer.WriteUInt32(Duration);
        writer.WriteBit(InterruptImmunities != null);
        writer.WriteBit(HealPrediction != null);
        writer.FlushBits();

        if (InterruptImmunities != null)
        {
            writer.WriteInt32(InterruptImmunities.SchoolImmunities);
            writer.WriteInt32(InterruptImmunities.Immunities);
        }

        if (HealPrediction != null)
        {
            writer.WritePackedGuid128(HealPrediction.TargetGUID.Low, HealPrediction.TargetGUID.High);
            writer.WriteUInt32(HealPrediction.Predict.Points);
            writer.WriteUInt8(HealPrediction.Predict.Type);
            writer.WritePackedGuid128(HealPrediction.Predict.BeaconGUID.Low, HealPrediction.Predict.BeaconGUID.High);
        }

        return writer.Position;
    }

    public WowGuid128 CasterGUID;
    public override bool NeedsObject(WowGuid128 guid) => guid == CasterGUID;
    public uint SpellID;
    public uint SpellXSpellVisualID;
    public uint Duration;
    public SpellChannelStartInterruptImmunities InterruptImmunities = null!;
    public SpellTargetedHealPrediction HealPrediction = null!;
}

public class SpellChannelStartInterruptImmunities
{
    public void Write(WorldPacket data)
    {
        data.WriteInt32(SchoolImmunities);
        data.WriteInt32(Immunities);
    }

    public int SchoolImmunities;
    public int Immunities;
}

public class SpellTargetedHealPrediction
{
    public void Write(WorldPacket data)
    {
        data.WritePackedGuid128(TargetGUID);
        Predict.Write(data);
    }

    public WowGuid128 TargetGUID;
    public SpellHealPrediction Predict = null!;
}

public class SpellChannelUpdate : ServerPacket, ISpanWritable
{
    public SpellChannelUpdate() : base(Opcode.SMSG_SPELL_CHANNEL_UPDATE, ConnectionType.Instance) { }

    public override void Write()
    {
        _worldPacket.WritePackedGuid128(CasterGUID);
        _worldPacket.WriteInt32(TimeRemaining);
    }

    public int MaxSize => PackedGuidHelper.MaxPackedGuid128Size + 4; // GUID + int

    public int WriteToSpan(Span<byte> buffer)
    {
        var writer = new SpanPacketWriter(buffer);
        writer.WritePackedGuid128(CasterGUID.Low, CasterGUID.High);
        writer.WriteInt32(TimeRemaining);
        return writer.Position;
    }

    public WowGuid128 CasterGUID;
    public override bool NeedsObject(WowGuid128 guid) => guid == CasterGUID;
    public int TimeRemaining;
}

class SpellPeriodicAuraLog : ServerPacket
{
    public SpellPeriodicAuraLog() : base(Opcode.SMSG_SPELL_PERIODIC_AURA_LOG, ConnectionType.Instance) { }

    // The 3.4.3 client reads a u32 count of supporters (and that many entries) after the seven
    // effect values, before the flag byte. Without it the client read that count from the flag byte
    // and the end of the packet, then read the flags past the end: every tick lost its crit flag
    // (#365). TrinityCore 3.4.3 writes its four zero bytes after the flag byte, also wrong.
    internal static bool HasSupporterCount => ForceV343ForTests ?? ModernVersion.IsWotLKClassicOrLater;
    // The test process never runs as V3_4_3; tests set this to reach the 3.4.3 layout.
    internal static bool? ForceV343ForTests;

    public override void Write()
    {
        _worldPacket.WritePackedGuid128(TargetGUID);
        _worldPacket.WritePackedGuid128(CasterGUID);
        _worldPacket.WriteUInt32(SpellID);
        _worldPacket.WriteInt32(Effects.Count);
        _worldPacket.WriteBit(LogData != null);
        _worldPacket.FlushBits();

        foreach (var effect in Effects)
            effect.Write(_worldPacket);

        if (LogData != null)
            LogData.Write(_worldPacket);
    }

    public WowGuid128 TargetGUID;
    public WowGuid128 CasterGUID;
    public uint SpellID;
    public SpellCastLogData LogData = null!;
    public List<SpellLogEffect> Effects = new();

    public class PeriodicalAuraLogEffectDebugInfo
    {
        public float CritRollMade { get; set; }
        public float CritRollNeeded { get; set; }
    }

    public class SpellLogEffect
    {
        public void Write(WorldPacket data)
        {
            data.WriteUInt32(Effect);
            data.WriteInt32(Amount);
            data.WriteInt32(OriginalDamage);
            data.WriteUInt32(OverHealOrKill);
            data.WriteUInt32(SchoolMaskOrPower);
            data.WriteUInt32(AbsorbedOrAmplitude);
            data.WriteUInt32(Resisted);
            if (SpellPeriodicAuraLog.HasSupporterCount)
                data.WriteUInt32(0);   // supporters: a 3.3.5a server has none

            data.WriteBit(Crit);
            data.WriteBit(DebugInfo != null);
            data.WriteBit(ContentTuning != null);
            data.FlushBits();

            if (ContentTuning != null)
                ContentTuning.Write(data);

            if (DebugInfo != null)
            {
                data.WriteFloat(DebugInfo.CritRollMade);
                data.WriteFloat(DebugInfo.CritRollNeeded);
            }
        }

        public uint Effect;
        public int Amount;
        public int OriginalDamage;
        public uint OverHealOrKill;
        public uint SchoolMaskOrPower;
        public uint AbsorbedOrAmplitude;
        public uint Resisted;
        public bool Crit;
        public PeriodicalAuraLogEffectDebugInfo DebugInfo = null!;
        public ContentTuningParams ContentTuning = null!;
    }
}

sealed class SpellEnergizeLog : ServerPacket, ISpanWritable
{
    // Cap for power types in SpellCastLogData
    private const int MaxPowerDataEntries = 10;

    internal static readonly ServerPacketLayouts<ServerPacketLayout<SpellEnergizeLog>> Layouts = new(
        (ClientVersionBuild.Zero, ClientVersionBuild.V4_4_2_60895, new PowerTypeLayout(bytePowerType: false)),
        (ClientVersionBuild.V4_4_2_60895, ClientVersionBuild.Zero, new PowerTypeLayout(bytePowerType: true)));

    private static readonly ServerPacketLayout<SpellEnergizeLog> Layout = Layouts.ForRunningClient();

    public SpellEnergizeLog() : base(Opcode.SMSG_SPELL_ENERGIZE_LOG, ConnectionType.Instance) { }

    public override void Write() => Layout.Write(this, _worldPacket);

    // MaxSize: 2 GUIDs (36) + 4 ints (16) + bit (1) + SpellCastLogData (22 + 10*12) = 195
    public int MaxSize => PackedGuidHelper.MaxPackedGuid128Size * 2 + 16 + 1 + 22 + MaxPowerDataEntries * 12;

    public int WriteToSpan(Span<byte> buffer) => Layout.WriteToSpan(this, buffer);

    /// <summary>
    /// The power type is a uint32 up to 3.4.3 and a byte from 4.4.2 (TrinityCore cata_classic,
    /// and the client's reader). Written as a uint32 on 4.4.2, the amount and overflow read three
    /// bytes early.
    /// </summary>
    internal sealed class PowerTypeLayout(bool bytePowerType) : ServerPacketLayout<SpellEnergizeLog>
    {
        public override void Write(SpellEnergizeLog packet, WorldPacket data)
        {
            data.WritePackedGuid128(packet.TargetGUID);
            data.WritePackedGuid128(packet.CasterGUID);

            data.WriteUInt32(packet.SpellID);
            if (bytePowerType)
                data.WriteUInt8((byte)packet.Type);
            else
                data.WriteUInt32((uint)packet.Type);
            data.WriteInt32(packet.Amount);
            data.WriteInt32(packet.OverEnergize);

            data.WriteBit(packet.LogData != null);
            data.FlushBits();

            if (packet.LogData != null)
                packet.LogData.Write(data);
        }

        public override int WriteToSpan(SpellEnergizeLog packet, Span<byte> buffer)
        {
            var writer = new SpanPacketWriter(buffer);
            writer.WritePackedGuid128(packet.TargetGUID.Low, packet.TargetGUID.High);
            writer.WritePackedGuid128(packet.CasterGUID.Low, packet.CasterGUID.High);
            writer.WriteUInt32(packet.SpellID);
            if (bytePowerType)
                writer.WriteUInt8((byte)packet.Type);
            else
                writer.WriteUInt32((uint)packet.Type);
            writer.WriteInt32(packet.Amount);
            writer.WriteInt32(packet.OverEnergize);
            writer.WriteBit(packet.LogData != null);
            writer.FlushBits();

            if (packet.LogData != null)
            {
                if (!SpellPacketHelpers.WriteSpellCastLogData(ref writer, packet.LogData, MaxPowerDataEntries))
                    return -1;
            }

            return writer.Position;
        }
    }

    public WowGuid128 TargetGUID;
    public WowGuid128 CasterGUID;
    public uint SpellID;
    public PowerType Type;
    public int Amount;
    public int OverEnergize;
    public SpellCastLogData LogData = null!;
}

class SpellDamageShield : ServerPacket, ISpanWritable
{
    private const int MaxPowerDataEntries = 10;

    public SpellDamageShield() : base(Opcode.SMSG_SPELL_DAMAGE_SHIELD, ConnectionType.Instance) { }

    public override void Write()
    {
        _worldPacket.WritePackedGuid128(VictimGUID);
        _worldPacket.WritePackedGuid128(CasterGUID);
        _worldPacket.WriteUInt32(SpellID);
        _worldPacket.WriteInt32(Damage);
        _worldPacket.WriteInt32(OriginalDamage);
        _worldPacket.WriteUInt32(OverKill);
        _worldPacket.WriteUInt32(SchoolMask);
        _worldPacket.WriteUInt32(LogAbsorbed);

        _worldPacket.WriteBit(LogData != null);
        _worldPacket.FlushBits();

        if (LogData != null)
            LogData.Write(_worldPacket);
    }

    // MaxSize: 2 GUIDs (36) + 6 ints (24) + bit (1) + SpellCastLogData (22 + 10*12) = 203
    public int MaxSize => PackedGuidHelper.MaxPackedGuid128Size * 2 + 24 + 1 +
        SpellPacketHelpers.SpellCastLogDataFixedSize + MaxPowerDataEntries * SpellPacketHelpers.SpellLogPowerDataSize;

    public int WriteToSpan(Span<byte> buffer)
    {
        var writer = new SpanPacketWriter(buffer);
        writer.WritePackedGuid128(VictimGUID.Low, VictimGUID.High);
        writer.WritePackedGuid128(CasterGUID.Low, CasterGUID.High);
        writer.WriteUInt32(SpellID);
        writer.WriteInt32(Damage);
        writer.WriteInt32(OriginalDamage);
        writer.WriteUInt32(OverKill);
        writer.WriteUInt32(SchoolMask);
        writer.WriteUInt32(LogAbsorbed);
        writer.WriteBit(LogData != null);
        writer.FlushBits();

        if (LogData != null)
        {
            if (!SpellPacketHelpers.WriteSpellCastLogData(ref writer, LogData, MaxPowerDataEntries))
                return -1;
        }

        return writer.Position;
    }

    public WowGuid128 VictimGUID;
    public WowGuid128 CasterGUID;
    public uint SpellID;
    public int Damage;
    public int OriginalDamage;
    public uint OverKill;
    public uint SchoolMask;
    public uint LogAbsorbed;
    public SpellCastLogData LogData = null!;
}

class EnvironmentalDamageLog : ServerPacket, ISpanWritable
{
    private const int MaxPowerDataEntries = 10;

    public EnvironmentalDamageLog() : base(Opcode.SMSG_ENVIRONMENTAL_DAMAGE_LOG) { }

    public override void Write()
    {
        _worldPacket.WritePackedGuid128(Victim);
        _worldPacket.WriteUInt8((byte)Type);
        _worldPacket.WriteInt32(Amount);
        _worldPacket.WriteInt32(Resisted);
        _worldPacket.WriteInt32(Absorbed);

        _worldPacket.WriteBit(LogData != null);
        _worldPacket.FlushBits();

        if (LogData != null)
            LogData.Write(_worldPacket);
    }

    // MaxSize: 1 GUID (18) + byte + 3 ints (13) + bit (1) + SpellCastLogData (22 + 10*12) = 174
    public int MaxSize => PackedGuidHelper.MaxPackedGuid128Size + 13 + 1 +
        SpellPacketHelpers.SpellCastLogDataFixedSize + MaxPowerDataEntries * SpellPacketHelpers.SpellLogPowerDataSize;

    public int WriteToSpan(Span<byte> buffer)
    {
        var writer = new SpanPacketWriter(buffer);
        writer.WritePackedGuid128(Victim.Low, Victim.High);
        writer.WriteUInt8((byte)Type);
        writer.WriteInt32(Amount);
        writer.WriteInt32(Resisted);
        writer.WriteInt32(Absorbed);
        writer.WriteBit(LogData != null);
        writer.FlushBits();

        if (LogData != null)
        {
            if (!SpellPacketHelpers.WriteSpellCastLogData(ref writer, LogData, MaxPowerDataEntries))
                return -1;
        }

        return writer.Position;
    }

    public WowGuid128 Victim;
    public EnvironmentalDamage Type;
    public int Amount;
    public int Resisted;
    public int Absorbed;
    public SpellCastLogData LogData = null!;
}

public sealed class SpellInstakillLog : ServerPacket, ISpanWritable
{
    internal static readonly ServerPacketLayouts<ServerPacketLayout<SpellInstakillLog>> Layouts = new(
        (ClientVersionBuild.Zero, ClientVersionBuild.V3_4_3_54261, new GuidOrderLayout(casterFirst: false)),
        (ClientVersionBuild.V3_4_3_54261, ClientVersionBuild.Zero, new GuidOrderLayout(casterFirst: true)));

    private static readonly ServerPacketLayout<SpellInstakillLog> Layout = Layouts.ForRunningClient();

    public SpellInstakillLog() : base(Opcode.SMSG_SPELL_INSTAKILL_LOG, ConnectionType.Instance) { }

    public override void Write() => Layout.Write(this, _worldPacket);

    public int MaxSize => PackedGuidHelper.MaxPackedGuid128Size * 2 + 4; // 2 GUIDs + uint

    public int WriteToSpan(Span<byte> buffer) => Layout.WriteToSpan(this, buffer);

    /// <summary>
    /// The 3.4.3 and 4.4.2 clients log the first GUID as the SPELL_INSTAKILL source, the one whose
    /// spell "instantly kills" the other. TrinityCore wotlk_classic and cata_classic and
    /// WowPacketParser call the first GUID the target, and with the target first both clients
    /// logged the victim as the killer of the caster. The 1.14 and 2.5 clients are untested and keep
    /// the target first.
    /// </summary>
    internal sealed class GuidOrderLayout(bool casterFirst) : ServerPacketLayout<SpellInstakillLog>
    {
        public override void Write(SpellInstakillLog packet, WorldPacket data)
        {
            var (first, second) = casterFirst ? (packet.CasterGUID, packet.TargetGUID) : (packet.TargetGUID, packet.CasterGUID);
            data.WritePackedGuid128(first);
            data.WritePackedGuid128(second);
            data.WriteUInt32(packet.SpellID);
        }

        public override int WriteToSpan(SpellInstakillLog packet, Span<byte> buffer)
        {
            var (first, second) = casterFirst ? (packet.CasterGUID, packet.TargetGUID) : (packet.TargetGUID, packet.CasterGUID);
            var writer = new SpanPacketWriter(buffer);
            writer.WritePackedGuid128(first.Low, first.High);
            writer.WritePackedGuid128(second.Low, second.High);
            writer.WriteUInt32(packet.SpellID);
            return writer.Position;
        }
    }

    public WowGuid128 TargetGUID;
    public WowGuid128 CasterGUID;
    public uint SpellID;
}

/// <summary>
/// A cast cut short by another spell (Kick, Counterspell), for the combat log: TrinityCore
/// cata_classic SpellInterruptLog, the caster and the victim, then the interrupted spell and the
/// one that interrupted it.
/// </summary>
public sealed class SpellInterruptLog : ServerPacket, ISpanWritable
{
    public SpellInterruptLog() : base(Opcode.SMSG_SPELL_INTERRUPT_LOG, ConnectionType.Instance) { }

    public override void Write()
    {
        _worldPacket.WritePackedGuid128(Caster);
        _worldPacket.WritePackedGuid128(Victim);
        _worldPacket.WriteInt32(InterruptedSpellID);
        _worldPacket.WriteInt32(SpellID);
    }

    public int MaxSize => PackedGuidHelper.MaxPackedGuid128Size * 2 + 8;

    public int WriteToSpan(Span<byte> buffer)
    {
        var writer = new SpanPacketWriter(buffer);
        writer.WritePackedGuid128(Caster.Low, Caster.High);
        writer.WritePackedGuid128(Victim.Low, Victim.High);
        writer.WriteInt32(InterruptedSpellID);
        writer.WriteInt32(SpellID);
        return writer.Position;
    }

    public WowGuid128 Caster;
    public WowGuid128 Victim;
    public int InterruptedSpellID;
    public int SpellID;
}

class SpellDispellLog : ServerPacket, ISpanWritable
{
    public SpellDispellLog() : base(Opcode.SMSG_SPELL_DISPELL_LOG, ConnectionType.Instance) { }

    public override void Write()
    {
        _worldPacket.WriteBit(IsSteal);
        _worldPacket.WriteBit(IsBreak);
        _worldPacket.WritePackedGuid128(TargetGUID);
        _worldPacket.WritePackedGuid128(CasterGUID);
        _worldPacket.WriteUInt32(DispelledBySpellID);

        _worldPacket.WriteInt32(DispellData.Count);
        foreach (var data in DispellData)
        {
            _worldPacket.WriteUInt32(data.SpellID);
            _worldPacket.WriteBit(data.Harmful);
            _worldPacket.WriteBit(data.Rolled.HasValue);
            _worldPacket.WriteBit(data.Needed.HasValue);
            if (data.Rolled.HasValue)
                _worldPacket.WriteInt32(data.Rolled.Value);
            if (data.Needed.HasValue)
                _worldPacket.WriteInt32(data.Needed.Value);

            _worldPacket.FlushBits();
        }
    }

    // Cap for dispells - typically 1-3 auras dispelled at once
    private const int MaxDispells = 8;
    // 1 byte (2 bits) + 2 GUIDs(36) + uint(4) + count(4) + entries(13 max each)
    // Each entry: SpellID(4) + 1 byte (3 bits flushed) + Rolled(4) + Needed(4) = 13
    public int MaxSize => 1 + PackedGuidHelper.MaxPackedGuid128Size * 2 + 4 + 4 + MaxDispells * 13;

    public int WriteToSpan(Span<byte> buffer)
    {
        if (DispellData.Count > MaxDispells)
            return -1;

        var writer = new SpanPacketWriter(buffer);
        writer.WriteBit(IsSteal);
        writer.WriteBit(IsBreak);
        writer.WritePackedGuid128(TargetGUID.Low, TargetGUID.High);
        writer.WritePackedGuid128(CasterGUID.Low, CasterGUID.High);
        writer.WriteUInt32(DispelledBySpellID);

        writer.WriteInt32(DispellData.Count);
        foreach (var data in DispellData)
        {
            writer.WriteUInt32(data.SpellID);
            writer.WriteBit(data.Harmful);
            writer.WriteBit(data.Rolled.HasValue);
            writer.WriteBit(data.Needed.HasValue);
            if (data.Rolled.HasValue)
                writer.WriteInt32(data.Rolled.Value);
            if (data.Needed.HasValue)
                writer.WriteInt32(data.Needed.Value);

            writer.FlushBits();
        }
        return writer.Position;
    }

    public bool IsSteal;
    public bool IsBreak;
    public WowGuid128 TargetGUID;
    public WowGuid128 CasterGUID;
    public uint DispelledBySpellID;
    public List<SpellDispellData> DispellData = new();
}

struct SpellDispellData
{
    public uint SpellID;
    public bool Harmful;
    public int? Rolled;
    public int? Needed;
}

class PlaySpellVisualKit : ServerPacket, ISpanWritable
{
    public PlaySpellVisualKit() : base(Opcode.SMSG_PLAY_SPELL_VISUAL_KIT) { }

    public override void Write()
    {
        _worldPacket.WritePackedGuid128(Unit);
        _worldPacket.WriteUInt32(KitRecID);
        _worldPacket.WriteUInt32(KitType);
        _worldPacket.WriteUInt32(Duration);
        _worldPacket.WriteBit(MountedVisual);
        _worldPacket.FlushBits();
    }

    public int MaxSize => PackedGuidHelper.MaxPackedGuid128Size + 13; // GUID + 3 uint + 1 byte for bit

    public int WriteToSpan(Span<byte> buffer)
    {
        var writer = new SpanPacketWriter(buffer);
        writer.WritePackedGuid128(Unit.Low, Unit.High);
        writer.WriteUInt32(KitRecID);
        writer.WriteUInt32(KitType);
        writer.WriteUInt32(Duration);
        writer.WriteBit(MountedVisual);
        writer.FlushBits();
        return writer.Position;
    }

    public WowGuid128 Unit;
    public uint KitRecID;
    public uint KitType;
    public uint Duration;
    public bool MountedVisual = false;
}

class ResurrectRequest : ServerPacket, ISpanWritable
{
    public ResurrectRequest() : base(Opcode.SMSG_RESURRECT_REQUEST) { }

    public override void Write()
    {
        _worldPacket.WritePackedGuid128(CasterGUID);
        _worldPacket.WriteUInt32(CasterVirtualRealmAddress);
        _worldPacket.WriteUInt32(PetNumber);
        _worldPacket.WriteUInt32(SpellID);
        _worldPacket.WriteBits(Name.GetByteCount(), 11);
        _worldPacket.WriteBit(UseTimer);
        _worldPacket.WriteBit(Sickness);
        _worldPacket.FlushBits();

        _worldPacket.WriteString(Name);
    }

    // MaxSize: GUID (18) + 3 uints (12) + bits (11+1+1=13 -> 2) + name (24) = 56
    public int MaxSize => PackedGuidHelper.MaxPackedGuid128Size + 12 + 2 + GameLimits.MaxPlayerNameBytes;

    public int WriteToSpan(Span<byte> buffer)
    {
        var writer = new SpanPacketWriter(buffer);
        writer.WritePackedGuid128(CasterGUID.Low, CasterGUID.High);
        writer.WriteUInt32(CasterVirtualRealmAddress);
        writer.WriteUInt32(PetNumber);
        writer.WriteUInt32(SpellID);
        writer.WriteBits((uint)Encoding.UTF8.GetByteCount(Name), 11);
        writer.WriteBit(UseTimer);
        writer.WriteBit(Sickness);
        writer.FlushBits();

        writer.WriteString(Name);
        return writer.Position;
    }

    public WowGuid128 CasterGUID;
    public uint CasterVirtualRealmAddress;
    public uint PetNumber;
    public uint SpellID;
    public bool UseTimer = false;
    public bool Sickness;
    public string Name = string.Empty;
}

public readonly record struct ResurrectResponse(WowGuid128 CasterGUID, uint Response);

public readonly record struct SelfRes(uint SpellId);

class TotemCreated : ServerPacket, ISpanWritable
{
    public TotemCreated() : base(Opcode.SMSG_TOTEM_CREATED) { }

    public override void Write()
    {
        _worldPacket.WriteUInt8(Slot);
        _worldPacket.WritePackedGuid128(Totem);
        _worldPacket.WriteUInt32(Duration);
        _worldPacket.WriteUInt32(SpellId);
        _worldPacket.WriteFloat(TimeMod);
        _worldPacket.WriteBit(CannotDismiss);
        _worldPacket.FlushBits();
    }

    public int MaxSize => 1 + PackedGuidHelper.MaxPackedGuid128Size + 12 + 1; // byte + GUID + 2 uint + float + 1 byte for bit

    public int WriteToSpan(Span<byte> buffer)
    {
        var writer = new SpanPacketWriter(buffer);
        writer.WriteUInt8(Slot);
        writer.WritePackedGuid128(Totem.Low, Totem.High);
        writer.WriteUInt32(Duration);
        writer.WriteUInt32(SpellId);
        writer.WriteFloat(TimeMod);
        writer.WriteBit(CannotDismiss);
        writer.FlushBits();
        return writer.Position;
    }

    public byte Slot;
    public WowGuid128 Totem;
    public uint Duration;
    public uint SpellId;
    public float TimeMod = 1;
    public bool CannotDismiss = false;
}

public readonly record struct TotemDestroyed(byte Slot, WowGuid128 Guid);

public sealed class SetSpellModifier : ServerPacket, ISpanWritable
{
    internal static readonly ServerPacketLayouts<ServerPacketLayout<SetSpellModifier>> Layouts = new(
        (ClientVersionBuild.Zero, ClientVersionBuild.V4_4_2_60895, new IntValueLayout()),
        (ClientVersionBuild.V4_4_2_60895, ClientVersionBuild.Zero, new FloatValueLayout()));

    private static readonly ServerPacketLayout<SetSpellModifier> Layout = Layouts.ForRunningClient();

    public SetSpellModifier(Opcode opcode) : base(opcode, ConnectionType.Instance) { }

    public override void Write() => Layout.Write(this, _worldPacket);

    // Sized from this packet's own modifiers: the count, then per modifier its index and count and
    // 5 bytes per value. The set the proxy sends again when the player is created holds every
    // modifier the character has, past any fixed cap: a level 80 death knight's went down the
    // boxed path with an "exceeded MaxSize" warning at every map change.
    public int MaxSize
    {
        get
        {
            int size = 4;
            foreach (SpellModifierInfo spellMod in Modifiers)
                size += 1 + 4 + spellMod.ModifierData.Count * 5;
            return size;
        }
    }

    public int WriteToSpan(Span<byte> buffer) => Layout.WriteToSpan(this, buffer);

    public List<SpellModifierInfo> Modifiers = new();

    /// <summary>Up to 4.4.0 (WowPacketParser reads an int32 until 3.4.4 and 4.4.1): the value is an int32.</summary>
    internal sealed class IntValueLayout : ServerPacketLayout<SetSpellModifier>
    {
        public override void Write(SetSpellModifier packet, WorldPacket data)
        {
            data.WriteInt32(packet.Modifiers.Count);
            foreach (SpellModifierInfo spellMod in packet.Modifiers)
            {
                data.WriteUInt8(spellMod.ModIndex);
                data.WriteInt32(spellMod.ModifierData.Count);
                foreach (SpellModifierData modData in spellMod.ModifierData)
                {
                    data.WriteInt32(modData.ModifierValue);
                    data.WriteUInt8(modData.ClassIndex);
                }
            }
        }

        public override int WriteToSpan(SetSpellModifier packet, Span<byte> buffer)
        {
            var writer = new SpanPacketWriter(buffer);
            writer.WriteInt32(packet.Modifiers.Count);
            foreach (SpellModifierInfo spellMod in packet.Modifiers)
            {
                writer.WriteUInt8(spellMod.ModIndex);
                writer.WriteInt32(spellMod.ModifierData.Count);
                foreach (SpellModifierData modData in spellMod.ModifierData)
                {
                    writer.WriteInt32(modData.ModifierValue);
                    writer.WriteUInt8(modData.ClassIndex);
                }
            }
            return writer.Position;
        }
    }

    /// <summary>
    /// 4.4.2 (TrinityCore cata_classic, WowPacketParser from 4.4.1): the value is a float, still
    /// the summed amount for flat and percent modifiers alike. The int32 bits read as a float are
    /// a denormal next to zero, so a +5 yard range glyph added nothing to the client's spell range.
    /// </summary>
    internal sealed class FloatValueLayout : ServerPacketLayout<SetSpellModifier>
    {
        public override void Write(SetSpellModifier packet, WorldPacket data)
        {
            data.WriteInt32(packet.Modifiers.Count);
            foreach (SpellModifierInfo spellMod in packet.Modifiers)
            {
                data.WriteUInt8(spellMod.ModIndex);
                data.WriteInt32(spellMod.ModifierData.Count);
                foreach (SpellModifierData modData in spellMod.ModifierData)
                {
                    data.WriteFloat(modData.ModifierValue);
                    data.WriteUInt8(modData.ClassIndex);
                }
            }
        }

        public override int WriteToSpan(SetSpellModifier packet, Span<byte> buffer)
        {
            var writer = new SpanPacketWriter(buffer);
            writer.WriteInt32(packet.Modifiers.Count);
            foreach (SpellModifierInfo spellMod in packet.Modifiers)
            {
                writer.WriteUInt8(spellMod.ModIndex);
                writer.WriteInt32(spellMod.ModifierData.Count);
                foreach (SpellModifierData modData in spellMod.ModifierData)
                {
                    writer.WriteFloat(modData.ModifierValue);
                    writer.WriteUInt8(modData.ClassIndex);
                }
            }
            return writer.Position;
        }
    }
}

public sealed class SpellModifierInfo
{
    public byte ModIndex;
    public List<SpellModifierData> ModifierData = new();
}

public struct SpellModifierData
{
    public int ModifierValue;
    public byte ClassIndex;
}

sealed class SpellExecuteLog : ServerPacket, ISpanWritable
{
    private const int MaxEffects = 3;
    private const int MaxTargets = 8;

    internal static readonly ServerPacketLayouts<ServerPacketLayout<SpellExecuteLog>> Layouts = new(
        (ClientVersionBuild.Zero, ClientVersionBuild.V4_4_2_60895, new EffectsLayout(bytePowerType: false)),
        (ClientVersionBuild.V4_4_2_60895, ClientVersionBuild.Zero, new EffectsLayout(bytePowerType: true)));

    private static readonly ServerPacketLayout<SpellExecuteLog> Layout = Layouts.ForRunningClient();

    public SpellExecuteLog() : base(Opcode.SMSG_SPELL_EXECUTE_LOG, ConnectionType.Instance) { }

    public override void Write() => Layout.Write(this, _worldPacket);

    public int MaxSize => PackedGuidHelper.MaxPackedGuid128Size + 8 + 1
        + MaxEffects * (28 + MaxTargets * (PackedGuidHelper.MaxPackedGuid128Size + 12));

    public int WriteToSpan(Span<byte> buffer) => Layout.WriteToSpan(this, buffer);

    /// <summary>
    /// A power drain target's power type is a uint32 up to 3.4.3 and a byte from 4.4.2
    /// (TrinityCore cata_classic, and the client's reader).
    /// </summary>
    internal sealed class EffectsLayout(bool bytePowerType) : ServerPacketLayout<SpellExecuteLog>
    {
        public override void Write(SpellExecuteLog packet, WorldPacket data)
        {
            data.WritePackedGuid128(packet.Caster);
            data.WriteInt32(packet.SpellID);
            data.WriteUInt32((uint)packet.Effects.Count);
            foreach (var effect in packet.Effects)
            {
                data.WriteInt32(effect.Effect);
                data.WriteUInt32((uint)effect.PowerDrainTargets.Count);
                data.WriteUInt32((uint)effect.ExtraAttacksTargets.Count);
                data.WriteUInt32((uint)effect.DurabilityDamageTargets.Count);
                data.WriteUInt32((uint)effect.GenericVictimTargets.Count);
                data.WriteUInt32((uint)effect.TradeSkillTargets.Count);
                data.WriteUInt32((uint)effect.FeedPetTargets.Count);

                foreach (var t in effect.PowerDrainTargets)
                {
                    data.WritePackedGuid128(t.Victim);
                    data.WriteUInt32(t.Points);
                    if (bytePowerType)
                        data.WriteUInt8((byte)t.PowerType);
                    else
                        data.WriteUInt32(t.PowerType);
                    data.WriteFloat(t.Amplitude);
                }
                foreach (var t in effect.ExtraAttacksTargets)
                {
                    data.WritePackedGuid128(t.Victim);
                    data.WriteUInt32(t.NumAttacks);
                }
                foreach (var t in effect.DurabilityDamageTargets)
                {
                    data.WritePackedGuid128(t.Victim);
                    data.WriteInt32(t.ItemID);
                    data.WriteInt32(t.Amount);
                }
                foreach (var t in effect.GenericVictimTargets)
                    data.WritePackedGuid128(t);
                foreach (int itemId in effect.TradeSkillTargets)
                    data.WriteInt32(itemId);
                foreach (int itemId in effect.FeedPetTargets)
                    data.WriteInt32(itemId);
            }

            data.WriteBit(false);
            data.FlushBits();
        }

        public override int WriteToSpan(SpellExecuteLog packet, Span<byte> buffer)
        {
            if (packet.Effects.Count > MaxEffects)
                return -1;
            foreach (var effect in packet.Effects)
            {
                if (effect.PowerDrainTargets.Count > MaxTargets
                    || effect.ExtraAttacksTargets.Count > MaxTargets
                    || effect.DurabilityDamageTargets.Count > MaxTargets
                    || effect.GenericVictimTargets.Count > MaxTargets
                    || effect.TradeSkillTargets.Count > MaxTargets
                    || effect.FeedPetTargets.Count > MaxTargets)
                    return -1;
            }

            var writer = new SpanPacketWriter(buffer);
            writer.WritePackedGuid128(packet.Caster.Low, packet.Caster.High);
            writer.WriteInt32(packet.SpellID);
            writer.WriteUInt32((uint)packet.Effects.Count);
            foreach (var effect in packet.Effects)
            {
                writer.WriteInt32(effect.Effect);
                writer.WriteUInt32((uint)effect.PowerDrainTargets.Count);
                writer.WriteUInt32((uint)effect.ExtraAttacksTargets.Count);
                writer.WriteUInt32((uint)effect.DurabilityDamageTargets.Count);
                writer.WriteUInt32((uint)effect.GenericVictimTargets.Count);
                writer.WriteUInt32((uint)effect.TradeSkillTargets.Count);
                writer.WriteUInt32((uint)effect.FeedPetTargets.Count);

                foreach (var t in effect.PowerDrainTargets)
                {
                    writer.WritePackedGuid128(t.Victim.Low, t.Victim.High);
                    writer.WriteUInt32(t.Points);
                    if (bytePowerType)
                        writer.WriteUInt8((byte)t.PowerType);
                    else
                        writer.WriteUInt32(t.PowerType);
                    writer.WriteFloat(t.Amplitude);
                }
                foreach (var t in effect.ExtraAttacksTargets)
                {
                    writer.WritePackedGuid128(t.Victim.Low, t.Victim.High);
                    writer.WriteUInt32(t.NumAttacks);
                }
                foreach (var t in effect.DurabilityDamageTargets)
                {
                    writer.WritePackedGuid128(t.Victim.Low, t.Victim.High);
                    writer.WriteInt32(t.ItemID);
                    writer.WriteInt32(t.Amount);
                }
                foreach (var t in effect.GenericVictimTargets)
                    writer.WritePackedGuid128(t.Low, t.High);
                foreach (int itemId in effect.TradeSkillTargets)
                    writer.WriteInt32(itemId);
                foreach (int itemId in effect.FeedPetTargets)
                    writer.WriteInt32(itemId);
            }

            writer.WriteBit(false);
            writer.FlushBits();
            return writer.Position;
        }
    }

    public WowGuid128 Caster;
    public int SpellID;
    public List<SpellExecuteLogEffect> Effects = new();
}

class SpellExecuteLogEffect
{
    public int Effect;
    public List<SpellLogEffectPowerDrain> PowerDrainTargets = new();
    public List<SpellLogEffectExtraAttacks> ExtraAttacksTargets = new();
    public List<SpellLogEffectDurabilityDamage> DurabilityDamageTargets = new();
    public List<WowGuid128> GenericVictimTargets = new();
    public List<int> TradeSkillTargets = new();
    public List<int> FeedPetTargets = new();
}

struct SpellLogEffectPowerDrain
{
    public WowGuid128 Victim;
    public uint Points;
    public uint PowerType;
    public float Amplitude;
}

struct SpellLogEffectExtraAttacks
{
    public WowGuid128 Victim;
    public uint NumAttacks;
}

struct SpellLogEffectDurabilityDamage
{
    public WowGuid128 Victim;
    public int ItemID;
    public int Amount;
}

class SpellMissLog : ServerPacket, ISpanWritable
{
    private const int MaxEntries = 16;

    public SpellMissLog() : base(Opcode.SMSG_SPELL_MISS_LOG, ConnectionType.Instance) { }

    public override void Write()
    {
        _worldPacket.WriteInt32(SpellID);
        _worldPacket.WritePackedGuid128(Caster);
        _worldPacket.WriteUInt32((uint)Entries.Count);
        foreach (var entry in Entries)
        {
            _worldPacket.WritePackedGuid128(entry.Victim);
            _worldPacket.WriteUInt8(entry.MissReason);
            _worldPacket.WriteBit(false);
            _worldPacket.FlushBits();
        }
    }

    public int MaxSize => 4 + PackedGuidHelper.MaxPackedGuid128Size + 4
        + MaxEntries * (PackedGuidHelper.MaxPackedGuid128Size + 2);

    public int WriteToSpan(Span<byte> buffer)
    {
        if (Entries.Count > MaxEntries)
            return -1;

        var writer = new SpanPacketWriter(buffer);
        writer.WriteInt32(SpellID);
        writer.WritePackedGuid128(Caster.Low, Caster.High);
        writer.WriteUInt32((uint)Entries.Count);
        foreach (var entry in Entries)
        {
            writer.WritePackedGuid128(entry.Victim.Low, entry.Victim.High);
            writer.WriteUInt8(entry.MissReason);
            writer.WriteBit(false);
            writer.FlushBits();
        }
        return writer.Position;
    }

    public int SpellID;
    public WowGuid128 Caster;
    public List<SpellMissLogEntry> Entries = new();
}

struct SpellMissLogEntry
{
    public WowGuid128 Victim;
    public byte MissReason;
}

class DispelFailed : ServerPacket, ISpanWritable
{
    private const int MaxFailed = 16;

    public DispelFailed() : base(Opcode.SMSG_DISPEL_FAILED, ConnectionType.Instance) { }

    public override void Write()
    {
        _worldPacket.WritePackedGuid128(CasterGUID);
        _worldPacket.WritePackedGuid128(VictimGUID);
        _worldPacket.WriteUInt32(SpellID);
        _worldPacket.WriteInt32(FailedSpells.Count);
        foreach (int spell in FailedSpells)
            _worldPacket.WriteInt32(spell);
    }

    public int MaxSize => PackedGuidHelper.MaxPackedGuid128Size * 2 + 8 + MaxFailed * 4;

    public int WriteToSpan(Span<byte> buffer)
    {
        if (FailedSpells.Count > MaxFailed)
            return -1;

        var writer = new SpanPacketWriter(buffer);
        writer.WritePackedGuid128(CasterGUID.Low, CasterGUID.High);
        writer.WritePackedGuid128(VictimGUID.Low, VictimGUID.High);
        writer.WriteUInt32(SpellID);
        writer.WriteInt32(FailedSpells.Count);
        foreach (int spell in FailedSpells)
            writer.WriteInt32(spell);
        return writer.Position;
    }

    public WowGuid128 CasterGUID;
    public WowGuid128 VictimGUID;
    public uint SpellID;
    public List<int> FailedSpells = new();
}

/// <summary>Why a mount could not be mounted.</summary>
public sealed class MountResult : ServerPacket
{
    // TrinityCore cata_classic sends it on the instance connection; on the realm one the 4.4.2
    // client drops it, and a refused mount said nothing.
    public MountResult() : base(Opcode.SMSG_MOUNT_RESULT, ConnectionType.Instance) { }

    public override void Write()
    {
        _worldPacket.WriteUInt32(Result);
    }

    public uint Result;
}
