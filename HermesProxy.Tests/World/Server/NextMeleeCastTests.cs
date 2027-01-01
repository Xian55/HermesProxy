using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HermesProxy.Tests.Support;
using HermesProxy.World;
using HermesProxy.World.Dispatch;
using HermesProxy.World.Enums;
using HermesProxy.World.Server.Packets;
using HermesProxy.World.Server.Systems;
using Xunit;

namespace HermesProxy.Tests.World.Server;

/// <summary>
/// A strike that waits for the next swing is announced with SMSG_SPELL_START when it is queued and
/// stays queued until the swing. The proxy tells such a cast by CSV/MeleeSpells*.csv. The 3.4.3
/// list ended at the TBC ranks, so Heroic Strike rank 12 counted as a normal cast in progress and
/// every other ability was refused until it landed (#609). From an AzerothCore capture of a warrior
/// (player 531) queuing Heroic Strike rank 12.
/// </summary>
public sealed class NextMeleeCastTests
{
    private const uint HeroicStrikeRank12 = 47449;
    private const uint Hamstring = 1715;

    private const string QueuedStart = "31010313020313020059b90000020800000000000002000000df1bbf01581330f1e8030000ff0f";
    private const string Landed = "32010313020313020059b90000000904002d7c9b0c011bbf0158130030f10002000000df1bbf01581330f1e8030000ff11";

    private static FrozenSet<uint> ShippedList(int expansion) =>
        File.ReadLines(Path.Combine("CSV", $"MeleeSpells{expansion}.csv"))
            .Skip(1)
            .Where(line => line.Length != 0)
            .Select(uint.Parse)
            .ToFrozenSet();

    private static CastSpell Cast(uint spellId, ulong counter) => new(new SpellCastRequest
    {
        CastID = WowGuid128.Create(HighGuidType703.Cast, SpellCastSource.Normal, 1, spellId, counter),
        SpellID = spellId,
    });

    /// <summary>The next-swing spells a level 80 player can have on a 3.3.5a server.</summary>
    [Theory]
    [InlineData(47449)] // Heroic Strike rank 12
    [InlineData(47450)] // Heroic Strike rank 13
    [InlineData(47519)] // Cleave rank 7
    [InlineData(47520)] // Cleave rank 8
    [InlineData(48479)] // Maul rank 9
    [InlineData(48480)] // Maul rank 10
    [InlineData(48995)] // Raptor Strike rank 10
    [InlineData(48996)] // Raptor Strike rank 11
    [InlineData(50581)] // Shadow Cleave, Metamorphosis
    [InlineData(56815)] // Rune Strike
    public void ForTheWrathClient_TheWrathRanks_AreListed(uint spellId)
    {
        IReadOnlySet<uint> shipped = ShippedList(3);

        Assert.Contains(spellId, shipped);
    }

    [Fact]
    public void QueuedStrike_LeavesOtherAbilitiesUsable()
    {
        Assert.SkipUnless(LegacyVersion.ExpansionVersion == 3, "3.3.5a packet layouts");

        var harness = new LegacyHandlerHarness(recordClientPackets: true, recordServerPackets: true);
        harness.SetActivePlayer(new WowGuid64(HighGuidTypeLegacy.Player, 531));
        var ctx = new SessionContext(harness.Session, socket: null, harness.Client);
        var loaded = GameData.NextMeleeSpells;
        GameData.NextMeleeSpells = ShippedList(3);
        try
        {
            SpellSystem.HandleCastSpell(Cast(HeroicStrikeRank12, 1), in ctx);
            harness.Deliver(Opcode.SMSG_SPELL_START, Convert.FromHexString(QueuedStart), harness.Client.HandleSpellStart);
            SpellSystem.HandleCastSpell(Cast(Hamstring, 2), in ctx);
        }
        finally
        {
            GameData.NextMeleeSpells = loaded;
        }

        Assert.DoesNotContain(harness.ClientWire.Sent, s => s.Packet is CastFailed);
        Assert.Equal(2, harness.ServerWire.Sent.Count(s => s.Opcode == LegacyVersion.GetCurrentOpcode(Opcode.CMSG_CAST_SPELL)));

        var queued = harness.Session.GameState.CurrentClientNextMeleeCast;
        Assert.NotNull(queued);
        harness.Deliver(Opcode.SMSG_SPELL_GO, Convert.FromHexString(Landed), harness.Client.HandleSpellGo);

        var go = Assert.IsType<SpellGo>(Assert.Single(harness.ClientWire.Sent, s => s.Packet is SpellGo).Packet);
        Assert.Equal(queued.ServerGUID, go.Cast.CastID);
        Assert.Null(harness.Session.GameState.CurrentClientNextMeleeCast);
    }
}
