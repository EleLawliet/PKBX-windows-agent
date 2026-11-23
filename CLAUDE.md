# Working on this repo

- Read first: `docs/vendor/protocol.md` (the contract; ask for it if missing),
  then the spec and the plan in `docs/superpowers/`.
- Implement the plan one task at a time, tests first, `dotnet test` green and a
  commit per task. Tick the plan's checkboxes as you go.
- `Pkbx.Protocol` is a 1:1 port of `core-protocol` in the `EleLawliet/PKBX` repo
  (Kotlin). Keep class names and test cases aligned; when behaviour differs, the
  protocol document decides, then fix both.
- Never commit `docs/vendor/`, credentials, device state files or real arena data.
- Windows hardening (Shell Launcher, Assigned Access, kiosk account, policies) is
  configuration done with Microsoft's tools, not code in this repo.
- Docs in Spanish, code and commit messages in English.
