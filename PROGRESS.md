# PROGRESS (handoff)

Branch `optimizations` on `usharma5uiuc/POE2Radar`, pushed. Every commit builds with
`dotnet build -c Release` at 0 warnings / 0 errors (upstream baseline a23cdb6 was also 0/0).
Paused 2026-12-02 at 90% weekly usage (Pro plan, resets 2026-12-04 18:00 UTC) on the user's request.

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

C6 needed nothing: upstream `RadarApp.Dispose` already joins the world thread (1 s timeout).

## Measured (offline only)
Pacer alone, 144 Hz cap, 4 s, empty frames (`scratchpad/pacer/pacer.cs`, `dotnet run pacer.cs`):
- old sleep+spin: 17.5% of one core, 122.9 fps, p99 frame 15.92 ms
- new hi-res timer: 0.0% of one core, 140.8 fps, p99 frame 7.47 ms
Everything else needs PoE2 running: compare `/state` `perf`, `worldMs`, `renderMs`, `fps` against
upstream v0.18.0 in the same map.

## Next, in order
1. 2.5 A* fixes in `Core/Pathfinding/AStar.cs` (not started, file untouched):
   - stale pops: enqueue with g, skip a pop whose g > `_gScore[idx]` (use `PriorityQueue<(int idx, float g), float>`).
   - corner cutting: for diagonal (dx,dy) skip when `pf.Read(cx+dx,cy)==0 || pf.Read(cx,cy+dy)==0`.
2. Section 6 messages: rate-limited log helper (one line per distinct cause per N s) using
   `MemoryReader.DescribeStatus`; chain-hop failure messages in `Bootstrap` / `TryResolve`; process-not-found
   should list the names searched; OpenProcess access denied -> "run as Administrator".
3. 2.6 rect math (carry parent unscaled pos down the BFS; cursor-in-rect before `ResolveComponent(it,"RenderItem")`).
4. 2.7 small items (shared tile pass for `ScanLandmarks`/`ScanTilePaths`, `TryResolve` list reuse,
   `ReadPointerChain` overloads, build `RadarState` at world rate, fold `WorldItem` into category,
   `BuildItemLabels` HashSet cache).
5. 2.1 DirectComposition renderer behind a fallback setting (see spec section 1 row; biggest item).
6. 2.5 flow fields for static targets, A* kept for moving targets; route interface only as wide as needed.
Deferred by user: 5.2-5.5, offset health check / patch detection / `--recover-all`, entity-cache sweep.

## In-game test checklist (user, [L])
1. Start overlay with PoE2 running as before. Console shows no "Auto-flask"; F8 does nothing; no keys sent.
2. Dashboard: no Auto-Flask card; HP/mana/ES bars still move; settings save (POST works from the dashboard).
3. Monster HP bars appear and drop as monsters take damage (vital heal still working).
4. `/state` has `perf` with non-zero `readsPerSec`/`cpuPct`. Note values in a map with the map open.
5. Alt-tab away: `fps` in `/state` drops to ~5 and `cpuPct` falls; alt-tab back: overlay resumes at cap.
6. Character name, league, area name, entity labels and tile landmarks read correctly (C2 wstring change).
7. Zone a few times incl. town <-> map <-> same map again: no stale entities/landmarks/terrain (C1).
8. Toggle the map with Tab repeatedly in several zones: map overlay tracks (2.4 one-block read).
9. Close PoE2 with the overlay running: console says "PoE2 closed. Waiting..."; relaunch and enter a zone:
   overlay reattaches and draws; tray icon still works; F9 still quits (C4).
10. From another site (or `curl -H "Origin: https://example.com" -X POST localhost:7777/api/settings -d "{}"`)
    a write returns 403; the dashboard's own writes still succeed (C5).
