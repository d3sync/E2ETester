# F10 · Reviewed database seeding

[Workflow, supported SQL and recovery](../../seeding.md) · [Runnable sample](../../../samples/generic/database-seed.jsee)

The shared service journals a reviewed seed, runs one transaction, verifies the result, publishes generated keys and restores by key in reverse order. Desktop requires review. Agent hosts require explicit approvals. A blocked prerequisite prevents HTTP dispatch.

## Acceptance checks

`SeedTests.cs` runs on SQLite and through `Test-Databases.ps1` on SQL Server, PostgreSQL and MySQL. Use `-MariaDb` for the MariaDB variant.

| Criterion | Coverage |
| --- | --- |
| 1. Generated key, request and cleanup | SeedTests generated key and recovery, CLI sample in tools/test_mcp.py |
| 2. Linked rows and rollback | SeedTests linked inserts and failing second insert |
| 3. Two columns and external edits | SeedTests restore, conflict, explicit overwrite and acknowledgment |
| 4. Ambiguous update | SeedTests ambiguous key rollback |
| 5. Wrong SQL count | SeedTests wrong SQL count, multi-row insert-select, preservation of a later row, join update and restoration |
| 6. Required cleanup path | SeedTests and tools/test_mcp.py validate_package |
| 7. Local write gate | SeedTests disabled and read-only profiles |
| 8. Process death | tools/test_mcp.py kills and restarts the host after commit, checks pending state and cleans up. SeedTests simulates interrupted commit and missing journal records |
| 9. Leftovers | SeedTests precheck reports matching rows |
| 10. Blocked finish | tools/test_mcp.py checks provisional conflict evidence and successful reconciliation |
| 11. Provider round trips | SeedTests typed originals and report privacy on both provider suites |
| 12. MySQL isolation | DatabaseSeedTarget.Begin checks driver and session isolation on every live transaction |
| 13. MCP approval and deduplication | tools/test_mcp.py checks denied access and one write across restart |
| 14. Compatibility | tools/test_run_data.py runs a 1.8 regression and 1.9 packages without seeds |

Desktop smoke uses `--smoke=<file.png> --seed-exercise` with optional `--dark`. It checks readiness, cancel, apply, restore and the authoring window. Use `./Test-Resilience.ps1 -PerconaOnly` for the [three-node seed and lost commit response tests](../../testing.md#cluster-and-recovery-validation) in `ClusterTests.RunAsync`.
