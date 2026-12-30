using System.Linq;
using Framework.Constants;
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
/// Using an item has the client open its precast kit under the CastID it predicted in
/// <c>CMSG_USE_ITEM</c>. The item-use path used to wait for the legacy <c>SMSG_SPELL_START</c>
/// before sending <c>SMSG_SPELL_PREPARE</c>, so the remap arrived together with the start and
/// the kit's visual and sound could stay bound to the predicted CastID after <c>SMSG_SPELL_GO</c>.
/// </summary>
public sealed class UseItemPrepareTests
{
    private const uint UndersporeFrondSpell = 33770;

    private static (LegacyHandlerHarness Harness, SessionContext Ctx, ClientCastRequest Pending) UseFrond()
    {
        var harness = new LegacyHandlerHarness(recordClientPackets: true, recordServerPackets: true);
        harness.SetActivePlayer(new WowGuid64(HighGuidTypeLegacy.Player, 189));

        var clientCastId = WowGuid128.Create(HighGuidType703.Cast, SpellCastSource.Normal, 530, UndersporeFrondSpell, 1172);
        var itemGuid = WowGuid128.Create(HighGuidType703.Item, 1650726);
        var use = new UseItem(
            PackSlot: 19,
            Slot: 11,
            CastItem: itemGuid,
            Cast: new SpellCastRequest
            {
                CastID = clientCastId,
                SpellID = UndersporeFrondSpell,
                SpellXSpellVisualID = 317370,
            });
        var ctx = new SessionContext(harness.Session, socket: null, harness.Client);

        SpellSystem.HandleUseItem(use, in ctx);

        return (harness, ctx, Assert.Single(harness.Session.GameState.PendingNormalCasts));
    }

    [Fact]
    public void HandleUseItem_SendsSpellPrepareBeforeServerReplies()
    {
        var (harness, _, pending) = UseFrond();

        Assert.True(pending.PrepareSent);
        var prepare = Assert.IsType<SpellPrepare>(Assert.Single(harness.ClientWire.Sent).Packet);
        Assert.Equal(pending.ClientGUID, prepare.ClientCastID);
        Assert.Equal(pending.ServerGUID, prepare.ServerCastID);

        var forwarded = Assert.Single(harness.ServerWire.Sent);
        Assert.Equal(LegacyVersion.GetCurrentOpcode(Opcode.CMSG_USE_ITEM), forwarded.Opcode);
    }

    [Fact]
    public void CastFailedBeforeStart_DoesNotSendASecondSpellPrepare()
    {
        var (harness, _, _) = UseFrond();
        byte[] wire = LegacyPacketBuilder.Build(Opcode.SMSG_CAST_FAILED, p =>
        {
            if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
                p.WriteUInt8(0); // cast count
            p.WriteUInt32(UndersporeFrondSpell);
            if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_0_1_6180))
                p.WriteUInt8(2);
            p.WriteUInt8(1); // AffectingCombat
            if (LegacyVersion.InVersion(ClientVersionBuild.V2_0_1_6180, ClientVersionBuild.V3_0_2_9056))
                p.WriteUInt8(0); // cast count
        });

        harness.Deliver(Opcode.SMSG_CAST_FAILED, wire, harness.Client.HandleCastFailed);

        Assert.Single(harness.ClientWire.Sent, s => s.Packet is SpellPrepare);
        Assert.Single(harness.ClientWire.Sent, s => s.Packet is CastFailed);
        Assert.Empty(harness.Session.GameState.PendingNormalCasts);
    }

    [Fact]
    public void AbandonedQueuedCast_DoesNotSendASecondSpellPrepare()
    {
        var (harness, ctx, pending) = UseFrond();

        SpellSystem.SendCastRequestFailed(in ctx, pending, isPet: false);

        Assert.Single(harness.ClientWire.Sent, s => s.Packet is SpellPrepare);
        Assert.Single(harness.ClientWire.Sent, s => s.Packet is CastFailed);
    }

    /// <summary>
    /// The realm and instance connections are separate sockets with no order between them. On
    /// different ones the client can read the start or the failure of a cast before the CastID
    /// remap, which leaves the precast kit looping or the spell current.
    /// </summary>
    [Fact]
    public void SpellPrepare_SharesTheConnectionOfTheCastItPrecedes()
    {
        ConnectionType prepare = new SpellPrepare().GetConnection();

        Assert.Equal(new SpellStart().GetConnection(), prepare);
        Assert.Equal(new SpellGo().GetConnection(), prepare);
        Assert.Equal(new CastFailed().GetConnection(), prepare);
    }
}
