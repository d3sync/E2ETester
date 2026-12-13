# OpenSearch connections, searches and seeding

Use a dedicated test cluster. The tester uses the OpenSearch REST API and create-only bulk indexing. Elasticsearch 7-compatible clusters use the same REST calls, but the live suite covers OpenSearch. No search client library is required.

## Try the sample

Run `dotnet build --configuration Release` and then `./Test-Databases.ps1 -AgentTests` on Windows with Docker, Python and `jsonschema`. This starts disposable services on random loopback ports, creates a source index with a keyword subfield, runs [the sample](../samples/generic/opensearch-seed.jsee) through MCP and CLI, and removes the containers. The harness tests an interrupted host and checks the final report against the schema.

For a manual run, start the HTTP echo server with `dotnet run --project tests/E2ETester.IntegrationTests --configuration Release -- --serve`. Use an isolated cluster containing a concrete `demo-template` index with `qty` mapped as long and `seed` as text with a keyword subfield. Use an empty target period or an index with that same mapping.

1. Open **Tools → OpenSearch connections**. Enter alias `demo-search` and the local origin. Test the connection and confirm the cluster name and version.
2. Select **Allow seeding on this connection** and enter `demo-events-*` under writable indices. Save the connection. An empty list permits no writes. A wildcard alone is invalid. Add protected server names to `protected-hosts.txt` in the workspace, one per line.
3. Import the sample and choose **Seeds → Review and apply**. Check the cluster, index, any proposed index creation, aliases, final IDs and resolved source. Applying the seed creates one recent reading. The HTTP case echoes the ID and index.
4. Choose **Restore changes** or finish. Inspect `run.seedEvents`. Created indices and aliases remain. Cleanup does not reverse worker actions or changes in other systems.

## Connection settings

Use HTTPS and system trust by default. To trust a local CA, enter its PEM file path. For a self-signed server choose **Test connection**, check the displayed SHA-256 fingerprint independently and explicitly accept it. Test again and save. A changed pin fails validation. HTTP outside loopback requires explicit opt-in and exposes credentials in transit. Redirects are disabled.

Authentication supports `none`, `basic` with username and password, and `apiKey` with the encoded key. Desktop credentials stay in memory unless **Remember** is selected. Remembered profiles are protected for the current Windows user. Clear Remember and save to remove the stored entry. Exported templates omit the username, secret, trust exceptions and write permission. Keep the template local because it contains the server address.

For [MCP and CLI](mcp.md), add `searchConnections` to the local host file. Each entry uses `alias`, `url`, `authentication`, `username` if basic, `secretEnvironmentVariable` for the password or key, `allowSeeding` and `writablePatterns`. Optional fields include `caFile`, `certificateFingerprint` and `allowHttp`. Set `protectedHosts` globally. Confirm the full seed definition before listing its fingerprint under `approvedSeeds`. Host and connection write flags default to false.

## Document contract

- Package 1.9 uses `seeds` with `kind` set to `openSearch`. Each seed has an ID, title, connection alias, tag, concrete index and 1–500 documents. Put the required seed IDs on the case. Default scope is `run`. Use `case` for per-attempt cleanup or `cleanup` set to `manual` for explicit desktop cleanup.
- Document IDs use letters, digits, underscores and hyphens. The final ID joins the tag, twelve characters of the run ID and the document ID. The tester adds the tag under `tagField`, default `seed`. Use a keyword field or a `.keyword` subfield for exact tag searches.
- Values may bind data, identity claims and case responses. Whole bindings preserve JSON types. Time uses one UTC instant fixed for the reviewed plan. Offsets support minutes, hours, days and calendar months. Examples include `{{now-5m}}`, `{{now+2h}}`, `{{now-1d}}`, `{{now-1M|yyyyMM}}`, `{{now|yyyy.MM.dd}}`, `{{now|epochMillis}}` and `{{now|epochSeconds}}`.
- Only a concrete matching index can receive writes. If missing, `ensureIndex.copyFrom` must name an existing concrete index. The tester copies mappings and settings, omits server-generated metadata and adds the requested aliases. Without a valid source it stops before writing.
- Optional `routing` applies to document operations. Set `refresh` to `true` (default), `wait_for` or `false`. With `false` a search may lag. Optional `verify` takes a search object and `expectHits`. Verification runs once after indexing. Poll a downstream database check if a worker needs time.
- Use `{{data.events.reading._id}}` and `{{data.events._index}}` after successful application.

## Recovery

