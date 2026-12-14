using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using FistVR;
using HarmonyLib;
using H3MP.Networking;
using H3MP.Scripts;
using UnityEngine;

namespace H3MP.Rotwieners
{
    /// <summary>
    /// Makes the Rotwieners game mode (ZosigGameManager and friends) playable with H3MP.
    ///
    /// Model:
    /// - One "scene master" per Rotwieners scene/instance (lowest H3MP player ID present) runs enemy,
    ///   turret and loot spawning. Everything it spawns is tracked by H3MP and shows up for everyone.
    ///   Enemy spawn zones consider the positions of all players, not just the master's.
    /// - Quest NPCs are spawned locally on every client and are NOT tracked by H3MP, so everyone can talk
    ///   to them without duplicates.
    /// - Zosig flags (quest/world progress) are shared: every change is broadcast, and on joining the
    ///   players merge their flags (highest value wins). Personal inventory flags (num_*) stay personal.
    /// - Nest tendril/core nodules, destroyables and jammers are kept in sync.
    /// </summary>
    public static class RotwienersCompat
    {
        public const string PacketId = "H3MP_RW";

        internal static ConfigEntry<bool> CfgShareProgress;
        internal static ConfigEntry<bool> CfgSaveWhileInMP;
        internal static ConfigEntry<bool> CfgVerbose;

        // Set while applying data received from the network so our own patches don't echo it back
        internal static int applyingRemote;

        private enum Msg : byte
        {
            FlagSet = 0,
            FlagDump = 1,          // bool wantsReply, int count, (string, int)*
            TendrilNoduleDestroyed = 2, // int tendrilIndex
            NestNoduleDestroyed = 3,    // int nestIndex, int spawnPointIndex
        }

        private static bool initialized;

        internal static ManualLogSource Log;

        /// <summary>Called by RotwienersPlugin.Awake</summary>
        public static void Init(Harmony harmony, ConfigFile config, ManualLogSource log, GameObject host)
        {
            if (initialized) return;
            initialized = true;
            Log = log;
            CfgShareProgress = config.Bind("Rotwieners", "ShareQuestProgress", true,
                "Share Rotwieners quest/world progress (flags) between players in the same scene.");
            CfgSaveWhileInMP = config.Bind("Rotwieners", "SaveProgressInMultiplayer", true,
                "If true, your Rotwieners save file is updated while playing with others (it then contains the shared progress). " +
                "Set to false to keep your own save untouched while connected to other players.");
            CfgVerbose = config.Bind("Rotwieners", "VerboseLogging", false, "Log every synced Rotwieners flag/event.");
            H3MP.Patches.SosigDeathPrediction.Bind(config);

            Mod.GenericCustomPacketReceived += OnGenericPacket;
            RotwienersPatches.DoPatching(harmony);
            host.AddComponent<RotwienersSync>();
            RotwienersCompat.Log.LogInfo("Rotwieners support initialized");
        }

        #region State helpers

        /// <summary>Connected to an H3MP session (as host or client)</summary>
        public static bool Connected
        {
            get { return Mod.managerObject != null && (ThreadManager.host || (Client.singleton != null && Client.singleton.gotConnectSync)); }
        }

        /// <summary>In a Rotwieners scene and connected</summary>
        public static bool Active
        {
            get { return Connected && GM.ZMaster != null && !GameManager.sceneLoading; }
        }

        /// <summary>Other players in the same scene and instance</summary>
        public static List<PlayerManager> OthersPresent()
        {
            List<PlayerManager> list = new List<PlayerManager>();
            for (int i = 0; i < GameManager.playersPresent.Count; ++i)
            {
                PlayerManager pm;
                if (GameManager.players.TryGetValue(GameManager.playersPresent[i], out pm) && pm != null)
                {
                    list.Add(pm);
                }
            }
            return list;
        }

        public static bool AnyOthersPresent
        {
            get { return GameManager.playersPresent.Count > 0; }
        }

        /// <summary>
        /// The player responsible for spawning in this scene/instance: lowest ID present (host = 0 wins if present).
        /// When not connected, or alone, we are always master.
        /// </summary>
        public static bool IsMaster
        {
            get
            {
                if (!Connected) return true;
                // While H3MP is still working out who is in the scene, do not spawn anything
                if (GameManager.sceneLoading) return false;
                for (int i = 0; i < GameManager.playersPresent.Count; ++i)
                {
                    if (GameManager.playersPresent[i] < GameManager.ID) return false;
                }
                return true;
            }
        }

        public static bool IsPersonalFlag(string flag)
        {
            if (string.IsNullOrEmpty(flag)) return true;
            return flag.StartsWith("num_") || flag == "flag_Difficulty" || flag == "skip_intro";
        }

