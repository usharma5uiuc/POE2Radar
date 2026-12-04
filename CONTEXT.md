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
- C4: `RadarApp.GameExited`; `Program.cs` loops attach -> Bootstrap -> Run. `OverlayWindow.Dispose`
  unregisters "POE2RadarOverlay" because the class held the old instance's WndProc delegate.
- Commits use a repo-local identity (`usharma5uiuc` + GitHub noreply email), not the user's real email.
- Edits were made with Python scripts; the working tree is LF and git warns LF->CRLF (harmless).
- [L] = needs a live PoE2 session: C2, C4, C1, 2.4, idle mode. See PROGRESS.md checklist.
- 2026-12 state: game on the 2026-11 'Forbidden Rites' build; AreaInstance offsets taken from an MIT community fork
  (`C:\Users\utkar\Downloads\POE2Radar.source.zip`) and confirmed attaching live; ES self-heal found 0x264.
  That fork also contains memory-patching cheats (`Core/Cheats`, WriteProcessMemory) and SendInput: never port those.
- User runs PoE2 as standard user `jtdok` via runas; the overlay/Research must run elevated to open the process.
- Read-failure log: silent unless non-null failures average >= 50/s for a minute; drift hint after 3 such minutes.
  Normal mapping churn is ~10-30/s incl. null reads (stale entity pointers), not drift.
- C4 auto-reattach was removed then restored at the user's request (GetExitCodeProcess every ~500 ms).
- Tooling gotcha: the Bash tool collapses `\\` to `\` inside heredocs, so Python edit scripts with `"\\n"` or
  Windows paths silently change or miss. Use the Edit/Write tools for anything with backslashes, or write the
  snippet to a scratch file with Write and have Python read it.
- Offset recovery design: 22 drift-prone offsets are `static int` (Poe2Offsets.cs); `OffsetOverrides` resets
  them to the compiled defaults on every attach, then applies `config/offsets_override.json` if its build
  matches. Health check (Core `OffsetHealth`) only validates; candidate search lives in Research
  `RecoverAll.cs` (repo rule: discovery stays in Research). Overlay runs `publish\research\POE2Radar.Research.exe`
  as a child. Apply writes `offsets_override.json.pending` (previous content + failing count); the next health
  check keeps or rolls back (OR-070). `Program.OverridePath` is the single path.
- Ghidra 12.1.4 + GhidraMCP 2.0 installed for static RE; see HANDOFF_RE.md. User rule: no Cheat Engine, no
  debugger on the live game.
