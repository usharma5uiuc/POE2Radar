# CONTEXT (handoff)

Decisions / gotchas:
- World-thread `_live.PlayerVitals(localPlayer)` in `WorldTick` is load-bearing: it runs
  `EnsureVitalOffsets`, which heals `_healthOff` for monster HP bars. Kept; its result now feeds the
  dashboard vitals bars (the render-thread vitals read was removed with auto-flask).
- Old `radar_settings.json` with flask keys loads fine: System.Text.Json ignores unknown members
  (no `UnmappedMemberHandling` set in `RadarSettings.Json`).
- C6 (join world thread) already existed upstream: `RadarApp.Dispose` does `_worldThread?.Join(1000)`.
- `MemoryReader.LastStatus` + `DescribeStatus` decode NTSTATUS; pseudo-statuses 0xE0000001 (null
  address) and 0xE0000002 (no handle). Readers are per-thread, so LastStatus is per-thread.
- Reattach (C4): `RadarApp.GameExited` set when `ProcessHandle.HasExited`; `Program.cs` loops.
  `OverlayWindow.Dispose` unregisters the window class (it held the old WndProc delegate).
- Python edits: files are LF in the working tree; git warns LF->CRLF, harmless (.gitattributes).
- Everything touching live memory layout is [L] (needs a PoE2 session): C2, C4, reattach.
