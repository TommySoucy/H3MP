using System;
using System.Collections.Generic;
using System.Reflection;
using FistVR;
using HarmonyLib;
using H3MP.Scripts;
using UnityEngine;

namespace H3MP.Rotwieners
{
    public static class RotwienersPatches
    {
        private static readonly Type[] patchClasses = new Type[]
        {
            typeof(FlagChangePatches),
            typeof(FlagSavePatches),
            typeof(SessionTracker),
            typeof(MasterOnlySpawnLoops),
            typeof(OneShotSpawnLoops),
            typeof(LocalNPCSpawns),
            typeof(MarkLocalNPCs),
            typeof(SkipLocalObjects),
            typeof(SpawnZonePatches),
            typeof(TendrilNoduleDestroyedPatch),
            typeof(NestNoduleDestroyedPatch),
            typeof(NestSetStatePatch),
        };

        public static void DoPatching(Harmony harmony)
        {
            for (int i = 0; i < patchClasses.Length; ++i)
            {
                try
                {
                    harmony.CreateClassProcessor(patchClasses[i]).Patch();
                }
                catch (Exception e)
                {
                    // Never let Rotwieners support break the rest of H3MP
                    RotwienersCompat.Log.LogError("Rotwieners patch " + patchClasses[i].Name + " failed: " + e);
                }
            }
        }
    }

    #region Flags: broadcast every change of a shared flag

