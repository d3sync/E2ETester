# Run data

For [OpenSearch fixtures](opensearch.md#saved-searches), specify `searchId` in place of `queryId`. A hit provides `_id`, `_index` and top-level source fields. For nested fields use a JSON Pointer such as `{{data.reading./_source/device/name}}`. The same selection, revision and invalidation rules apply.

A package using schema 1.9 can read a row once and share it across cases. To run [the sample](../samples/generic/run-data.jsee) with a disposable SQLite database and local demo server, run `python tools/test_run_data.py` after a Release build. The first request echoes an item and verifies it against the database. The second uses the same revision.

## Declare a fixture

```json
{
  "queries": [
    { "id": "items", "connectionRef": "demo-sqlite", "provider": "sqlite",
      "sql": "SELECT id, name FROM demo_fixture ORDER BY id" }
  ],
  "data": [
    { "id": "item", "kind": "fixture", "title": "Demo item",
      "queryId": "items", "select": "choose", "rememberBy": ["id"],
      "resolve": "firstUse", "staleAfter": ["edit-item"] }
  ]
}
```

The example is a package fragment. Replace `edit-item` with the ID of a case that changes the item. Each ID uses letters, digits, underscores or hyphens. Use **Edit package → Run data and bindings** to add an entry from a saved query, select a policy or append a binding to the current URL.

| Policy | Result |
| --- | --- |
| `single` | Exactly one row must match. |
| `first` | Select row zero. Use `ORDER BY` to guarantee a stable order. |
| `choose` | Confirm a row in the result grid. Optional `rememberBy` columns preselect a unique matching row in the same workspace, API origin, package and entry. |

Use a single read-only SELECT. Automatic queries reject comments, batches and write statements. SQLite opens the file read-only. For other providers, grant the account read-only access and mark **Read-only account** in connection setup. SQL text checks cannot establish the permissions of stored functions. Review the package before opening it with saved connections. The agent also requires `allowSavedQueries`, exact `savedQueries` definitions and configured database aliases.

## Bind values

- Use `{{data.item.id}}` in paths, enabled query fields, headers and form values. Paths are percent-encoded. In JSON, use a whole string value to retain numeric, boolean and null types.
- Use the complete marker in assertion `expected` or database `expectedJson`. Text assertions use the cell text. In `keyJson` or `valueJson` use a JSON string such as `"keyJson": "\"{{data.item.id}}\""`.
- Driver parameters can read a named entry, an earlier passing response (`{{case.create./id}}`) or a scalar JWT claim (`{{identity.reader.sub}}`). Bindings in SQL are forbidden. A fixture query cannot depend on the current response or manual row.
- A manual `{{fixture.id}}` still requires per-case selection. A request can combine it with run data and prior responses.

## Resolve, inspect and reload

`firstUse` resolves dependencies when needed. `runStart` requests early resolution. A failed, empty, ambiguous or truncated query cannot supply a row. A missing connection or earlier case leaves the entry unresolved. Correct the prerequisite and use **Resolve**. Cases that bind an entry always need it, even with `required` set to false. Unrelated cases remain available.

Open **Tools → Run data** to inspect states, usage and query evidence. Choose **Reload** to query again, or **Choose another row** to change the selection from existing results. Both preserve earlier revisions. A changed parent makes dependent entries stale. Completing a case named in `staleAfter` also makes the entry stale. Automatic `firstUse` selections refresh on demand. Reload other stale entries explicitly.

Report 1.12 stores `run.data` and `run.attempts[].dataSources`. The evidence includes the resolved parameters and returned rows. Share reports only with people allowed to see them. Connection credentials stay local.

## Unattended execution

See [MCP tools](mcp.md). For CLI choices use `--data item=id:2`. Repeat the option for distinct entries. Missing or ambiguous choices leave cases incomplete and return exit code 2.
