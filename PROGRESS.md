# PROGRESS (handoff)

Baseline: `dotnet build -c Release` 0 warnings / 0 errors at upstream a23cdb6.

Done (branch `optimizations`, pushed):
1. `/state.perf` counters: reads/s, KB/s, failed reads/s, CPU% (all three reader stacks).
2. Auto-flask removed (read-only). Vital heal kept.
3. C3 + C7: NTSTATUS decoding in read exceptions; page-clipped retry for string reads.
4. C2: std::wstring SSO by capacity. [L]
5. C5: Origin check in the shared API write guard.
6. C4: game-exit detection + reattach loop. [L]
(C6 was already present upstream.)

Next, in order:
- C1: area caches keyed on (address, AreaHash) everywhere (Poe2Live `_entCacheKey`, `_areaCodeFor`,
  `_areaNameFor`, `_leagueFor`, `_landmarksKey`, `_tilePathsKey`, `_mapCacheKey`; RadarApp
  `_lastAreaInstance`, `_navTargetsArea`). One change.
- Section 6 messages: rate-limited actionable log lines (one per distinct cause per N s).
- 2.4 ReadMap back-off, 2.3 component-resolve cache, 2.6 rect math, 2.7 small items.
- 2.2 waitable-timer pacer + idle mode; 2.1 DirectComposition renderer (fallback setting);
  2.5 A* fixes then flow fields.

Measured numbers: none yet (needs PoE2 running; read `/state.perf` before/after).
