using System;
using HermesProxy.Enums;
using HermesProxy.Tests.Support;
using HermesProxy.World;
using HermesProxy.World.Client;
using HermesProxy.World.Dispatch;
using HermesProxy.World.Enums;
using HermesProxy.World.Objects;
using HermesProxy.World.Server.Packets;
using HermesProxy.World.Server.Systems;
using Xunit;

namespace HermesProxy.Tests.World.Server;

/// <summary>
/// TBC 2.5.x shows the legacy server's heroic portal skull doodad in normal mode because the
/// modern client no longer filters portal doodads by difficulty. The proxy withholds the skull
/// icon in Normal, shows it in Heroic, and takes it out of range when switching back to Normal.
/// </summary>
public sealed class DungeonDifficultyTests
{
    private static SentClientPacket DeliverLegacyDifficulty(int legacyDifficulty)
    {
        byte[] wire = LegacyPacketBuilder.Build(Opcode.MSG_SET_DUNGEON_DIFFICULTY, packet =>
        {
            packet.WriteInt32(legacyDifficulty);
            packet.WriteInt32(1);
            packet.WriteInt32(0);
        });
        var harness = new LegacyHandlerHarness(recordClientPackets: true);
        harness.Deliver(Opcode.MSG_SET_DUNGEON_DIFFICULTY, wire, harness.Client.HandleSetDungeonDifficulty);
        return Assert.Single(harness.ClientWire.Sent);
    }

    private static (SentServerPacket ToServer, DungeonDifficultySet Echo, int EchoDifficulty, uint EchoOpcode, DifficultyLegacy Legacy)
        TranslateClientDifficulty(uint modernDifficulty)
    {
        var harness = new LegacyHandlerHarness(recordClientPackets: true);
        var ctx = new SessionContext(harness.Session, socket: null, harness.Client);

        var (packet, echo, legacy) = MiscSystem.TranslateSetDungeonDifficulty(
            new SetDungeonDifficulty(modernDifficulty));
        var toServer = new SentServerPacket(packet.GetOpcode(), packet.GetDataSpan().ToArray());
        packet.Dispose();

        echo.WritePacketData();
        uint echoOpcode = echo.GetOpcode();
        byte[] echoBytes = echo.GetDataSpan().ToArray();
        int echoDifficulty = BitConverter.ToInt32(echoBytes);
        Assert.Equal(BitConverter.GetBytes(echoDifficulty), echoBytes);
        Assert.Equal(ModernVersion.GetCurrentOpcode(Opcode.SMSG_SET_DUNGEON_DIFFICULTY), echoOpcode);
        echo.ReleaseData();
        return (toServer, echo, echoDifficulty, echoOpcode, legacy);
    }

    private static byte[] GameObjectDespawnWire(WowGuid64 guid)
        => LegacyPacketBuilder.Build(Opcode.SMSG_GAME_OBJECT_DESPAWN, packet => packet.WriteGuid(guid));

