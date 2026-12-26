# Documentation

| Path | Content |
|---|---|
| `design/themis-foundation-design.md` | Snapshot of the Themis Foundation Design: principles, kernel domain model, the core rules, the decision log |
| `design/themis-phase-0-specification.md` | Snapshot of the Themis Phase 0 Specification: entity attributes, state machines, posting profile, invariants |
| `design/themis-build-brief.md` | Snapshot of the Themis Build Brief: stack, repository layout, database roles, the current milestone |
| `development.md` | Local development: toolchain, the compose stack, migrator, tests, database roles, telemetry |
| `operations-notes.md` | Four facts for whoever runs an installation: migrations that can block a large ledger while they run, suspending, the recovery path, `pg_dump` under row-level security (D-80, H1-8). Not the operations guide, which is still to be written |
| `kpi/stock-value.md` | The stock value KPI, version 1: the definition the view `reporting.stock_by_warehouse` serves (D-54, I-15), its owner and its change log |
| `development/test-seams.md` | The register of everything that exists only for development and tests, with how each part stays out of production (Build Brief, Test seams) |
| `milestones/milestone-1.md` | The milestone 1 acceptance map: every checklist item of the Build Brief with the tests that prove it, or the manual steps for the start-up item |
| `../db/invariants/README.md` | The invariant queries, one file per checkable invariant, run by the tests and later by the production nightly check |
| `../CONTRIBUTING.md` | How to contribute: the Developer Certificate of Origin sign-off (D-36), the local checks, the pull request rules |
| `../CLAUDE.md` | Ground rules for the build session, taken from the brief |
| `../src/Modules/README.md` | How a process module is laid out and what it may reference |
| `../db/bootstrap/01-roles.sql` | The database role model, with its reasoning in the file header |

The snapshots under `design/` are generated from the live documents and are not edited by hand. The live documents
are authoritative; a snapshot is refreshed in its own pull request (label `docs`) whenever the live document changes
in a way the code depends on, and the pull request names the decisions that changed.
