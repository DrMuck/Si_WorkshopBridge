/*
 Si_WorkshopBridge 0.1.0 - lets a Silica DEDICATED server announce official mod content (a local folder) as the Steam
 Workshop item it was published as, so vanilla clients download it themselves on join (no Mods\Client copy, no
 'content validate' on the client). Server-only MelonLoader mod (Mono). Built against Silica 1.0.29 (public branch).

 Why it works (1.0.29 decompile, C:\tmp\silica_decompile_1029):
  - A dedicated server has no Workshop environment (Content\SteamWorkshopEnvironment.cs:5-8 returns null), so its
    match list ContentManager._matchWorkshopPackages stays empty and WriteWorkshopIds (ContentManager.cs:601-615)
    announces nothing. AddMatchWorkshopItem (ContentManager.cs:526-533) only takes packages with Source == Workshop.
  - This mod builds such a package from a local folder (same field values ContentPackage.CreateWorkshopAsync sets,
    Content\ContentPackage.cs:85-146: Key = "steam.<id>", Mod = new ContentDirectory(folder, id)) and adds it to the
    match list. The server then: reports itself modded and sends the list on every join (NetworkGameServer.cs:1006-1010),
    loads the folder on every level load without -mods and without 'content validate' (CanLoadContent via
    HasMatchWorkshopItems ContentManager.cs:146; match packages ContentManager.cs:1141-1148, not gated by IsEnabled /
    RequireValidation), and validates the client's checksum (ContentManager.cs:580-599).
  - The client (EnsureServerWorkshopItemsAsync, ContentManager.cs:661-765) subscribes + downloads the item, sends
    SHA256(key + CRC of its copy) and sets QueueClientLoad, so its next level load loads the item.

 Not solvable server-side: a client connected across a server map change loses the content (GameLevelLoader.cs:142,158;
 QueueClientLoad is only set while joining, ContentManager.cs:619/657). This mod only tells those players to rejoin.

 Config: UserData\cfg\Si_WorkshopBridge\workshopbridge.json (written with defaults when missing). Restart after a change.
*/

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Content;
using HarmonyLib;
using MelonLoader;
using MelonLoader.Utils;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Silica.Utilities.DirectoryUtilities;
using UnityEngine;

[assembly: MelonInfo(typeof(Si_WorkshopBridge.WorkshopBridgeMod), "Si_WorkshopBridge", Si_WorkshopBridge.WorkshopBridgeMod.Version, "DrMuck")]
[assembly: MelonGame("Bohemia Interactive", "Silica")]
[assembly: MelonPlatformDomain(MelonPlatformDomainAttribute.CompatibleDomains.MONO)]

namespace Si_WorkshopBridge
{
    public sealed class BridgeItem
    {
        [JsonProperty("enabled")] public bool Enabled = true;

        [JsonProperty("workshopId")] public ulong WorkshopId = 3850574225UL;

        [JsonProperty("dependencyName")] public string DependencyName = "drmuck.doomer";

        [JsonProperty("localFolder")] public string LocalFolder = "";

        [JsonProperty("timeUpdated")] public uint TimeUpdated = 0;

        [JsonProperty("acfPath")] public string AcfPath = "";
    }

    public sealed class BridgeConfig
    {
        [JsonProperty("_comment")]
        public string Comment = "Si_WorkshopBridge. items: one entry per Workshop item to announce. localFolder = the server's copy of the item " +
            "(absolute, or relative to the server folder); it must be a byte-identical copy of the Workshop download (all files, incl. " +
            "workshopinfo.kson and thumb.jpg) or the client checksum will not match. Empty localFolder = search Mods\\Server, Mods\\Client and " +
            "UserData\\WorkshopBridge for a folder whose info.json has this dependencyName. workshopId = the Steam Workshop item id. " +
            "timeUpdated = Steam's time_updated of the CURRENT Workshop revision (unix seconds); it must be exact: lower -> clients get " +
            "'host outdated', higher -> clients cannot match it. 0 = read it from acfPath (a Steam appworkshop_1494420.acf), or, when acfPath is " +
            "empty and localFolder lies in ...\\steamapps\\workshop\\content\\1494420\\<id>, from the acf next to it. " +
            "setRequireValidationFalse: set ContentManager.RequireValidation = false (what 'content validate' toggles) so the server skips the " +
            "client checksum compare; the mod logs MATCH/MISMATCH per joining player either way. advertiseAsVanilla: report 'v' instead of " +
            "'m,<size>' in the server-list tags so the server shows without the 'modded' filter (joining still downloads the item). " +
            "staleClientNotice: after a server map change, tell the players who were connected across it to rejoin (the game drops mod content " +
            "on a map change and only reloads it on join). {names} is replaced by their names. Restart the server after a change.";

