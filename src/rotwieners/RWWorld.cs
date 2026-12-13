using System.Collections.Generic;
using FistVR;
using HarmonyLib;
using UnityEngine;

namespace H3MP.Rotwieners
{
    /// <summary>
    /// Access to Rotwieners world state and the functions that apply remote changes to it.
    /// Scene objects are identified by their index in a list sorted by world position, which is the same
    /// on every client because they all load the same scene.
    /// </summary>
    internal static class RWWorld
    {
        private static readonly AccessTools.FieldRef<ZosigFlagManager, Dictionary<string, int>> flagsRef =
            AccessTools.FieldRefAccess<ZosigFlagManager, Dictionary<string, int>>("m_flags");

        private static readonly AccessTools.FieldRef<RotwienerNest, List<RotwienerNest_Nodule>> finalNodulesRef =
            AccessTools.FieldRefAccess<RotwienerNest, List<RotwienerNest_Nodule>>("m_finalNodules");
        private static readonly AccessTools.FieldRef<RotwienerNest, ZosigGameManager> nestMRef =
            AccessTools.FieldRefAccess<RotwienerNest, ZosigGameManager>("M");
        private static readonly AccessTools.FieldRef<RotwienerNest_Tendril, RotwienerNest_Nodule> tendrilNoduleRef =
            AccessTools.FieldRefAccess<RotwienerNest_Tendril, RotwienerNest_Nodule>("n_spawnedNodule");

        private static readonly AccessTools.FieldRef<ZosigDestroyable, bool> destroyableDestroyedRef =
            AccessTools.FieldRefAccess<ZosigDestroyable, bool>("m_isDestroyed");
        private static readonly AccessTools.FieldRef<ZosigJammer, bool> jammerDisabledRef =
            AccessTools.FieldRefAccess<ZosigJammer, bool>("m_isDisabled");

        public static List<RotwienerNest> Nests = new List<RotwienerNest>();
        public static List<RotwienerNest_Tendril> Tendrils = new List<RotwienerNest_Tendril>();
        public static List<ZosigDestroyable> Destroyables = new List<ZosigDestroyable>();
        public static List<ZosigJammer> Jammers = new List<ZosigJammer>();

        /// <summary>Nests whose last core nodule was destroyed because of a network message</summary>
        public static HashSet<RotwienerNest> RemotelyFinishedNests = new HashSet<RotwienerNest>();

        private static int CompareByPosition(Component x, Component y)
        {
            Vector3 a = x.transform.position;
            Vector3 b = y.transform.position;
            int c = a.x.CompareTo(b.x);
            if (c != 0) return c;
            c = a.y.CompareTo(b.y);
            if (c != 0) return c;
            c = a.z.CompareTo(b.z);
            if (c != 0) return c;
            return string.CompareOrdinal(x.name, y.name);
        }

        private static List<T> Collect<T>() where T : Component
        {
            List<T> list = new List<T>(Object.FindObjectsOfType<T>());
            list.Sort((x, y) => CompareByPosition(x, y));
            return list;
        }

        public static void Rebuild()
        {
            Nests = Collect<RotwienerNest>();
            Tendrils = Collect<RotwienerNest_Tendril>();
            Destroyables = Collect<ZosigDestroyable>();
            Jammers = Collect<ZosigJammer>();
            RemotelyFinishedNests.Clear();
            RotwienersCompat.Log.LogInfo("Rotwieners world indexed: " + Nests.Count + " nests, " + Tendrils.Count + " tendrils, " +
                               Destroyables.Count + " destroyables, " + Jammers.Count + " jammers. Master: " + RotwienersCompat.IsMaster);
        }

        public static Dictionary<string, int> GetFlags()
        {
            if (GM.ZMaster == null || GM.ZMaster.FlagM == null) return null;
            return flagsRef(GM.ZMaster.FlagM);
        }

        /// <summary>Set a flag without triggering our own broadcast patches</summary>
        public static void ApplyRemoteFlag(string flag, int value, bool maxBlend)
        {
            Dictionary<string, int> flags = GetFlags();
            if (flags == null || string.IsNullOrEmpty(flag) || RotwienersCompat.IsPersonalFlag(flag)) return;

            int current;
            bool has = flags.TryGetValue(flag, out current);
            if (maxBlend)
            {
                if (value > current || !has && value != 0)
                {
                    flags[flag] = value;
                }
            }
            else if (value == 0)
            {
                if (has) flags.Remove(flag);
            }
            else
            {
                flags[flag] = value;
            }
        }