    private static ObjectUpdate CreatePortalIconUpdate(LegacyHandlerHarness harness, WowGuid128 guid)
    {
        var update = new ObjectUpdate(guid, UpdateTypeModern.CreateObject1, harness.Session);
        update.CreateData.ObjectType = ObjectType.GameObject;
        update.CreateData.MoveInfo = new MovementInfo();
        update.GameObjectData.TypeID = (sbyte)GameObjectTypeLegacy.DungeonDifficulty;
        update.GameObjectData.DisplayID = WorldClient.TbcPortalIconDisplayId;
        return update;
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 2)]
    public void LegacyDifficulty_ReachesEveryClientAsTheModernId(int legacyDifficulty, int expected)
    {
        var sent = DeliverLegacyDifficulty(legacyDifficulty);

        var difficulty = Assert.IsType<DungeonDifficultySet>(sent.Packet);
        Assert.Equal(expected, difficulty.DifficultyID);
        Assert.Equal(BitConverter.GetBytes(expected), sent.Bytes);
    }

    [Theory]
    [InlineData(1u, 0u)]
    [InlineData(2u, 1u)]
    public void ClientDifficultyChange_GoesToServerAsLegacyAndEchoesTheModernId(uint modernDifficulty, uint expectedLegacy)
    {
        // A 1.12 server has no dungeon difficulty: the WorldPacket cannot be built there.
        Assert.SkipUnless(LegacyVersion.GetCurrentOpcode(Opcode.MSG_SET_DUNGEON_DIFFICULTY) != 0,
            "a legacy server with MSG_SET_DUNGEON_DIFFICULTY");

        var (toServer, echo, echoDifficulty, echoOpcode, legacy) = TranslateClientDifficulty(modernDifficulty);

        Assert.Equal(LegacyVersion.GetCurrentOpcode(Opcode.MSG_SET_DUNGEON_DIFFICULTY), toServer.Opcode);
        Assert.Equal(BitConverter.GetBytes(expectedLegacy), toServer.Bytes);
        Assert.Equal(ModernVersion.GetCurrentOpcode(Opcode.SMSG_SET_DUNGEON_DIFFICULTY), echoOpcode);
        Assert.Equal((int)modernDifficulty, echoDifficulty);
        Assert.Equal((int)modernDifficulty, echo.DifficultyID);
        Assert.Equal((DifficultyLegacy)expectedLegacy, legacy);
    }

    [Fact]
    public void TbcPortalIcon_IsWithheldInNormalModeAndShownInHeroic()
    {
        Assert.SkipUnless(ModernVersion.ExpansionVersion == 2, "a 2.5.x client");

        var harness = new LegacyHandlerHarness(recordClientPackets: true);
        var state = harness.Session.GameState;
        var guid = WowGuid128.Create(HighGuidType703.GameObject, 0, 184128, 1);
        var update = new ObjectUpdate(guid, UpdateTypeModern.CreateObject1, harness.Session);
        update.GameObjectData.TypeID = (sbyte)GameObjectTypeLegacy.DungeonDifficulty;
        update.GameObjectData.DisplayID = WorldClient.TbcPortalIconDisplayId;

        state.LegacyDungeonDifficulty = DifficultyLegacy.Normal;
        Assert.True(harness.Client.FilterTbcPortalIcon(update, filtered: false));
        Assert.Same(update, state.TbcPortalIconUpdates[guid]);
        Assert.DoesNotContain(guid, state.VisibleTbcPortalIcons);

        state.LegacyDungeonDifficulty = DifficultyLegacy.Heroic;
        Assert.False(harness.Client.FilterTbcPortalIcon(update, filtered: false));
        Assert.Contains(guid, state.VisibleTbcPortalIcons);
    }

    [Fact]
    public void TbcPortalIcon_GoesOutOfRangeWhenDifficultyReturnsToNormal()
    {
        Assert.SkipUnless(ModernVersion.ExpansionVersion == 2, "a 2.5.x client");

        var harness = new LegacyHandlerHarness(recordClientPackets: true);
        var state = harness.Session.GameState;
        var guid = WowGuid128.Create(HighGuidType703.GameObject, 0, 184128, 1);
        state.TbcPortalIconUpdates[guid] = new ObjectUpdate(guid, UpdateTypeModern.CreateObject1, harness.Session);
        state.VisibleTbcPortalIcons.Add(guid);
        state.LegacyDungeonDifficulty = DifficultyLegacy.Normal;

        harness.Client.ApplyTbcPortalIconDifficulty();

        // A despawn only plays the animation on the 2.5.x client; the skull has to leave its world.
        var sent = Assert.Single(harness.ClientWire.Sent);
        var batch = Assert.IsType<UpdateObject>(sent.Packet);
        Assert.Equal(guid, Assert.Single(batch.OutOfRangeGuids));
        Assert.Empty(batch.ObjectUpdates);
        Assert.Empty(state.VisibleTbcPortalIcons);
        Assert.Contains(guid, state.TbcPortalIconUpdates.Keys);
    }

    [Fact]
    public void TbcPortalIcon_NothingIsSentInNormalWhenNoIconIsShown()
    {
        Assert.SkipUnless(ModernVersion.ExpansionVersion == 2, "a 2.5.x client");

        var harness = new LegacyHandlerHarness(recordClientPackets: true);
        var state = harness.Session.GameState;
        var guid = WowGuid128.Create(HighGuidType703.GameObject, 0, 184128, 1);
        state.TbcPortalIconUpdates[guid] = new ObjectUpdate(guid, UpdateTypeModern.CreateObject1, harness.Session);
        state.LegacyDungeonDifficulty = DifficultyLegacy.Normal;

        harness.Client.ApplyTbcPortalIconDifficulty();

        Assert.Empty(harness.ClientWire.Sent);
    }

    [Fact]
    public void TbcPortalIcon_VisibleDespawn_GoesOutOfRange()
    {
        Assert.SkipUnless(ModernVersion.ExpansionVersion == 2, "a 2.5.x client");

        var harness = new LegacyHandlerHarness(recordClientPackets: true);
        var state = harness.Session.GameState;
        var legacyGuid = new WowGuid64(HighGuidTypeLegacy.GameObject, 184128, 1);
        var guid = legacyGuid.To128(state);
        state.TbcPortalIconUpdates[guid] = CreatePortalIconUpdate(harness, guid);
        state.VisibleTbcPortalIcons.Add(guid);

        harness.Deliver(Opcode.SMSG_GAME_OBJECT_DESPAWN, GameObjectDespawnWire(legacyGuid),
            harness.Client.HandleGameObjectDespawn);

        var sent = Assert.Single(harness.ClientWire.Sent);
        var batch = Assert.IsType<UpdateObject>(sent.Packet);
        Assert.Equal(guid, Assert.Single(batch.OutOfRangeGuids));
        Assert.Empty(state.TbcPortalIconUpdates);
        Assert.Empty(state.VisibleTbcPortalIcons);
        Assert.Contains(legacyGuid, state.DespawnedGameObjects);
    }

    [Fact]
    public void TbcPortalIcon_HiddenDespawn_IsSuppressed()
    {
        Assert.SkipUnless(ModernVersion.ExpansionVersion == 2, "a 2.5.x client");

        var harness = new LegacyHandlerHarness(recordClientPackets: true);
        var state = harness.Session.GameState;
        var legacyGuid = new WowGuid64(HighGuidTypeLegacy.GameObject, 184128, 1);
        var guid = legacyGuid.To128(state);
        state.TbcPortalIconUpdates[guid] = CreatePortalIconUpdate(harness, guid);

        harness.Deliver(Opcode.SMSG_GAME_OBJECT_DESPAWN, GameObjectDespawnWire(legacyGuid),
            harness.Client.HandleGameObjectDespawn);

        Assert.Empty(harness.ClientWire.Sent);
        Assert.Empty(state.TbcPortalIconUpdates);
        Assert.Empty(state.VisibleTbcPortalIcons);
        Assert.Contains(legacyGuid, state.DespawnedGameObjects);
    }

    [Fact]
    public void TbcPortalIcon_HiddenValuesUpdate_IsSuppressed()
    {
        Assert.SkipUnless(ModernVersion.ExpansionVersion == 2, "a 2.5.x client");

        var harness = new LegacyHandlerHarness(recordClientPackets: true);
        var state = harness.Session.GameState;
        var legacyGuid = new WowGuid64(HighGuidTypeLegacy.GameObject, 184128, 1);
        var guid = legacyGuid.To128(state);
        state.TbcPortalIconUpdates[guid] = CreatePortalIconUpdate(harness, guid);
        byte[] wire = LegacyPacketBuilder.Build(Opcode.SMSG_UPDATE_OBJECT, packet =>
        {
            packet.WriteUInt32(1);
            if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V3_0_2_9056))
                packet.WriteBool(false);
            int stateField = LegacyVersion.GetUpdateField(GameObjectField.GAMEOBJECT_STATE);
            LegacyPacketBuilder.WriteValuesBlock(packet, legacyGuid, stateField + 1, (stateField, 1u));
        });

        harness.Deliver(Opcode.SMSG_UPDATE_OBJECT, wire, harness.Client.HandleUpdateObject);

        Assert.Empty(harness.ClientWire.Sent);
    }

    [Fact]
    public void TbcPortalIcon_IsReEmittedWhenDifficultyBecomesHeroic()
    {
        Assert.SkipUnless(ModernVersion.ExpansionVersion == 2, "a 2.5.x client");

        var harness = new LegacyHandlerHarness(recordClientPackets: true);
        var state = harness.Session.GameState;
        var guid = WowGuid128.Create(HighGuidType703.GameObject, 0, 184128, 1);
        var update = CreatePortalIconUpdate(harness, guid);
        state.TbcPortalIconUpdates[guid] = update;
        state.LegacyDungeonDifficulty = DifficultyLegacy.Heroic;

        harness.Client.ApplyTbcPortalIconDifficulty();

        var sent = Assert.Single(harness.ClientWire.Sent);
        var batch = Assert.IsType<UpdateObject>(sent.Packet);
        Assert.Same(update, Assert.Single(batch.ObjectUpdates));
        Assert.Contains(guid, state.VisibleTbcPortalIcons);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void TbcGroupList_SyncsThePortalIconDifficulty(int legacyDifficulty)
    {
        Assert.SkipUnless(ModernVersion.ExpansionVersion == 2 && LegacyVersion.ExpansionVersion == 2,
            "a 2.4.3 server with a 2.5.x client");

        var harness = new LegacyHandlerHarness(recordClientPackets: true);
        var state = harness.Session.GameState;
        const ulong groupGuid = 0x1F50000000000005ul;
        const ulong playerGuid = 0x2BFul;
        var player = harness.SetActivePlayer(new WowGuid64(playerGuid));
        var iconGuid = WowGuid128.Create(HighGuidType703.GameObject, 0, 184128, 1);
        var icon = CreatePortalIconUpdate(harness, iconGuid);
        state.TbcPortalIconUpdates[iconGuid] = icon;
        state.LegacyDungeonDifficulty = legacyDifficulty == 0 ? DifficultyLegacy.Heroic : DifficultyLegacy.Normal;
        if (state.LegacyDungeonDifficulty == DifficultyLegacy.Heroic)
            state.VisibleTbcPortalIcons.Add(iconGuid);
        harness.ClientWire.Sent.Clear();

        byte[] wire = LegacyPacketBuilder.Build(Opcode.SMSG_GROUP_LIST, packet =>
        {
            packet.WriteUInt8(0); // isRaid
            packet.WriteUInt8(0); // isBattleground
            packet.WriteUInt8(0); // own subgroup
            packet.WriteUInt8(0); // own flags
            packet.WriteUInt64(groupGuid);
            packet.WriteUInt32(1); // membersCount
            packet.WriteCString("Other");
            packet.WriteUInt64(0x2C0ul);
            packet.WriteUInt8(1); // online
            packet.WriteUInt8(0); // subgroup
            packet.WriteUInt8(0); // flags
            packet.WriteUInt64(playerGuid); // leader
            packet.WriteUInt8(2); // loot method
            packet.WriteUInt64(0); // master looter
            packet.WriteUInt8(2); // threshold
            packet.WriteUInt8((byte)legacyDifficulty);
        });
        harness.Deliver(Opcode.SMSG_GROUP_LIST, wire, harness.Client.HandleGroupListTBC);

        Assert.Equal(DungeonDifficulties.NormalizeLegacy(legacyDifficulty), state.LegacyDungeonDifficulty);
        Assert.Equal(player, state.CurrentPlayerGuid);
        if (legacyDifficulty == 0)
        {
            Assert.DoesNotContain(iconGuid, state.VisibleTbcPortalIcons);
            Assert.Contains(harness.ClientWire.Sent,
                sent => sent.Packet is UpdateObject batch && batch.OutOfRangeGuids.Contains(iconGuid));
        }
        else
        {
            Assert.Contains(iconGuid, state.VisibleTbcPortalIcons);
            Assert.Contains(harness.ClientWire.Sent,
                sent => sent.Packet is UpdateObject batch && batch.ObjectUpdates.Contains(icon));
        }
    }

    [Fact]
    public void TbcPortalIcon_IsForgottenWhenTheObjectLeaves()
    {
        Assert.SkipUnless(ModernVersion.ExpansionVersion == 2, "a 2.5.x client");

        var harness = new LegacyHandlerHarness(recordClientPackets: true);
        var state = harness.Session.GameState;
        var guid = WowGuid128.Create(HighGuidType703.GameObject, 0, 184128, 1);
        state.TbcPortalIconUpdates[guid] = new ObjectUpdate(guid, UpdateTypeModern.CreateObject1, harness.Session);
        state.VisibleTbcPortalIcons.Add(guid);

        harness.Client.ForgetTbcPortalIcon(guid);

        Assert.Empty(state.TbcPortalIconUpdates);
        Assert.Empty(state.VisibleTbcPortalIcons);
    }
}
