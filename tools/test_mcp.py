"""Exercise the real MCP stdio protocol with no third-party Python dependencies."""
import json
import pathlib
import sqlite3
import uuid
import os
import queue
import subprocess
import tempfile
import threading
import sys
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

root = pathlib.Path(__file__).resolve().parents[1]
class Api(BaseHTTPRequestHandler):
    calls = 0
    def log_message(self, *args):
        pass
    def do_POST(self):
        body = self.rfile.read(int(self.headers["Content-Length"]))
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.end_headers()
        self.wfile.write(body)
    def do_GET(self):
        Api.calls += 1
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.end_headers()
        self.wfile.write(b'{"ok":true}')

api = ThreadingHTTPServer(("127.0.0.1", 0), Api)
threading.Thread(target=api.serve_forever, daemon=True).start()
base_url = f"http://127.0.0.1:{api.server_port}"
with tempfile.TemporaryDirectory(prefix="e2etester-mcp-") as directory:
    config = pathlib.Path(directory) / "config.json"
    db = pathlib.Path(directory) / "fixture.db"
    with sqlite3.connect(db) as setup:
        setup.execute("CREATE TABLE demo_fixture(id INTEGER PRIMARY KEY, name TEXT, enabled INTEGER)")
    setup.close()
    queries = [{"id": "one", "sql": "SELECT 1 AS id"}, {"id": "many", "sql": "SELECT 1 AS id UNION ALL SELECT 2 ORDER BY id"}]
    config.write_text(json.dumps({"allowSavedQueries": True, "savedQueries": queries,
        "databases": [{"alias": "local-db", "provider": "sqlite", "connectionEnvironmentVariable": "TEST_FIXTURES"}], "workspace": str(pathlib.Path(directory) / "workspace"), "allowedBaseUrls": [base_url], "allowHttp": True, "allowAuthoring": True}), encoding="utf-8")
    command = [sys.argv[1]] if len(sys.argv) > 1 else ["dotnet", str(root / "src/E2ETester.Mcp/bin/Release/net10.0/E2ETester.Mcp.dll")]
    def start_host():
        return subprocess.Popen([*command, "--config", str(config)], env={**os.environ, "TEST_FIXTURES": f"Data Source={db}"}, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
    process = start_host()
    received = queue.Queue()
    def reader():
        for line in process.stdout:
            received.put(json.loads(line))
    threading.Thread(target=reader, daemon=True).start()
    def send(value):
        process.stdin.write(json.dumps({"jsonrpc": "2.0", **value}) + "\n")
        process.stdin.flush()
    def response(identifier):
        while True:
            value = received.get(timeout=15)
            if value.get("id") == identifier:
                assert "error" not in value, value
                return value["result"]
    try:
        send({"id": 1, "method": "initialize", "params": {"protocolVersion": "2025-06-18", "capabilities": {}, "clientInfo": {"name": "integration-test", "version": "1"}}})
        assert response(1)["serverInfo"]["name"] == "E2E Tester"
        send({"method": "notifications/initialized"})
        send({"id": 2, "method": "tools/list", "params": {}})
        names = {tool["name"] for tool in response(2)["tools"]}
        assert {"run_saved_search", "preview_seed", "apply_seed", "list_seeds", "cleanup_seeds", "resolve_data", "list_data", "select_data_row", "prepare_case", "execute_prepared", "get_operation", "get_report", "run_saved_query", "prepare_environment", "restore_environment", "list_preparations"} <= names
        send({"id": 3, "method": "tools/call", "params": {"name": "capabilities", "arguments": {}}})
        result = json.loads(response(3)["content"][0]["text"])
        assert result["ok"] and result["result"]["allowHttp"] and result["result"]["allowSavedQueries"]
        send({"id": 4, "method": "tools/call", "params": {"name": "validate_package", "arguments": {"packageJson": "{}"}}})
        result = json.loads(response(4)["content"][0]["text"])
        assert not result["ok"] and result["error"] == "operation_rejected"
        identifier = 4
        def call(name, arguments):
            global identifier
            identifier += 1
            send({"id": identifier, "method": "tools/call", "params": {"name": name, "arguments": arguments}})
            value = json.loads(response(identifier)["content"][0]["text"])
            assert value["ok"], value
            return value["result"]
        package = {"schemaVersion": "1.2", "id": "protocol-test", "title": "Protocol test", "cases": [{"id": "health", "title": "Health", "request": {"url": "/health"}, "assertions": [{"expected": "200"}]}]}
        action_package = {"schemaVersion": "1.6", "id": "action-protocol-test", "title": "Action protocol", "cases": [{"id": "create", "title": "Create", "request": {"url": "/health"}}], "guidedActions": [{"id": "cleanup", "title": "Cleanup", "request": {"method": "DELETE", "url": "/items/{{case.create./id}}"}}]}
        action_result = call("validate_package", {"packageJson": json.dumps(action_package)})
        assert action_result["cases"] == 1 and action_result["guidedActions"] == 1 and action_result["guidedActionExecution"] == "desktop-only"
        malformed = json.loads(json.dumps(package))
        malformed["cases"][0]["assertions"] = [{"kind": "jsonEquals", "expected": "private-sentinel"}]
        identifier += 1
        send({"id": identifier, "method": "tools/call", "params": {"name": "validate_package", "arguments": {"packageJson": json.dumps(malformed)}}})
        rejected = json.loads(response(identifier)["content"][0]["text"])
        assert not rejected["ok"] and rejected["error"] == "invalid_package_field" and rejected["path"] == "$.cases[0].assertions[0].expected", rejected
        assert "private-sentinel" not in json.dumps(rejected)
        call("save_package", {"packageJson": json.dumps(package)})
        library = call("list_packages", {})
        assert call("get_package", {"packageId": library[0]["id"]})["id"] == "protocol-test"
        run = call("start_run", {"packageJson": json.dumps(package), "baseUrl": base_url})
        fixtures = dict(package, schemaVersion="1.9", queries=queries, data=[
            dict(id=policy, title=policy, kind="fixture", queryId="one" if policy == "single" else "many", select=policy)
            for policy in ("single", "first", "choose")])
        early = json.loads(json.dumps(fixtures))
        early["data"][0]["resolve"] = "runStart"
        early_run = call("start_run", {"packageJson": json.dumps(early), "baseUrl": base_url})
        assert [x["state"] for x in call("list_data", {"runId": early_run["id"]})] == ["resolved", "unresolved", "unresolved"]
        data_run = call("start_run", {"packageJson": json.dumps(fixtures), "baseUrl": base_url})
        data_args = {"runId": data_run["id"]}
        rows = call("resolve_data", data_args)
        assert [x["state"] for x in rows] == ["resolved", "resolved", "unresolved"], rows
        call("select_data_row", dict(data_args, entryId="choose", keys={"id": "2"}))
        assert call("list_data", data_args)[2]["values"]["id"] == 2
        report = call("get_report", data_args)
        assert report["schemaVersion"] == "1.12" and len(report["run"]["data"]) == 3
        denied = dict(fixtures, queries=[dict(queries[0], sql="SELECT 3 AS id"), queries[1]])
        denied_run = call("start_run", {"packageJson": json.dumps(denied), "baseUrl": base_url})
        for tool in ("resolve_data", "list_data", "select_data_row"):
            identifier += 1
            arguments = {"runId": denied_run["id"]}
            if tool == "select_data_row":
                arguments.update(entryId="single", rowIndex=0)
            send({"id": identifier, "method": "tools/call", "params": {"name": tool, "arguments": arguments}})
            error = json.loads(response(identifier)["content"][0]["text"])
            assert not error["ok"] and error["error"] == "query_not_permitted", error
        print("PASS: run data policies, selection, report and exact query permissions")
        def execute(case_id):
            prepared = call("prepare_case", {"runId": run["id"], "caseId": case_id})
            arguments = {"executionId": prepared["executionId"]}
            call("execute_prepared", arguments)
            call("execute_prepared", arguments)
            deadline = time.monotonic() + 10
            while call("get_operation", arguments)["state"] == "running":
                assert time.monotonic() < deadline, "Operation timed out"
                time.sleep(0.02)
        execute("health")
        variation = call("add_variation", {"runId": run["id"], "caseId": "health", "requestJson": json.dumps({"url": "/variation"}), "title": "Extra test"})
        execute(variation["id"])
        report = call("get_report", {"runId": run["id"]})
        assert Api.calls == 2 and report["summary"]["verdict"] == "pass" and report["summary"]["attempts"] == 2
        call("finish_run", {"runId": run["id"]})
        assert not call("get_report", {"runId": run["id"]})["provisional"]
        if sys.platform == "win32":
            def restart():
                global process
                process.kill()
                process.wait(timeout=10)
                process = start_host()
                threading.Thread(target=reader, daemon=True).start()
                send({"id": 1, "method": "initialize", "params": {"protocolVersion": "2025-06-18", "capabilities": {}, "clientInfo": {"name": "recovery-test", "version": "1"}}})
                response(1)
                send({"method": "notifications/initialized"})

            def rejected(tool, arguments):
                global identifier
                identifier += 1
                send({"id": identifier, "method": "tools/call", "params": {"name": tool, "arguments": arguments}})
                error = json.loads(response(identifier)["content"][0]["text"])
                assert not error["ok"], error
                return error

            def sql(command):
                with sqlite3.connect(db) as local:
                    result = local.execute(command).fetchall()
                local.close()
                return result

            source = root / "samples/generic/database-seed.jsee"
            seed_package = json.loads(source.read_text())
            seed_package["cases"][0].update(request={"url": "/health?item={{data.example.item.id}}"}, assertions=[{"expected":"200"}])
            broken = json.loads(json.dumps(seed_package))
            broken["seeds"][0]["steps"] = [{"id":"raw","op":"sql","sql":"INSERT INTO demo_fixture (name) VALUES (@name)","expectAffected":1}]
            assert rejected("validate_package",{"packageJson":json.dumps(broken)})["path"] == "$.seeds[0].steps[0].cleanup"
            seed_run = call("start_run", {"packageJson": json.dumps(seed_package), "baseUrl": base_url})
            target = {"runId": seed_run["id"]}
            selection = dict(target, seedId="example")
            operation = dict(selection, operationId=str(uuid.uuid4()))
            assert rejected("apply_seed",operation)["error"] == "seeding_not_permitted"
            assert rejected("prepare_case",dict(target,caseId="read"))["error"] == "seed_required"
            assert not sql("SELECT * FROM demo_fixture")
            fingerprint = call("list_seeds",target)[0]["fingerprint"]
            host = json.loads(config.read_text())
            host.update(allowSeeding=True,approvedSeeds=[fingerprint])
            host["databases"][0]["allowSeeding"] = True
            host["databases"].append(dict(alias="demo-sqlite",provider="sqlite",connectionEnvironmentVariable="TEST_FIXTURES",allowSeeding=True))
            config.write_text(json.dumps(host))
            restart()
            assert call("preview_seed",selection)["fingerprint"] == fingerprint
            assert not sql("SELECT * FROM demo_fixture")
            applied = call("apply_seed",operation)
            assert applied["state"] == "applied", applied
            restart()
            replay = call("apply_seed",operation)
            assert replay == applied, (replay, applied)
            assert len(sql("SELECT * FROM demo_fixture")) == 1
            assert call("list_seeds",target)[0]["pending"]
            call("prepare_case",dict(target,caseId="read"))
            sql("UPDATE demo_fixture SET name='external'")
            rejected("finish_run",target)
            report = call("get_report",target)
            assert report["provisional"] and report["run"]["seedEvents"][-1]["state"] == "conflict"
            assert sql("SELECT name FROM demo_fixture") == [("external",)]
            sql("UPDATE demo_fixture SET name='demo-seed'")
            call("cleanup_seeds",target)
            call("finish_run",target)
            assert not sql("SELECT * FROM demo_fixture")
            if len(sys.argv) == 1:
                cli = root / "src/E2ETester.Cli/bin/Release/net10.0/E2ETester.Cli.dll"
                host["workspace"] += "-cli"
                cli_config = config.with_name("cli.json")
                cli_config.write_text(json.dumps(host))
                for approved in (False, True):
                    out = config.parent / str(approved)
                    args = ["--allow-seeding"] if approved else []
                    result = subprocess.run(["dotnet", cli, "run", "--package", source, "--config", cli_config,
                        "--base-url", base_url, "--output", out, *args], capture_output=True, text=True,
                        env={**os.environ, "TEST_FIXTURES": f"Data Source={db}"})
                    assert result.returncode == (0 if approved else 2), (result.stdout,result.stderr,(out / "diagnostics.json").read_text())
                    assert not sql("SELECT * FROM demo_fixture")
                choice = json.loads(source.read_text())
                choice.update(queries=queries, data=[fixtures["data"][-1]])
                choice["seeds"][0].update(scope="case", cleanup="manual")
                choice["cases"].append(dict(choice["cases"][0], id="read_again"))
                choice["seeds"][0]["steps"][0]["values"]["enabled"] = "{{data.choose.id}}"
                source_choice = config.parent / "choice.jsee"
                source_choice.write_text(json.dumps(choice))
                host["approvedSeeds"].append(call("validate_package", {"packageJson": json.dumps(choice)})["seeds"][0]["fingerprint"])
                cli_config.write_text(json.dumps(host))
                out = config.parent / "seed-choice"
                result = subprocess.run(["dotnet", cli, "run", "--package", source_choice, "--config", cli_config,
                    "--base-url", base_url, "--output", out, "--allow-seeding", "--data", "choose=id:2"],
                    capture_output=True, text=True, env={**os.environ, "TEST_FIXTURES": f"Data Source={db}"})
                assert result.returncode == 0, (result.stdout,result.stderr,(out / "diagnostics.json").read_text())
                assert not sql("SELECT * FROM demo_fixture")
                final = json.loads((out / "report.json").read_text())
                assert [e["state"] for e in final["run"]["seedEvents"] if e["state"] in ("applied", "cleaned")] == [
                    "applied", "cleaned", "applied", "cleaned"]
                assert any(r["id"] == "choose" and r.get("rowIndex") == 1 for r in final["run"]["data"])
                assert final["run"]["seedEvents"][-1]["state"] == "cleaned"
                try:
                    import jsonschema
                except ImportError:
                    print("SKIP: optional JSON Schema validation")
                else:
                    jsonschema.validate(json.loads(source.read_text()),json.loads((root / "schemas/test-package.v1.9.schema.json").read_text()))
                    jsonschema.validate(final,json.loads((root / "schemas/test-report.v1.12.schema.json").read_text()))
                    print("PASS: CLI opt-in, sample request, cleanup and schema validation")
            sample = root / "samples/generic/opensearch-seed.jsee"
            for bad_name in ("demo*", "a,b", ".hidden", "_all"):
                bad = json.loads(sample.read_text())
                bad["seeds"][0]["index"] = bad_name
                rejected("validate_package", {"packageJson": json.dumps(bad)})
            read_sample = sample.with_name("opensearch-read.jsee")
            read_package = json.loads(read_sample.read_text())
            read_run = call("start_run", {"packageJson": read_sample.read_text(), "baseUrl": base_url})
            read_args = {"runId": read_run["id"], "searchId": "recent"}
            assert rejected("run_saved_search", read_args)["error"] == "search_not_permitted"
            assert rejected("prepare_case",{"runId":read_run["id"],"caseId":"read"})["error"] == "search_not_permitted"
            if os.environ.get("E2E_SEARCH_PORT") and len(sys.argv) == 1:
                import jsonschema
                endpoint = "http://127.0.0.1:" + str(int(os.environ["E2E_SEARCH_PORT"]))
                search = call("start_run", {"packageJson":sample.read_text(),"baseUrl":base_url})
                target = {"runId":search["id"]}
                selection = dict(target, seedId="events")
                operation = dict(selection,operationId=str(uuid.uuid4()))
                fingerprint = call("list_seeds",target)[0]["fingerprint"]
                host = json.loads(config.read_text())
                profile = dict(alias="demo-search",url=endpoint,allowSeeding=True,writablePatterns=["demo-events-*"])
                host.update(searchConnections=[profile],approvedSeeds=[fingerprint])
                for enabled, approvals, patterns in [(False,[fingerprint],["demo-*"]),(True,[],["demo-*"]),(True,[fingerprint],["other-*"])]:
                    host.update(allowSeeding=enabled,approvedSeeds=approvals)
                    profile.update(writablePatterns=patterns)
                    config.write_text(json.dumps(host))
                    restart()
                    assert rejected("apply_seed",operation)["error"] == "seeding_not_permitted"
                profile.update(writablePatterns=["demo-events-*"])
                config.write_text(json.dumps(host))
                restart()
                preview = call("preview_seed",selection)
                assert "e2e-disposable" in preview["destination"] and endpoint not in json.dumps(preview)
                indexed = call("apply_seed",operation)
                assert indexed["state"]=="applied",indexed
                restart()
                assert call("apply_seed",operation)==indexed
                assert call("list_seeds",target)[0]["pending"]
                read_host = dict(host, allowSeeding=False, approvedSeeds=[],allowSavedSearches=True,
                    searchConnections=[dict(alias="demo-search",url=endpoint)], savedSearches=read_package["searches"])
                config.write_text(json.dumps(read_host))
                restart()
                rows = call("run_saved_search",read_args)
                assert rows["total"] == 1 and rows["result"]["rows"][0]["device"]["name"] == "alpha",rows
                modified = json.loads(read_sample.read_text())
                modified["searches"][0]["index"] = "*"
                other = call("start_run", {"packageJson": json.dumps(modified), "baseUrl": base_url})
                assert rejected("run_saved_search", dict(read_args,runId=other["id"]))["error"]=="search_not_permitted"
                prepared = call("prepare_case",{"runId":read_run["id"],"caseId":"read"})
                args = {"executionId":prepared["executionId"]}
                call("execute_prepared",args)
                deadline = time.monotonic()+15
                while call("get_operation",args)["state"]=="running":
                    assert time.monotonic()<deadline
                    time.sleep(.05)
                read_target={"runId":read_run["id"]}
                pending=call("get_report",read_target)
                attempt=pending["run"]["attempts"][0]
                assert attempt["verdict"]=="inconclusive"
                call("verify_database",dict(read_target,attemptId=attempt["id"]))
                call("finish_run",read_target)
                report=call("get_report",read_target)
                assert report["summary"]["verdict"]=="pass",report["run"]["attempts"][0]["checks"]
                assert endpoint not in json.dumps(report)
                read_host["workspace"] += "-read-cli"
                cli_config.write_text(json.dumps(read_host))
                out=config.parent / "read-out"
                subprocess.run(["dotnet",cli,"run","--package",read_sample,"--config",cli_config,"--base-url",base_url,
                    "--output",out],timeout=45,check=True)
                final=json.loads((out/"report.json").read_text())
                assert len(final["run"]["attempts"][0]["searchEvidence"])==5
                jsonschema.validate(read_package,json.loads((root / "schemas/test-package.v1.9.schema.json").read_text()))
                jsonschema.validate(final,json.loads((root / "schemas/test-report.v1.12.schema.json").read_text()))
                subprocess.run([sys.executable,root / "tools/validate_report.py",out / "report.json"],check=True)
                print("PASS: OpenSearch read-only MCP, exact approval, typed fixture, four check kinds, CLI and schemas")
                config.write_text(json.dumps(host))
                restart()
                call("restore_environment",target)
                call("finish_run",target)
                report=call("get_report",target)
                assert report["run"]["seedEvents"][-1]["search"]["documents"][0]["cleanup"]=="deleted"
                assert endpoint not in json.dumps(report)
                host["workspace"] += "-search-cli"
                cli_config.write_text(json.dumps(host))
                out = config.parent / "search-out"
                subprocess.run(["dotnet",cli,"run","--package",sample,"--config",cli_config,"--base-url",base_url,
                    "--output",out,"--allow-seeding"],timeout=45,check=True)
                choice = json.loads(source.read_text())
                choice.update(queries=queries, data=[fixtures["data"][-1]])
                choice["seeds"][0].update(scope="case", cleanup="manual")
                choice["cases"].append(dict(choice["cases"][0], id="read_again"))
                choice["seeds"][0]["steps"][0]["values"]["enabled"] = "{{data.choose.id}}"
                source_choice = config.parent / "choice.jsee"
                source_choice.write_text(json.dumps(choice))
                host["approvedSeeds"].append(call("validate_package", {"packageJson": json.dumps(choice)})["seeds"][0]["fingerprint"])
                cli_config.write_text(json.dumps(host))
                out = config.parent / "seed-choice"
                result = subprocess.run(["dotnet", cli, "run", "--package", source_choice, "--config", cli_config,
                    "--base-url", base_url, "--output", out, "--allow-seeding", "--data", "choose=id:2"],
                    capture_output=True, text=True, env={**os.environ, "TEST_FIXTURES": f"Data Source={db}"})
                assert result.returncode == 0, (result.stdout,result.stderr,(out / "diagnostics.json").read_text())
                assert not sql("SELECT * FROM demo_fixture")
                final = json.loads((out / "report.json").read_text())
                assert [e["state"] for e in final["run"]["seedEvents"] if e["state"] in ("applied", "cleaned")] == [
                    "applied", "cleaned", "applied", "cleaned"]
                assert any(r["id"] == "choose" and r.get("rowIndex") == 1 for r in final["run"]["data"])
                assert final["run"]["seedEvents"][-1]["state"]=="cleaned"
                jsonschema.validate(json.loads(sample.read_text()),json.loads((root / "schemas/test-package.v1.9.schema.json").read_text()))
                jsonschema.validate(final,json.loads((root / "schemas/test-report.v1.12.schema.json").read_text()))
                print("PASS: OpenSearch MCP permissions, process kill, restore, CLI sample and schemas")
            print("PASS: seed approvals, preview, crash recovery, idempotency, conflict, cleanup and finish")
        print(f"PASS: MCP initialize, discovery ({len(names)} tools), call, safe error, permissions")
        print("PASS: MCP package library, API execution, duplicate delivery, variation, finish and canonical report")
    finally:
        process.stdin.close()
        try:
            process.wait(timeout=10)
        except subprocess.TimeoutExpired:
            process.kill()
            process.wait()
api.shutdown()
api.server_close()