        internal static void Verbose(string s)
        {
            if (CfgVerbose != null && CfgVerbose.Value) RotwienersCompat.Log.LogInfo(s);
        }

        #endregion


        #region Sending

        private static Packet NewPacket(Msg type)
        {
            Packet p = new Packet(-1);
            p.Write(PacketId);
            p.Write((byte)type);
            p.Write(GameManager.ID);
            p.Write(GameManager.scene);
            p.Write(GameManager.instance);
            return p;
        }

        private static void Send(Packet p)
        {
            try
            {
                if (ThreadManager.host)
                {
                    ServerSend.SendTCPDataToAll(p);
                }
                else
                {
                    ClientSend.SendTCPData(p);
                }
            }
            catch (Exception e)
            {
                RotwienersCompat.Log.LogError("Send failed: " + e);
            }
            finally
            {
                p.Dispose();
            }
        }

        public static void SendFlagSet(string flag, int value)
        {
            if (!Active || !AnyOthersPresent || !CfgShareProgress.Value || IsPersonalFlag(flag)) return;
            Packet p = NewPacket(Msg.FlagSet);
            p.Write(flag);
            p.Write(value);
            Verbose("Send flag " + flag + "=" + value);
            Send(p);
        }

        public static void SendFlagDump(bool wantsReply)
        {
            if (!Active || !CfgShareProgress.Value) return;
            Dictionary<string, int> flags = RWWorld.GetFlags();
            if (flags == null) return;
            List<KeyValuePair<string, int>> shared = new List<KeyValuePair<string, int>>();
            foreach (KeyValuePair<string, int> kv in flags)
            {
                if (!IsPersonalFlag(kv.Key)) shared.Add(kv);
            }
            Packet p = NewPacket(Msg.FlagDump);
            p.Write(wantsReply);
            p.Write(shared.Count);
            for (int i = 0; i < shared.Count; ++i)
            {
                p.Write(shared[i].Key);
                p.Write(shared[i].Value);
            }
            RotwienersCompat.Log.LogInfo("Sending Rotwieners flag dump (" + shared.Count + " flags), wantsReply=" + wantsReply);
            Send(p);
        }

        public static void SendTendrilNoduleDestroyed(int tendrilIndex)
        {
            if (!Active || !AnyOthersPresent || tendrilIndex < 0) return;
            Packet p = NewPacket(Msg.TendrilNoduleDestroyed);
            p.Write(tendrilIndex);
            Verbose("Send tendril nodule destroyed " + tendrilIndex);
            Send(p);
        }

        public static void SendNestNoduleDestroyed(int nestIndex, int spawnPointIndex)
        {
            if (!Active || !AnyOthersPresent || nestIndex < 0) return;
            Packet p = NewPacket(Msg.NestNoduleDestroyed);
            p.Write(nestIndex);
            p.Write(spawnPointIndex);
            Verbose("Send nest nodule destroyed " + nestIndex + "/" + spawnPointIndex);
            Send(p);
        }

        #endregion

        #region Receiving

