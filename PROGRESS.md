# PROGRESS (handoff)

**Start here (2026-12-07, latest): atlas player-hideout rewards.** GGG added server-side player hideouts to the
atlas (no client patch; exe still the Nov 17 build). Found live with the new `Research --atlas-hideouts` census
(every node's EndgameMaps code/name, badges, pointer-string sniff; matches `--needle`, default "ideout"):
player hideout node `+0x3B0` = std::wstring owner "Name#1234", `+0x3D0` = EndgamePlayerHideoutRewards.dat row
(`+0x00` id "Headhunter"/"CurrencyAddModToRarex10", `+0x1E` display "Headhunter"/"10x Exalted Orb"; row stride
0x5A). Claimable hideout maps have no owner/reward; their code ends `_Claimable`. `Poe2Atlas.ResolveTags` tags
nodes "Player Hideout" / "Claimable Hideout"; `AtlasNodeLive` gained `HideoutOwner`/`HideoutReward`/`HideoutRewardId`.
**Hideout Rewards module** (`settings.HideoutRewards`, dashboard Atlas tab box): marks (gold ring + label + arrow)
only wanted rewards. Default: Divine Orb, Hinekora's Lock, Mirror of Kalandra (per-item switches) plus uniques
tiered by poe.ninja price, T0 >= 50 div and T1 >= 5 div (editable), unpriced uniques fail open. Other currency
(id starts "Currency") stays off unless switched on. `RadarApp.HideoutRewardVerdict`; `/api/atlas` `hideouts[]`
carries tier/div/show.
Also fixed (Nov 17 drift; together they made `ReadNodes` return 0, so the overlay's atlas has been blank since):
`AtlasPanel.UiRootChildIndex` 22 -> 21 and `AtlasNode.GridPos` 0x310 -> 0x320 (Y is now negative too, so the
class detector's grid range was widened). Verified live in the new league: 651 nodes, 650-node graph, current grid.
`AtlasNode.DataStatus` 0x2BC -> 0x2CF (GameHelper's original offset; 468/651 nodes had read "completed" on a
fresh atlas). Found with the new `--atlas-statusdiff` (run after finishing one map on a fresh atlas: lists bytes
where the current node is rare). Live after the fix: 4 completed, 9 accessible, auto-routes back (hops 4, 15). `--atlas-readnodes` now prints which gate fails when it returns 0. Live check 2026-12-07 (new league): reader path works; this league's atlas has only 3 claimable hideouts,
no player hideouts yet, so reward marking is untested in the overlay (rewards were read on the old league's atlas). After a patch: open the
atlas, run `--atlas-hideouts`, re-pin the two node offsets + row Name offset from the sniff and the panel index
from its first line.

**Start here (2026-12-06, latest): 1.0 launch day is automated (outside the repo).** `..\poe2-launch-day\Poe2LaunchDay.ps1`
plus Windows tasks: preflight Thu Dec 10 10 PM, watchdog every 5 min Fri Dec 11 1:01 AM to 1 PM (starts `PathOfExile.exe` when
the realm goes down, relaunches until GGG's patch shows in `logs\Client.txt`, done = `[ENGINE] Init` after the new
`Web root`, 12:35 PM hotfix relaunch). Alerts via ntfy (topic in `topic.txt`) and Claude tasks at 10:05 PM, 7:30 AM,
11:05 AM, 12:45 PM; a static RE task at 6:00 AM writes `RE_1.0.md` on branch `re-1.0`. Offline test: `test-watch.ps1`.
The game binary is `PathOfExile.exe` (78 MB), not the `PathOfExile_x64.exe` stub. Client.txt shows the game running
under a second Windows account (jtdok), so the 2026-12-05 clarity config edit (utkar's config) may not apply in game.

**Earlier (2026-12-05):** monster rings (checklist item 34): a coloured ground ring under hostile magic and
rare monsters only (user choice; dot colour, rares larger, dark halo) so targets read through skill effects. Rides the
HP-bar pipeline (`HpBarSpec.Ring`), so it costs one extra projection per mob. Radius is a guess (16 world units for
a magic mob, `MonsterRingRadius`); tune it in game. Also set the user's PoE2 config for clarity (outside the repo):
bloom 0, time-manipulation effects off, dynamic particle culling on, runic ward screen effects off; backup
`poe2_production_Config.ini.bak-20261205` next to it. Effect-removal patches (VisualGGPK3) and ReShade rejected:
they edit game files / inject, and ReShade is reported blocked at login.

**Earlier (2026-12-05):** overlay preload alerts built (checklist item 33): `config/preload_alerts.txt`
rules (`path;label`, trailing `*` = prefix over entity paths) matched against the area's loaded files every 5 s,
shown as amber rows beside the nav header; `/api/preloads` lists the area's entity paths for writing rules.
Shared reader `Core/Game/PreloadReader.cs` (also used by `--preload-files`, validated live on 0.5.5). Waiting on
an in-game check.

**Earlier (2026-12-05):** two new Research probes waiting for an in-game run (0.5.5 is live until
1.0 on 2026-12-11): `--reward-refs` (item names reachable from nearby entities, for reward previews beyond the
monolith) and `--preload` (loaded-files table hunt for preload alerts). See CONTEXT.md. Overlay features follow
once the probes show which fields exist. Checklist item 32.

**Earlier today:** new `Research --reward-hunt` for league launch (see CONTEXT.md "Reward
hunt"); run it on a fresh character around the first +2 passive reward. The RE scheduled task mentions it. Old
`--serverdata*` probes fixed to the current ServerData offset. Before that today: landmarks are re-read every 5 s in every mode (was campaign-only), and a
selected landmark whose cluster centre moved on a rescan keeps its slot (`RetargetLandmarkSelection`, offline check
passed). Checklist item 31. Extra camera zoom was ruled out: it needs a game-memory write (read-only rule).

**Earlier (2026-12-05, later):** reward labels + runtime pass (commit after b9fbd29). 13 curated labels gained
their reward text (28 reward spots now, Acts 1-4 + interludes); reward words add Mana and Buff. Runtime: display-rule
and junk-filter results memoized (render thread no longer scans every rule per entity per frame); ritual shop
search no longer walks the whole visible UI tree every world tick when closed (cached signature, 4 Hz re-scan);
reward-label parsing and best act time cached. Checklist item 30.

**Earlier 2026-12-05:** campaign/QoL batch (one commit after 35c80a2): extra price categories from settings
(`groundItems.extraPriceTypes`), leveling HUD (XP multiplier + per-act timer, `showLevelingHud`), campaign reward
targets (curated labels with a permanent reward in parentheses), dangerous-mod tags over rare/unique HP bars
(`showDangerMods`). The "15 s API stall during a zone load" was an overlay restart (new PID at 3:52:34, first reply
3:52:35), not a stall; no change. Height terrain offsets matched live once (delta 0.00 at the lowest point of a
zone); one more reading on high ground confirms them. New checklist items 26-29. Earlier state below.

**Earlier (2026-12-04, final):** every item in `HANDOFF_FEATURES.md` is DONE and pushed (`main` ==
`optimizations`): 00fccf3 health check + OR codes; 81ae1f5 override file; d26f9c0 Research
`--recover-all`; 74f1432 Recover/Map check backend + publish ships `publish\research\`; ddd9ad7 Control
Center tab; 3fa394f height-adjusted terrain (5.5); 00a0028 zoom panel (5.3); 72b07d4 campaign guidance (5.4);
0ccc714 campaign exits matched on every raw label (Keth's stairs); baae094 flask-comment cleanup; f3fef72
GPU device-loss recovery for both renderers (offline recreate check passed). `publish\` rebuilt with
`publish.ps1 main` (config kept). Nothing code-side is left; everything since the optimization table is [L]:
next step is the user running the checklist below (items 18-25 are new).
Reverse-engineering setup and the Friday 2026-12-11 Ghidra session are in `HANDOFF_RE.md`.

Older note: next session finishes all remaining features from `HANDOFF_FEATURES.md`
(offset health check, override file, recover button, `--recover-all`, height terrain, zoom panel, campaign
guidance).
Since the table below: November-patch offsets (799382b), auto-reattach restored (6b5b871), quieter read-failure
log (ff09496), ES 0x264 (53c292e), offset-recovery plan (a98d0fb). `main` == `optimizations`.


Branch `optimizations` on `usharma5uiuc/POE2Radar`, pushed. Every commit builds with
`dotnet build -c Release` at 0 warnings / 0 errors (upstream baseline a23cdb6 was also 0/0).
All planned optimization items are done. Stopped 2026-12-02 at 92% weekly usage (Pro plan, resets
2026-12-04 18:00 UTC). Nothing has been run against the live game yet.

## Done (one commit each)
| Commit | Item |
|---|---|
| 04d82de | `/state.perf`: reads/s, KB/s, failed reads/s, CPU% (all three reader stacks) |
| dbff8d0 | 5.1 auto-flask removed (read-only). Vital heal kept; vitals feed dashboard bars from the world tick |
| 2fb23fe | C3 + C7: decoded NTSTATUS in read exceptions; page-clipped retry for string reads |
| 16c64a3 | C2: std::wstring SSO by capacity [L] |
| 72c6980 | C5: Origin check in the shared API write guard |
| 00abd7a | C4: game-exit detection + reattach loop; window class unregistered on dispose [L] |
| 87483af | C1: per-area caches keyed on (address, AreaHash) in Poe2Live + RadarApp |
| b00e86c | 2.4: map-element rediscovery back-off (1.5 s), reused BFS buffers, one block read per element, actionable log after 4 failures |
| 4e6769d | 2.3: ComponentLookUp name->index cache per lookup pointer, cleared on area change |
| 24b5c53 | 2.2: high-res waitable-timer pacer (fallback: old sleep+spin); 5 Hz idle for both loops when unfocused |
| a072e4f | 2.5 A*: skip stale queue pops, no diagonal corner-cutting, reused open queue |
| 90dd417 | 6: process-not-found lists exe names; access denied -> "Run as Administrator"; AOB miss prints module size + PE timestamp + Research recovery steps; chain miss names the failing hop |
| 27d88a5 | 6: read-failure log, one line per distinct NTSTATUS per 60 s (null-address reads excluded) |
| b6353bb | 2.6: hovered-item BFS carries parent position, one block read per node, cursor-in-rect before RenderItem lookup [L] |
| 3999e55 | 2.7: TryResolve skips the LocalPlayer metadata read when the pointer is unchanged |
| 889cd18 | 2.7: tile scans read all TgtFilePtrs with one bulk read [L] |
| e042c12 | 2.5: flow fields for static nav targets (built on second request, LRU of 4); A* kept for moving targets |
| 8853d15 | 2.1: DirectComposition renderer; falls back to the layered window on init failure or `LegacyLayeredPresent: true`; empty frames skipped [L] |
| 4bd3e17 | 5.2: explored-area tint, opt-in `ShowExplored` (dashboard toggle); needs Show terrain on [L] |

C6 needed nothing: upstream `RadarApp.Dispose` already joins the world thread (1 s timeout).
Skipped from 2.7 as negligible: `ReadPointerChain` overloads (no hot callers), `RadarState` at world rate,
`WorldItem` fold, `BuildItemLabels` HashSet.

## Measured (offline only)
- Pacer, 144 Hz cap, empty frames: old sleep+spin 17.5% of a core / p99 15.92 ms; new timer 0.0% / p99 7.47 ms.
- Pathing, 1500x1500 grid, 25% blocked, corner to corner: A* 94 ms; flow field build 265 ms, walk 0.015 ms.
  531 random pairs: field paths legal and never costlier than A*.
- Present, 2576x1456, 300 frames: DirectComposition 1.41 ms CPU/frame vs layered 2.66 ms. Both render
  correctly, transparent pixels show through, WindowFromPoint passes through (dev machine only).
Everything else needs PoE2 running: compare `/state` `perf`, `worldMs`, `renderMs`, `fps` against
upstream v0.18.0 in the same map.

## Next
1. User runs the in-game checklist below and reports failures.
2. Deferred by the spec until live numbers justify it: entity-cache sweep (section 4 of the optimization spec;
   measure cache size over a long map session first). `FogBitmap`/`ExplorationTracker` are no longer dead:
   5.2 Show explored uses them.

## In-game test checklist (user, [L])
1. Start overlay with PoE2 running. Console shows "Renderer: DirectComposition"; no "Auto-flask"; F8 does nothing; no keys sent.
2. Overlay draws, is transparent and click-through. If not: set `LegacyLayeredPresent: true` in
   `radar_settings.json`, restart, confirm "Renderer: layered window" works.
3. Dashboard: no Auto-Flask card; HP/mana/ES bars move; settings save (POST works from the dashboard).
4. Monster HP bars appear and drop as monsters take damage (vital heal still working).
5. `/state` has `perf` with non-zero `readsPerSec`/`cpuPct`; `cpuPct` with the map open lower than upstream.
6. Alt-tab away: `fps` drops to ~5 and `cpuPct` falls; alt-tab back: overlay resumes at cap.
7. Character name, league, area name, entity labels correct (C2 wstring change).
8. Landmarks and the tile picker fill in after zoning (bulk tile read).
9. Zone a few times incl. town <-> map <-> same map again: no stale entities/landmarks/terrain (C1).
10. Toggle the map with Tab repeatedly in several zones: map overlay tracks (2.4).
11. Hover items in stash and inventory: the price chip anchors on the hovered slot (2.6).
12. Nav lines to a landmark: no cutting through wall corners; line updates instantly while moving (2.5).
13. Close PoE2 with the overlay running: "PoE2 closed. Waiting..."; relaunch: overlay reattaches; tray
    icon and F9 still work (C4). Read-failure lines appear at most once per cause per minute.
14. From another origin (`curl -H "Origin: https://example.com" -X POST localhost:7777/api/settings -d "{}"`)
    a write returns 403; the dashboard's own writes succeed (C5).
15. Run the overlay before PoE2 starts, and once without admin: messages list the exe names / say "Run as Administrator".
16. Turn on "Show explored" in the dashboard, walk a map, open the map: unvisited ground is dimmed, visited ground clear; town portal back in keeps it.
17. After a game patch: startup prints "Game patched since the last successful run (build A -> B)" once, then not again after a successful attach.
18. Startup prints the offset health summary; dashboard Control Center tab shows all families ok, the flags,
    and the recent log. Re-check button reruns it.
19. Control Center "Recover offsets" on the current build reports nothing changed (no override written).
    "Map check": toggle the map when asked; it reports the visibility bit as matching.
20. `config\offsets_override.json` with a wrong build stamp is ignored with a log line; with the right stamp
    its values apply on attach.
21. Height terrain: turn on `heightAdjustedTerrain`, walk a zone with stairs/cliffs; walls line up better
    than flat. Also run `research\POE2Radar.Research.exe --terrain-height` in game: offsets 0x134 (tile height
    multiplier) and 0x1B0 (Render terrain height) are unvalidated.
22. Zoom panel: enable in Settings; panel draws in the chosen corner with the map open or closed;
    PageUp/PageDown change its scale and the value persists.
23. Campaign mode (Control Center toggle) on a campaign character: entering an area selects the exit to the
    next main-path area as nav target 0 and logs "Campaign: next: ..."; the Campaign flag shows the same.
    Hub steps (town, waypoint, ship) give a "no unvisited main-path area reachable" status by design.
    `config\campaign_progress.json` gains the area per league/character.
24. Recover offsets with a deliberately bad override applied: the next health check rolls it back (OR-070).
25. Device loss (optional): with the overlay drawing, press Win+Ctrl+Shift+B (graphics driver reset). Console
    prints "Renderer: GPU device lost ..." then "Renderer: device recreated."; the overlay comes back
    without a restart. In Keth (Act 2), campaign mode should select a stairs exit to The Lost City.
26. Extra price categories: Value tab, "Extra price categories" = a poe.ninja type; status reloads with more items.
27. Leveling HUD: box beside the POE2Radar chip shows "XP 100%" in band, amber/red when over/under-levelled; none
    in town. With campaign mode on it adds "Act N m:ss" and, after a finished run of that act, "(best m:ss)".
    Times persist in `config\campaign_times.json`; gaps over 5 s (loads) are not counted.
28. Campaign rewards: in e.g. Clearfell (G1_2) Beira is selected after the exit; walking within 25 cells logs
    "Campaign: reward reached" and drops the target; it is not offered again for that character.
29. Danger tags: rares/uniques with volatile, proximal, flask-drain, on-death ground etc. show red tags above
    their HP bar; toggle "Dangerous mod tags" in Control Center.
30. Runtime pass: `/state.perf` readsPerSec with no ritual shop open should be well below the 2026-12-04 ~110k/s;
    rules edited in the dashboard still apply immediately; opening the Ritual tribute shop still prices rewards
    within ~1/4 s.
31. Landmark rescan: in a big zone (campaign mode off), a landmark that was missing on entry shows up within ~5 s
    of its tiles loading; a selected landmark's route does not drop or change colour when the rescan moves it.
32. Probes, round 1 done 2026-12-05 (CONTEXT.md). Round 2: `--preload-files` in town and in a map. Strongbox reward
    check dropped (server-side loot); rogue exile gear is a real drop preview (candidate feature, declined for now). `--preload-files` validated live.
33. Preload alerts: in a map with a rogue exile or an Incursion miniboss, an amber row ("Rogue exile" / "Incursion
    miniboss") appears beside the nav header within ~5 s; none in town. `localhost:7777/api/preloads` lists
    `files`; add a rule for one of them to `config/preload_alerts.txt` and its row appears within 5 s. Dashboard
    Control Center "Preload alerts" toggle hides the rows.
34. Monster rings: in a map, hostile magic and rare monsters have a ring at their feet in their dot colour (rares larger),
    staying under the mob while it moves and on slopes; no rings on normal or unique monsters, minions or NPCs; rings vanish on death. If the
    size is off, change "Ring radius" in the dashboard (Monster HP Bars card) and report the value that fits.
