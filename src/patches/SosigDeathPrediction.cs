using System;
using BepInEx.Configuration;
using FistVR;
using H3MP.Tracking;
using UnityEngine;

namespace H3MP.Patches
{
    /// <summary>
    /// Client side prediction of sosig damage for players that do not control the sosig.
    ///
    /// Normally H3MP forwards damage on a sosig we don't control to its controller and waits for the result,
    /// so for the shooter the sosig keeps walking/attacking for a full round trip before it dies.
    /// With prediction the damage is still forwarded (the controller stays authoritative), but it is also run
    /// through the game's own damage code locally. If that destroys the head/torso, the sosig dies right away
    /// and H3MP's normal SosigDies message makes it die for everyone else too.
    ///
    /// Notes:
    /// - Link integrity and mustard of non controlled sosigs are kept in sync by H3MP, so the prediction also
    ///   accounts for damage dealt by other players.
    /// - Bleeding only runs on the controller, so bleed outs are never predicted.
    /// - Joint severing and hit decals are not sent from a prediction, the controller's result handles those.
    /// </summary>
    public static class SosigDeathPrediction
    {
        /// <summary>For how long after a predicted hit a received (older) link integrity may not raise ours</summary>
        public const float IntegrityHoldTime = 1.5f;

        internal static ConfigEntry<bool> CfgEnabled;

        // > 0 while predicted damage is being processed
        private static int predicting;

        public static bool Enabled
        {
            get { return CfgEnabled == null || CfgEnabled.Value; }
        }

        public static bool Predicting
        {
            get { return predicting > 0; }
        }

        public static void Bind(ConfigFile config)
        {
            CfgEnabled = config.Bind("Sosigs", "PredictDamage", true,
                "Process hits on sosigs controlled by another player locally too, so a lethal hit kills the sosig immediately " +
                "instead of after a network round trip. The controller stays authoritative for everything else.");
        }

        /// <summary>Called after the damage has been forwarded to the controller</summary>
        public static void Predict(SosigLink link, Damage d, TrackedSosig trackedSosig)
        {
            if (!Enabled || link == null || d == null || trackedSosig == null || trackedSosig.data == null)
            {
                return;
            }

            Sosig sosig = link.S;
            if (sosig == null || trackedSosig.data.trackedID == -1 || link.IsExploded || sosig.BodyState == Sosig.SosigBodyState.Dead)
            {
                return;
            }

            if (trackedSosig.sosigData != null)
            {
                trackedSosig.sosigData.lastPredictedDamageTime = Time.time;
            }

            ++predicting;
            ++SosigLinkDamagePatch.skip;
            ++SosigPatch.sosigRequestHitDecalSkip;
            try
            {
                link.Damage(d);
            }
            catch (Exception e)
            {
                Mod.LogError("Sosig damage prediction failed: " + e);
            }
            finally
            {
                --SosigPatch.sosigRequestHitDecalSkip;
                --SosigLinkDamagePatch.skip;
                --predicting;
            }
        }

        /// <summary>
        /// Integrity received from the controller can be older than our prediction (the controller has not processed
        /// our latest hit yet). Shortly after a predicted hit, keep the lower of the two values.
        /// </summary>
        public static float ReceivedIntegrity(TrackedSosigData data, SosigLink link, float received)
        {
            if (Enabled && data != null && link != null && Time.time - data.lastPredictedDamageTime < IntegrityHoldTime)
            {
                return Mathf.Min(received, link.m_integrity);
            }
            return received;
        }
    }
}