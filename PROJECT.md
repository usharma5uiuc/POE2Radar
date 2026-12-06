# PROJECT (handoff)

Goal: optimization pass plus the `HANDOFF_FEATURES.md` features on POE2Radar (fork
`usharma5uiuc/POE2Radar`, branch `optimizations`, mirrored to `main`). Spec: `..\POE2Radar_OPTIMIZATIONS.md`.
Both are done in code; what remains is in-game verification ([L] items in `PROGRESS.md`).

Rules: repo `CLAUDE.md`. No game-memory writes, no injection, no input. Never push a `v*` tag. No PRs
to upstream `Sikaka/POE2Radar`. One logical change per commit, `dotnet build -c Release` after each
(TreatWarningsAsErrors). Commits use the repo-local noreply identity.

Key files: `src/POE2Radar.Core/MemoryReader.cs`, `Game/Poe2Live.cs` (reader), `src/POE2Radar.Overlay/
RadarApp.cs` (render loop `Run`/`Tick`, world loop `WorldTick`), `Overlay/OverlayWindow.cs` (present
path), `Web/ApiServer.cs` (`/state`, settings, write guard), `Core/Pathfinding/*`,
`Overlay/Navigation/*`. Feature files: Core `Game/OffsetHealth.cs`, `OffsetOverrides.cs`, `OrCodes.cs`,
`CampaignGuide.cs` + `campaign_progression.json`, `TerrainHeightGrid.cs`; Overlay `RadarApp.Control.cs`
(Control Center API), `RadarApp.Recover.cs` (Research child jobs), `RadarApp.Campaign.cs` (campaign exits + rewards, leveling HUD), `RadarApp.Preload.cs` (preload alerts; reader in Core `Game/PreloadReader.cs`), `LogTee.cs`;
Research `RecoverAll.cs`, `TerrainHeightProbe.cs`, `RewardHunt.cs` (`--reward-hunt`, quest/passive-point diff), `RewardRefs.cs` (`--reward-refs`), `PreloadProbe.cs` (`--preload`, `--preload-files`). `publish.ps1 main` builds `publish\` + `publish\research\`.

Handoff docs: `PROGRESS.md` (done/next), `CONTEXT.md` (decisions), `HANDOFF_FEATURES.md` (remaining features,
ordered with estimates), `OFFSET_RECOVERY_PLAN.md` (stages 1-3 + OR error codes), `HANDOFF_RE.md` (Ghidra/MCP).
Optimization spec: `..\POE2Radar_OPTIMIZATIONS.md`.
