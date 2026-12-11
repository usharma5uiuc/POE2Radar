# RE_1.0: PoE2 1.0 static offset candidates

Written 2026-12-11 12:00-12:25 CST by the scheduled run poe2-1-0-re-rest (the 6:00 AM run did nothing: the patch
was not finished then). Static analysis only, on exe copies in `Downloads\Ghidra\poe2-builds`. **Every value
below is a 1.0 static candidate, unvalidated** until the live checks after 1:00 PM.

## Builds

| Build | Stamp (SizeOfImage-PEtimestamp) | Where |
|---|---|---|
| 0.5.5.10 (Nov 17, offsets in Poe2Offsets.cs validated on it) | `4CBB000-6AFB7637` | Ghidra project `poe2` |
| 1.0.0.1 launch build (pre-hotfix) | `53D5000-6B1B7B07` | project `poe2` (not used for offsets) |
| **1.0 hotfix, CURRENT** (10:03 AM) | **`53D9000-6B1BADC3`** | project `poe2hf`, GhidraMCP; image base 0x140000000 |

## Method

1. `DumpDispFingerprints.java` (in `Downloads\Ghidra\scripts`) dumped, per function, the referenced-string set,
   mnemonics, call targets and base+disp displacements for 0.5.5 and the hotfix build (headless, read-only; the
   hotfix project was copied to scratch because the GUI holds `poe2hf.lock`).
2. Python: 8,240 functions seeded by unique string sets, propagated through aligned call targets to 33,329
   matched pairs; instruction sequences aligned (difflib) and old->new displacements voted.
3. Raw votes mix every struct that shares a displacement, so each result below was checked against a specific
   aligned function or the decompiled/disassembled code in the hotfix build via GhidraMCP.
4. `DerefChains.java` (register tracking from `[x+0x2A0]`) was tried for AreaInstance; too few direct chains.

## Campaign essentials

| Offset | Old | 1.0 candidate | Confidence | Evidence |
|---|---|---|---|---|
| GameState AOB `48 39 2D ?? ?? ?? ?? 0F 85 ?? ?? ?? ?? B9 ...` (full AobPatterns.cs pattern) | 1 match | **unchanged, 1 match** | high | file off 0x1333FE / VA 0x140133FFE (`cmp [rip+0x4ADE093],rbp`), slot 0x144C12098. Short form `48 39 2D .. 0F 85`: 2 matches (3 in 0.5.5). |
| IngameState AOB (`8B C7 48 83 C4 40 5F C3 48 8B 05 ...`) | 0 | 0 | n/a | already 0 matches on 0.5.5; GameState chain is the live path |
| InGameState.AreaInstanceData | 0x2A0 | 0x2A0 (unchanged) | medium | 253 identity votes vs 69 for 0x2B0 |
| InGameState.UiRoot | 0x300 | 0x300 (unchanged) | medium | 887 identity votes; 145 in functions that also use 0x378 |
| InGameState.Camera | 0x378 | 0x378 (unchanged) | medium | 368 identity votes; 108 with 0x300 |
| AreaInstance.AreaInfoPtr / +0xA8 file | 0xA0 | 0xA0 (unchanged) | medium-low | 1,398 identity votes in AreaInstance-field functions (0xA0 is a very common disp) |
| AreaInstance.CurrentAreaLevel | 0xC4 | 0xC4 (unchanged) | medium-low | 63 identity votes, 7 for 0xB4/0xCC |
| AreaInstance.CurrentAreaHash | 0x11C | 0x11C (unchanged) | medium-low | 40 identity votes |
| AreaInstance.ServerDataPtr | 0x5B8 | **unresolved: 0x5B8 or 0x5C0** | low | aligned anchors disagree (0.5.5 0x140637F10 -> hotfix 0x140767610 and 4 small UI functions say +0x8; 0x14292D3F0 -> 0x142D8F2E0 and 0x1417833E0 -> 0x141A005D0 say unchanged) |
| AreaInstance.LocalPlayer | 0x5D8 | **unresolved: 0x5D8 or 0x5E0** | low | same; ServerData = LocalPlayer - 0x20 should still hold |
| AreaInstance.AwakeEntities / Sleeping | 0x718 / 0x728 | **unresolved: unchanged or 0x720/0x730** | low | same split |
| AreaInstance.TerrainMetadata | 0x8F8 | **unresolved** (0x8F8, 0x908, 0x9D0, 0xA78 all seen) | low | no clean anchor |
| Life.Health / Mana / EnergyShield | 0x1B0 / 0x208 / 0x264 | unchanged | medium-low | Max/Current disps 0x1E0 (127), 0x238 (74), 0x290 (57) all identity in vital functions |
| UiElement Children/Parent/Flags/RelativePos/PositionModifier | 0x10/0xB8/0x168/0x100/0x108 | unchanged | medium | 30k/2.7k/2.4k/1.6k/750 identity votes; UI ctors still put secondary vtables at 0x228/0x230/0x2C8 |

