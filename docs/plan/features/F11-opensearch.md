# F11 · OpenSearch connections, document seeding and reads

[Guide](../../opensearch.md) · [Sample](../../../samples/generic/opensearch-seed.jsee)

Step 3 adds local credentials and trust settings, reviewed bulk creation, verification, published IDs and recovery. Step 4 covers saved searches as fixtures and polling checks.

Run `./Test-Databases.ps1 -AgentTests` and `./Test-Databases.ps1 -MariaDb -AgentTests` after a Release build. The default suite uses a disposable loopback node with security disabled and an ephemeral TLS server. Run `./Test-Resilience.ps1 -SearchOnly` to exercise the [secured node](../../testing.md#cluster-and-recovery-validation) with a private CA, certificate pin and separate reader account.

| Acceptance criterion | Test |
| --- | --- |
| 1. Tagged document searchable immediately | SearchTests.LiveAsync create, mapping copy, tag and term verification |
| 2. Cleanup and evidence | LiveAsync restart recovery, retained index and missing-index recovery, test_mcp.py report check |
| 3. Run isolation | LiveAsync changed sequence and other run preserved |
| 4. Permission before network | SearchTests.LocalAsync pattern refusal checks the listener |
| 5. Invalid index names | LocalAsync validation and test_mcp.py validate_package |
| 6. Copy mapping and aliases, retain index | LiveAsync copied keyword field, alias, creation audit and post-cleanup metadata |
| 7. Failed bulk item | LiveAsync mixed valid and invalid quantities and compensation |
| 8. Existing ID | LiveAsync collision preserves original source and returns 409 |
| 9. Process termination | test_mcp.py kills the host after indexing, reopens and restores |
| 10. UTC offsets and index dates | LocalAsync month rollover, fixed epoch and five-minute offset |
| 11. Self-signed certificate | LocalAsync rejection and explicit SHA-256 pin |
| 12. Disposable container | Test-Databases.ps1 and LiveAsync assert the isolated cluster name |
| 13. MCP approvals | test_mcp.py checks host flag, fingerprint, writable pattern and operation replay |

The desktop `--seed-exercise` smoke opens the connection editor and checks the cluster and composed ID in the review dialog. Test both themes with `--smoke=<file.png>` and optional `--dark`.

## Step 4 acceptance coverage

[Read sample](../../../samples/generic/opensearch-read.jsee) · [Search guide](../../opensearch.md#saved-searches)

| Requirement | Coverage |
| --- | --- |
| Saved JSON definitions, alias and pattern reads, typed values, no bindings in keys | SearchReadTests.Run, SearchTests.LiveAsync, tools/test_mcp.py |
| Hits as fixtures, nested pointers, typed fields, selection and hit limits | SearchReadTests.Run and CLI sample |
| All four check kinds, first-hit and aggregation pointers | SearchReadTests.Run, live read-only sample and SearchTests.LiveAsync missing-index guard |
| Bounded polling without repeating the HTTP request, revision history and interruption-safe evidence | SearchReadTests.Run checks one send, two polls, frozen values and report reload |
| Read permission independent of seeding | tools/test_mcp.py denies missing or edited approvals and runs MCP and CLI with seeding disabled |
| Package 1.9 and report 1.12 | tools/test_mcp.py validates the read sample, CLI report and check pointers |
| Desktop editor and selection | `--run-data-exercise` in light and dark themes |
