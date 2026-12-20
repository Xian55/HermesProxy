using Framework;
using HermesProxy.Enums;
using HermesProxy.World.Dispatch;
using HermesProxy.World.Enums;
using HermesProxy.World.Logging;
using HermesProxy.World.Objects;
using HermesProxy.World.Server;
using HermesProxy.World.Server.Packets;
using System;
using System.Collections.Generic;

namespace HermesProxy.World.Client;

public partial class WorldClient
{
    /// <summary>
    /// The graveyards of the zone, for the map of a dead player (TrinityCore 4.3.4
    /// <c>RequestCemeteryListResponse::Write</c>): one bit and a 24-bit count, then the ids.
    /// </summary>
    [HandlesSmsg(Opcode.SMSG_REQUEST_CEMETERY_LIST_RESPONSE)]
    internal void HandleRequestCemeteryListResponse(WorldPacket packet)
    {
        RequestCemeteryListResponse cemeteries = new();
        cemeteries.IsGossipTriggered = packet.HasBit();
        uint count = packet.ReadBits<uint>(24);
        for (uint i = 0; i < count; i++)
            cemeteries.CemeteryID.Add(packet.ReadUInt32());
        SendPacketToClient(cemeteries);
    }

    // Handlers for SMSG opcodes coming the legacy world server
    [HandlesSmsg(Opcode.SMSG_PONG)]
    internal void HandlePingResponse(WorldPacket packet)
    {
        uint serial = packet.ReadUInt32();
        if ((serial & 0x80000000) != 0)
            return; // keepalive pong, don't forward to modern client
        SendPacketToClient(new Pong(serial));
    }

    [HandlesSmsg(Opcode.SMSG_TUTORIAL_FLAGS)]
    internal void HandleTutorialFlags(WorldPacket packet)
    {
        TutorialFlags tutorials = new TutorialFlags();
        for (byte i = 0; i < (byte)Tutorials.Max; ++i)
            tutorials.TutorialData[i] = packet.ReadUInt32();
        SendPacketToClient(tutorials);
    }