No Poe2Offsets.cs edits for this block: the current values are the best single guess for everything except the
AreaInstance pointer block, which `--recover` brute-forces live in seconds.

## Economy / items (4c2)

| Offset | Old | 1.0 candidate | Confidence | Evidence |
|---|---|---|---|---|
| ServerData.League (std::wstring) | 0x2160 | **0x22E0** (edited) | medium | the "Connecting to instance server at {}:{}" function (0.5.5 0x14212D3B0 -> hotfix 0x1424FB2D0) copies the wstring with MOVUPS/MOV at 0x2160 -> 0x22E0; 0x14194B8E0 -> 0x141BEBDA0 shows 0x2160 -> 0x21E0 for another struct. ServerData grew 0x180 bytes ahead of this field. |
| ServerData.PlayerServerDataVec | 0x48 | 0x48 | low-medium | 1,360 identity votes in functions also using 0x320 |
| ServerDataStructure.PlayerInventoriesVec | 0x320 | 0x320 | low | 629 identity votes (but 0x330 seen 64x); ServerData grew, so check live |
| Inventory TotalBoxesX / ItemListVec | 0x150 / 0x170 | 0x150 / 0x170 | low | identity votes only, no struct-specific anchor |
| Mods Identified/Rarity/Implicit/Explicit/Enchant | 0x90/0x94/0xA0/0xB8/0xD0 | unchanged | low | identity votes only |
| ModArrayStruct stride / row ptr | 0x40 / 0x28 | unchanged | low | not checked statically |
| Stack.Count / RenderItem.ResourcePath | 0x18 / 0x28 | unchanged | low | too common to vote on |

### Economy notes (from the 6 AM task, still true)

Every patch resets the economy. Day-1 poe.ninja has no or junk prices for chase uniques, currency ratios are
warped, so never re-tune anything in divines or exalts from launch-day prices. Hideout rewards tier by unique
price RANK (top 3% T0, top 15% T1) using max(live rank, reference rank from the last ENDED league,
`price_reference.json`).

### 1 PM live checklist (economy)

1. `POE2Radar.Research --league`: must print the new league name exactly as poe.ninja/poe2scout spell it. If it
   reads garbage at 0x22E0, try 0x2160 (old) and report.
2. `POE2Radar.Research --inventory --itemmods`: inventory grid sizes sane (main 12x5), items list mods.
3. Dashboard price status: poe.ninja index-state `economyLeagues` must list the new league (can lag hours).
4. `publish\config\price_reference.json` exists; Mageblood/Headhunter rank T0.
5. Loot "div" labels will read low and jumpy for days: expected, not a bug.
6. PriceBook ExchangeTypes: Verisium/Ritual/Idols etc. may be renamed or gone; new categories (castle reforging
   material) may be missing.
7. Name tables vs 1.0: entity_names.json, known_mods.json, item-mod JSONs, atlas_maps.json / world_areas.json
   (Acts 5-6, removed Interludes).

## Atlas + player hideouts (4b2)

Anchor: the atlas node constructor in the hotfix build is **FUN_140cbbd50** (vtable 0x1435C6478; it references
"Data/Balance/EndgamePlayerHideoutRewards.dat" and "Data/Balance/WorldAreas.dat"). Two node readers that
reference "Corrupted|CorruptionNexus|Data/Balance/WorldAreas..." align across builds: 0.5.5 0x140B5A520 ->
hotfix 0x140CBD260 and 0x140B6BB80 -> 0x140CF6DF0. Node-specific fields moved **+0x28** uniformly; the
UiElement base did not move.

