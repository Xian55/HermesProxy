using System.Linq;
using HermesProxy.Enums;
using HermesProxy.Tests.Support;
using HermesProxy.World;
using HermesProxy.World.Client;
using HermesProxy.World.Enums;
using HermesProxy.World.Server.Packets;
using Xunit;

namespace HermesProxy.Tests.World.Client;

/// <summary>
/// A quest whose reward is fixed items rather than a choice — like "Smooth as Butter" (9356) —
/// still has to put those items in the offer-reward packet. The legacy reward block begins with
/// the reward item count; if the proxy drops it, the modern client shows an empty reward page and
/// the player only sees the items arrive after handing in.
/// </summary>
public sealed class QuestRewardItemsTests
{
    [Fact]
    public void OfferReward_FixedItemRewards_KeepTheirCount()
    {
        if (WorldClient.IsCataLegacy)
            return;

        var guid = new WowGuid64(HighGuidTypeLegacy.Creature, 19671);
        byte[] wire = LegacyPacketBuilder.Build(Opcode.SMSG_QUEST_GIVER_OFFER_REWARD_MESSAGE, packet =>
        {
            packet.WritePackedGuid(guid);
            packet.WriteUInt32(9356);
            packet.WriteCString("Smooth as Butter");
            packet.WriteCString("Have some buzzard wings.");

            if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_3_0_10958))
                packet.WriteBool(false);
            else
                packet.WriteUInt32(0);

            if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_3_3_11685))
                packet.WriteUInt32(136);

            if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
                packet.WriteUInt32(0);

            packet.WriteUInt32(0); // emote count

            packet.WriteUInt32(0); // choice item count

            packet.WriteUInt32(2); // reward item count
            packet.WriteUInt32(27651);
            packet.WriteUInt32(5);
            packet.WriteUInt32(0); // display id
            packet.WriteUInt32(27684);
            packet.WriteUInt32(1);
            packet.WriteUInt32(0); // display id

            packet.WriteUInt32(20000); // money

            if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_2_2_10482))
                packet.WriteUInt32(11700); // XP

            if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_3_0_7561))
                packet.WriteUInt32(0); // honor

            if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_3_0_10958))
                packet.WriteFloat(0f); // honor multiplier

            packet.WriteUInt32(136); // quest flags
            packet.WriteUInt32(0);   // spell completion id

            if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
                packet.WriteUInt32(0); // spell cast id

            if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_4_0_8089))
                packet.WriteUInt32(0); // title

            if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
                packet.WriteUInt32(0); // skill ups

            if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_3_0_10958))
            {
                packet.WriteUInt32(0); // arena points
                packet.WriteUInt32(0); // unk
                for (int i = 0; i < 5; i++) packet.WriteUInt32(0); // faction ids
                for (int i = 0; i < 5; i++) packet.WriteUInt32(0); // faction values
                for (int i = 0; i < 5; i++) packet.WriteUInt32(0); // reputation values
            }
        });

        var harness = new LegacyHandlerHarness(recordClientPackets: true);
        harness.Deliver(Opcode.SMSG_QUEST_GIVER_OFFER_REWARD_MESSAGE, wire,
            harness.Client.HandleQuestGiverOfferRewardMessage);

        var offer = Assert.Single(harness.ClientWire.Sent.Select(s => s.Packet)
            .OfType<QuestGiverOfferRewardMessage>());
        var rewards = offer.QuestData.Rewards;

        Assert.Equal(0u, rewards.ChoiceItemCount);
        Assert.Equal(2u, rewards.ItemCount);
        Assert.Equal(27651u, rewards.ItemID[0]);
        Assert.Equal(5u, rewards.ItemQty[0]);
        Assert.Equal(27684u, rewards.ItemID[1]);
        Assert.Equal(1u, rewards.ItemQty[1]);
        Assert.Equal(20000u, rewards.Money);
    }
}
