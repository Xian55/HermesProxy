using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using HermesProxy.Enums;
using HermesProxy.Tests.Support;
using HermesProxy.World;
using HermesProxy.World.Dispatch;
using HermesProxy.World.Enums;
using HermesProxy.World.Server.Packets;
using HermesProxy.World.Server.Systems;
using Xunit;

namespace HermesProxy.Tests.World.Server;

/// <summary>
/// A spell pressed while another is being cast. A 3.3.5a server decides itself what becomes of it, but
/// only for a cast with a cast count: one pressed early is refused, and AzerothCore keeps one pressed
/// in the last 400 ms and starts it when the first ends. The proxy sent count 0 and refused the second
/// cast itself, so nothing was ever queued, and a used item, which it did not refuse, interrupted the
/// cast. Server packets from an AzerothCore capture of a mage (player 705).
/// </summary>
public sealed class CastQueueTests
{
    private const uint Pyroblast = 11366;
    private const uint Frostbolt = 116;
    private const uint LionsStrength = 2367;

    private static SessionContext Context(LegacyHandlerHarness harness) => new(harness.Session, socket: null, harness.Client);

    private static LegacyHandlerHarness Mage()
    {
        var harness = new LegacyHandlerHarness(recordClientPackets: true, recordServerPackets: true);
        harness.SetActivePlayer(new WowGuid64(HighGuidTypeLegacy.Player, 705));
        return harness;
    }

    private static WowGuid128 ClientCastId(uint spellId, ulong counter) =>
        WowGuid128.Create(HighGuidType703.Cast, SpellCastSource.Normal, 1, spellId, counter);

    private static ClientCastRequest Press(LegacyHandlerHarness harness, uint spellId, ulong counter)
    {
        var ctx = Context(harness);
        SpellSystem.HandleCastSpell(new CastSpell(new SpellCastRequest { CastID = ClientCastId(spellId, counter), SpellID = spellId }), in ctx);
        return harness.Session.GameState.PendingNormalCasts.Last();
    }

    private static ClientCastRequest UseElixir(LegacyHandlerHarness harness, ulong counter)
    {
        var ctx = Context(harness);
        SpellSystem.HandleUseItem(new UseItem(
            PackSlot: 255,
            Slot: 29,
            CastItem: WowGuid128.Create(HighGuidType703.Item, 4773115),
            Cast: new SpellCastRequest { CastID = ClientCastId(LionsStrength, counter), SpellID = LionsStrength }), in ctx);
        return harness.Session.GameState.PendingNormalCasts.Last();
    }

    private static void Stop(LegacyHandlerHarness harness, ClientCastRequest cast)
    {
        var ctx = Context(harness);
        SpellSystem.HandleCancelCast(new CancelCast(cast.ServerGUID, cast.SpellId), in ctx);
    }

    private static void Start(LegacyHandlerHarness harness, ClientCastRequest cast)
    {
        string wire = cast.SpellId switch
        {
            Pyroblast => $"310103c10203c102{cast.CastCount:x2}662c0000020800008813000002000000df7a3902581330f124130000",
            Frostbolt => $"310103c10203c102{cast.CastCount:x2}7400000002080000dc05000002000000df7a3902581330f11a130000",
            _ => $"310187fbd4484003c102{cast.CastCount:x2}3f090000020000000000000000000000",
        };
        harness.Deliver(Opcode.SMSG_SPELL_START, Convert.FromHexString(wire), harness.Client.HandleSpellStart);
    }

    private static void Go(LegacyHandlerHarness harness, ClientCastRequest cast) => harness.Deliver(
        Opcode.SMSG_SPELL_GO,
        Convert.FromHexString($"320103c10203c102{cast.CastCount:x2}662c0000000900008153ca0c017a390258130030f10002000000df7a3902581330f11d130000"),
        harness.Client.HandleSpellGo);

    private static void Refuse(LegacyHandlerHarness harness, ClientCastRequest cast, SpellCastResultWotLK reason) => harness.Deliver(
        Opcode.SMSG_CAST_FAILED,
        Convert.FromHexString($"3001{cast.CastCount:x2}{BitConverter.GetBytes(cast.SpellId).Aggregate("", (s, b) => s + b.ToString("x2"))}{(byte)reason:x2}"),
        harness.Client.HandleCastFailed);