        [JsonProperty("items")] public List<BridgeItem> Items = new List<BridgeItem> { new BridgeItem() };

        [JsonProperty("setRequireValidationFalse")] public bool SetRequireValidationFalse = true;

        [JsonProperty("advertiseAsVanilla")] public bool AdvertiseAsVanilla = false;

        [JsonProperty("staleClientNotice")] public bool StaleClientNotice = true;

        [JsonProperty("staleClientNoticeText")]
        public string StaleClientNoticeText = "Map changed: {names} - please rejoin the server to see the Doomer (the game unloads mod content on a map change).";

        [JsonProperty("staleClientNoticeDelaySeconds")] public float StaleClientNoticeDelaySeconds = 45f;

        [JsonProperty("checksumTimeoutSeconds")] public float ChecksumTimeoutSeconds = 120f;

        [JsonProperty("verbose")] public bool Verbose = true;
    }

    public sealed class WorkshopBridgeMod : MelonMod
    {
        public const string Version = "0.1.0";

        internal static WorkshopBridgeMod Instance;
        internal static BridgeConfig Cfg = new BridgeConfig();

        // Packages built once at startup; the same instances are re-added (the game's Contains check is by reference).
        internal static readonly List<ContentPackage> Packages = new List<ContentPackage>();

        private static MethodInfo _addMatchWorkshopItem;

        // remoteID -> realtime when the Workshop list was sent (waiting for the client's checksum)
        private static readonly Dictionary<string, float> _pendingChecksum = new Dictionary<string, float>();
        // players connected across a server level load (their client dropped the mod content)
        private static readonly Dictionary<string, string> _stale = new Dictionary<string, string>();
        private static float _staleNoticeAt = -1f;
        private static float _nextHousekeeping;
        private static bool _validationLogged;

        // per-folder CRC cache, keyed by folder; invalidated when the folder's file signature changes
        private static readonly Dictionary<string, (string sig, byte[] crc)> _crcCache = new Dictionary<string, (string, byte[])>(StringComparer.OrdinalIgnoreCase);

        public override void OnInitializeMelon()
        {
            Instance = this;
            Cfg = LoadConfig();
            Msg($"Si_WorkshopBridge {Version}: setRequireValidationFalse={Cfg.SetRequireValidationFalse}, advertiseAsVanilla={Cfg.AdvertiseAsVanilla}, " +
                $"staleClientNotice={Cfg.StaleClientNotice}, items={Cfg.Items.Count}");

            _addMatchWorkshopItem = AccessTools.Method(typeof(ContentManager), "AddMatchWorkshopItem", new[] { typeof(ContentPackage) });
            if (_addMatchWorkshopItem == null)
            {
                Err("ContentManager.AddMatchWorkshopItem(ContentPackage) not found: game changed, nothing will be announced");
                return;
            }

            foreach (BridgeItem item in Cfg.Items)
            {
                if (!item.Enabled)
                {
                    Msg($"item {item.WorkshopId} ({item.DependencyName}): disabled in config");
                    continue;
                }
                try
                {
                    ContentPackage package = BuildPackage(item);
                    if (package != null)
                    {
                        Packages.Add(package);
                    }
                }
                catch (Exception ex)
                {
                    Err($"item {item.WorkshopId} ({item.DependencyName}): {ex}");
                }
            }

            if (Packages.Count == 0)
            {
                Warn("no usable item: the mod patches nothing");
                return;
            }

            Patches.Apply(HarmonyInstance);
        }

        public override void OnUpdate()
        {
            float now = Time.realtimeSinceStartup;
            if (now < _nextHousekeeping)
            {
                return;
            }
            _nextHousekeeping = now + 2f;

            if (_pendingChecksum.Count > 0)
            {
                foreach (KeyValuePair<string, float> kv in _pendingChecksum.ToList())
                {
                    if (now - kv.Value > Cfg.ChecksumTimeoutSeconds)
                    {
                        _pendingChecksum.Remove(kv.Key);
                        Warn($"join {kv.Key}: no checksum {Cfg.ChecksumTimeoutSeconds:0} s after the Workshop list was sent. The client failed before validation " +
                             "(download failed / item not visible to it / 'host outdated' / no bundles for its platform / it cancelled) and saw a popup; see its Player.log");
                    }
                }
            }

            if (_staleNoticeAt > 0f && now >= _staleNoticeAt)
            {
                _staleNoticeAt = -1f;
                SendStaleNotice();
            }
        }

