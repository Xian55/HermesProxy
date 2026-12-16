using HermesProxy.Enums;
using HermesProxy.World.Dispatch;
using HermesProxy.World.Enums;
using HermesProxy.World.Logging;
using HermesProxy.World.Objects;
using HermesProxy.World.Server.Packets;
using System;
using System.Collections.Generic;

namespace HermesProxy.World.Client;

public partial class WorldClient
{
    // Handlers for SMSG opcodes coming the legacy world server
    [HandlesSmsg(Opcode.SMSG_QUEST_GIVER_QUEST_DETAILS)]
    internal void HandleQuestGiverQuestDetails(WorldPacket packet)
    {
        QuestGiverQuestDetails quest = new();
        quest.QuestGiverGUID = packet.ReadGuid().To128(GetSession().GameState);
        GetSession().GameState.CurrentInteractedWithNPC = quest.QuestGiverGUID;
        quest.QuestGiverCreatureID = quest.QuestGiverGUID.GetEntry();

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
            quest.InformUnit = packet.ReadGuid().To128(GetSession().GameState);
        else
            quest.InformUnit = quest.QuestGiverGUID;

        quest.QuestID = packet.ReadUInt32();
        quest.QuestTitle = packet.ReadCString();
        quest.DescriptionText = packet.ReadCString();
        quest.LogDescription = packet.ReadCString();

        // 4.3.4 (TrinityCore 4.3.4 QuestGiverQuestDetails): the portraits here, start-cheat,
        // popup and required spell where 3.3.5a has one unknown byte, and the 4.x reward block.
        if (IsCataLegacy)
        {
            quest.PortraitGiverText = packet.ReadCString();
            quest.PortraitGiverName = packet.ReadCString();
            quest.PortraitTurnInText = packet.ReadCString();
            quest.PortraitTurnInName = packet.ReadCString();
            quest.PortraitGiver = packet.ReadUInt32();
            quest.PortraitTurnIn = packet.ReadUInt32();
        }

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_3_0_10958))
            quest.AutoLaunched = packet.ReadBool();
        else
            quest.AutoLaunched = packet.ReadUInt32() != 0;

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_3_3_11685))
            quest.QuestFlags[0] = packet.ReadUInt32();

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
            quest.SuggestedPartyMembers = packet.ReadUInt32();

        if (IsCataLegacy)
        {
            quest.StartCheat = packet.ReadBool();
            quest.DisplayPopup = packet.ReadBool();
            packet.ReadUInt32();                // RequiredSpellID
        }
        else if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
            packet.ReadUInt8(); // Unknown

        if (LegacyVersion.InVersion(ClientVersionBuild.V3_1_0_9767, ClientVersionBuild.V3_3_3a_11723))
        {
            quest.StartCheat = packet.ReadBool();
            if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_3_2_11403))
                quest.DisplayPopup = packet.ReadBool();
        }

        if (quest.QuestFlags[0].HasAnyFlag((uint)QuestFlags.HiddenRewards) && LegacyVersion.RemovedInVersion(ClientVersionBuild.V3_3_5a_12340))
        {
            packet.ReadUInt32(); // Hidden Chosen Items
            packet.ReadUInt32(); // Hidden Items
            quest.Rewards.Money = packet.ReadUInt32(); // Hidden Money

            if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_2_2_10482))
                quest.Rewards.XP = packet.ReadUInt32(); // Hidden XP
        }

        if (IsCataLegacy)
            ReadQuestRewardsCata(packet, quest.Rewards);
        else
            ReadExtraQuestInfo(packet, quest.Rewards, false);

        var emoteCount = packet.ReadUInt32();
        for (var i = 0; i < emoteCount; i++)
        {
            quest.DescEmotes[i].Type = packet.ReadUInt32();
            quest.DescEmotes[i].Delay = packet.ReadUInt32();
        }
        MarkQuestDetailsOpen(quest);
        SendPacketToClient(quest);
    }

    void ReadExtraQuestInfo(WorldPacket packet, QuestRewards rewards, bool readFlags)
    {
        rewards.ChoiceItemCount = packet.ReadUInt32();
        for (var i = 0; i < rewards.ChoiceItemCount; i++)
        {
            rewards.ChoiceItems[i].Item.ItemID = packet.ReadUInt32();
            rewards.ChoiceItems[i].Quantity = packet.ReadUInt32();
            packet.ReadUInt32(); // Choice Item Display Id
        }

        rewards.ItemCount = packet.ReadUInt32();
        for (var i = 0; i < rewards.ItemCount; i++)
        {
            rewards.ItemID[i] = packet.ReadUInt32();
            rewards.ItemQty[i] = packet.ReadUInt32();
            packet.ReadUInt32(); // Reward Item Display Id
        }

        rewards.Money = packet.ReadUInt32();

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_2_2_10482))
           rewards.XP = packet.ReadUInt32();

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_3_0_7561))
            rewards.Honor = packet.ReadUInt32();

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_3_0_10958))
            packet.ReadFloat(); // Honor Multiplier

        if (readFlags)
            packet.ReadUInt32(); // Quest Flags

        rewards.SpellCompletionID = packet.ReadUInt32();

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
            packet.ReadUInt32(); // Spell Cast Id

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_4_0_8089))
            rewards.Title = packet.ReadUInt32();

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
            rewards.NumSkillUps = packet.ReadUInt32(); // Bonus Talents

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_3_0_10958))
        {
            packet.ReadUInt32(); // Arena Points
            packet.ReadUInt32(); // Unk
        }

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_3_0_10958))
        {
            for (var i = 0; i < 5; i++)
                rewards.FactionID[i] = packet.ReadUInt32(); // Reputation Faction

            for (var i = 0; i < 5; i++)
                rewards.FactionValue[i] = packet.ReadInt32(); // Reputation Value Id

            for (var i = 0; i < 5; i++)
                packet.ReadInt32(); // Reputation Value
        }
    }

    /// <summary>
    /// The 4.3.4 reward block (TrinityCore 4.3.4 QuestRewards): every slot of each array is sent
    /// whatever the count says, ids first, then quantities, then display ids, and it ends with
    /// spells, currencies and the skill reward.
    /// </summary>
    static void ReadQuestRewardsCata(WorldPacket packet, QuestRewards rewards)
    {
        rewards.ChoiceItemCount = packet.ReadUInt32();
        for (int i = 0; i < QuestConst.QuestRewardChoicesCount; i++)
            rewards.ChoiceItems[i].Item.ItemID = packet.ReadUInt32();
        for (int i = 0; i < QuestConst.QuestRewardChoicesCount; i++)
            rewards.ChoiceItems[i].Quantity = packet.ReadUInt32();
        for (int i = 0; i < QuestConst.QuestRewardChoicesCount; i++)
            packet.ReadUInt32();                // DisplayID

        rewards.ItemCount = packet.ReadUInt32();
        for (int i = 0; i < QuestConst.QuestRewardItemCount; i++)
            rewards.ItemID[i] = packet.ReadUInt32();
        for (int i = 0; i < QuestConst.QuestRewardItemCount; i++)
            rewards.ItemQty[i] = packet.ReadUInt32();
        for (int i = 0; i < QuestConst.QuestRewardItemCount; i++)
            packet.ReadUInt32();                // ItemDisplayID

        rewards.Money = packet.ReadUInt32();
        rewards.XP = packet.ReadUInt32();
        rewards.Title = packet.ReadUInt32();
        packet.ReadUInt32();
        packet.ReadFloat();
        packet.ReadUInt32();                    // NumBonusTalents
        packet.ReadUInt32();
        rewards.FactionFlags = packet.ReadUInt32();

        for (int i = 0; i < QuestConst.QuestRewardReputationsCount; i++)
            rewards.FactionID[i] = packet.ReadUInt32();
        for (int i = 0; i < QuestConst.QuestRewardReputationsCount; i++)
            rewards.FactionValue[i] = packet.ReadInt32();
        for (int i = 0; i < QuestConst.QuestRewardReputationsCount; i++)
            rewards.FactionOverride[i] = packet.ReadInt32();

        rewards.SpellCompletionDisplayID[0] = packet.ReadInt32();
        rewards.SpellCompletionID = packet.ReadUInt32();

        // In the client's ids and, where it keeps a currency in hundredths, in hundredths, as the
        // quest log's (QueryHandler).
        for (int i = 0; i < QuestConst.QuestRewardCurrencyCount; i++)
            rewards.CurrencyID[i] = ModernCurrencyId(packet.ReadUInt32());
        for (int i = 0; i < QuestConst.QuestRewardCurrencyCount; i++)
            rewards.CurrencyQty[i] = packet.ReadUInt32() * ModernCurrencyScale(rewards.CurrencyID[i]);

        rewards.SkillLineID = packet.ReadUInt32();
        rewards.NumSkillUps = packet.ReadUInt32();
    }

    // 4.3.4 sends the status as a uint32 with one bit per state, bit n standing for the 3.3.5a
    // value n (TrinityCore 4.3.4 QuestGiverStatus: UNAVAILABLE 0x2 is 3.3.5a's 1, REWARD 0x400
    // its 10). Bit 0 is an unknown state with no 3.3.5a value.
    private static byte ReadLegacyQuestGiverStatus(WorldPacket packet)
    {
        if (!IsCataLegacy)
            return packet.ReadUInt8();

        uint status = packet.ReadUInt32();
        return status > 1 ? (byte)BitOperations.Log2(status) : (byte)0;
    }

    [HandlesSmsg(Opcode.SMSG_QUEST_GIVER_STATUS)]
    internal void HandleQuestGiverStatus(WorldPacket packet)
    {
        QuestGiverStatusPkt response = new QuestGiverStatusPkt();
        response.QuestGiver.Guid = packet.ReadGuid().To128(GetSession().GameState);
        byte legacyStatus = ReadLegacyQuestGiverStatus(packet);
        response.QuestGiver.Status = LegacyVersion.ConvertQuestGiverStatus(legacyStatus);
        Framework.Logging.Log.Print(Framework.Logging.LogType.Trace,
            $"[QuestStatusTrace] SMSG_QUEST_GIVER_STATUS recv: GUID={response.QuestGiver.Guid} entry={response.QuestGiver.Guid.GetEntry()} " +
            $"legacyByte={legacyStatus} → modern={response.QuestGiver.Status}");
        SendPacketToClient(response);
    }

    [HandlesSmsg(Opcode.SMSG_QUEST_GIVER_STATUS_MULTIPLE)]
    internal void HandleQuestGiverStatusMultple(WorldPacket packet)
    {
        QuestGiverStatusMultiple response = new QuestGiverStatusMultiple();
        int count = packet.ReadInt32();
        Framework.Logging.Log.Print(Framework.Logging.LogType.Trace,
            $"[QuestStatusTrace] SMSG_QUEST_GIVER_STATUS_MULTIPLE recv: count={count}");
        for (int i = 0; i < count; i++)
        {
            QuestGiverInfo info = new();
            info.Guid = packet.ReadGuid().To128(GetSession().GameState);
            byte legacyStatus = ReadLegacyQuestGiverStatus(packet);
            info.Status = LegacyVersion.ConvertQuestGiverStatus(legacyStatus);
            Framework.Logging.Log.Print(Framework.Logging.LogType.Trace,
                $"[QuestStatusTrace]   recv[{i}] GUID={info.Guid} entry={info.Guid.GetEntry()} " +
                $"legacyByte={legacyStatus} → modern={info.Status}");
            response.QuestGivers.Add(info);
        }
        SendPacketToClient(response);
    }

    [HandlesSmsg(Opcode.SMSG_QUEST_GIVER_QUEST_LIST_MESSAGE)]
    internal void HandleQuestGiverQuestListMessage(WorldPacket packet)
    {
        QuestGiverQuestListMessage quests = new QuestGiverQuestListMessage();
        quests.QuestGiverGUID = packet.ReadGuid().To128(GetSession().GameState);
        GetSession().GameState.CurrentInteractedWithNPC = quests.QuestGiverGUID;
        quests.Greeting = packet.ReadCString();
        quests.GreetEmoteDelay = packet.ReadUInt32();
        quests.GreetEmoteType = packet.ReadUInt32();

        byte count = packet.ReadUInt8();
        for (int i = 0; i < count; i++)
        {
            ClientGossipQuest quest = ReadGossipQuestOption(packet);
            quests.QuestOptions.Add(quest);
        }
        var state = GetSession().GameState;
        state.LastQuestList = quests;
        state.LastGossip = null;
        state.CloseQuestDetails();
        SendPacketToClient(quests);
    }

    ClientGossipQuest ReadGossipQuestOption(WorldPacket packet)
    {
        ClientGossipQuest quest = new();
        quest.QuestID = packet.ReadUInt32();
        // The per-quest gossip icon byte's encoding is backend-version specific:
        //   WotLK+ (V3_0_2+): backend already emits modern GossipQuestIcon values
        //                     directly. TC wotlk_classic `Player.cpp:13572-13598`
        //                     calls AddMenuItem(quest_id, 0|2|4) using exactly the
        //                     {AvailableRepeatable=0, Available=2, Complete=4} set.
        //                     Pass through.
        //   TBC   (V2_0_1..V3_0_2): backend emits QuestGiverStatusTBC ordinal
        //                     (Incomplete=3, AvailableRep=5, Available=6, etc).
        //                     Translate to GossipQuestIcon — verified against
        //                     `hermes-20260505_015835.log:283` where V2_4_3 emitted
        //                     byte 3 for the in-progress quest 179.
        //   Vanilla (pre-V2_0_1): backend emits QuestGiverStatusVanilla ordinal.
        // Note: do NOT route through ConvertQuestGiverStatus here; that converter
        // is for the byte in SMSG_QUEST_GIVER_STATUS (the world-space `?`/`!`
        // over the NPC's head), not the per-quest gossip icon byte.
        int rawIcon = packet.ReadInt32();
        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
        {
            quest.QuestType = rawIcon;
        }
        else if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
        {
            quest.QuestType = (int)((QuestGiverStatusTBC)rawIcon switch
            {
                QuestGiverStatusTBC.LowLevelAvailable => GossipQuestIcon.Available,
                QuestGiverStatusTBC.Incomplete        => GossipQuestIcon.Complete,
                QuestGiverStatusTBC.RewardRep         => GossipQuestIcon.Complete,
                QuestGiverStatusTBC.AvailableRep      => GossipQuestIcon.Available,
                QuestGiverStatusTBC.Available         => GossipQuestIcon.Available,
                QuestGiverStatusTBC.Reward2           => GossipQuestIcon.Complete,
                QuestGiverStatusTBC.Reward            => GossipQuestIcon.Complete,
                _                                     => GossipQuestIcon.AvailableRepeatable,
            });
        }
        else
        {
            quest.QuestType = (int)((QuestGiverStatusVanilla)rawIcon switch
            {
                QuestGiverStatusVanilla.LowLevelAvailable => GossipQuestIcon.Available,
                QuestGiverStatusVanilla.Available         => GossipQuestIcon.Available,
                QuestGiverStatusVanilla.Incomplete        => GossipQuestIcon.Complete,
                QuestGiverStatusVanilla.RewardRep         => GossipQuestIcon.Complete,
                QuestGiverStatusVanilla.Reward2           => GossipQuestIcon.Complete,
                QuestGiverStatusVanilla.Reward            => GossipQuestIcon.Complete,
                _                                         => GossipQuestIcon.AvailableRepeatable,
            });
        }
        Framework.Logging.Log.Print(Framework.Logging.LogType.Trace,
            $"[QuestStatusTrace] ReadGossipQuestOption: questId={quest.QuestID} legacyIcon={rawIcon} → modernQuestType={quest.QuestType}");

        quest.QuestLevel = packet.ReadInt32();

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_3_3_11685))
            quest.QuestFlags = packet.ReadUInt32();

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_3_3_11685))
            quest.Repeatable = packet.ReadBool();

        GetSession().GameState.GossipQuestTypesById[quest.QuestID] = quest.QuestType;

        quest.QuestTitle = packet.ReadCString();
        return quest;
    }

    void MarkQuestDetailsOpen(QuestGiverQuestDetails quest)
    {
        var state = GetSession().GameState;
        if (state.LastGossip != null && state.LastGossip.GossipGUID != quest.QuestGiverGUID)
            state.LastGossip = null;
        if (state.LastQuestList != null && state.LastQuestList.QuestGiverGUID != quest.QuestGiverGUID)
            state.LastQuestList = null;
        state.LastQuestDetails = quest;
        state.QuestDetailsOpen = true;
        state.JustLeftGossipForDetails = true;
    }

    [HandlesSmsg(Opcode.SMSG_QUEST_GIVER_REQUEST_ITEMS)]
    internal void HandleQuestGiverRequestItems(WorldPacket packet)
    {
        QuestGiverRequestItems quest = new QuestGiverRequestItems();
        quest.QuestGiverGUID = packet.ReadGuid().To128(GetSession().GameState);
        GetSession().GameState.CurrentInteractedWithNPC = quest.QuestGiverGUID;
        quest.QuestGiverCreatureID = quest.QuestGiverGUID.GetEntry();
        quest.QuestID = packet.ReadUInt32();
        quest.QuestTitle = packet.ReadCString();
        quest.CompletionText = packet.ReadCString();
        quest.CompEmoteDelay = packet.ReadUInt32();
        quest.CompEmoteType = packet.ReadUInt32();
        quest.AutoLaunched = packet.ReadUInt32() != 0;

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_3_3_11685))
            quest.QuestFlags[0] = packet.ReadUInt32();

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
            quest.SuggestPartyMembers = packet.ReadUInt32();

        quest.MoneyToGet = packet.ReadInt32();

        uint itemsCount = packet.ReadUInt32();
        for (int i = 0; i < itemsCount; i++)
        {
            QuestObjectiveCollect item = new();
            item.ObjectID = packet.ReadUInt32();
            item.Amount = packet.ReadUInt32();
            packet.ReadUInt32(); // Item Display Id
            quest.Collect.Add(item);
        }

        if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_0_1_6180))
            packet.ReadUInt32(); // unknown meaning, mangos sends always 2

        // 4.3.4 adds the required currencies here and a fifth status word below
        // (TrinityCore 4.3.4 QuestGiverRequestItems).
        if (IsCataLegacy)
        {
            uint currencyCount = packet.ReadUInt32();
            for (int i = 0; i < currencyCount; i++)
            {
                uint currencyId = ModernCurrencyId(packet.ReadUInt32());
                quest.Currency.Add(new QuestCurrency
                {
                    CurrencyID = currencyId,
                    Amount = (int)(packet.ReadUInt32() * ModernCurrencyScale(currencyId)),
                });
            }
        }

        // flags
        uint statusFlags = packet.ReadUInt32();
        packet.ReadUInt32(); // Unk flags 2
        packet.ReadUInt32(); // Unk flags 3
        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
            packet.ReadUInt32(); // Unk flags 4
        if (IsCataLegacy)
            packet.ReadUInt32();

        bool itemsMet = RequestItemsObjectivesMet(quest);
        quest.StatusFlags = QuestGiverRequestItems.StatusForClient(statusFlags, itemsMet);

        var state = GetSession().GameState;
        state.AwaitingQuestRewardId = quest.QuestID;
        state.AwaitingQuestGiver = quest.QuestGiverGUID;
        state.LastRequestItems = quest;
        state.JustSentRequestItems = true;
        state.CloseQuestDetails();
        WorldClientLogMessages.RequestItems(
            _melLog, _sourceFile, _netDirRecv,
            quest.QuestID, statusFlags, quest.StatusFlags, itemsMet, quest.Collect.Count, quest.AutoLaunched);
        SendPacketToClient(quest);
    }

    bool RequestItemsObjectivesMet(QuestGiverRequestItems quest)
    {
        Dictionary<uint, uint>? counts = null;
        foreach (QuestObjectiveCollect item in quest.Collect)
        {
            if (item.ObjectID == 0 || item.Amount == 0)
                continue;
            counts ??= GetSession().GameState.GetInventoryItemCounts();
            counts.TryGetValue(item.ObjectID, out uint have);
            if (have < item.Amount)
                return false;
        }
        return true;
    }

    [HandlesSmsg(Opcode.SMSG_QUEST_GIVER_OFFER_REWARD_MESSAGE)]
    internal void HandleQuestGiverOfferRewardMessage(WorldPacket packet)
    {
        QuestGiverOfferRewardMessage quest = new QuestGiverOfferRewardMessage();
        quest.QuestData.QuestGiverGUID = packet.ReadGuid().To128(GetSession().GameState);
        GetSession().GameState.CurrentInteractedWithNPC = quest.QuestData.QuestGiverGUID;
        quest.QuestData.QuestGiverCreatureID = quest.QuestData.QuestGiverGUID.GetEntry();
        quest.QuestData.QuestID = packet.ReadUInt32();
        quest.QuestTitle = packet.ReadCString();
        quest.RewardText = packet.ReadCString();

        // 4.3.4 (TrinityCore 4.3.4 QuestGiverOfferRewardMessage): portraits here, 4.x reward block.
        if (IsCataLegacy)
        {
            quest.PortraitGiverText = packet.ReadCString();
            quest.PortraitGiverName = packet.ReadCString();
            quest.PortraitTurnInText = packet.ReadCString();
            quest.PortraitTurnInName = packet.ReadCString();
            quest.PortraitGiver = packet.ReadUInt32();
            quest.PortraitTurnIn = packet.ReadUInt32();
        }

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_3_0_10958))
            quest.QuestData.AutoLaunched = packet.ReadBool();
        else
            quest.QuestData.AutoLaunched = packet.ReadUInt32() != 0;

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_3_3_11685))
            quest.QuestData.QuestFlags[0] = packet.ReadUInt32();

        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_0_1_6180))
            quest.QuestData.SuggestedPartyMembers = packet.ReadUInt32();

        uint emotesCount = packet.ReadUInt32();
        for (int i = 0; i < emotesCount; i++)
        {
            QuestDescEmote emote = new();
            emote.Delay = packet.ReadUInt32();
            emote.Type = packet.ReadUInt32();
        }

        if (IsCataLegacy)
            ReadQuestRewardsCata(packet, quest.QuestData.Rewards);
        else
            ReadExtraQuestInfo(packet, quest.QuestData.Rewards, true);

        // Proactively query the quest template if it isn't cached. The proxy-side
        // CHOOSE_REWARD handler needs `QuestTemplate.UnfilteredChoiceItems` to map
        // the modern client's ItemID back to the legacy choice index. Without
        // this query the user's first reward click fails with QUEST_FAILED until
        // they retry (after the cache populates from a manual query).
        if (GameData.GetQuestTemplate(quest.QuestData.QuestID) == null)
        {
            WorldPacket queryQuest = new WorldPacket(Opcode.CMSG_QUERY_QUEST_INFO);
            queryQuest.WriteUInt32(quest.QuestData.QuestID);
            SendPacketToServer(queryQuest);
        }

        GetSession().GameState.JustSentOfferReward = true;
        GetSession().GameState.LastRequestItems = null;
        GetSession().GameState.AwaitingQuestRewardId = 0;
        GetSession().GameState.CloseQuestDetails();
        SendPacketToClient(quest);
    }

    [HandlesSmsg(Opcode.SMSG_QUEST_GIVER_QUEST_COMPLETE)]
    internal void HandleQuestGiverQuestComplete(WorldPacket packet)
    {
        QuestGiverQuestComplete quest = new QuestGiverQuestComplete();
        if (IsCataLegacy)
        {
            // 4.3.4 reorders the fields and ends on two bits (TrinityCore 4.3.4 QuestGiverQuestComplete).
            packet.ReadUInt32();                // TalentReward
            quest.NumSkillUpsReward = packet.ReadUInt32();
            quest.MoneyReward = packet.ReadUInt32();
            quest.XPReward = packet.ReadUInt32();
            quest.QuestID = packet.ReadUInt32();
            quest.SkillLineIDReward = packet.ReadUInt32();
            packet.HasBit();                    // LaunchGossip
            packet.HasBit();                    // UseQuestReward
            GetSession().GameState.CurrentPlayerStorage.CompletedQuests.MarkQuestAsCompleted(quest.QuestID);
        }
        else
        {
            quest.QuestID = packet.ReadUInt32();

            GetSession().GameState.CurrentPlayerStorage.CompletedQuests.MarkQuestAsCompleted(quest.QuestID);
            if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V3_0_2_9056))
                packet.ReadUInt32(); // mangos sends always 3

            quest.XPReward = packet.ReadUInt32();
            quest.MoneyReward = packet.ReadInt32();

            if (LegacyVersion.AddedInVersion(ClientVersionBuild.V2_3_0_7561))
                packet.ReadInt32(); // Honor

            if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_0_2_9056))
            {
                packet.ReadInt32(); // Talents
                packet.ReadInt32(); // Arena Points
            }
        }

        uint itemId = 0;
        uint itemCount = 0;
        if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V3_0_2_9056))
        {
            uint itemsCount = packet.ReadUInt32();
            for (uint i = 0; i < itemsCount; ++i)
            {
                uint itemId2 = packet.ReadUInt32();
                uint itemCount2 = packet.ReadUInt32();

                if (itemId2 != 0 && itemCount2 != 0)
                {
                    itemId = itemId2;
                    itemCount = itemCount2;
                }
            }
        }

        quest.ItemReward.ItemID = itemId;
        QuestTemplate? questTemplate = GameData.GetQuestTemplate((uint)quest.QuestID);
        if (ModernVersion.IsWotLKClassicOrLater)
        {
            // AC already pushes the next QUEST_DETAILS on the same NPC.
            // LaunchQuest makes 3.4.3 HELLO again and the details window opens twice.
            quest.LaunchQuest = false;
        }
        else if (questTemplate != null && questTemplate.RewardNextQuest == 0)
        {
            quest.LaunchQuest = false;
        }

        if (!ModernVersion.IsWotLKClassicOrLater
            && !quest.LaunchQuest
            && GetSession().GameState.CurrentInteractedWithNPC != default)
        {
            uint npcFlags = GetSession().GameState.GetLegacyFieldValueUInt32(GetSession().GameState.CurrentInteractedWithNPC, UnitField.UNIT_NPC_FLAGS);
            if (npcFlags.HasAnyFlag((uint)NPCFlags.Gossip))
                quest.LaunchGossip = true;
        }

        GetSession().GameState.CloseQuestDetails();
        GetSession().GameState.LastGossip = null;
        GetSession().GameState.LastQuestList = null;
        SendPacketToClient(quest);
        if (ModernVersion.IsWotLKClassicOrLater)
            SendPacketToClient(new GossipComplete());

        DisplayToast toast = new();
        toast.QuestID = quest.QuestID;
        if (itemId != 0 && itemCount != 0)
        {
            toast.Quantity = 1;
            toast.Type = 0;
            toast.ItemReward.ItemID = itemId;
        }
        else
        {
            toast.Quantity = 60;
            toast.Type = 2;
        }
        SendPacketToClient(toast);
    }

    [HandlesSmsg(Opcode.SMSG_QUEST_GIVER_QUEST_FAILED)]
    internal void HandleQuestGiverQuestFailed(WorldPacket packet)
    {
        QuestGiverQuestFailed quest = new QuestGiverQuestFailed();
        quest.QuestID = packet.ReadUInt32();
        quest.Reason = LegacyVersion.ConvertInventoryResult(packet.ReadUInt32());
        SendPacketToClient(quest);
    }

    [HandlesSmsg(Opcode.SMSG_QUEST_GIVER_INVALID_QUEST)]
    internal void HandleQuestGiverInvalidQuest(WorldPacket packet)
    {
        QuestGiverInvalidQuest quest = new QuestGiverInvalidQuest();
        quest.Reason = (QuestFailedReasons)packet.ReadUInt32();
        Framework.Logging.Log.Print(Framework.Logging.LogType.Trace,
            $"[QuestInvalidTrace] Reason={quest.Reason} ({(uint)quest.Reason})");
        SendPacketToClient(quest);
    }

    [HandlesSmsg(Opcode.SMSG_QUEST_UPDATE_COMPLETE)]
    [HandlesSmsg(Opcode.SMSG_QUEST_UPDATE_FAILED)]
    [HandlesSmsg(Opcode.SMSG_QUEST_UPDATE_FAILED_TIMER)]
    internal void HandleQuestUpdateStatus(WorldPacket packet)
    {
        QuestUpdateStatus quest = new QuestUpdateStatus(packet.GetUniversalOpcode(false));
        quest.QuestID = packet.ReadUInt32();
        SendPacketToClient(quest);
    }

    [HandlesSmsg(Opcode.SMSG_QUEST_UPDATE_ADD_ITEM)]
    internal void HandleQuestUpdateAddItem(WorldPacket packet)
    {
        // 3.3.5a client counts quest items from bags. AzerothCore even sends this
        // packet empty. 3.4.3 needs SMSG_QUEST_UPDATE_ADD_CREDIT (type Item).
        if (packet.CanRead())
        {
            uint itemId = packet.ReadUInt32();
            if (packet.CanRead())
                packet.ReadUInt32(); // count; inventory total is authoritative
            SendItemQuestCredit(itemId);
            return;
        }

        ResyncItemQuestCredits();
    }

    // Credits a single looted item across every in-log quest that wants it. The
    // count always comes from the bags, so this is also correct when the same item
    // id satisfies two quests at once.
    void SendItemQuestCredit(uint itemId)
    {
        if (itemId == 0)
            return;

        uint have = GetSession().GameState.GetItemCountInInventory(itemId);
        bool sent = false;

        foreach (int questId in GetSession().GameState.QuestLogQuestIDs)
        {
            if (questId == 0)
                continue;
            QuestTemplate? template = GameData.GetQuestTemplate((uint)questId);
            if (template == null)
                continue;
            foreach (QuestObjective obj in template.Objectives)
            {
                if (obj.Type != QuestObjectiveType.Item || obj.ObjectID != (int)itemId)
                    continue;
                SendItemCredit((uint)questId, itemId, have, (ushort)Math.Max(obj.Amount, 1));
                sent = true;
            }
        }

        if (!sent)
            RequestMissingQuestTemplates();
    }

    void SendItemCredit(uint questId, uint itemId, uint have, ushort required)
    {
        ushort count = (ushort)Math.Min(have, required);
        var key = (questId, itemId);
        var sentCredits = GetSession().GameState.SentItemQuestCredits;
        if (sentCredits.TryGetValue(key, out ushort last) && last == count)
            return;
        sentCredits[key] = count;
        GetSession().GameState.RememberObjectiveCount(questId, QuestObjectiveType.Item, (int)itemId, (short)count);

        QuestLogMessages.QuestItemCredit(_melLog, questId, itemId, have, required);
        SendPacketToClient(new QuestUpdateAddCredit
        {
            QuestID = questId,
            ObjectID = (int)itemId,
            Count = count,
            Required = required,
            ObjectiveType = QuestObjectiveType.Item,
            VictimGUID = WowGuid128.Empty,
        });
    }

    // Drives every item objective of every in-log quest off one bag snapshot, so a
    // count that dropped (sold, destroyed, traded) is pushed down as well as up.
    // SendItemCredit swallows unchanged values, so calling this often is cheap.
    void ResyncItemQuestCredits()
    {
        Dictionary<uint, uint>? counts = null;
        foreach (int questId in GetSession().GameState.QuestLogQuestIDs)
        {
            if (questId == 0)
                continue;
            QuestTemplate? template = GameData.GetQuestTemplate((uint)questId);
            if (template == null)
                continue;
            foreach (QuestObjective obj in template.Objectives)
            {
                if (obj.Type != QuestObjectiveType.Item)
                    continue;
                counts ??= GetSession().GameState.GetInventoryItemCounts();
                counts.TryGetValue((uint)obj.ObjectID, out uint have);
                SendItemCredit((uint)questId, (uint)obj.ObjectID, have, (ushort)Math.Max(obj.Amount, 1));
            }
        }
    }

    void RequestMissingQuestTemplates()
    {
        var updateFields = GetSession().GameState.GetCachedObjectFieldsLegacy(GetSession().GameState.CurrentPlayerGuid);
        if (updateFields == null)
            return;
        int questsCount = LegacyVersion.GetQuestLogSize();
        for (int i = 0; i < questsCount; i++)
        {
            QuestLog? logEntry = ReadQuestLogEntry(i, null, updateFields, isActivePlayer: true);
            if (logEntry?.QuestID == null)
                continue;
            if (GameData.GetQuestTemplate((uint)logEntry.QuestID) != null)
                continue;
            // One query per quest id. Without this, every looted trash item replays
            // the whole log's missing-template queries.
            if (!GetSession().GameState.RequestedQuestTemplateIds.Add((uint)logEntry.QuestID))
                continue;
            WorldPacket query = new WorldPacket(Opcode.CMSG_QUERY_QUEST_INFO);
            query.WriteUInt32((uint)logEntry.QuestID);
            SendPacketToServer(query);
        }
    }

    [HandlesSmsg(Opcode.SMSG_QUEST_UPDATE_ADD_KILL)]
    internal void HandleQuestUpdateAddKill(WorldPacket packet)
    {
        QuestUpdateAddCredit credit = new QuestUpdateAddCredit();
        credit.QuestID = packet.ReadUInt32();
        var entry = packet.ReadEntry();
        credit.ObjectID = entry.Key;
        credit.ObjectiveType = entry.Value ? QuestObjectiveType.GameObject : QuestObjectiveType.Monster;
        credit.Count = (ushort)packet.ReadUInt32();
        credit.Required = (ushort)packet.ReadUInt32();
        credit.VictimGUID = packet.ReadGuid().To128(GetSession().GameState);
        GetSession().GameState.RememberObjectiveCount(
            credit.QuestID, credit.ObjectiveType, credit.ObjectID, (short)credit.Count);
        SendPacketToClient(credit);
    }

    [HandlesSmsg(Opcode.SMSG_QUEST_CONFIRM_ACCEPT)]
    internal void HandleQuestConfirmAccept(WorldPacket packet)
    {
        QuestConfirmAccept quest = new QuestConfirmAccept();
        quest.QuestID = packet.ReadUInt32();
        quest.QuestTitle = packet.ReadCString();
        quest.InitiatedBy = packet.ReadGuid().To128(GetSession().GameState);
        SendPacketToClient(quest);
    }

    [HandlesSmsg(Opcode.MSG_QUEST_PUSH_RESULT)]
    internal void HandleQuestPushResult(WorldPacket packet)
    {
        QuestPushResult quest = new QuestPushResult();
        quest.SenderGUID = packet.ReadGuid().To128(GetSession().GameState);
        quest.Result = LegacyVersion.ConvertQuestPushReason(packet.ReadUInt8());
        SendPacketToClient(quest);
    }

    [HandlesSmsg(Opcode.SMSG_QUEST_POI_QUERY_RESPONSE)]
    internal void HandleQuestPOIQueryResponse(WorldPacket packet)
    {
        // Legacy 3.3.5a wire layout (mangos-wotlk QueryHandler.cpp:526):
        //   uint32 count
        //   per quest:
        //     uint32 questID, uint32 blobs.Count
        //     per blob:
        //       uint32 BlobIndex, int32 ObjectiveIndex, uint32 MapID,
        //       uint32 WorldMapAreaID, uint32 FloorID, uint32 Unk3, uint32 Unk4,
        //       uint32 points.Count
        //       per point: int32 X, int32 Y
        //
        // Field mapping:
        //   legacy WorldMapAreaID → modern UiMapID, translated to the Classic UiMap id the
        //     V3_4_3 client expects (Teldrassil WMA 41 -> 1438). Retail UiMap ids are a
        //     different set and do not work here; see GameData.GetUiMapId.
        //   modern Flags          → synthesized below, NOT taken from the wire
        //   legacy FloorID/Unk3/Unk4 → discarded
        // QuestObjectiveID synthesized from the cached QuestTemplate's objective IDs so the
        // client can associate the blob with a specific objective row in its tracker.
        QuestPOIQueryResponse response = new();
        uint count = packet.ReadUInt32();
        for (uint i = 0; i < count; i++)
        {
            QuestPOIData data = new();
            data.QuestID = (int)packet.ReadUInt32();
            uint blobCount = packet.ReadUInt32();
            QuestTemplate? template = GameData.GetQuestTemplate((uint)data.QuestID);
            for (uint b = 0; b < blobCount; b++)
            {
                QuestPOIBlobData blob = new();
                blob.BlobIndex = (int)packet.ReadUInt32();
                blob.ObjectiveIndex = packet.ReadInt32();
                blob.MapID = (int)packet.ReadUInt32();
                int legacyWMA = (int)packet.ReadUInt32();
                blob.UiMapID = legacyWMA;
                packet.ReadUInt32(); // FloorID
                packet.ReadUInt32(); // Unk3 / Priority
                packet.ReadUInt32(); // Unk4 / Flags

                bool isV343 = ModernVersion.IsWotLKClassicOrLater;

                // The V3_4_3 client wants a Classic UiMap id here, not the legacy
                // WorldMapArea id. Zones outside the derived set fall back to the raw id.
                if (isV343)
                    blob.UiMapID = GameData.GetUiMapId(legacyWMA);

                if (template != null && blob.ObjectiveIndex >= 0)
                    BindLegacyPoiObjective(blob, template);

                // Legacy 3.3.5a stored FloorID in this field (typically 0) which the
                // V3_4_3 client rejects as a no-render flag. Rewrite with the native
                // V3_4_3 convention: objective markers get ShowOnMap + ObjectiveNumber,
                // pure location markers (ObjectiveIndex=-1) get ShowOnMap only.
                if (isV343)
                {
                    QuestPOIFlags flags = QuestPOIFlags.ShowOnMap;
                    if (blob.ObjectiveIndex >= 0 && blob.QuestObjectiveID != 0)
                        flags |= QuestPOIFlags.ObjectiveNumber;
                    blob.Flags = (int)flags;
                }
                uint pointsCount = packet.ReadUInt32();
                for (uint p = 0; p < pointsCount; p++)
                {
                    QuestPOIBlobPoint point = new()
                    {
                        X = (short)packet.ReadInt32(),
                        Y = (short)packet.ReadInt32(),
                        Z = 0
                    };
                    blob.Points.Add(point);
                }
                Framework.Logging.Log.Print(Framework.Logging.LogType.Debug,
                    $"[QuestPOI] quest={data.QuestID} blob={blob.BlobIndex} objIdx={blob.ObjectiveIndex} " +
                    $"map={blob.MapID} wma={legacyWMA} uiMap={blob.UiMapID} flags={blob.Flags} " +
                    $"objId={blob.QuestObjectiveID} points={pointsCount}");
                data.Blobs.Add(blob);
            }
            response.QuestPOIDataStats.Add(data);
        }
        SendPacketToClient(response);
        ResyncItemQuestCredits();
    }

    static void BindLegacyPoiObjective(QuestPOIBlobData blob, QuestTemplate template)
    {
        QuestObjective? match = null;

        // Legacy blobs address the raw template column (0-3 creature/GO, 4+N items).
        // Quest 179 stores its meat at column 4 while StorageIndex is 0.
        foreach (QuestObjective objective in template.Objectives)
        {
            if (objective.LegacyPoiIndex >= 0 && objective.LegacyPoiIndex == blob.ObjectiveIndex)
            {
                match = objective;
                break;
            }
        }

        if (match == null)
        {
            foreach (QuestObjective objective in template.Objectives)
            {
                if (objective.StorageIndex == blob.ObjectiveIndex)
                {
                    match = objective;
                    break;
                }
            }
        }

        if (match == null && template.Objectives.Count == 1)
            match = template.Objectives[0];

        if (match == null)
            return;

        blob.ObjectiveIndex = match.StorageIndex;
        blob.QuestObjectiveID = (int)match.Id;
        blob.QuestObjectID = match.ObjectID;
    }
    // More quests than a quest log holds would be a misread count, not an answer.
    private const int MaxQuestsInCompletionAnswer = 256;

    /// <summary>
    /// TrinityCore 4.3.4 <c>HandleQuestNPCQuery</c>: 23 bits of quests, 24 bits of entries for each
    /// of them, then for each quest its id and its entries.
    /// </summary>
    [HandlesSmsg(Opcode.SMSG_QUEST_COMPLETION_NPC_RESPONSE)]
    internal void HandleQuestCompletionNPCResponse(WorldPacket packet)
    {
        int quests = packet.ReadBits<int>(23);
        if (quests > MaxQuestsInCompletionAnswer)
            return;

        int[] entries = new int[quests];
        for (int i = 0; i < quests; i++)
            entries[i] = packet.ReadBits<int>(24);

        QuestCompletionNPCResponse response = new();
        for (int i = 0; i < quests; i++)
        {
            int questId = packet.ReadInt32();
            List<uint> npcs = [];
            for (int j = 0; j < entries[i]; j++)
                npcs.Add(packet.ReadUInt32());
            response.Quests.Add((questId, npcs));
        }
        SendPacketToClient(response);
    }
    [HandlesSmsg(Opcode.SMSG_QUEST_LOG_FULL)]
    internal void HandleQuestLogFull(WorldPacket packet)
    {
        // The client says "Your quest log is full." only when told. The 1.14 and 2.5 tables have
        // the opcode as well, but those clients are left as they were until it is played there.
        if (ModernVersion.IsWotLKClassicOrLater)
            SendPacketToClient(new QuestLogFull());
    }
}