    private static CastFailed[] Failures(LegacyHandlerHarness harness) =>
        [.. harness.ClientWire.Sent.Select(s => s.Packet).OfType<CastFailed>()];

    private static uint DontReport => ModernVersion.IsWotLKClassicOrLater
        ? (uint)SpellCastResultV343.DontReport
        : (uint)SpellCastResultClassic.DontReport;

    private static void SkipUnlessWrathServer() =>
        Assert.SkipUnless(LegacyVersion.ExpansionVersion == 3, "3.3.5a packet layouts");

    private static void SkipUnlessVanillaServer() =>
        Assert.SkipUnless(LegacyVersion.ExpansionVersion == 1, "vanilla servers");

    [Fact]
    public void PressedDuringACast_GoesToTheServer_WithACountOfItsOwn()
    {
        SkipUnlessWrathServer();
        var harness = Mage();

        var first = Press(harness, Pyroblast, 1);
        Start(harness, first);
        var second = Press(harness, Frostbolt, 2);

        Assert.Empty(Failures(harness));
        byte[] counts = [.. harness.ServerWire.Sent
            .Where(s => s.Opcode == LegacyVersion.GetCurrentOpcode(Opcode.CMSG_CAST_SPELL))
            .Select(s => s.Bytes[0])];
        Assert.Equal([first.CastCount, second.CastCount], counts);
        Assert.DoesNotContain((byte)0, counts);
        Assert.NotEqual(first.CastCount, second.CastCount);
    }

    [Fact]
    public void SameSpellPressedEarly_TheRefusalIsForTheSecondPress()
    {
        SkipUnlessWrathServer();
        var harness = Mage();

        var first = Press(harness, Pyroblast, 1);
        Start(harness, first);
        var second = Press(harness, Pyroblast, 2);
        Refuse(harness, second, SpellCastResultWotLK.SpellInProgress);
        Go(harness, first);

        Assert.Equal(second.ServerGUID, Assert.Single(Failures(harness)).CastID);
        var go = Assert.IsType<SpellGo>(Assert.Single(harness.ClientWire.Sent, s => s.Packet is SpellGo).Packet);
        Assert.Equal(first.ServerGUID, go.Cast.CastID);
        Assert.Empty(harness.Session.GameState.PendingNormalCasts);
    }

    [Fact]
    public void RefusalOfACastAlreadyOver_LeavesTheNextOneOfThatSpell()
    {
        SkipUnlessWrathServer();
        var harness = Mage();

        var first = Press(harness, Pyroblast, 1);
        Start(harness, first);
        Go(harness, first);
        var second = Press(harness, Pyroblast, 2);
        Refuse(harness, first, SpellCastResultWotLK.Interrupted);

        Assert.Equal(first.ServerGUID, Assert.Single(Failures(harness)).CastID);
        Assert.Same(second, Assert.Single(harness.Session.GameState.PendingNormalCasts));
    }

    [Fact]
    public void StoppedCast_TakesTheQueuedOneWithIt_WithoutAMessage()
    {
        SkipUnlessWrathServer();
        var harness = Mage();

        var first = Press(harness, Pyroblast, 1);
        Start(harness, first);
        var queued = Press(harness, Frostbolt, 2);
        Stop(harness, first);
        Assert.Empty(Failures(harness));
        Refuse(harness, first, SpellCastResultWotLK.Interrupted);

        var failures = Failures(harness);
        Assert.Equal([first.ServerGUID, queued.ServerGUID], failures.Select(f => f.CastID));
        Assert.Equal(DontReport, failures[1].Reason);
        Assert.Empty(harness.Session.GameState.PendingNormalCasts);
    }

    /// <summary>The first cast ended before the server read the stop, so the queued one went ahead.</summary>
    [Fact]
    public void StopThatComesTooLate_LeavesTheQueuedCastItsOwnId()
    {
        SkipUnlessWrathServer();
        var harness = Mage();

        var first = Press(harness, Pyroblast, 1);
        Start(harness, first);
        var queued = Press(harness, Frostbolt, 2);
        Stop(harness, first);
        Go(harness, first);
        Start(harness, queued);

        Assert.Empty(Failures(harness));
        var last = harness.ClientWire.Sent.Select(s => s.Packet).OfType<SpellStart>().Last();
        Assert.Equal(queued.ServerGUID, last.Cast.CastID);
    }