        // ---------------------------------------------------------------- package

        private static ContentPackage BuildPackage(BridgeItem item)
        {
            string tag = $"item {item.WorkshopId} ({item.DependencyName})";
            if (item.WorkshopId == 0)
            {
                Err($"{tag}: workshopId is 0, skipped");
                return null;
            }

            string folder = ResolveFolder(item);
            if (folder == null)
            {
                Err($"{tag}: no folder found (localFolder='{item.LocalFolder}'), skipped");
                return null;
            }

            string infoPath = Path.Combine(folder, "info.json");
            if (!File.Exists(infoPath))
            {
                Err($"{tag}: '{infoPath}' missing, skipped (the client would treat it as no mod part)");
                return null;
            }
            JObject info = JObject.Parse(File.ReadAllText(infoPath));
            string depName = (string)info["DependencyName"];
            string scope = (string)info["Scope"] ?? "Game";
            if (!string.IsNullOrEmpty(item.DependencyName) && !string.Equals(depName, item.DependencyName, StringComparison.Ordinal))
            {
                Warn($"{tag}: info.json DependencyName is '{depName}', config says '{item.DependencyName}' (using the folder as is)");
            }
            if (string.Equals(scope, "Client", StringComparison.OrdinalIgnoreCase))
            {
                Err($"{tag}: Scope 'Client' - client mods are never match items (ContentManager.AddMatchWorkshopItem), skipped");
                return null;
            }
            string bundles = Path.Combine(folder, "bundles");
            if (Directory.Exists(bundles))
            {
                string platform = Path.Combine(bundles, "StandaloneWindows64");
                if (!Directory.Exists(platform) || Directory.GetFiles(platform).Length == 0)
                {
                    Warn($"{tag}: bundles\\ has no StandaloneWindows64 files - Windows clients would fail with 'WorkshopJoinPlatform'");
                }
            }

            uint timeUpdated = ResolveTimeUpdated(item, folder, out string timeSource);
            if (timeUpdated == 0)
            {
                Err($"{tag}: timeUpdated unknown ({timeSource}); set 'timeUpdated' (Steam time_updated of the current revision) or 'acfPath'. Skipped");
                return null;
            }

            var id = new WorkshopItemId(WorkshopItemId.PROVIDER_STEAM, item.WorkshopId);
            ContentPackage package = (ContentPackage)AccessTools.Constructor(typeof(ContentPackage), Type.EmptyTypes).Invoke(null);
            SetPrivate(package, "Source", EContentSource.Workshop);
            SetPrivate(package, "Key", id.ToKey());
            SetPrivate(package, "Type", EWorkshopContentType.Mod);
            SetPrivate(package, "Folder", folder);
            SetPrivate(package, "WorkshopId", id);
            SetPrivate(package, "TimeUpdated", timeUpdated);
            SetPrivate(package, "Mod", new ContentDirectory(folder, item.WorkshopId));
            package.DisplayName = string.IsNullOrEmpty(package.Mod.Info.DisplayName) ? id.ToKey() : package.Mod.Info.DisplayName;
            package.Description = string.Empty;

            string[] files = Directory.GetFiles(folder, "*.*", SearchOption.AllDirectories);
            long bytes = files.Sum(f => new FileInfo(f).Length);
            byte[] own = ComputeChecksum(new[] { package });
            Msg($"{tag}: ready. key='{package.Key}' provider='{id.Provider}' id={id.Value} type={package.Type} timeUpdated={timeUpdated} " +
                $"({DateTimeOffset.FromUnixTimeSeconds(timeUpdated).UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC, from {timeSource}) folder='{folder}' " +
                $"dependencyName='{package.Mod.Info.DependencyName}' files={files.Length} bytes={bytes} checksum(this item alone)={Hex(own)}");
            return package;
        }

        private static void SetPrivate(object target, string property, object value)
        {
            PropertyInfo p = AccessTools.Property(target.GetType(), property);
            MethodInfo setter = p?.GetSetMethod(true);
            if (setter == null)
            {
                throw new MissingMemberException(target.GetType().Name, property + " setter");
            }
            setter.Invoke(target, new[] { value });
        }

