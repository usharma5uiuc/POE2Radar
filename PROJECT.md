# PROJECT (handoff)

Goal: optimization pass on POE2Radar (fork `usharma5uiuc/POE2Radar`, branch `optimizations`).
Spec: `..\POE2Radar_OPTIMIZATIONS.md` (sections 1 = dependency map, 7 = order). Scope: optimization
only (section 2, C1-C7, auto-flask removal, actionable messages). Features 5.2-5.5 and the offset
health check / patch detection / `--recover-all` are deferred.

Rules: repo `CLAUDE.md`. No game-memory writes, no injection, no input. Never push a `v*` tag. No PRs
to upstream `Sikaka/POE2Radar`. One logical change per commit, `dotnet build -c Release` after each
(TreatWarningsAsErrors). Commits use the repo-local noreply identity.

Key files: `src/POE2Radar.Core/MemoryReader.cs`, `Game/Poe2Live.cs` (reader), `src/POE2Radar.Overlay/
RadarApp.cs` (render loop `Run`/`Tick`, world loop `WorldTick`), `Overlay/OverlayWindow.cs` (present
path), `Web/ApiServer.cs` (`/state`, settings, write guard), `Core/Pathfinding/*`,
`Overlay/Navigation/*`.

Handoff docs: `PROGRESS.md` (done/next), `CONTEXT.md` (decisions), `HANDOFF_FEATURES.md` (remaining features,
ordered with estimates), `OFFSET_RECOVERY_PLAN.md` (stages 1-3 + OR error codes), `HANDOFF_RE.md` (Ghidra/MCP).
Optimization spec: `..\POE2Radar_OPTIMIZATIONS.md`.
