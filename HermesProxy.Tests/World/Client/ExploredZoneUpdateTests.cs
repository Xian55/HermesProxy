using System.Linq;

using HermesProxy.Tests.Support;
using HermesProxy.World;
using HermesProxy.World.Enums;
using HermesProxy.World.Server.Packets;

using Xunit;

namespace HermesProxy.Tests.World.Client;

/// <summary>
/// End-to-end explored-zone remap through the legacy update handler for the 3.3.5a -> 3.4.3 pair.
/// Runs under a WotLK Classic client with the default 3.3.5a legacy build.
/// </summary>
public sealed class ExploredZoneUpdateTests
{
    [Fact]
    public void CreateAndDelta_RemapAndEmitOnlyChangedWords_UncachedDeltaIsIgnored()
    {
        Assert.SkipUnless(
            LegacyVersion.ExpansionVersion == 3 && ModernVersion.ExpansionVersion is 3 or 4,
            "WotLK 3.3.5a -> 3.4.3/4.4.2 explored-zone remap");

        ExploredZoneRemap.Load();
        Assert.True(ExploredZoneRemap.Applies);

        var harness = new LegacyHandlerHarness(recordClientPackets: true);
        var legacyGuid = new WowGuid64(HighGuidTypeLegacy.Player, 79);
        var guid = harness.SetActivePlayer(legacyGuid);
        int explored = LegacyVersion.GetUpdateField(PlayerField.PLAYER_EXPLORED_ZONES_1);
        int playerEnd = LegacyVersion.GetUpdateField(PlayerField.PLAYER_END);

        // Create with Hellfire Peninsula (field 34) and The Stair of Destiny (field 36, bit 11).
        byte[] createWire = BuildValues(legacyGuid, playerEnd,
            (explored + 34, 1u << (1108 % 32)),
            (explored + 36, 1u << (1163 % 32)));
        using (var legacy = LegacyPacketBuilder.Receive(createWire))
        {
            Assert.Equal(1u, legacy.ReadUInt32());
            Assert.Equal((byte)UpdateTypeLegacy.Values, legacy.ReadUInt8());
            Assert.Equal(legacyGuid, legacy.ReadPackedGuid());
            var create = new ObjectUpdate(guid, UpdateTypeModern.CreateObject1, harness.Session);
            create.CreateData.ObjectType = ObjectType.Player;
            harness.Client.ReadValuesUpdateBlockOnCreate(
                legacy, ref guid, ObjectType.Player, create, new AuraUpdate(guid, true), 0);

            ulong?[] created = create.ActivePlayerData!.EnsureExploredZones();
            Assert.True(created[17] is not null);
            Assert.True(created[24] is not null);
            Assert.Equal(2, created.Count(word => word is not null));
        }

        // Cached delta adding Thrallmar (old bit 1160, same legacy field): only modern word 24 changes.
        harness.ClientWire.Sent.Clear();
        harness.Deliver(Opcode.SMSG_UPDATE_OBJECT, BuildValues(legacyGuid, playerEnd,
            (explored + 36, (1u << (1163 % 32)) | (1u << (1160 % 32)))),
            harness.Client.HandleUpdateObject);
        var updatePacket = Assert.Single(harness.ClientWire.Sent.Select(s => s.Packet).OfType<UpdateObject>());
        var delta = Assert.Single(updatePacket.ObjectUpdates);
        ulong?[] changed = delta.ActivePlayerData!.EnsureExploredZones();
        Assert.Equal(24, Assert.Single(Enumerable.Range(0, changed.Length), i => changed[i] is not null));
        Assert.True((harness.Session.GameState.ExploredZoneState!.ModernWords[24] & (1UL << (1588 % 64))) != 0);

        // Validate a Values delta with no cached legacy create: it must not replace the shadow
        // with a zeroed full bitmask or emit any explored-zone field.
        lock (harness.Session.GameState.ObjectCacheLock)
            harness.Session.GameState.ObjectCacheLegacy.Remove(guid);
        harness.ClientWire.Sent.Clear();
        harness.Deliver(Opcode.SMSG_UPDATE_OBJECT, BuildValues(legacyGuid, playerEnd,
            (explored + 36, (1u << (1163 % 32)) | (1u << (1160 % 32)) | (1u << (1162 % 32)))),
            harness.Client.HandleUpdateObject);

        Assert.DoesNotContain(
            harness.ClientWire.Sent.Select(s => s.Packet).OfType<UpdateObject>(),
            packet => packet.ObjectUpdates.Any(update => update.ActivePlayerData?.ExploredZones != null));
        Assert.True((harness.Session.GameState.ExploredZoneState!.ModernWords[24] & (1UL << (1588 % 64))) != 0);
    }

    private static byte[] BuildValues(
        WowGuid64 guid,
        int fieldEnd,
        params (int Field, uint Value)[] fields)
        => LegacyPacketBuilder.Build(Opcode.SMSG_UPDATE_OBJECT, packet =>
        {
            packet.WriteUInt32(1);
            LegacyPacketBuilder.WriteValuesBlock(packet, guid, fieldEnd, fields);
        });
}