        private static string ResolveFolder(BridgeItem item)
        {
            if (!string.IsNullOrWhiteSpace(item.LocalFolder))
            {
                string path = Path.IsPathRooted(item.LocalFolder) ? item.LocalFolder : Path.Combine(MelonEnvironment.GameRootDirectory, item.LocalFolder);
                path = Path.GetFullPath(path);
                return Directory.Exists(path) ? path : null;
            }
            if (string.IsNullOrEmpty(item.DependencyName))
            {
                return null;
            }
            string[] roots =
            {
                // = ContentManager.LocalServerDirectory / LocalClientDirectory (ContentManager.cs:36-42), built here so the
                // mod does not run ContentManager's static initializer from OnInitializeMelon
                Path.Combine(MelonEnvironment.GameRootDirectory, "Mods", "Server"),
                Path.Combine(MelonEnvironment.GameRootDirectory, "Mods", "Client"),
                Path.Combine(MelonEnvironment.UserDataDirectory, "WorkshopBridge"),
            };
            foreach (string root in roots)
            {
                if (!Directory.Exists(root))
                {
                    continue;
                }
                foreach (string dir in Directory.GetDirectories(root))
                {
                    string infoPath = Path.Combine(dir, "info.json");
                    if (!File.Exists(infoPath))
                    {
                        continue;
                    }
                    try
                    {
                        if (string.Equals((string)JObject.Parse(File.ReadAllText(infoPath))["DependencyName"], item.DependencyName, StringComparison.Ordinal))
                        {
                            Msg($"item {item.WorkshopId}: found '{item.DependencyName}' in '{dir}'");
                            return Path.GetFullPath(dir);
                        }
                    }
                    catch (Exception ex)
                    {
                        Warn($"'{infoPath}' unreadable: {ex.Message}");
                    }
                }
            }
            return null;
        }

        private static uint ResolveTimeUpdated(BridgeItem item, string folder, out string source)
        {
            if (item.TimeUpdated != 0)
            {
                source = "config timeUpdated";
                return item.TimeUpdated;
            }
            string acf = item.AcfPath;
            if (string.IsNullOrWhiteSpace(acf))
            {
                // <steamapps>\workshop\content\<appid>\<id>  ->  <steamapps>\workshop\appworkshop_<appid>.acf
                DirectoryInfo appDir = Directory.GetParent(folder);
                DirectoryInfo contentDir = appDir?.Parent;
                if (appDir != null && contentDir != null && string.Equals(contentDir.Name, "content", StringComparison.OrdinalIgnoreCase) && contentDir.Parent != null)
                {
                    acf = Path.Combine(contentDir.Parent.FullName, "appworkshop_" + appDir.Name + ".acf");
                }
            }
            if (string.IsNullOrWhiteSpace(acf) || !File.Exists(acf))
            {
                source = string.IsNullOrWhiteSpace(acf) ? "no timeUpdated, no acfPath" : $"acf '{acf}' not found";
                return 0;
            }
            string text = File.ReadAllText(acf);
            uint installed = ReadAcfTime(text, "WorkshopItemsInstalled", item.WorkshopId, "timeupdated");
            uint latest = ReadAcfTime(text, "WorkshopItemDetails", item.WorkshopId, "latest_timeupdated");
            if (latest != 0 && installed != 0 && latest > installed)
            {
                Warn($"item {item.WorkshopId}: acf says Steam has a NEWER revision ({latest}) than the installed copy ({installed}); clients will get " +
                     "'host outdated' until that copy is updated and copied to the server");
            }
            source = installed != 0 ? $"acf '{acf}'" : $"item not in '{acf}'";
            return installed;
        }

        private static uint ReadAcfTime(string acfText, string section, ulong id, string key)
        {
            int s = acfText.IndexOf("\"" + section + "\"", StringComparison.Ordinal);
            if (s < 0)
            {
                return 0;
            }
            Match m = Regex.Match(acfText.Substring(s), "\"" + id + "\"\\s*\\{[^}]*?\"" + key + "\"\\s*\"(\\d+)\"");
            return m.Success && uint.TryParse(m.Groups[1].Value, out uint v) ? v : 0;
        }

        // ---------------------------------------------------------------- announce