        /// <summary>Bring flag driven scene objects in line with the current flags (no loot/effect spawns)</summary>
        public static void RefreshFromFlags()
        {
            ZosigFlagManager f = GM.ZMaster != null ? GM.ZMaster.FlagM : null;
            if (f == null) return;

            for (int i = 0; i < Destroyables.Count; ++i)
            {
                ZosigDestroyable d = Destroyables[i];
                if (d == null) continue;
                if (!destroyableDestroyedRef(d) && f.GetFlagValue(d.AssociatedFlag) >= d.AssociatedFlagValue)
                {
                    destroyableDestroyedRef(d) = true;
                    Traverse.Create(d).Method("SetDestroyedVisual", new object[] { true }).GetValue();
                    RotwienersCompat.Verbose("Destroyable " + i + " destroyed by remote flag " + d.AssociatedFlag);
                }
            }

            for (int i = 0; i < Jammers.Count; ++i)
            {
                ZosigJammer j = Jammers[i];
                if (j == null) continue;
                if (!jammerDisabledRef(j) && f.GetFlagValue(j.Flag) > 0)
                {
                    j.Init(GM.ZMaster); // Init disables jamming and destroys boxes when the flag is set
                    RotwienersCompat.Verbose("Jammer " + i + " shut down by remote flag " + j.Flag);
                }
            }

            for (int i = 0; i < Nests.Count; ++i)
            {
                RotwienerNest n = Nests[i];
                if (n == null || n.State == RotwienerNest.NestState.Destroyed) continue;
                if (f.GetFlagValue(n.AssociatedFlag) >= n.AssociatedFlagValue)
                {
                    ForceNestDestroyed(n);
                    RotwienersCompat.Verbose("Nest " + i + " destroyed by remote flag " + n.AssociatedFlag);
                }
            }
        }

        private static void ForceNestDestroyed(RotwienerNest n)
        {
            for (int i = 0; i < n.RootTendrils.Count; ++i)
            {
                if (n.RootTendrils[i] != null && n.RootTendrils[i].State != RotwienerNest_Tendril.TendrilState.Destroyed)
                {
                    DestroyTendrilChain(n.RootTendrils[i]);
                }
            }
            List<RotwienerNest_Nodule> finals = finalNodulesRef(n);
            for (int i = 0; i < finals.Count; ++i)
            {
                if (finals[i] != null) Object.Destroy(finals[i].gameObject);
            }
            finals.Clear();
            if (nestMRef(n) == null) nestMRef(n) = GM.ZMaster;
            Traverse.Create(n).Method("SetState", new object[] { RotwienerNest.NestState.Destroyed, true }).GetValue();
        }

        private static void DestroyTendrilChain(RotwienerNest_Tendril t)
        {
            while (t != null)
            {
                RotwienerNest_Nodule nod = tendrilNoduleRef(t);
                if (nod != null)
                {
                    // isInit = true: no loot or effects, calls back into tendril.NoduleDestroyed
                    nod.SetState(RotwienerNest_Nodule.NoduleState.Destroyed, true);
                }
                if (t.State != RotwienerNest_Tendril.TendrilState.Destroyed)
                {
                    t.SetState(RotwienerNest_Tendril.TendrilState.Destroyed, true);
                }
                t = t.ChildTendril;
            }
        }

        public static void ApplyTendrilNoduleDestroyed(int index)
        {
            if (index < 0 || index >= Tendrils.Count || Tendrils[index] == null) return;
            RotwienerNest_Tendril t = Tendrils[index];
            RotwienerNest_Nodule nod = tendrilNoduleRef(t);
            if (nod != null)
            {
                nod.SetState(RotwienerNest_Nodule.NoduleState.Destroyed, true);
            }
            else if (t.State != RotwienerNest_Tendril.TendrilState.Destroyed)
            {
                t.SetState(RotwienerNest_Tendril.TendrilState.Destroyed, true);
            }
        }

        public static void ApplyNestNoduleDestroyed(int nestIndex, int spawnPointIndex)
        {
            if (nestIndex < 0 || nestIndex >= Nests.Count || Nests[nestIndex] == null) return;
            RotwienerNest n = Nests[nestIndex];
            List<RotwienerNest_Nodule> finals = finalNodulesRef(n);
            RotwienerNest_Nodule target = null;
            if (spawnPointIndex >= 0 && spawnPointIndex < n.NoduleSpawnPoints.Count)
            {
                Vector3 p = n.NoduleSpawnPoints[spawnPointIndex].position;
                float best = 0.5f;
                for (int i = 0; i < finals.Count; ++i)
                {
                    if (finals[i] == null) continue;
                    float d = Vector3.Distance(finals[i].transform.position, p);
                    if (d < best)
                    {
                        best = d;
                        target = finals[i];
                    }
                }
            }
            if (target == null) return;
            if (finals.Count == 1)
            {
                // This removes the last core: the nest will switch to destroyed on its next check.
                // Make that switch skip the destruction spawns, the destroying player already spawned them.
                RemotelyFinishedNests.Add(n);
            }
            target.SetState(RotwienerNest_Nodule.NoduleState.Destroyed, true);
        }

        public static int NestIndex(RotwienerNest n)
        {
            return Nests.IndexOf(n);
        }

        public static int TendrilIndex(RotwienerNest_Tendril t)
        {
            return Tendrils.IndexOf(t);
        }

        public static int NearestSpawnPoint(RotwienerNest n, RotwienerNest_Nodule nod)
        {
            int best = -1;
            float bestDist = float.MaxValue;
            for (int i = 0; i < n.NoduleSpawnPoints.Count; ++i)
            {
                float d = Vector3.Distance(n.NoduleSpawnPoints[i].position, nod.transform.position);
                if (d < bestDist)
                {
                    bestDist = d;
                    best = i;
                }
            }
            return best;
        }
    }
}