        private static void OnGenericPacket(int clientID, string id, Packet packet)
        {
            if (id != PacketId) return;

            Msg type;
            int sender;
            string scene;
            int instance;
            // Raw payload, kept so the host can relay it untouched
            List<KeyValuePair<string, int>> dump = null;
            bool wantsReply = false;
            string flag = null;
            int value = 0, a = 0, b = 0;

            try
            {
                type = (Msg)packet.ReadByte();
                sender = packet.ReadInt();
                scene = packet.ReadString();
                instance = packet.ReadInt();
                switch (type)
                {
                    case Msg.FlagSet:
                        flag = packet.ReadString();
                        value = packet.ReadInt();
                        break;
                    case Msg.FlagDump:
                        wantsReply = packet.ReadBool();
                        int count = packet.ReadInt();
                        dump = new List<KeyValuePair<string, int>>(count);
                        for (int i = 0; i < count; ++i)
                        {
                            string k = packet.ReadString();
                            int v = packet.ReadInt();
                            dump.Add(new KeyValuePair<string, int>(k, v));
                        }
                        break;
                    case Msg.TendrilNoduleDestroyed:
                        a = packet.ReadInt();
                        break;
                    case Msg.NestNoduleDestroyed:
                        a = packet.ReadInt();
                        b = packet.ReadInt();
                        break;
                    default:
                        return;
                }
            }
            catch (Exception e)
            {
                RotwienersCompat.Log.LogError("Malformed " + PacketId + " packet: " + e);
                return;
            }

            // Host relays client messages to everyone else
            if (ThreadManager.host && clientID != 0)
            {
                Packet relay = new Packet(-1);
                relay.Write(PacketId);
                relay.Write((byte)type);
                relay.Write(sender);
                relay.Write(scene);
                relay.Write(instance);
                switch (type)
                {
                    case Msg.FlagSet:
                        relay.Write(flag);
                        relay.Write(value);
                        break;
                    case Msg.FlagDump:
                        relay.Write(wantsReply);
                        relay.Write(dump.Count);
                        for (int i = 0; i < dump.Count; ++i)
                        {
                            relay.Write(dump[i].Key);
                            relay.Write(dump[i].Value);
                        }
                        break;
                    case Msg.TendrilNoduleDestroyed:
                        relay.Write(a);
                        break;
                    case Msg.NestNoduleDestroyed:
                        relay.Write(a);
                        relay.Write(b);
                        break;
                }
                try
                {
                    ServerSend.SendTCPDataToAll(clientID, relay);
                }
                catch (Exception e)
                {
                    RotwienersCompat.Log.LogError("Relay failed: " + e);
                }
                finally
                {
                    relay.Dispose();
                }
            }

            // Only apply if it concerns our current scene/instance
            if (sender == GameManager.ID || !Active || scene != GameManager.scene || instance != GameManager.instance)
            {
                return;
            }

            ++applyingRemote;
            try
            {
                switch (type)
                {
                    case Msg.FlagSet:
                        if (CfgShareProgress.Value)
                        {
                            Verbose("Recv flag " + flag + "=" + value + " from " + sender);
                            RWWorld.ApplyRemoteFlag(flag, value, false);
                            RWWorld.RefreshFromFlags();
                        }
                        break;
                    case Msg.FlagDump:
                        if (CfgShareProgress.Value)
                        {
                            RotwienersCompat.Log.LogInfo("Received Rotwieners flag dump from player " + sender + " (" + dump.Count + " flags)");
                            for (int i = 0; i < dump.Count; ++i)
                            {
                                RWWorld.ApplyRemoteFlag(dump[i].Key, dump[i].Value, true);
                            }
                            RWWorld.RefreshFromFlags();
                            if (wantsReply)
                            {
                                --applyingRemote;
                                try { SendFlagDump(false); }
                                finally { ++applyingRemote; }
                            }
                        }
                        break;
                    case Msg.TendrilNoduleDestroyed:
                        RWWorld.ApplyTendrilNoduleDestroyed(a);
                        break;
                    case Msg.NestNoduleDestroyed:
                        RWWorld.ApplyNestNoduleDestroyed(a, b);
                        break;
                }
            }
            catch (Exception e)
            {
                RotwienersCompat.Log.LogError("Failed to apply " + type + ": " + e);
            }
            finally
            {
                --applyingRemote;
            }
        }

        #endregion
    }
}

namespace H3MP.Rotwieners
{
    /// <summary>
    /// Separate BepInEx plugin living in H3MP.dll, loaded after H3MP. Keeping Rotwieners support in its own
    /// plugin means it has its own config file and can never prevent H3MP itself from loading.
    /// </summary>
    [BepInPlugin(Guid, "H3MP Rotwieners support", "1.0.0")]
    [BepInDependency(Mod.pluginGuid, BepInDependency.DependencyFlags.HardDependency)]
    public class RotwienersPlugin : BaseUnityPlugin
    {
        public const string Guid = "VIP.TommySoucy.H3MP.Rotwieners";

        private void Awake()
        {
            try
            {
                RotwienersCompat.Init(new Harmony(Guid), Config, Logger, gameObject);
            }
            catch (Exception e)
            {
                Logger.LogError("Rotwieners support failed to initialize: " + e);
            }
        }
    }

    /// <summary>Per-frame part: exchanges flags with the other players when we arrive in a Rotwieners scene</summary>
    public class RotwienersSync : MonoBehaviour
    {
        // ZosigGameManager instance whose flags we already exchanged with the others
        private ZosigGameManager syncedFor;
        private float syncDelay;

        private void Update()
        {
            if (!RotwienersCompat.Active)
            {
                syncedFor = null;
                return;
            }

            if (syncedFor != GM.ZMaster)
            {
                // Freshly arrived in a Rotwieners scene. Give H3MP a moment to settle, then exchange flags.
                // Players that arrive after us send us their dump (wantsReply) themselves.
                syncedFor = GM.ZMaster;
                syncDelay = 2f;
                RWWorld.Rebuild();
            }

            if (syncDelay > 0f)
            {
                syncDelay -= Time.deltaTime;
                if (syncDelay <= 0f && RotwienersCompat.AnyOthersPresent)
                {
                    RotwienersCompat.SendFlagDump(true);
                }
            }
        }
    }
}