| Offset | Old | 1.0 candidate | Confidence | Evidence |
|---|---|---|---|---|
| AtlasNode.GridPos | 0x320 | **0x348** (edited) | high | aligned `MOV:320 -> MOV:348` in FUN_140cbd260; ctor copies the grid qword from its argument to +0x348 |
| AtlasNode.Flags (u8) | 0x32F | **0x357** (edited) | high | aligned `MOVZX/TEST:32F -> 357` 4x in both readers |
| AtlasNode.HideoutOwner (std::wstring) | 0x3B0 | **0x3D8** (edited) | high | ctor zero-inits a wstring at 0x3D8..0x3F8 (cap 7) and later assigns it |
| AtlasNode.HideoutReward (row) / file | 0x3D0 / 0x3D8 | **0x3F8 / 0x400** (edited) | high | ctor resolves the EndgamePlayerHideoutRewards row into +0x3F8 and the refcounted .dat file into +0x400 |
| AtlasNode.MapNodeId | 0x300 | **0x328** (edited, +0x28) | low | +0x28 rule; but the ctor stores a WorldAreas row at 0x320 and its .dat file at 0x328 (keyed by a u16 from the packet). If 0x328 reads a pointer, try 0x320 or the packet u32 at 0x350 |
| AtlasNode.State / Biome / Completion / ContentVec | 0x32C / 0x32E / 0x339 / 0x350 | +0x28 expected (0x354 / 0x356 / 0x361 / 0x378) | low | not edited; ctor writes bytes at 0x354..0x361 |
| AtlasNode DataStatus (nodeData, via +0x10 -> +0x20) | 0x2CF | not found statically | n/a | live `--atlas-statusdiff` |
| AtlasGraph.ConnectionsVec (canvas) | 0x590 | 0x590 or 0x598 | low | votes 0x598 (61) vs 0x590 (45), no canvas-specific anchor; not edited |
| UiElement fields | see above | unchanged | medium | |
| AtlasPanel.UiRootChildIndex, HideoutRewardRow Id/Name, row stride | 21 / 0x00 / 0x1E / 0x5A | not static | n/a | data, live probes only |

Poe2Atlas.cs logic was not touched (the 12:30 session owns it). 1.0 adds new atlas boss content (league
castles/fortresses, new pinnacle bosses): boss-like map codes missing from the 0.5 `atlas_maps.json` show as kind
"New Boss" (Poe2Atlas.NewBossHints). Once 1.0 map data exists, add the real codes to `atlas_maps.json` and tighten
NewBossHints.

## Mod tables (4d)

`resources/poe2-data/regenerate.py` (mentioned in CLAUDE.md) does not exist in the repo (still missing on
2026-12-11; the whole `resources/poe2-data` folder is absent). The item-mod JSONs need regenerating once community
data for 1.0 exists. Nothing was downloaded.

## Live validation after login (in this order)

```
POE2Radar.Research --recover          # AreaInstance pointer block (LocalPlayer/ServerData/entities/terrain)
POE2Radar.Research --verify-fields    # terrain, area info, UI root, camera
POE2Radar.Research --vitals           # Life HP/Mana/ES
POE2Radar.Research --league           # ServerData.League 0x22E0
POE2Radar.Research --inventory --itemmods
POE2Radar.Research --atlas-hideouts   # Atlas open: owner 0x3D8 / reward 0x3F8
POE2Radar.Research --atlas-graph      # GridPos 0x348, ConnectionsVec 0x590/0x598
POE2Radar.Research --atlas-readnodes  # MapNodeId / Flags
POE2Radar.Research --atlas-statusdiff # after one map on a fresh atlas: DataStatus
```

## Tools left behind

`Downloads\Ghidra\scripts\DumpDispFingerprints.java`, `DerefChains.java`. Scratch analysis scripts (prop.py,
grp.py, pair2.py) were in the session scratchpad and are not kept; rerun the dumps and re-derive if needed.