    /// <summary>
    /// A spell queued for the end of the global cooldown has no cast before it whose failure would
    /// tell that the stop was read. The start of a later one does.
    /// </summary>
    [Fact]
    public void CastStoppedWhileNothingRan_FailsWithTheNextStart()
    {
        SkipUnlessWrathServer();
        var harness = Mage();

        var queued = Press(harness, Frostbolt, 1);
        Stop(harness, queued);
        var next = Press(harness, Pyroblast, 2);
        Start(harness, next);

        var failure = Assert.Single(Failures(harness));
        Assert.Equal(queued.ServerGUID, failure.CastID);
        Assert.Equal(DontReport, failure.Reason);
        Assert.Same(next, Assert.Single(harness.Session.GameState.PendingNormalCasts));
    }

    /// <summary>A trinket macro: the item's start comes while the spell is still on its way.</summary>
    [Fact]
    public void ItemAndSpellPressedTogether_BothKeepTheirIds()
    {
        SkipUnlessWrathServer();
        var harness = Mage();

        var item = UseElixir(harness, 1);
        var spell = Press(harness, Frostbolt, 2);
        Start(harness, item);
        Start(harness, spell);

        Assert.Empty(Failures(harness));
        Assert.Equal(
            [item.ServerGUID, spell.ServerGUID],
            harness.ClientWire.Sent.Select(s => s.Packet).OfType<SpellStart>().Select(s => s.Cast.CastID));
    }

    /// <summary>TrinityCore 4.3.4 says nothing to an item used early in a cast.</summary>
    [Fact]
    public void ItemTheServerNeverAnswered_IsGivenUpWithALaterStart()
    {
        SkipUnlessWrathServer();
        var harness = Mage();

        var item = UseElixir(harness, 1);
        item.Timestamp = Environment.TickCount - 10_000;
        Start(harness, Press(harness, Pyroblast, 2));

        var failure = Assert.Single(Failures(harness));
        Assert.Equal(item.ServerGUID, failure.CastID);
        Assert.Equal(DontReport, failure.Reason);
    }

    /// <summary>With count 0 the server lets the item interrupt the cast in progress.</summary>
    [Fact]
    public void ItemUsedDuringACast_HasACount()
    {
        SkipUnlessWrathServer();
        var harness = Mage();

        Start(harness, Press(harness, Pyroblast, 1));
        var item = UseElixir(harness, 2);

        var use = Assert.Single(harness.ServerWire.Sent, s => s.Opcode == LegacyVersion.GetCurrentOpcode(Opcode.CMSG_USE_ITEM));
        Assert.NotEqual(0, item.CastCount);
        Assert.Equal(item.CastCount, use.Bytes[2]); // after bag and slot
    }

    /// <summary>
    /// The client sends Auto Shot again while it runs. A native 3.4.3 server answers "don't report"; the
    /// proxy answered "Another action is in progress".
    /// </summary>
    [Fact]
    public void AutoShotPressedAgain_FailsWithoutAMessage()
    {
        const uint AutoShot = 75;
        var harness = Mage();
        var loaded = GameData.AutoRepeatSpells;
        GameData.AutoRepeatSpells = new HashSet<uint> { AutoShot }.ToFrozenSet();
        try
        {
            var ctx = Context(harness);
            SpellSystem.HandleCastSpell(new CastSpell(new SpellCastRequest { CastID = ClientCastId(AutoShot, 1), SpellID = AutoShot }), in ctx);
            SpellSystem.HandleCastSpell(new CastSpell(new SpellCastRequest { CastID = ClientCastId(AutoShot, 2), SpellID = AutoShot }), in ctx);
        }
        finally
        {
            GameData.AutoRepeatSpells = loaded;
        }

        Assert.Equal(DontReport, Assert.Single(Failures(harness)).Reason);
        Assert.Single(harness.ServerWire.Sent, s => s.Opcode == LegacyVersion.GetCurrentOpcode(Opcode.CMSG_CAST_SPELL));
        Assert.Equal(ClientCastId(AutoShot, 1), harness.Session.GameState.CurrentClientAutoRepeatCast!.ClientGUID);
    }

