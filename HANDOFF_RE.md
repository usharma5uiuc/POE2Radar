# HANDOFF: reverse-engineering setup (Ghidra + GhidraMCP)

Written 2026-12-04. Purpose: be able to recover offsets and patterns statically after a patch (ideally from the
pre-download, before anyone logs in), with Claude driving Ghidra through GhidraMCP.

## What is installed

| Piece | Where | State |
|---|---|---|
| Ghidra 12.1.4 (official NSA release, SHA-256 `ddac49f9...d2d4db` verified) | `C:\Users\utkar\Downloads\Ghidra\ghidra_12.1.4_PUBLIC` | Unpacked; needs JDK 21+ (JDK 25 installed) |
| GhidraMCP 2.0 Ghidra extension | copied into `...\ghidra_12.1.4_PUBLIC\Ghidra\Extensions\GhidraMCP` (zip also in `C:\Users\utkar\Downloads\GhidraMCP`) | Installed; plugin must be enabled once in the GUI |
| GhidraMCP bridge (MCP server `ghidra`) | Claude Code user config `C:\Users\utkar\.claude.json`: `uvx --from git+https://github.com/LaurieWired/GhidraMCP@2.0 ghidra-mcp --ghidra-server http://127.0.0.1:8080/` | Registered; tools appear as `mcp__ghidra__*` |

Last check (2026-12-04): the bridge answered `BACKEND_UNAVAILABLE` because Ghidra was not running with the plugin
enabled and a program open. That is expected until the GUI steps below are done.

## One-time GUI steps (user)

1. Run `C:\Users\utkar\Downloads\Ghidra\ghidra_12.1.4_PUBLIC\ghidraRun.bat` (point it at the JDK 25 folder if asked).
2. If GhidraMCP is not listed under File -> Install Extensions, add it with `+` from
   `C:\Users\utkar\Downloads\GhidraMCP\GhidraMCP-release-2-0\ghidra_12.1.4_PUBLIC_20261010_GhidraMCP.zip`, restart.
3. File -> New Project (non-shared), e.g. `C:\Users\utkar\Downloads\Ghidra\projects\poe2`.
4. Copy the exe out of the game folder first (never analyze the live file):
   `C:\Program Files (x86)\Grinding Gear Games\Path of Exile 2 - poe2_production\PathOfExile.exe` (the 78 MB game; `PathOfExile_x64.exe` is a 0.5 MB stub) ->
   `C:\Users\utkar\Downloads\Ghidra\poe2-builds\PathOfExile_<build>.exe`, where `<build>` is the overlay's
   build stamp (`publish\config\last_game_build.txt`, format `<moduleSize>-<PEtimestamp>`).
5. File -> Import File -> that copy; open in CodeBrowser; accept auto-analysis (can take an hour or more).
6. CodeBrowser: File -> Configure -> Developer -> tick **GhidraMCPPlugin**. Default port 8080.
7. Leave Ghidra open with the program loaded. In Claude: call `mcp__ghidra__get_program_info` first.

## Rules

- Static analysis only on a **copy** of the exe. No debugger attached to the running game, no Cheat Engine (user
  decision). Live reads only through POE2Radar / Research / `--devtree`.
- Analysis output goes into the repo as notes and offsets; nothing is written to the game.

## Friday 2026-12-11 practice session (reminder scheduled for 9:00 AM Central)

Goal: build an "anchor" table so later patches can be diffed statically.

1. `get_program_info` to confirm the binary and its image base.
2. Find the "Game States" string (`list_strings` / search), its xrefs (`get_xrefs_to`), and confirm the code there
   matches POE2Radar's GameState AOB in `src/POE2Radar.Core/Game/AobPatterns.cs`
   (`48 39 2D ?? ?? ?? ?? 0F 85`). Note the function address.