The Windows-protected seed journal records the resolved plan before writes. The tester checks every bulk result. A failed item triggers cleanup of successful creates. Rejected IDs, including collisions, are skipped. A failed verification also triggers cleanup. Reports include cluster name, alias, index, creation status, resolved sources, per-item statuses and cleanup outcomes. Keep source values synthetic.

After interruption, reopen the same workspace and profile. Review the recorded IDs and choose **Restore changes**. The tester checks cluster and index UUIDs. Missing documents count as cleaned. Confirmed creations with changed sequence numbers are removed with a note. An unconfirmed write with different source data requires inspection. Refresh and search verify cleanup. No index deletion or delete-by-query is used.

For older leftovers select an OpenSearch seed and choose **Find seeded documents**. Review up to 500 matches per tag across the writable indices of that connection. The list shows the source date when available. Select specific rows and confirm their IDs. The tester rechecks tags and uses sequence and primary-term conditions. Repeat the search if more matches remain.

Cleanup treats a missing index on the original cluster as already absent and records a note. A replacement index with a different UUID blocks cleanup.

## Saved searches

For version 0.9.0 and package 1.9, open **Tools → Saved searches and checks** before starting a run. Edit the two JSON arrays, then save them. The top list belongs to the package and the bottom list belongs to the selected case. **Add search** and **Add check** insert editable examples. Under **Edit package → Run data and bindings**, pick a saved search as the source for a new fixture.

[The read-only sample](../samples/generic/opensearch-read.jsee) uses one reading created by [the seeding sample](../samples/generic/opensearch-seed.jsee). For a manual trial keep that seed active in its original workspace, open the read package in another workspace with read-only access to the same test cluster, and start the demo echo server. After verification, restore the original workspace's seed. For an automated trial run `./Test-Databases.ps1 -AgentTests`. The harness switches to a read-only configuration before running the read package.

Each `searches` entry supplies `id`, `connectionRef`, `index` and an object `body`. The index may be a concrete name, alias or pattern. The default timeout is 30 seconds, configurable from 1 to 600. The default hit limit is 100, configurable from 1 to 10,000. The tester caps the requested size and asks for an exact total. Use `size` zero for aggregation-only searches. Keep credentials and cluster addresses in local connection settings.

Body values can bind `{{data.item.id}}`, `{{case.create./id}}`, identity claims or UTC time. Whole bindings keep their JSON types. A check can also bind `{{response./id}}` and selected SQL fixture values. Keys and index names cannot contain bindings. Use named inputs for a run fixture, which resolves independently of the current HTTP response.

### Use a hit as a fixture

Declare `data` with `kind` set to `fixture` and exactly one of `searchId` or `queryId`. Choose `single` to require exactly one matching hit, `first` with a deterministic sort, or `choose` to select a hit. For any fixture policy, narrow the search or raise the hit limit if the captured result is truncated. Checks can still compare exact totals. Use `rememberBy` with `_index` and `_id` to distinguish hits across indices. The tester records the submitted search and selection with the revision.

Use `{{data.reading.qty}}` for a top-level source value or `{{data.reading./_source/device/name}}` for a nested value. Use JSON Pointer escaping for keys containing slashes or tildes. Hit metadata includes `_id` and `_index`.

### Check the selected attempt

Each case can declare `searchChecks`. Set `searchId` and `kind`, optionally a unique `id` and `required` (default true). Required checks remain inconclusive until verified. Select **Verify database and search checks** in the desktop, or use the [MCP verification tool](mcp.md#saved-opensearch-reads).

| Kind | Comparison |
| --- | --- |
| `hitCount` | Exact total against a non-negative integer in `expectedJson`, independent of the page size |
| `hitExists` | At least one matching hit |
| `hitAbsent` | Zero matching hits |
| `valueEquals` | JSON equality at a pointer into the first hit or `/aggregations/...` |

For `valueEquals`, set `pointer` to a path such as `/_source/device/name` or `/aggregations/sumQty/value`. Supply JSON text in `expectedJson`, including JSON quotes for strings, or use a whole data binding. A missing pointer fails the check. A timeout, partial response, unavailable connection or wildcard matching no indices is inconclusive.

`pollTimeoutSeconds` defaults to zero for a single search and allows up to 600 seconds. `pollIntervalMilliseconds` defaults to 1000 and accepts 100–60000. Only a mismatch triggers another search. The tester reuses the attempt's data revisions and response and keeps one clock instant across polls. Each result appears in `run.attempts[].searchEvidence` in report 1.12. The latest result determines that check's verdict. Results include source values, so treat exported evidence as sensitive.