    /// <summary>Vanilla has no cast count, and a cast sent to cMaNGOS interrupts the first.</summary>
    [Fact]
    public void Vanilla_TheProxyRefusesTheSecondCast()
    {
        SkipUnlessVanillaServer();
        var harness = Mage();

        Press(harness, Pyroblast, 1).HasStarted = true;
        Press(harness, Frostbolt, 2);

        Assert.Equal(Frostbolt, Assert.Single(Failures(harness)).SpellID);
        Assert.Single(harness.ServerWire.Sent, s => s.Opcode == LegacyVersion.GetCurrentOpcode(Opcode.CMSG_CAST_SPELL));
    }

    /// <summary>It was forwarded, and the elixir interrupted the cast.</summary>
    [Fact]
    public void Vanilla_TheProxyRefusesAnItemUsedDuringACast()
    {
        SkipUnlessVanillaServer();
        var harness = Mage();

        var cast = Press(harness, Pyroblast, 1);
        cast.HasStarted = true;
        UseElixir(harness, 2);

        var failure = Assert.Single(Failures(harness));
        Assert.Equal(LionsStrength, failure.SpellID);
        Assert.NotEqual(DontReport, failure.Reason);
        Assert.DoesNotContain(harness.ServerWire.Sent, s => s.Opcode == LegacyVersion.GetCurrentOpcode(Opcode.CMSG_USE_ITEM));
        Assert.Same(cast, Assert.Single(harness.Session.GameState.PendingNormalCasts));
    }

    [Fact]
    public void Vanilla_AnItemUsedWithNoCastRunning_GoesToTheServer()
    {
        SkipUnlessVanillaServer();
        var harness = Mage();

        UseElixir(harness, 1);

        Assert.Empty(Failures(harness));
        Assert.Single(harness.ServerWire.Sent, s => s.Opcode == LegacyVersion.GetCurrentOpcode(Opcode.CMSG_USE_ITEM));
    }

    /// <summary>
    /// A 2.4.3 server checks the count as later ones do, and sends it back in SMSG_SPELL_START after the
    /// spell and in SMSG_CAST_FAILED after the reason. SMSG_SPELL_GO has none.
    /// </summary>
    [Fact]
    public void Tbc_ItemAndSpellDuringACast_CarryACount_AndTheRefusalsAreTheirs()
    {
        Assert.SkipUnless(LegacyVersion.ExpansionVersion == 2, "2.4.3 packet layouts");
        var harness = Mage();

        var first = Press(harness, Pyroblast, 1);
        harness.Deliver(Opcode.SMSG_SPELL_START, Convert.FromHexString(
            $"310103c10203c102662c0000{first.CastCount:x2}02007017000000000000"), harness.Client.HandleSpellStart);
        Assert.True(first.HasStarted);
        var item = UseElixir(harness, 2);
        var again = Press(harness, Pyroblast, 3);

        var use = Assert.Single(harness.ServerWire.Sent, s => s.Opcode == LegacyVersion.GetCurrentOpcode(Opcode.CMSG_USE_ITEM));
        Assert.NotEqual(0, item.CastCount);
        Assert.Equal(item.CastCount, use.Bytes[3]); // after bag, slot and the item's spell slot
        var casts = harness.ServerWire.Sent.Where(s => s.Opcode == LegacyVersion.GetCurrentOpcode(Opcode.CMSG_CAST_SPELL)).ToArray();
        Assert.Equal([first.CastCount, again.CastCount], casts.Select(s => s.Bytes[4])); // after the spell

        const byte InProgress = (byte)SpellCastResultTBC.SpellInProgress;
        harness.Deliver(Opcode.SMSG_CAST_FAILED, Convert.FromHexString($"3001662c0000{InProgress:x2}{again.CastCount:x2}"), harness.Client.HandleCastFailed);
        harness.Deliver(Opcode.SMSG_CAST_FAILED, Convert.FromHexString($"30013f090000{InProgress:x2}{item.CastCount:x2}"), harness.Client.HandleCastFailed);

        Assert.Equal([again.ServerGUID, item.ServerGUID], Failures(harness).Select(f => f.CastID));
        Assert.Same(first, Assert.Single(harness.Session.GameState.PendingNormalCasts));
    }

    [Fact]
    public void CastCount_IsNeverZero()
    {
        var state = Mage().Session.GameState;

        var counts = Enumerable.Range(0, 512).Select(_ => state.NextCastCount()).ToArray();

        Assert.DoesNotContain((byte)0, counts);
        Assert.Equal(255, counts.Distinct().Count());
        Assert.All(counts.Zip(counts.Skip(1)), pair => Assert.NotEqual(pair.First, pair.Second));
    }
}
