# Database seeds

A seed prepares test data for a run or one case. Opening a package or starting a run leaves the database unchanged. A missing, failed or uncertain seed blocks the request. Use a dedicated disposable database and the least privileges needed for the planned operations.

## Try the SQLite example

1. Start the local demo HTTP server on port 5188 and load the desktop database demo to create `demo_fixture`. Keep the absolute path to the demo database.
2. Import [database-seed.jsee](../samples/generic/database-seed.jsee). In Query Studio connect `demo-sqlite` to that file. Clear the read-only setting and select **Allow seeding on this connection**. This local setting defaults to off. Keep separate read-only aliases for automatic fixtures.
3. Open **Seeds**, choose **Review and apply**, and check the bold destination, tag, resolved values and cleanup. Cancel leaves the database untouched. Apply creates one row and publishes `{{data.example.item.id}}`. Send the case to echo its generated ID.
4. Choose **Restore changes** or finish. Verify the inserted row is absent and the two demo rows remain. Review `run.seedEvents` and `run.data` in the report.

For unattended testing see [MCP and CLI](mcp.md). For desktop host protection put one server name per line in `protected-hosts.txt` in the workspace. Review aliases and alternate names separately. Local name checks cannot identify every production endpoint.

## Write a seed

Use the package editor to add a step. Query Studio can use a selected row as a starting point. Remove generated columns and replace private or unique values before saving. For advanced settings edit the [package JSON](../schemas/test-package.v1.9.schema.json).

- Give each database seed a unique ID across fixtures and seeds. Put its `tag` in test values so the team can find them. Each case lists required seed IDs in order.
- `insert` creates one row. Set `values` and either a single generated primary key name or `key` as an array of identifying column names from the values. A later step can use `{{data.seedId.stepId.id}}`.
- `update` supplies a non-null equality `key` and columns to `set`. The match count defaults to one. Explicit `rows` greater than one requires primary keys. Key columns cannot be changed.
- `sql` supports one parameterized `INSERT INTO … VALUES` or `INSERT INTO … SELECT` with simple column projections. Project a bound key or unused label directly into the insert. Supply a matching `cleanup` with `DELETE FROM table WHERE column = @key` and the same typed parameter. Multiple inserted rows require a primary key.
- Version 0.9.0 also accepts a parameterized `UPDATE` by equality key, optionally joined to one source. Use `t` for the target and `s` for the source. Assign parameters or source columns. The target key must identify exactly the declared number of rows before the join. Keep primary keys unchanged. Use lower-case PostgreSQL target identifiers.
- Optional `precheck` and `verify` name a saved query using `queryId` and expect `rowAbsent` or `rowExists`. Select identifying columns first. SQL `outputs` names a one-row saved query. Use the same alias, simple SELECT columns and optional equality or IS NULL conditions joined by AND. Function calls and nested SQL are excluded because prechecks run on the write connection before approval.
- Supply values as JSON scalars or typed objects such as `{"type":"int64","value":"42"}`. Types include string, int64, decimal, boolean, guid and dateTimeOffset. Whole values can reference data, identity claims, case captures or UTC `{{now}}` with offsets like `{{now-5m}}`. The review fixes the time. Keys generated during the transaction resolve as each step completes.
- Default scope is `run`. Use `case` to restore after the attempt and any database verification. A fixture listing this seed in `staleAfter` becomes stale on apply and cleanup.

## SQL cleanup example

For PostgreSQL and SQLite use `UPDATE demo AS t SET label=s.label FROM source_rows AS s WHERE t.id=s.id AND t.id=@id`. For SQL Server use `UPDATE t SET label=s.label FROM demo AS t JOIN source_rows AS s ON t.id=s.id WHERE t.id=@id`. For MySQL and MariaDB use `UPDATE demo AS t JOIN source_rows AS s ON t.id=s.id SET t.label=s.label WHERE t.id=@id`.

Use `UPDATE demo SET label=@original_label WHERE id=@id` for cleanup. Bind `id` identically in both parameter lists. The tester supplies each `@original_column` from protected storage. Set both `expectAffected` values to the exact count. Cleanup adds each recorded key to the predicate and verifies the result. Use one statement per step. Batches, arbitrary predicates and changes to existing rows by deletion are rejected.

## Recovery and evidence

The Windows user’s protected workspace records the plan before writing and keeps original column values locally. Each seed uses a fresh transaction. SQLite uses native storage values, SQL Server and PostgreSQL use driver types, and MySQL and MariaDB retain the driver's actual boolean or numeric representation of tiny integers. The recovery store distinguishes decimals, GUIDs, timestamps, text, bytes and SQL NULL. MySQL requires InnoDB and repeatable read, disables pipelining and locks rows with `FOR UPDATE`. Other providers use serializable transactions. Later HTTP calls are outside the transaction.

After a crash reopen the same workspace under the same Windows account with the original profile. Inspect recorded keys and use **Restore changes**. Never repeat an uncertain application. A missing protected record blocks finish until the original workspace is restored. Restore proceeds newest first, including preparations. Failed verification triggers cleanup. Manual cleanup blocks normal desktop and MCP finish until explicitly requested. The CLI treats `--allow-seeding` as approval to clean up even manual seeds, including case-scoped seeds after each attempt. A missing row is recorded as absent.

Cleanup compares inserted rows and the updated columns before undoing them. A conflict rolls back the seed cleanup. Review the rows and retry, or acknowledge a confirmed conflict in the desktop and handle **every step** of that seed manually. The report retains the conflict. For structured updates only, use `restore` set to `always` when an API is expected to change those columns. It allows overwriting intervening edits and records the replaced values. Original update values remain in protected recovery storage. Reports contain resolved step values, keys and outputs, so use synthetic data.
