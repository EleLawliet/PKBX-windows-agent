# PKBX Station Agent — Windows

The station agent for PCs, sim rigs and VR stations in pkbx arenas (platform
`windows`). It keeps the PC locked until the desk charges a session, opens it
for that session, launches the arena's games, and locks again on its own at the
end time.

Sibling of the Android TV kiosk (`EleLawliet/PKBX`): same protocol, same rules,
same acceptance test (`device-sim conformance`).

## Status

Design and plan only. Implementation follows the plan task by task.

- Design: [docs/superpowers/specs/2026-11-23-windows-agent-design.md](docs/superpowers/specs/2026-11-23-windows-agent-design.md)
- Plan: [docs/superpowers/plans/2026-11-23-windows-agent.md](docs/superpowers/plans/2026-11-23-windows-agent.md)

## Contract

pkbx's device kit (`protocol.md`, `simulator.md`, `device-sim.mjs`) is
internal. Put your copy in `docs/vendor/`; git ignores it.

## Requirements

- Windows 10/11 for the service and the shell; the class libraries build anywhere.
- .NET 10 SDK.
- Node.js 20+ to run `device-sim` for the acceptance test.