3. For each drift-prone offset, find instructions that use it as a displacement and record 2-3 anchor functions:
   AreaInstance `LocalPlayer 0x5D8`, `ServerDataPtr 0x5B8`, `AwakeEntities 0x718`, `SleepingEntities 0x728`,
   `TerrainMetadata 0x8F8`, `AreaInfoPtr 0xA0`, `CurrentAreaLevel 0xC4`, `CurrentAreaHash 0x11C`;
   InGameState `AreaInstanceData 0x2A0`, `UiRoot 0x300`, `Camera 0x378`; `Life.EnergyShield 0x264`.
   Searching raw displacements is noisy: start from known callers (e.g. functions referencing area/entity
   strings) and confirm by context.
4. Write `RE_ANCHORS.md` in the repo: build stamp, image base, per offset: function address, a short byte
   signature for that function (so it can be found again in a new build), the instruction, and the offset.
   Rename the functions in Ghidra (`rename_function_by_address`) so Version Tracking carries the names forward.
5. Estimate: 3-5% weekly usage.

## Patch-day flow (pre-download if it ships the new exe)

1.0 (2026-12-11) is automated: `..\poe2-launch-day\Poe2LaunchDay.ps1` patches the client overnight, then copies the
new exe to `poe2-builds`, counts the GameState AOB and starts a headless analysis into `projects\poe2` (0.5.5 baseline
`PathOfExile_4CBB000-6AFB7637.exe` imported 2026-12-06). A Claude task at 6:00 AM does steps 3-4 headless and writes
`RE_1.0.md` on local branch `re-1.0`.

1. After the pre-download, check whether `PathOfExile.exe` changed (size / PE timestamp; Claude can read the
   timestamp the same way `Bootstrap.cs` does). If unchanged, the exe swaps at launch: do the live flow instead.
2. Copy the new exe to `poe2-builds\` with its new build stamp; import; auto-analyze.
3. Ghidra Version Tracking (or BinDiff + BinExport) old -> new; renamed anchor functions map across.
4. For each anchor read the new displacement -> new offset; for the GameState function, generate a new pattern
   if the old one no longer matches (signature-maker script, e.g. `nosoop/ghidra_scripts` makesig; verify the
   repo before downloading).
5. Update `Poe2Offsets.cs` / `AobPatterns.cs`, build, commit with the patch name in the comments, push both
   branches, rebuild `publish`.
6. When servers open: run the overlay (health check from HANDOFF_FEATURES stage 1 if built, else Research
   `--verify-fields` elevated) for a 10-minute live confirmation. Static results are candidates until then.

## Atlas offsets (live probes; added 2026-12-07)

The Nov 17 build moved every atlas field the overlay uses and blanked its atlas until 2026-12-07. Current values
(`Poe2Offsets.cs`): `AtlasPanel.UiRootChildIndex 21`, `AtlasNode.GridPos 0x320`, `AtlasNode.DataStatus 0x2CF`
(nodeData; bit0 accessible, bit1 completed), `AtlasGraph.ConnectionsVec 0x590`, player hideouts
`AtlasNode.HideoutOwner 0x3B0` (std::wstring) / `HideoutReward 0x3D0` (EndgamePlayerHideoutRewards.dat row; +0x3D8 =
file object), `HideoutRewardRow.Id 0x00` / `.Name 0x1E` (row stride 0x5A). Static anchors: xrefs to
"Data/Balance/EndgamePlayerHideoutRewards.dat" and "Data/Balance/EndgameMaps.dat". Live re-check after a patch,
with the Atlas open: `--atlas-hideouts`, `--atlas-graph`, `--atlas-readnodes`; after one finished map on a fresh
atlas, `--atlas-statusdiff`. The 6:00 AM 1.0 RE task tries the static anchors for 25 minutes after the core offsets.

## RE levels (what to expect)

1. Offsets shift: tools / anchors handle it (every patch so far: Jun, Jul, Sep, Nov 2026).
2. Code around the pattern changes: diff + new signature, under 30 minutes once anchors exist.
3. A structure changes shape (container type, terrain layout): live exploration with `--devtree`, reading MSVC
   STL layouts; hours to days; check GameHelper2 (MIT) for their updated layout.
4. Deliberate protection (pointer encryption, kernel anti-cheat): out of scope for this read-only project.
