# Offset recovery from the overlay (plan, not started)

Status: planned 2026-12-02, to pick up after the weekly usage reset. Nothing here is implemented yet.

## Goal

After a game patch, recover the drift-prone offsets from inside the overlay instead of running the Research
tools by hand and editing `Poe2Offsets.cs`:

1. A dashboard button runs `POE2Radar.Research --recover`, `--verify-fields` and a guided `--map-watch`.
2. The dashboard shows what changed (old -> new, with each tool's validation result).
3. On **Apply**, the new values go into a runtime override file and the overlay reattaches with them.
4. When something cannot be recovered automatically, the terminal and dashboard print a **numbered error code
   with the expected solution**, including "reverse engineering needed" when that is the honest answer.

## Constraints (unchanged project rules)

- Read-only toward the game. No writes, injection or input. A wrong offset can only produce a wrong or empty
  overlay, never touch the game.
- **Never edit source at runtime.** Recovered values go into `config/offsets_override.json`, not into
  `Poe2Offsets.cs`. The tool also prints a paste-ready `Poe2Offsets.cs` diff so a confirmed fix gets committed
  properly.
- Research stays a separate project, never linked into the overlay. The overlay launches it as a child process
  (it inherits the overlay's rights, so it works when PoE2 runs as another user and the overlay is elevated).
- Nothing applies without the user confirming. Results that fail validation get no Apply button.

## Stages (each useful on its own)

| Stage | What | Usage (weekly) | Time |
|---|---|---|---|
| 1 | Startup offset health check: the `--verify-fields` shape checks run in the overlay at startup, PASS/DRIFT per offset family, also at `/api/offsets` | ~3-4% | ~1 session |
| 2 | Runtime override file for the drift-prone offsets (AreaInstance block, entity maps, terrain, map UiElement, Life vitals) | ~2-3% | ~1 session |
| 3 | Dashboard "Recover offsets" button: run Research, show the diff, guided map toggle, Apply -> reattach via the existing auto-reattach path, roll back if validation fails | ~4-5% | 1-2 sessions |

Notes:
- Stage 2: the offsets are `const int` today, compiled into the exe. Only the drift-prone set becomes
  overridable (static fields filled from defaults, then from the override file). Anything used inside other
  constant expressions stays `const` or gets refactored.
- Stage 3: Research needs a machine-readable output mode (`--json`) so the overlay parses results instead of
  scraping console text.
- Stage 3 can only be fully tested right after a real patch breaks offsets. Before that, it should report
  "nothing changed" on the current build.

## Error codes with expected solutions (add with stage 1, extend in stage 3)

Every failure the overlay or Research can detect prints one line in the terminal and the dashboard:

```
[OR-010] GameState pattern not found. Reverse engineering needed: the code around the pattern changed.
         Expected solution: <what to do, see below>
```

The table below is the starting catalogue. "Auto" says whether stage 3 can fix it without a person.

| Code | Meaning | Auto | Expected solution shown |
|---|---|---|---|
| OR-001 | PoE2 process not found | No | Start the game; lists the exe names searched |
| OR-002 | OpenProcess access denied | No | Run the overlay elevated, or as the same Windows user as the game |
| OR-010 | GameState AOB pattern not found, relaxed scan also fails | No (**reverse engineering needed**) | See "Pattern changed" below |
| OR-011 | Strict pattern fails, relaxed scan finds a candidate | Yes, with confirm | Show the proposed new pattern (see below) and the chain validation result |
| OR-020 | Pointer-chain hop fails (names the hop, address, offset) | Yes (`--recover`) | Show the shift `--recover` found, old -> new |
| OR-021 | `--recover` finds no consistent shift for a hop | No (**reverse engineering needed**) | Name the hop and the structure shape searched; suggest DevTree (`--devtree`) on that object |
| OR-030 | A field family drifted (AreaInfo, level/hash, entity maps, terrain, UiRoot, Camera) | Yes (`--verify-fields`) | old -> new per field, with the shape check that confirmed it |
| OR-031 | Field family has no candidate matching its shape | No (**reverse engineering needed**) | Name the family and the expected shape (e.g. "StdMap whose nodes hold entity pointers"); suggest the matching `--find-*` probe |
| OR-040 | Map visibility bit not found | Guided | Walk the user through `--map-watch` (toggle the map on prompt) |
| OR-050 | Vital offsets (Health/ES) drifted | Yes (runtime self-heal) | Print the relocated value; suggest `--vitals` to confirm and the line to commit |
| OR-051 | Vital self-heal found no candidate | No | Suggest `--vitals`; HP bars / ES stay disabled until fixed |
| OR-060 | Read failures stay high (>= 50/s non-null for 3+ minutes) | No | Run the stage 1 health check; most likely one OR-030 family |
| OR-070 | Applied override failed validation after reattach | Yes (rollback) | Restore the previous override, show which offset failed |
| OR-090 | Offset outside this tool's coverage (inventory, atlas, item mods) | No | Name the matching probe: `--inventory`, `--atlas-probe`, `--atlas-graph`, `--itemdump` |

### Pattern changed: show the expected solution (OR-010 / OR-011)

When the code around the GameState pattern changes, the overlay should do more than say "not found":

1. Run the relaxed scan (`--recover` already has one: fewer fixed bytes, structural validation of the result).
2. If it finds a candidate that passes chain validation (OR-011): diff the old pattern against the bytes at the
   candidate, wildcard the bytes that differ, and print the **proposed new pattern** next to the old one,
   paste-ready for `AobPatterns.GameStateRefs`, plus the GameState slot it resolves to.
3. If nothing validates (OR-010): print that **reverse engineering is needed**, plus the starting points that
   are still known:
   - the "Game States" string is still the anchor: find its cross-references in the new exe
     (Ghidra / IDA / x64dbg) and look for the `cmp [rip+X], reg` + `jnz` shape the old pattern matched;
   - the old pattern and which part of it no longer matches (the first mismatching byte offset);
   - the module size and PE timestamp, so the result can be tied to a build.
4. Same idea for other patterns added later (e.g. the terrain rotation tables from the fork's
   `TerrainRotatorFunction`): every AOB gets an OR code, a relaxed fallback and a proposed-pattern printout.

## Where things live now (for whoever picks this up)

- Patterns: `src/POE2Radar.Core/Game/AobPatterns.cs`, scanner `AobScanner.cs`, startup in
  `src/POE2Radar.Overlay/Bootstrap.cs` (already prints module size + PE timestamp on a miss, and the failing
  chain hop via `Poe2Live.DescribeResolveFailure`).
- Offsets: `src/POE2Radar.Core/Game/Poe2Offsets.cs`.
- Recovery tools: `src/POE2Radar.Research/Recovery.cs`, `RecoveryVerify.cs`, `MapWatch.cs`.
- Reattach path: `Program.cs` loop + `RadarApp.GameExited` (restored in 6b5b871); stage 3 adds a second reason
  to leave `Run` ("offsets applied") that loops back to attach the same way.
- Patch detection: `config/last_game_build.txt` (Bootstrap), the natural trigger to suggest running stage 1.
