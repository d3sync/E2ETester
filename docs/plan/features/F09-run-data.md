# F09 — Run data and automatic fixtures

See [Run data](../../run-data.md) for the package contract, workflow and runnable sample.

## Engine

The package declares fixtures by saved query ID. Resolve dependencies before consumers and reject cycles with a path. Automatic resolution uses a read-only account. Use driver parameters for claims, earlier passing responses and other entries. Preserve JSON types in request bodies, preparation and comparisons. Keep manual per-case selections separate.

The run journal holds the query fingerprint, executed query, result, selection, time and state for each revision. Restore this evidence on resume. A missing prerequisite leaves an entry unresolved. Failed, truncated and invalid-cardinality results block the entry. Neither state can supply a bound value. Never send a request missing its run data.

Reloading or replacing a row creates another revision. Dependent entries become stale. A completed case listed in `staleAfter` invalidates the named fixture. Only automatic first-use entries refresh without confirmation. Each attempt references specific revisions, including for verification after a reload.

## Acceptance checks

| # | Behavior | Exercise |
| --- | --- | --- |
| 1 | Five cases reuse one query | `RunDataTests.Run` checks query count and evidence |
| 2 | Resume retains the selection | `RunDataTests.Run` reopens journal snapshots |
| 3 | Two rows block a single lookup before HTTP | `RunDataTests.Run` checks attempt count and report reason |
| 4 | Confirm a choice and preselect it next run | `--run-data-exercise` checks both dialogs and readiness |
| 5 | Resolve parents first and reject cycles | `RunDataTests.Run` checks parameters and cycle path |
| 6 | Combine three binding sources | `RunDataTests.Run` checks the echo response |
| 7 | Preserve number, null and escaped path | `RunDataTests.Run` checks typed body and URL |
| 8 | Retain historical revisions | `RunDataTests.Run` checks original attempt references |
| 9 | Reload a stale automatic entry | `RunDataTests.Run` uses case completion. `SeedTests` checks invalidation after seed application. |
| 10 | Preserve manual fixtures and report shape | `tools/test_run_data.py` compares a normalized 1.8 demo report to the 0.8.6 reference |
| 11 | MCP handles three policies and permissions | `tools/test_mcp.py` exercises stdio and CLI selection before a case-scoped seed |
| 12 | Preserve provider values | `RunDataTests.Typed` runs in SQLite and both Docker suites |