        internal static void EnsureAnnounced(string where)
        {
            if (_addMatchWorkshopItem == null)
            {
                return;
            }
            foreach (ContentPackage package in Packages)
            {
                if (ContentManager.MatchWorkshopPackages.Contains(package))
                {
                    continue;
                }
                _addMatchWorkshopItem.Invoke(null, new object[] { package });
                bool ok = ContentManager.MatchWorkshopPackages.Contains(package);
                if (ok)
                {
                    Msg($"announce [{where}]: added '{package.Key}' ({package.Mod.Info.DependencyName}) to the match items; match items now: {DescribeMatch()}");
                }
                else
                {
                    Err($"announce [{where}]: the game refused '{package.Key}' (AddMatchWorkshopItem)");
                }
            }
        }

        internal static void ApplyValidationSetting(string where)
        {
            if (Cfg.SetRequireValidationFalse && ContentManager.RequireValidation)
            {
                ContentManager.RequireValidation = false;
                Msg($"validation [{where}]: ContentManager.RequireValidation set to false (server skips the client checksum compare; same as 'content validate')");
                _validationLogged = true;
            }
            else if (!_validationLogged)
            {
                _validationLogged = true;
                Msg($"validation [{where}]: ContentManager.RequireValidation = {ContentManager.RequireValidation} (left as is)");
            }
        }

        internal static void OnWriteWorkshopIds()
        {
            if (!Cfg.Verbose)
            {
                return;
            }
            Msg($"WorkshopIDs packet: {ContentManager.MatchWorkshopPackages.Count} item(s): {DescribeMatch()}; content enabled flag written = {ContentManager.IsEnabled}");
        }

        internal static string DescribeMatch()
        {
            IReadOnlyList<ContentPackage> list = ContentManager.MatchWorkshopPackages;
            if (list.Count == 0)
            {
                return "(none)";
            }
            return string.Join(", ", list.Select(p => $"{p.Key} type={p.Type} provider={p.WorkshopId.Provider} id={p.WorkshopId.Value} time={p.TimeUpdated}"));
        }

        // ---------------------------------------------------------------- join / checksum

        internal static void OnWorkshopIdsSent(NetworkID playerId)
        {
            string key = playerId.ToString();
            _pendingChecksum[key] = Time.realtimeSinceStartup;
            Msg($"join {key}: Workshop list sent, waiting for the client's download + checksum");
        }

        internal static void OnClientChecksum(NetworkID remoteId, byte[] received)
        {
            string key = remoteId.ToString();
            float waited = _pendingChecksum.TryGetValue(key, out float t0) ? Time.realtimeSinceStartup - t0 : -1f;
            _pendingChecksum.Remove(key);
            if (_stale.Remove(key))
            {
                Msg($"join {key}: was stale (connected across a map change), has rejoined");
            }

            byte[] expected = ComputeChecksum(ContentManager.MatchWorkshopPackages);
            bool match = received != null && expected.AsSpan().SequenceEqual(received);
            string verdict = match ? "MATCH" : "MISMATCH";
            string outcome = ContentManager.RequireValidation
                ? (match ? "the game accepts the join" : "the game rejects the join (ChecksumFail -> client popup 'validation failed')")
                : "RequireValidation=false: the game accepts the join without comparing";
            string line = $"join {key}: checksum arrived after {(waited >= 0 ? waited.ToString("0.0") + " s" : "?")}: {verdict} " +
                          $"(received {received?.Length ?? 0} bytes {Hex(received)}, expected {Hex(expected)}); {outcome}";
            if (match)
            {
                Msg(line);
            }
            else
            {
                Warn(line + ". A mismatch means the server folder is not a byte-identical copy of the client's Workshop download");
            }
        }

        // Same bytes as ContentManager.GetWorkshopClientChecksum (ContentManager.cs:540-556) with CrcDirectoryHelper.ComputeAsync
        // (Silica.Utilities.DirectoryUtilities\CrcDirectoryHelper.cs:43-75), computed synchronously.
        internal static byte[] ComputeChecksum(IReadOnlyList<ContentPackage> packages)
        {
            if (packages.Count == 0)
            {
                return Array.Empty<byte>();
            }
            var data = new List<byte>();
            foreach (ContentPackage p in packages)
            {
                data.AddRange(Encoding.UTF8.GetBytes(p.Key));
                data.AddRange(FolderCrc(p.Folder));
            }
            using (SHA256 sha = SHA256.Create())
            {
                return sha.ComputeHash(data.ToArray());
            }
        }

