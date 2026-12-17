using System;
using System.Reflection;
using HarmonyLib;

namespace Si_WorkshopBridge
{
    // All targets checked in the 1.0.29 decompile (C:\tmp\silica_decompile_1029). Patches are applied one by one so a
    // missing member is logged instead of failing the whole mod.
    internal static class Patches
    {
        internal static void Apply(HarmonyLib.Harmony harmony)
        {
            // ContentManager.cs:383 - the server sets its match items at start (NetworkGameServer.cs:515) and for hosted
            // scenarios (ScenarioManager.cs:140); SetMatchWorkshopItem(...) inside it clears the list first (ContentManager.cs:327-332).
            Patch(harmony, AccessTools.Method(typeof(ContentManager), nameof(ContentManager.SetHostedMatchWorkshopItems)),
                postfix: nameof(SetHosted_Postfix));

            // ContentManager.cs:1121 - every server level load (GameLevelLoader.cs:158-161). Reads RequireValidation at :1149.
            Patch(harmony, AccessTools.Method(typeof(ContentManager), nameof(ContentManager.LoadContent), new[] { typeof(bool), typeof(bool) }),
                prefix: nameof(LoadContent_Prefix));

            // ContentManager.cs:601 - writes the join list (NetworkLayer.cs:2198).
            Patch(harmony, AccessTools.Method(typeof(ContentManager), nameof(ContentManager.WriteWorkshopIds)),
                prefix: nameof(WriteWorkshopIds_Prefix));

            // ContentManager.cs:580 - client checksum arrives (NetworkLayer.cs:1192-1198). Reads RequireValidation at :585.
            Patch(harmony, AccessTools.Method(typeof(ContentManager), nameof(ContentManager.CompareChecksumAndNotify)),
                prefix: nameof(CompareChecksum_Prefix));

            // NetworkLayer.cs:2191 - sent only when ContentManager.IsModded (NetworkGameServer.cs:1006-1010).
            Patch(harmony, AccessTools.Method(typeof(NetworkLayer), nameof(NetworkLayer.SendWorkshopIDs)),
                postfix: nameof(SendWorkshopIDs_Postfix));

            // GameLevelLoader.cs:41 - server map changes (NetworkGameServer.LoadLevel, NetworkGameServer.cs:446-458).
            Patch(harmony, AccessTools.Method(typeof(GameLevelLoader), nameof(GameLevelLoader.StartLoadLevelCoroutine)),
                prefix: nameof(StartLoadLevel_Prefix));

            if (WorkshopBridgeMod.Cfg.AdvertiseAsVanilla)
            {
                // NetworkGameServer.cs:320-331 - server-list tags; the join path uses ContentManager.IsModded, not the tag.
                Patch(harmony, AccessTools.Method(typeof(NetworkGameServer), nameof(NetworkGameServer.GetServerGameTags)),
                    postfix: nameof(GetServerGameTags_Postfix));
            }
        }

        private static void Patch(HarmonyLib.Harmony harmony, MethodBase target, string prefix = null, string postfix = null)
        {
            string name = prefix ?? postfix;
            if (target == null)
            {
                WorkshopBridgeMod.Err($"patch {name}: target method not found (game changed?)");
                return;
            }
            try
            {
                harmony.Patch(target,
                    prefix: prefix == null ? null : new HarmonyMethod(typeof(Patches), prefix),
                    postfix: postfix == null ? null : new HarmonyMethod(typeof(Patches), postfix));
                WorkshopBridgeMod.Msg($"patched {target.DeclaringType?.Name}.{target.Name} ({name})");
            }
            catch (Exception ex)
            {
                WorkshopBridgeMod.Err($"patch {name} on {target.DeclaringType?.Name}.{target.Name} failed: {ex.Message}");
            }
        }

        private static void SetHosted_Postfix()
        {
            Guard(() => WorkshopBridgeMod.EnsureAnnounced("SetHostedMatchWorkshopItems"));
        }

        private static void LoadContent_Prefix()
        {
            Guard(() =>
            {
                if (!Game.GetIsServer())
                {
                    return;
                }
                WorkshopBridgeMod.ApplyValidationSetting("LoadContent");
                WorkshopBridgeMod.EnsureAnnounced("LoadContent");
            });
        }

        private static void WriteWorkshopIds_Prefix()
        {
            Guard(() =>
            {
                WorkshopBridgeMod.EnsureAnnounced("WriteWorkshopIds");
                WorkshopBridgeMod.OnWriteWorkshopIds();
            });
        }

        private static void CompareChecksum_Prefix(NetworkID remoteID, byte[] cChecksum)
        {
            Guard(() =>
            {
                WorkshopBridgeMod.ApplyValidationSetting("CompareChecksumAndNotify");
                WorkshopBridgeMod.OnClientChecksum(remoteID, cChecksum);
            });
        }

        private static void SendWorkshopIDs_Postfix(NetworkID playerID)
        {
            Guard(() => WorkshopBridgeMod.OnWorkshopIdsSent(playerID));
        }

        private static void StartLoadLevel_Prefix(string scenePath)
        {
            Guard(() =>
            {
                if (Game.GetIsServer() && scenePath != "Baltarus/Scenes/MainMenu/MainMenu")
                {
                    WorkshopBridgeMod.OnServerLevelLoadStart(scenePath);
                }
            });
        }

        private static void GetServerGameTags_Postfix(ref string __result)
        {
            if (__result != null)
            {
                __result = WorkshopBridgeMod.AdvertiseTag(__result);
            }
        }

        private static void Guard(Action a)
        {
            try
            {
                a();
            }
            catch (Exception ex)
            {
                WorkshopBridgeMod.Err(ex.ToString());
            }
        }
    }
}
