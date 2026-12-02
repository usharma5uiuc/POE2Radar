# CONTEXT (handoff)

Decisions / gotchas:
- World-thread `_live.PlayerVitals(localPlayer)` in `WorldTick` is load-bearing: it runs
  `EnsureVitalOffsets`, which heals `_healthOff` for monster HP bars. Kept; its result now feeds the
  dashboard vitals bars (the render-thread vitals read was removed with auto-flask).
- Old `radar_settings.json` with flask keys loads: System.Text.Json ignores unknown members (no
  `UnmappedMemberHandling` in `RadarSettings.Json`). Keys disappear on the next save.
- `MemoryReader.LastStatus` + `DescribeStatus` decode NTSTATUS; pseudo-statuses 0xE0000001 (null address),
  0xE0000002 (no handle). Readers are per-thread, so LastStatus is per-thread.
- C1: `Poe2Live.AreaHash()` caches (address, hash) and clears the component-index cache on change;
  `AreaKey()` reuses it. World and render loops call AreaHash first each tick, so no extra reads; the API
  thread's `TilePaths` refreshes it itself. Any new per-area cache must key on `AreaKey(areaInstance)`.
- 2.3: `_compIndex` misses mean "type has no such component" (not re-read); an index >= compCount drops
  that lookup's map.
- 2.4: `TryReadMapElement` reads `UiElement.Flags .. MapUiElement.Zoom+4` in one block; assumes
  Flags < Shift < DefaultShift < Zoom (true for the 2026-09-05 offsets). Re-check if offsets reorder.
- 2.2: `_idle` set by the render loop (PoE2 not foreground and AlwaysShowOverlay off) also slows the world
  loop to 5 Hz. Hotkeys are polled at 5 Hz while idle.
- C4 exit detection (`GetExitCodeProcess`) and the reattach loop were removed at the user's request:
  the overlay keeps the handle until quit, like upstream. `OverlayWindow.Dispose` still unregisters
  "POE2RadarOverlay" (harmless hygiene).
- Commits use a repo-local identity (`usharma5uiuc` + GitHub noreply email), not the user's real email.
- Edits were made with Python scripts; the working tree is LF and git warns LF->CRLF (harmless).
- [L] = needs a live PoE2 session: C2, C1, 2.4, idle mode. See PROGRESS.md checklist.