        private static byte[] FolderCrc(string folder)
        {
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
            {
                return Array.Empty<byte>();
            }
            string[] files = Directory.GetFiles(folder, "*.*", SearchOption.AllDirectories).ToArray();
            if (files.Length == 0)
            {
                return Array.Empty<byte>();
            }
            Array.Sort(files, StringComparer.Ordinal);
            var sig = new StringBuilder();
            foreach (string f in files)
            {
                var fi = new FileInfo(f);
                sig.Append(f).Append('|').Append(fi.Length).Append('|').Append(fi.LastWriteTimeUtc.Ticks).Append(';');
            }
            string s = sig.ToString();
            if (_crcCache.TryGetValue(folder, out var cached) && cached.sig == s)
            {
                return cached.crc;
            }
            var crc = new List<byte>(files.Length * 4);
            foreach (string f in files)
            {
                crc.AddRange(BitConverter.GetBytes(CrcDirectoryHelper.Crc32.Compute(File.ReadAllBytes(f))));
            }
            byte[] result = crc.ToArray();
            _crcCache[folder] = (s, result);
            return result;
        }

        // ---------------------------------------------------------------- map change (B-02)

        internal static void OnServerLevelLoadStart(string scenePath)
        {
            var names = new List<string>();
            foreach (Player p in Player.Players)
            {
                if (!p || p.PlayerID == NetworkGameServer.GetServerID())
                {
                    continue;
                }
                string key = p.PlayerID.ToString();
                _stale[key] = p.PlayerName;
                names.Add(p.PlayerName);
            }
            if (names.Count == 0)
            {
                return;
            }
            Msg($"level load '{scenePath}': {names.Count} connected player(s) lose the mod content on their client now (vanilla drops it on every level " +
                $"load and reloads it only on join): {string.Join(", ", names)}");
            if (Cfg.StaleClientNotice)
            {
                _staleNoticeAt = Time.realtimeSinceStartup + Math.Max(5f, Cfg.StaleClientNoticeDelaySeconds);
            }
        }

        private static void SendStaleNotice()
        {
            var connected = new List<string>();
            foreach (Player p in Player.Players)
            {
                if (p && _stale.ContainsKey(p.PlayerID.ToString()))
                {
                    connected.Add(p.PlayerName);
                }
            }
            if (connected.Count == 0)
            {
                return;
            }
            string names = connected.Count <= 8 ? string.Join(", ", connected) : string.Join(", ", connected.Take(8)) + $" +{connected.Count - 8}";
            string text = Cfg.StaleClientNoticeText.Replace("{names}", names);
            Player.SendServerChatMessage(text);
            Msg($"stale notice sent to chat ({connected.Count} player(s)): {text}");
        }

        internal static string AdvertiseTag(string tags)
        {
            int i = tags.LastIndexOf(",m,", StringComparison.Ordinal);
            return i >= 0 ? tags.Substring(0, i) + ",v" : tags;
        }

        // ---------------------------------------------------------------- config / log

        private static BridgeConfig LoadConfig()
        {
            string dir = Path.Combine(MelonEnvironment.UserDataDirectory, "cfg", "Si_WorkshopBridge");
            string path = Path.Combine(dir, "workshopbridge.json");
            var settings = new JsonSerializerSettings { ObjectCreationHandling = ObjectCreationHandling.Replace };
            BridgeConfig cfg = new BridgeConfig();
            try
            {
                Directory.CreateDirectory(dir);
                if (File.Exists(path))
                {
                    cfg = JsonConvert.DeserializeObject<BridgeConfig>(File.ReadAllText(path), settings) ?? new BridgeConfig();
                }
                else
                {
                    File.WriteAllText(path, JsonConvert.SerializeObject(cfg, Formatting.Indented), new UTF8Encoding(false));
                    MelonLogger.Msg($"[Si_WorkshopBridge] wrote default config '{path}'");
                }
            }
            catch (Exception ex)
            {
                MelonLogger.Error($"[Si_WorkshopBridge] config '{path}': {ex.Message}; using defaults");
                cfg = new BridgeConfig();
            }
            cfg.Items ??= new List<BridgeItem>();
            return cfg;
        }

        internal static string Hex(byte[] b)
        {
            if (b == null || b.Length == 0)
            {
                return "<empty>";
            }
            var sb = new StringBuilder(b.Length * 2);
            foreach (byte x in b)
            {
                sb.Append(x.ToString("x2"));
            }
            return sb.ToString();
        }

        internal static void Msg(string s) => Instance?.LoggerInstance.Msg(s);
        internal static void Warn(string s) => Instance?.LoggerInstance.Warning(s);
        internal static void Err(string s) => Instance?.LoggerInstance.Error(s);
    }
}