    [HarmonyPatch]
    internal static class FlagChangePatches
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            Type t = typeof(ZosigFlagManager);
            yield return AccessTools.Method(t, "SetFlag", new Type[] { typeof(string), typeof(bool) });
            yield return AccessTools.Method(t, "SetFlag", new Type[] { typeof(string), typeof(int) });
            yield return AccessTools.Method(t, "AddToFlag");
            yield return AccessTools.Method(t, "SubstractFromFlag");
            yield return AccessTools.Method(t, "SetFlagMaxBlend");
        }

        private static void Postfix(ZosigFlagManager __instance, string flag)
        {
            if (RotwienersCompat.applyingRemote > 0 || GM.ZMaster == null || __instance != GM.ZMaster.FlagM) return;
            try
            {
                RotwienersCompat.SendFlagSet(flag, __instance.GetFlagValue(flag));
            }
            catch (Exception e)
            {
                RotwienersCompat.Log.LogError("Flag broadcast failed: " + e);
            }
        }
    }

    [HarmonyPatch]
    internal static class FlagSavePatches
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(ZosigFlagManager), "Save");
            yield return AccessTools.Method(typeof(ZosigFlagManager), "PlayerDeathSaveToSaveFile");
        }

        private static bool Prefix()
        {
            if (!RotwienersCompat.CfgSaveWhileInMP.Value && SessionTracker.PlayedWithOthers)
            {
                RotwienersCompat.Log.LogInfo("Skipping Rotwieners save: played with other players this session (SaveProgressInMultiplayer = false)");
                return false;
            }
            return true;
        }
    }

    /// <summary>Remembers whether this Rotwieners session had other players in it (for the save option)</summary>
    [HarmonyPatch(typeof(ZosigGameManager), "Update")]
    internal static class SessionTracker
    {
        public static bool PlayedWithOthers;
        private static ZosigGameManager current;

        private static void Postfix(ZosigGameManager __instance)
        {
            if (current != __instance)
            {
                current = __instance;
                PlayedWithOthers = false;
            }
            if (RotwienersCompat.Active && RotwienersCompat.AnyOthersPresent)
            {
                PlayedWithOthers = true;
            }
        }
    }

    #endregion

    #region Spawning: only the scene master spawns enemies, turrets and loot

    [HarmonyPatch]
    internal static class MasterOnlySpawnLoops
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            Type t = typeof(ZosigSpawnManager);
            yield return AccessTools.Method(t, "ZosigSpawnLoop");
            yield return AccessTools.Method(t, "TestEnemySpawnLoop");
        }

        private static bool Prefix()
        {
            return RotwienersCompat.IsMaster;
        }
    }

    /// <summary>
    /// Turrets and loot tables spawn once. When someone else is master, mark them as spawned on our side too
    /// (the master's copies reach us through H3MP), so a later master handover does not spawn everything again.
    /// </summary>
    [HarmonyPatch(typeof(ZosigSpawnManager))]
    internal static class OneShotSpawnLoops
    {
        private static readonly AccessTools.FieldRef<ZosigSpawnManager, List<ZosigTurretSpawn>> turrets =
            AccessTools.FieldRefAccess<ZosigSpawnManager, List<ZosigTurretSpawn>>("m_zosigTurrets");
        private static readonly AccessTools.FieldRef<ZosigSpawnManager, int> turretIndex =
            AccessTools.FieldRefAccess<ZosigSpawnManager, int>("m_zosigTurretSpawnIndex");
        private static readonly AccessTools.FieldRef<ZosigTurretSpawn, bool> turretSpawned =
            AccessTools.FieldRefAccess<ZosigTurretSpawn, bool>("m_hasSpawned");

        private static readonly AccessTools.FieldRef<ZosigSpawnManager, List<ZosigSpawnFromTable>> tables =
            AccessTools.FieldRefAccess<ZosigSpawnManager, List<ZosigSpawnFromTable>>("m_spawnsFromTable");
        private static readonly AccessTools.FieldRef<ZosigSpawnManager, int> tableIndex =
            AccessTools.FieldRefAccess<ZosigSpawnManager, int>("m_spawnFromTableCheckIndex");
        private static readonly AccessTools.FieldRef<ZosigSpawnFromTable, bool> tableSpawned =
            AccessTools.FieldRefAccess<ZosigSpawnFromTable, bool>("m_hasSpawned");

        [HarmonyPatch("TurretSpawnLoop")]
        [HarmonyPrefix]
        private static bool TurretPrefix(ZosigSpawnManager __instance)
        {
            if (RotwienersCompat.IsMaster) return true;
            List<ZosigTurretSpawn> list = turrets(__instance);
            if (list.Count == 0) return false;
            int i = turretIndex(__instance) + 1;
            if (i >= list.Count) i = 0;
            turretIndex(__instance) = i;
            if (list[i] != null) turretSpawned(list[i]) = true;
            return false;
        }

        [HarmonyPatch("SpawnFromTableLoop")]
        [HarmonyPrefix]
        private static bool TablePrefix(ZosigSpawnManager __instance)
        {
            if (RotwienersCompat.IsMaster) return true;
            List<ZosigSpawnFromTable> list = tables(__instance);
            if (list.Count == 0) return false;
            int i = tableIndex(__instance) + 1;
            if (i >= list.Count) i = 0;
            tableIndex(__instance) = i;
            ZosigSpawnFromTable s = list[i];
            if (s != null && !tableSpawned(s) && WouldSpawn(s))
            {
                tableSpawned(s) = true;
            }
            return false;
        }

        // Same conditions as ZosigSpawnFromTable.SpawnKernel
        private static bool WouldSpawn(ZosigSpawnFromTable s)
        {
            ZosigFlagManager f = s.F != null ? s.F : (GM.ZMaster != null ? GM.ZMaster.FlagM : null);
            if (f == null) return false;
            if (s.HasBlockingFlag && f.GetFlagValue(s.BlockingFlag) > 0) return false;
            if (s.NeedsFlag && s.FlagNeedsEquality && f.GetFlagValue(s.FlagNeeded) != s.FlagNeededValue) return false;
            if (s.NeedsFlag && !s.FlagNeedsEquality && f.GetFlagValue(s.FlagNeeded) < s.FlagNeededValue) return false;
            return true;
        }
    }

    /// <summary>Marks objects that must never be tracked by H3MP (they exist separately on every client)</summary>
    public class RotwienersLocalObject : MonoBehaviour
    {
    }

    /// <summary>
    /// Quest NPCs: every client spawns its own, untracked by H3MP, so dialogue works for everybody
    /// and the NPC is not duplicated.
    /// </summary>
    [HarmonyPatch]
    internal static class LocalNPCSpawns
    {
        // > 0 while an NPC spawn method runs
        internal static int depth;

        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(ZosigSpawnManager), "NPCSpawnLoop");
            yield return AccessTools.Method(typeof(ZosigSpawnManager), "SpawnNPCToPoint");
        }

        private static void Prefix(out bool __state)
        {
            ++depth;
            __state = RotwienersCompat.Connected;
            if (__state) ++Mod.skipAllInstantiates;
        }

        private static Exception Finalizer(Exception __exception, bool __state)
        {
            --depth;
            if (__state) --Mod.skipAllInstantiates;
            return __exception;
        }
    }

    [HarmonyPatch(typeof(ZosigSpawnManager), "SpawnEnemySosig")]
    internal static class MarkLocalNPCs
    {
        private static void Postfix(Sosig __result)
        {
            if (LocalNPCSpawns.depth > 0 && __result != null && __result.GetComponent<RotwienersLocalObject>() == null)
            {
                __result.gameObject.AddComponent<RotwienersLocalObject>();
            }
        }
    }

    /// <summary>
    /// H3MP tracks everything it finds in the scene when a player arrives or starts hosting.
    /// Keep local NPCs (and the weapons they hold) out of that.
    /// </summary>
    [HarmonyPatch(typeof(GameManager), "SyncTrackedObjects", new Type[] { typeof(Transform), typeof(bool), typeof(H3MP.Tracking.TrackedObjectData) })]
    internal static class SkipLocalObjects
    {
        private static bool Prefix(Transform root)
        {
            return root == null || !IsLocal(root);
        }

        private static bool IsMarked(Sosig s)
        {
            return s != null && s.GetComponent<RotwienersLocalObject>() != null;
        }

        internal static bool IsLocal(Transform root)
        {
            if (root.GetComponent<RotwienersLocalObject>() != null) return true;
            SosigWeapon w = root.GetComponent<SosigWeapon>();
            if (w == null)
            {
                SosigWeaponPlayerInterface pi = root.GetComponent<SosigWeaponPlayerInterface>();
                if (pi != null) w = pi.W;
            }
            return w != null && (IsMarked(w.SosigHoldingThis) || IsMarked(w.SosigWithInventory));
        }
    }

    /// <summary>Enemy spawn zones that take every player in the scene into account (master only)</summary>
    [HarmonyPatch(typeof(ZosigEnemySpawnZone))]
    internal static class SpawnZonePatches
    {
        private static readonly AccessTools.FieldRef<ZosigEnemySpawnZone, float> timeUntilCheck =
            AccessTools.FieldRefAccess<ZosigEnemySpawnZone, float>("m_timeUntilSpawnCheck");
        private static readonly AccessTools.FieldRef<ZosigEnemySpawnZone, List<Sosig>> spawned =
            AccessTools.FieldRefAccess<ZosigEnemySpawnZone, List<Sosig>>("m_spawnedSosigs");
        private static readonly AccessTools.FieldRef<ZosigEnemySpawnZone, int> spawnedSoFar =
            AccessTools.FieldRefAccess<ZosigEnemySpawnZone, int>("m_spawnedSofar");
        private static readonly AccessTools.FieldRef<ZosigEnemySpawnZone, bool> wasIn =
            AccessTools.FieldRefAccess<ZosigEnemySpawnZone, bool>("m_wasIn");
        private static readonly MethodInfo spawnEnemy = AccessTools.Method(typeof(ZosigEnemySpawnZone), "SpawnEnemy");
        private static readonly MethodInfo despawnSosig = AccessTools.Method(typeof(ZosigEnemySpawnZone), "DespawnSosig");

        private struct Viewer
        {
            public Vector3 pos;
            public Vector3 fwd;
        }

        private static List<Viewer> GetViewers()
        {
            List<Viewer> list = new List<Viewer>();
            if (GM.CurrentPlayerBody != null && GM.CurrentPlayerBody.Head != null)
            {
                list.Add(new Viewer { pos = GM.CurrentPlayerBody.Head.position, fwd = GM.CurrentPlayerBody.Head.forward });
            }
            List<PlayerManager> others = RotwienersCompat.OthersPresent();
            for (int i = 0; i < others.Count; ++i)
            {
                if (others[i].head != null && others[i].health > 0)
                {
                    list.Add(new Viewer { pos = others[i].head.position, fwd = others[i].head.forward });
                }
            }
            return list;
        }

        private static void RemoveNulls(List<Sosig> list)
        {
            for (int i = list.Count - 1; i >= 0; --i)
            {
                if (list[i] == null) list.RemoveAt(i);
            }
        }

        [HarmonyPatch("Tick")]
        [HarmonyPrefix]
        private static void TickPrefix(ZosigEnemySpawnZone __instance)
        {
            // Sosigs can be destroyed by H3MP (control handover), don't let the patrol logic hit a dead reference
            RemoveNulls(spawned(__instance));
        }

        [HarmonyPatch("CheckIfDeadSosigWasMine")]
        [HarmonyPrefix]
        private static void DeadPrefix(ZosigEnemySpawnZone __instance)
        {
            RemoveNulls(spawned(__instance));
        }

        [HarmonyPatch("Check")]
        [HarmonyPrefix]
        private static bool CheckPrefix(ZosigEnemySpawnZone __instance)
        {
            if (!RotwienersCompat.Active || !RotwienersCompat.AnyOthersPresent) return true; // vanilla when alone
            try
            {
                MultiCheck(__instance);
            }
            catch (Exception e)
            {
                RotwienersCompat.Log.LogError("Spawn zone check failed: " + e);
            }
            return false;
        }

        private static void MultiCheck(ZosigEnemySpawnZone z)
        {
            List<Sosig> list = spawned(z);
            RemoveNulls(list);
            List<Viewer> viewers = GetViewers();
            if (viewers.Count == 0) return;

            MultiDespawn(z, list, viewers);

            List<Viewer> inside = new List<Viewer>();
            for (int i = 0; i < viewers.Count; ++i)
            {
                if (z.IsPlayerInAnyVolumes(viewers[i].pos)) inside.Add(viewers[i]);
            }

            bool entryTrigger = false;
            if (inside.Count > 0)
            {
                if (!wasIn(z))
                {
                    wasIn(z) = true;
                    if (z.DoesSpawnOnEntry) entryTrigger = true;
                }
            }
            else
            {
                wasIn(z) = false;
            }

            if (timeUntilCheck(z) > 0f && !entryTrigger) return;
            timeUntilCheck(z) = UnityEngine.Random.Range(z.RefireTickRangeAfterSpawnFailure.x, z.RefireTickRangeAfterSpawnFailure.y);

            ZosigFlagManager f = GM.ZMaster.FlagM;
            if ((z.RequiresFlagToSpawn && f.GetFlagValue(z.RequiredFlag) != z.RequiredFlagValue)
                || (z.HasBlockingFlag && f.GetFlagValue(z.BlockingFlag) > z.BlockingFlagThreshold)
                || list.Count >= z.MaxCanBeAlive
                || (z.UsesMaxTotalSpawnedCount && spawnedSoFar(z) >= z.MaxToSpawnEver))
            {
                return;
            }
            if (inside.Count == 0 || z.SpawnGroups == null || z.SpawnGroups.Count == 0) return;

            ZosigEnemySpawnZone.ZosigSpawnGroup group = z.SpawnGroups[UnityEngine.Random.Range(0, z.SpawnGroups.Count)];
            int num = UnityEngine.Random.Range(group.MinSpawnedInGroup, group.MaxSpawnedInGroup + 1);
            List<Transform> points = new List<Transform>(z.IsPatrolZone ? z.PatrolSpawnPoints : z.SpawnPoints);
            if (points.Count > 0) points.Shuffle();

            bool spawnedAny = false;
            for (int k = 0; k < num && points.Count > 0; ++k)
            {
                int index = -1;
                for (int p = points.Count - 1; p >= 0; --p)
                {
                    if (IsUsefulPoint(z, points[p].position, inside, viewers))
                    {
                        index = p;
                        break;
                    }
                }
                if (index < 0) break;
                Transform point = points[index];
                points.RemoveAt(index);
                spawnEnemy.Invoke(z, new object[] { group.GetTemplate(), point, group.IFF });
                spawnedAny = true;
                spawnedSoFar(z)++;
            }

            if (spawnedAny)
            {
                timeUntilCheck(z) = UnityEngine.Random.Range(z.RefireTickRangeAfterSpawnSuccess.x, z.RefireTickRangeAfterSpawnSuccess.y);
            }
        }

        /// <summary>
        /// A point is useful if it is in spawn range of at least one player inside the zone,
        /// not too close to any player, and (unless allowed) not in view of any player near enough to see it.
        /// </summary>
        private static bool IsUsefulPoint(ZosigEnemySpawnZone z, Vector3 p, List<Viewer> inside, List<Viewer> all)
        {
            bool inRangeOfSomeone = false;
            for (int i = 0; i < inside.Count; ++i)
            {
                float d = Vector3.Distance(p, inside[i].pos);
                if (d >= z.SpawnRange.x && d <= z.SpawnRange.y)
                {
                    inRangeOfSomeone = true;
                    break;
                }
            }
            if (!inRangeOfSomeone) return false;

            for (int i = 0; i < all.Count; ++i)
            {
                float d = Vector3.Distance(p, all[i].pos);
                if (d < z.SpawnRange.x) return false;
                if (!z.CanSpawnInView && d <= z.SpawnRange.y && Vector3.Angle(p - all[i].pos, all[i].fwd) < 60f) return false;
            }
            return true;
        }

        private static void MultiDespawn(ZosigEnemySpawnZone z, List<Sosig> list, List<Viewer> viewers)
        {
            if (list.Count < 1) return;
            for (int v = 0; v < viewers.Count; ++v)
            {
                float num = 0f;
                for (int i = 0; i < z.VolumesToCheck.Count; ++i)
                {
                    Transform vol = z.VolumesToCheck[i];
                    Vector3 closest = new Bounds(vol.position, vol.localScale).ClosestPoint(viewers[v].pos);
                    num = Mathf.Max(num, Vector3.Distance(closest, viewers[v].pos));
                }
                if (num < z.DespawnRange) return; // someone is still close enough, keep everything
            }
            for (int s = list.Count - 1; s >= 0; --s)
            {
                bool seen = false;
                for (int v = 0; v < viewers.Count; ++v)
                {
                    if (Vector3.Angle(list[s].transform.position - viewers[v].pos, viewers[v].fwd) <= 90f)
                    {
                        seen = true;
                        break;
                    }
                }
                if (!seen)
                {
                    despawnSosig.Invoke(z, new object[] { list[s] });
                    list.RemoveAt(s);
                }
            }
        }
    }

    #endregion

    #region Nests

    [HarmonyPatch(typeof(RotwienerNest_Tendril), "NoduleDestroyed")]
    internal static class TendrilNoduleDestroyedPatch
    {
        private static void Postfix(RotwienerNest_Tendril __instance)
        {
            if (RotwienersCompat.applyingRemote > 0) return;
            RotwienersCompat.SendTendrilNoduleDestroyed(RWWorld.TendrilIndex(__instance));
        }
    }

    [HarmonyPatch(typeof(RotwienerNest), "NoduleDestroyed")]
    internal static class NestNoduleDestroyedPatch
    {
        private static void Prefix(RotwienerNest __instance, RotwienerNest_Nodule n)
        {
            if (RotwienersCompat.applyingRemote > 0 || n == null) return;
            RotwienersCompat.SendNestNoduleDestroyed(RWWorld.NestIndex(__instance), RWWorld.NearestSpawnPoint(__instance, n));
        }
    }

    [HarmonyPatch(typeof(RotwienerNest), "SetState")]
    internal static class NestSetStatePatch
    {
        private static void Prefix(RotwienerNest __instance, RotwienerNest.NestState s, ref bool isInit)
        {
            if (s == RotwienerNest.NestState.Destroyed && !isInit && RWWorld.RemotelyFinishedNests.Remove(__instance))
            {
                // Another player destroyed the last core, they already spawned the rewards (tracked by H3MP)
                isInit = true;
            }
        }
    }

    #endregion
}
