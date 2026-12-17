# Si_WorkshopBridge 0.1.0 (prototype)

Server-only MelonLoader mod for the Silica **dedicated** server (Mono), built against **1.0.29** (public branch).
It announces a local copy of an official mod as the Steam Workshop item it was published as. Vanilla clients then
subscribe to it, download it and load it themselves when they join. They need no `Mods\Client` copy, no
`content validate` and no `-mods`.

**Status:** run once on 1.0.29 (2026-12-09) with the server and one client on the same PC: announce, join, checksum
match and the mod unit in game all worked. Not yet tried: a player who is not subscribed to the item, a server on
another machine, `advertiseAsVanilla`, and the 1.0.30 test build (its content code is the same as 1.0.29).
The dedicated server itself cannot subscribe to or download a Workshop item; it only announces the copy you give it.

## What it does

1. **At startup** it builds a Workshop-type `ContentPackage` from `localFolder`. The fields match what the game's own
   `ContentPackage.CreateWorkshopAsync` sets: key `steam.<id>`, provider `steam`, type Mod,
   `ContentDirectory(folder, id)` and the configured `timeUpdated`. It logs the folder, file count, size and checksum.
2. **Announce.** It adds that package to the match items with the game's own `AddMatchWorkshopItem`. This happens after
   `SetHostedMatchWorkshopItems`, and again before every `LoadContent` and `WriteWorkshopIds` in case the list was
   cleared. The server then:
   - reports itself as modded;
   - sends the item to every joining client;
   - loads the folder on every level load. This needs no `-mods` and no console command.
3. **Checksum.** With `setRequireValidationFalse`, it sets `ContentManager.RequireValidation = false`. That is all
   `content validate` does. In either mode it logs for each joining player whether a checksum arrived, how long it took,
   and whether it is a MATCH or a MISMATCH against the server copy. If no checksum arrives within
   `checksumTimeoutSeconds`, it logs that too.
4. **Map change.** The game drops mod content on the client at every level load and reloads it only on join (a game
   bug, still present in 1.0.30). This cannot be fixed from the server. The mod logs who was connected across a map change and, if
   `staleClientNotice` is on, posts the configured chat line `staleClientNoticeDelaySeconds` later.
5. **Server list (optional).** With `advertiseAsVanilla`, the server-list tag reads `v` instead of `m,<size>`, so the
   server shows up without the "modded" filter. Joining still triggers the download, because the join path checks
   `ContentManager.IsModded` and not the tag.

## Setup

1. Copy the **whole** Workshop download into the server, byte for byte. For example, copy
   `C:\SteamLibrary\steamapps\workshop\content\1494420\3850574225\` to
   `<server>\UserData\WorkshopBridge\3850574225\`. The copy must keep `workshopinfo.kson` and `thumb.jpg`.
   The client checksum is computed over every file. Do **not** use `Mods\Server\Doomer` or the ModStaging copy: on
   2026-12-09 their bundle and `doomer_20_balance.json` differ from the Workshop revision.
2. Take the revision's `timeupdated` from `C:\SteamLibrary\steamapps\workshop\appworkshop_1494420.acf` (section
   `WorkshopItemsInstalled`, the item's id). For the Doomer upload of 2026-12-09 it is `1796839818`. Alternatively, set
   `acfPath` to that file.
3. Remove `Mods\Server\Doomer` from the server. If you keep it and run with `-mods` and validation off, the game skips
   it as a duplicate DependencyName. `-mods` is no longer needed for this item.
4. `UserData\cfg\Si_WorkshopBridge\workshopbridge.json`:

```json
{
  "items": [
    { "enabled": true, "workshopId": 3850574225, "dependencyName": "drmuck.doomer",
      "localFolder": "UserData\\WorkshopBridge\\3850574225", "timeUpdated": 1796839818, "acfPath": "" }
  ],
  "setRequireValidationFalse": true,
  "advertiseAsVanilla": false,
  "staleClientNotice": true,
  "staleClientNoticeText": "Map changed: {names} - please rejoin the server to see the Doomer (the game unloads mod content on a map change).",
  "staleClientNoticeDelaySeconds": 45,
  "checksumTimeoutSeconds": 120,
  "verbose": true
}
```

`timeUpdated` belongs **inside the item entry**, not at the top level of the file. If it is `0` or missing there and no
acf is found, the log shows `timeUpdated unknown ... Skipped` and nothing is announced.

Server on the same PC as a subscribed Steam client: point `localFolder` straight at the client's download
(`...\steamapps\workshop\content\1494420\<id>`) and leave `timeUpdated` at `0`. The mod then reads the time from the
`appworkshop_1494420.acf` next to it and follows Steam's updates.

**Every new Workshop upload** needs both updates before anyone can join again: the server copy and `timeUpdated`.
If the server announces an older time than Steam has, clients fail with "host outdated".

The Workshop item must be **Public** or **Unlisted**. Friends-only or private items cannot be fetched by other players
(this is an inference about Steam's behaviour).

## Build

`dotnet build -c Release`. The output is `bin\Release\Si_WorkshopBridge.dll`. Reference DLLs:
`..\_silica_refs\versions\1.0.29\server_Managed` (game) and `..\_silica_refs\test` (MelonLoader, Harmony, Newtonsoft).

## In-game test (own vanilla client, no MelonLoader, no `-mods`)

1. **Client preparation.**
   - Delete `C:\SteamLibrary\steamapps\common\Silica\Mods\Client\Doomer`, if it exists.
   - Do not type `content validate`.
   - For the "new player" case, unsubscribe the item in Steam first.
2. **Start the server** with `launch.bat`. The server log should show:
   - `item 3850574225 (drmuck.doomer): ready ... timeUpdated=<the configured time> ... checksum(this item alone)=...`;
   - `announce [SetHostedMatchWorkshopItems]: added 'steam.3850574225'`;
   - after the level load, `Mod 'drmuck.doomer': loaded ... networked prefab(s)`.
3. **Find the server.** In the client's server list, tick the "modded" filter (not needed with `advertiseAsVanilla`).
   The mods column should show about 15 MB.
4. **Join.**
   - Client: the loading box reads "Downloading content", then "Validating..".
   - Server log: `join <steamid>: Workshop list sent`, then `checksum arrived ... MATCH`.
   - Client `Player.log`: `Loading content..`, `Mod 'drmuck.doomer': loaded ...`, `Loaded content`.
   - In game: build a Doomer at the Grand Spawning Cyst and check that it is visible.
   - If it fails, the client shows a popup (download failed / host outdated / platform / validation failed). Note the
     popup text and check the server log for `no checksum ...` or `MISMATCH`.
5. **Map change.** Change the map without leaving.
   - Client `Player.log`: `Unloading mod content..` and no `Loading mod content..`. A Doomer then logs
     `Failed to find prefab - prefab index: N`.
   - Server log: `level load ... lose the mod content`, followed by the chat notice.
   - Rejoin. The Doomer should work again, and the server logs `was stale ... has rejoined`.
6. **Same-map restart.** Restart a round on the same map (restart vote, or a next-map vote that picks the current
   map). That path is `Restart_Synced` without a level load, so the Doomer should stay visible.