    [HandlesSmsg(Opcode.SMSG_ACCOUNT_DATA_TIMES)]
    internal void HandleAccountDataTimes(WorldPacket packet)
    {
        SendPacketToClient(WorldSocket.BuildAccountDataTimes(GetSession()));

        // These packets don't exist in Vanilla and we must send them here.
        if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_0_1_6180))
        {
            SendPacketToClient(WorldSocket.BuildFeatureSystemStatus(GetSession()));
            SendPacketToClient(new MOTD());
            SendPacketToClient(WorldSocket.BuildSetTimeZoneInformation());
            SendPacketToClient(WorldSocket.BuildSeasonInfo());
        }
    }

    [HandlesSmsg(Opcode.SMSG_BIND_POINT_UPDATE)]
    internal void HandleBindPointUpdate(WorldPacket packet)
    {
        BindPointUpdate point = new BindPointUpdate();
        point.BindPosition = packet.ReadVector3();
        point.BindMapID = packet.ReadUInt32();
        point.BindAreaID = packet.ReadUInt32();
        SendPacketToClient(point);
    }

    [HandlesSmsg(Opcode.SMSG_PLAYER_BOUND)]
    internal void HandlePlayerBound(WorldPacket packet)
    {
        PlayerBound bound = new PlayerBound();
        bound.BinderGUID = packet.ReadGuid().To128(GetSession().GameState);
        bound.AreaID = packet.ReadUInt32();
        SendPacketToClient(bound);
    }

    [HandlesSmsg(Opcode.SMSG_DEATH_RELEASE_LOC)]
    internal void HandleDeathReleaseLoc(WorldPacket packet)
    {
        DeathReleaseLoc death = new();
        death.MapID = packet.ReadInt32();
        death.Location = packet.ReadVector3();
        SendPacketToClient(death);
    }

    [HandlesSmsg(Opcode.SMSG_PRE_RESSURECT)]
    internal void HandlePreRessurect(WorldPacket packet)
    {
        PreRessurect pre = new();
        pre.PlayerGUID = packet.ReadPackedGuid().To128(GetSession().GameState);
        SendPacketToClient(pre);
    }

    [HandlesSmsg(Opcode.SMSG_CORPSE_RECLAIM_DELAY)]
    internal void HandleCorpseReclaimDelay(WorldPacket packet)
    {
        CorpseReclaimDelay delay = new CorpseReclaimDelay();
        delay.Remaining = packet.ReadUInt32();
        SendPacketToClient(delay);
    }

    [HandlesSmsg(Opcode.SMSG_TIME_SYNC_REQUEST)]
    internal void HandleTimeSyncRequest(WorldPacket packet)
    {
        TimeSyncRequest sync = new TimeSyncRequest();
        sync.SequenceIndex = packet.ReadUInt32();
        SendPacketToClient(sync);
    }

    [HandlesSmsg(Opcode.SMSG_WEATHER)]
    internal void HandleWeather(WorldPacket packet)
    {
        WeatherPkt weather = new WeatherPkt();
        if (LegacyVersion.RemovedInVersion(ClientVersionBuild.V2_0_1_6180))
        {
            WeatherType type = (WeatherType)packet.ReadUInt32();
            weather.Intensity = packet.ReadFloat();
            weather.WeatherID = Weather.ConvertWeatherTypeToWeatherState(type, weather.Intensity);
            packet.ReadUInt32(); // sound
            if (packet.CanRead())
                weather.Abrupt = packet.ReadBool();
        }
        else
        {
            weather.WeatherID = (WeatherState)packet.ReadUInt32();
            weather.Intensity = packet.ReadFloat();
            weather.Abrupt = packet.ReadBool();
        }
        SendPacketToClient(weather);
        SendPacketToClient(new StartLightningStorm());
    }

    [HandlesSmsg(Opcode.SMSG_LOGIN_SET_TIME_SPEED)]
    internal void HandleLoginSetTimeSpeed(WorldPacket packet)
    {
        uint serverTime = packet.ReadUInt32();
        GetSession().GameState.LegacyServerUtcOffset = CalendarClock.ServerOffset(serverTime, System.DateTimeOffset.UtcNow);

        if (!GetSession().GameState.IsFirstEnterWorld)
            return;

        LoginSetTimeSpeed login = new LoginSetTimeSpeed();
        login.ServerTime = serverTime;
        login.GameTime = login.ServerTime;
        login.NewSpeed = packet.ReadFloat();
        if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_1_2_9901))
        {
            login.ServerTimeHolidayOffset = packet.ReadInt32();
            login.GameTimeHolidayOffset = login.ServerTimeHolidayOffset;
        }
        SendPacketToClient(login);
    }

    [HandlesSmsg(Opcode.SMSG_AREA_TRIGGER_MESSAGE)]
    internal void HandleAreaTriggerMessage(WorldPacket packet)
    {
        uint length = packet.ReadUInt32();
        string message = packet.ReadString(length);

        // The 3.4.3 client prints the message its AreaTrigger.db2 has for the trigger it is sent,
        // and only 93 of 1154 triggers have one. Sent trigger 2848, AzerothCore's "You must be in a
        // raid group to enter this instance." at Onyxia's Lair showed nothing (#362). A native
        // 3.4.3 server never sends this packet, so show the server's own text instead.
        bool sendsTriggerId = !ModernVersion.IsWotLKClassicOrLater;
        if (sendsTriggerId && GetSession().GameState.LastEnteredAreaTrigger != 0)
        {
            AreaTriggerMessage denied = new AreaTriggerMessage();
            denied.AreaTriggerID = GetSession().GameState.LastEnteredAreaTrigger;
            SendPacketToClient(denied);
        }
        else
        {
            ChatPkt chat = new ChatPkt(GetSession(), ChatMessageTypeModern.System, message);
            SendPacketToClient(chat);
        }
    }

    [HandlesSmsg(Opcode.MSG_CORPSE_QUERY)]
    internal void HandleCorpseQuery(WorldPacket packet)
    {
        CorpseLocation corpse = new()
        {
            Player = GetSession().GameState.CurrentPlayerGuid,
            Transport = WowGuid128.Empty,
        };

        corpse.Valid = packet.ReadBool();
        if (corpse.Valid)
        {
            corpse.ActualMapID = packet.ReadInt32();
            corpse.Position = packet.ReadVector3();
            corpse.MapID = packet.ReadInt32();
            if (LegacyVersion.AddedInVersion(ClientVersionBuild.V3_2_2_10482))
                packet.ReadInt32(); // Corpse Low GUID
        }
        else
        {
            corpse.MapID = corpse.ActualMapID = (int)GetSession().GameState.CurrentMapId!;
        }

        SendPacketToClient(corpse);
    }

    [HandlesSmsg(Opcode.SMSG_STAND_STATE_UPDATE)]
    internal void HandleStandStateUpdate(WorldPacket packet)
    {
        StandStateUpdate state = new();
        state.StandState = packet.ReadUInt8();
        SendPacketToClient(state);
    }

    [HandlesSmsg(Opcode.SMSG_EXPLORATION_EXPERIENCE)]
    internal void HandleExplorationExperience(WorldPacket packet)
    {
        ExplorationExperience explore = new();
        explore.AreaID = packet.ReadUInt32();
        explore.Experience = packet.ReadUInt32();
        SendPacketToClient(explore);
    }

    [HandlesSmsg(Opcode.SMSG_PLAY_MUSIC)]
    internal void HandlePlayMusic(WorldPacket packet)
    {
        PlayMusic music = new();
        music.SoundEntryID = packet.ReadUInt32();
        SendPacketToClient(music);
    }

    [HandlesSmsg(Opcode.SMSG_PLAY_SOUND)]
    internal void HandlePlaySound(WorldPacket packet)
    {
        PlaySound sound = new();
        sound.SoundEntryID = packet.ReadUInt32();
        sound.SourceObjectGuid = GetSession().GameState.CurrentPlayerGuid;
        if (IsCataLegacy)
        {
            // 4.3.4 PlaySound::Write names the source; earlier servers leave it out.
            WowGuid64 source = packet.ReadGuid();
            if (!source.IsEmpty())
                sound.SourceObjectGuid = source.To128(GetSession().GameState);
        }
        SendPacketToClient(sound);
    }

    [HandlesSmsg(Opcode.SMSG_PLAY_OBJECT_SOUND)]
    internal void HandlePlayObjectSound(WorldPacket packet)
    {
        PlayObjectSound sound = new();
        sound.SoundEntryID = packet.ReadUInt32();
        sound.SourceObjectGUID = packet.ReadGuid().To128(GetSession().GameState);
        sound.TargetObjectGUID = sound.SourceObjectGUID;
        // 4.3.4 PlayObjectSound::Write names the target as well: the one a creature whispers to.
        if (IsCataLegacy)
            sound.TargetObjectGUID = packet.ReadGuid().To128(GetSession().GameState);
        SendPacketToClient(sound);
    }

    /// <summary>
    /// TrinityCore 4.3.4 PlayOneShotAnimKit::Write: the unit's packed GUID, then the kit. A script
    /// plays one on a creature (a dragon lifting off, a boss's gesture) or a GM with
    /// <c>.debug play animkit</c>; the 4.4.2 client was never told, and the unit stood still.
    /// </summary>
    [HandlesSmsg(Opcode.SMSG_PLAY_ONE_SHOT_ANIM_KIT)]
    internal void HandlePlayOneShotAnimKit(WorldPacket packet)
    {
        PlayOneShotAnimKit animKit = new();
        animKit.Unit = packet.ReadPackedGuid().To128(GetSession().GameState);
        animKit.AnimKitID = packet.ReadUInt16();
        SendPacketToClient(animKit);
    }

    /// <summary>
    /// TrinityCore 4.3.4 SetAIAnimKit::Write: the unit's packed GUID, then the kit it idles in, 0
    /// for none. Scripts set one on a creature (Zul'Gurub's zombies get theirs as the instance
    /// loads); the 4.4.2 client was never told, and the creatures stood in their plain stance.
    /// </summary>
    [HandlesSmsg(Opcode.SMSG_SET_AI_ANIM_KIT)]
    internal void HandleSetAIAnimKit(WorldPacket packet)
    {
        SetAIAnimKit animKit = new();
        animKit.Unit = packet.ReadPackedGuid().To128(GetSession().GameState);
        animKit.AnimKitID = packet.ReadUInt16();
        SendPacketToClient(animKit);
    }

    // The modern client prints its "You feel tipsy" / "You drink the X and feel drunk" lines from
    // this packet, not from the Inebriation field. Vanilla servers never send it.
    [HandlesSmsg(Opcode.SMSG_CROSSED_INEBRIATION_THRESHOLD)]
    internal void HandleCrossedInebriationThreshold(WorldPacket packet)
    {
        CrossedInebriationThreshold threshold = new();
        threshold.Guid = packet.ReadGuid().To128(GetSession().GameState);
        threshold.Threshold = packet.ReadInt32();
        threshold.ItemID = packet.ReadInt32();
        SendPacketToClient(threshold);
    }

    [HandlesSmsg(Opcode.SMSG_TRIGGER_CINEMATIC)]
    internal void HandleTriggerCinematic(WorldPacket packet)
    {
        TriggerCinematic cinematic = new();
        cinematic.CinematicID = packet.ReadUInt32();
        SendPacketToClient(cinematic);
    }

    [HandlesSmsg(Opcode.SMSG_SPECIAL_MOUNT_ANIM)]
    internal void HandleSpecialMountAnim(WorldPacket packet)
    {
        SpecialMountAnim mount = new();
        mount.UnitGUID = packet.ReadGuid().To128(GetSession().GameState);
        SendPacketToClient(mount);
    }

    [HandlesSmsg(Opcode.SMSG_START_MIRROR_TIMER)]
    internal void HandleStartMirrorTimer(WorldPacket packet)
    {
        StartMirrorTimer timer = new();
        timer.Timer = (MirrorTimerType)packet.ReadUInt32();
        timer.Value = packet.ReadInt32();
        timer.MaxValue = packet.ReadInt32();
        timer.Scale = packet.ReadInt32();
        timer.Paused = packet.ReadBool();
        timer.SpellID = packet.ReadInt32();
        SendPacketToClient(timer);
    }

    [HandlesSmsg(Opcode.SMSG_PAUSE_MIRROR_TIMER)]
    internal void HandlePauseMirrorTimer(WorldPacket packet)
    {
        PauseMirrorTimer timer = new();
        timer.Timer = (MirrorTimerType)packet.ReadUInt32();
        timer.Paused = packet.ReadBool();
        SendPacketToClient(timer);
    }

    [HandlesSmsg(Opcode.SMSG_STOP_MIRROR_TIMER)]
    internal void HandleStopMirrorTimer(WorldPacket packet)
    {
        StopMirrorTimer timer = new();
        timer.Timer = (MirrorTimerType)packet.ReadUInt32();
        SendPacketToClient(timer);
    }

    [HandlesSmsg(Opcode.SMSG_INVALIDATE_PLAYER)]
    internal void HandleInvalidatePlayer(WorldPacket packet)
    {
        InvalidatePlayer invalidate = new();
        invalidate.Guid = packet.ReadGuid().To128(GetSession().GameState);
        SendPacketToClient(invalidate);

        if (GetSession().GameState.CachedPlayers.ContainsKey(invalidate.Guid))
            GetSession().GameState.CachedPlayers.Remove(invalidate.Guid);
    }

    [HandlesSmsg(Opcode.SMSG_ZONE_UNDER_ATTACK)]
    internal void HandleZoneUnderAttack(WorldPacket packet)
    {
        ZoneUnderAttack zone = new();
        zone.AreaID = packet.ReadInt32();
        SendPacketToClient(zone);
    }

    [HandlesSmsg(Opcode.MSG_SET_DUNGEON_DIFFICULTY)]
    internal void HandleSetDungeonDifficulty(WorldPacket packet)
    {
        DungeonDifficultySet difficulty = new();
        int difficultyId = packet.ReadInt32();
        if (ModernVersion.ExpansionVersion == 2)
            GetSession().GameState.LegacyDungeonDifficulty = DungeonDifficulties.NormalizeLegacy(difficultyId);
        DifficultyModern modernDifficulty = DungeonDifficulties.ToModern(difficultyId);
        difficulty.DifficultyID = (int)modernDifficulty;
        packet.ReadInt32(); // always 1
        packet.ReadInt32(); // IsInGroup
        SendPacketToClient(difficulty);

        RefreshGroupDifficulty(dungeon: modernDifficulty, raidLegacyMode: null);
        ApplyTbcPortalIconDifficulty();
    }

    /// <summary>
    /// While in a group the 3.4.3 difficulty pickers read the party's own difficulty settings, not
    /// SMSG_SET_DUNGEON_DIFFICULTY / SMSG_RAID_DIFFICULTY_SET - those only drive the chat line.
    /// Legacy announces a change with MSG_SET_*_DIFFICULTY and never re-sends SMSG_GROUP_LIST, so
    /// the party settings the client received when the group formed were never updated and the
    /// picker kept showing whatever the group started on. Re-issue the party update with the new
    /// values so the tick lands on the entry the player actually chose.
    /// </summary>
    private void RefreshGroupDifficulty(DifficultyModern? dungeon, byte? raidLegacyMode)
    {
        var group = GetSession().GameState.GetCurrentGroup();
        if (group?.DifficultySettings == null)
            return;

        if (dungeon != null)
            group.DifficultySettings.DungeonDifficultyID = dungeon.Value;

        if (raidLegacyMode != null)
        {
            // A native 3.4.3 server puts the chosen difficulty in RaidDifficultyID (3-6) and
            // leaves LegacyRaidDifficultyID at its default - captured from Wrathion, where
            // picking 10N then 25N gives RaidDifficultyID 3 then 4 with LegacyRaidDifficultyID
            // pinned at 3 throughout. The picker reads RaidDifficultyID, so writing the Classic
            // ids (175/176/193/194) there left no row highlighted no matter what was chosen.
            group.DifficultySettings.RaidDifficultyID = RaidDifficulties.ToLegacyId(raidLegacyMode.Value);
        }

        // The cached PartyUpdate has already been written once and its buffer disposed, so
        // re-emitting the instance would resend the original bytes - the difficulty edits above
        // and even the new SequenceNum would never reach the client. Clone first.
        var refreshed = group.CloneUnwritten();
        refreshed.SequenceNum = GetSession().GameState.GroupUpdateCounter++;
        group.SequenceNum = refreshed.SequenceNum;
        SendPacketToClient(refreshed);
    }

    [HandlesSmsg(Opcode.MSG_SET_RAID_DIFFICULTY)]
    internal void HandleSetRaidDifficulty(WorldPacket packet)
    {
        RaidDifficultySet difficulty = new();
        byte legacyRaidMode = (byte)packet.ReadUInt32();
        difficulty.DifficultyID = (int)RaidDifficulties.ToLegacyId(legacyRaidMode);

        // Legacy selects which id family DifficultyID carries - native picks
        // GetLegacyRaidDifficultyID() when set and GetRaidDifficultyID() otherwise, and
        // HandleSetRaidDifficultyOpcode rejects a request whose flag disagrees with the
        // difficulty's DIFFICULTY_FLAG_LEGACY. The ids written above (3-6) are not legacy-flagged
        // on 3.4.3: the client itself sends them with Legacy 0 for all four raid sizes. Claiming
        // Legacy here filed the answer under the legacy slot, so the picker never showed a
        // selection and fell back to 25-player.
        difficulty.Legacy = (byte)(ModernVersion.IsWotLKClassicOrLater ? 0 : 1);
        packet.ReadInt32(); // always 1
        packet.ReadInt32(); // IsInGroup
        SendPacketToClient(difficulty);

        RefreshGroupDifficulty(dungeon: null, raidLegacyMode: legacyRaidMode);
    }
    [HandlesSmsg(Opcode.SMSG_TITLE_EARNED)]
    internal void HandleTitleEarned(WorldPacket packet)
    {
        if (IsCataLegacy || ModernVersion.IsWotLKClassicOrLater)
            HandleTitleEarnedOrLost(packet);
    }

    /// <summary>
    /// <c>Player::SetTitle</c> on 3.3.5a and 4.3.4: the title's bit, then 1 for earned and 0 for
    /// lost. The 3.4.3 and 4.4.2 clients have a packet for each.
    /// </summary>
    internal void HandleTitleEarnedOrLost(WorldPacket packet)
    {
        uint index = packet.ReadUInt32();
        bool earned = packet.ReadUInt32() != 0;
        TitleEarned title = new(lost: !earned);
        title.Index = index;
        SendPacketToClient(title);
    }

    /// <summary>
    /// 3.3.5a and 4.3.4 send the movie id alone, the u32 the 3.4.3 and 4.4.2 clients read.
    /// </summary>
    [HandlesSmsg(Opcode.SMSG_TRIGGER_MOVIE)]
    internal void HandleTriggerMovie(WorldPacket packet)
    {
        TriggerMovie movie = new();
        movie.MovieID = packet.ReadUInt32();
        SendPacketToClient(movie);
    }
    /// <summary>
    /// The raid frame profiles a 4.3.4 server keeps for the character, sent at login and after
    /// every change of map. The client is given them in its own shape; what they have that it
    /// has no bit for is remembered, to go back with the next save.
    /// </summary>
    [HandlesSmsg(Opcode.SMSG_LOAD_CUF_PROFILES)]
    internal void HandleLoadCUFProfiles(WorldPacket packet)
    {
        List<CufProfile> profiles = [];
        if (!CufProfiles.TryReadLegacy(packet, profiles))
        {
            WorldClientLogMessages.CufProfilesUnreadable(_melLog, _sourceFile, _netDirRecv, (int)packet.GetSize());
            return;
        }

        var legacyOnly = GetSession().GameState.CufOptionsKeptForServer;
        legacyOnly.Clear();
        foreach (CufProfile profile in profiles)
            legacyOnly[profile.Name] = profile.LegacyOnly;

        LoadCUFProfiles cuf = new();
        cuf.Data = CufProfiles.WriteModern(profiles);
        SendPacketToClient(cuf);
    }
}
