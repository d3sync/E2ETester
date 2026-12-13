"""Exercise the CLI against the local demo HTTP server and a disposable SQLite database."""
import json
import hashlib
import re
import os
from pathlib import Path
import sqlite3
import subprocess
import sys
import tempfile

import jsonschema

root = Path(__file__).resolve().parents[1]
sample = json.loads((root / "samples/generic/run-data.jsee").read_text())
cli = root / "src/E2ETester.Cli/bin/Release/net10.0/E2ETester.Cli.dll"
server = root / "tests/E2ETester.IntegrationTests/bin/Release/net10.0/E2ETester.IntegrationTests.dll"
schema = json.loads((root / "schemas/test-package.v1.9.schema.json").read_text())
with tempfile.TemporaryDirectory() as folder:
    tmp = Path(folder)
    db = tmp / "demo.db"
    connection = sqlite3.connect(db)
    connection.executescript("CREATE TABLE demo_fixture(id INTEGER, name TEXT, enabled INTEGER);"
                             "INSERT INTO demo_fixture VALUES (1,'Example fixture',1),(2,'Second',0);")
    connection.close()
    host = tmp / "host.json"
    host.write_text(json.dumps(dict(allowHttp=True, allowedBaseUrls=[sample["baseUrl"]], allowSavedQueries=True,
        savedQueries=sample["queries"], databases=[dict(alias="demo-sqlite", provider="sqlite", connectionEnvironmentVariable="DEMO_DB")])))
    demo = subprocess.Popen(["dotnet", server, "--serve"], stdout=subprocess.PIPE, text=True)
    try:
        assert "Local demo" in demo.stdout.readline()
        legacy = json.loads((root / "samples/generic/database-demo.json").read_text())
        legacy["schemaVersion"] = "1.8"
        legacy["cases"][0]["fixtureRequired"] = True
        package = tmp / "legacy.jsee"
        package.write_text(json.dumps(legacy))
        for index, executable in enumerate([cli, *map(Path,sys.argv[1:])]):
            out = tmp / f"legacy-{index}"
            subprocess.run(["dotnet", executable, "run", "--package", package, "--config", host, "--output", out],
                           env={**os.environ, "DEMO_DB": f"Data Source={db}"}, timeout=30, check=True)
            text = (out / "report.json").read_text()
            assert json.loads(text)["schemaVersion"] == "1.11"
            # Normalize only build and per-execution metadata before comparing serialized reports.
            text = re.sub(r'"(?:[a-f0-9]{32}|[0-9]{4}-[0-9]{2}-[0-9]{2}T[^"]+)"', '"dynamic"', text)
            text = re.sub(r'("(?:applicationVersion|durationMs)": )("[^"]+"|[0-9]+)', r'\1null', text)
            text = re.sub(r'[A-Z][a-z]{2}, [0-9]{2} [A-Z][a-z]{2} [0-9]{4} [0-9:]+ GMT', 'date', text)
            # Reference generated with the released 0.8.6 code on Windows.
            if sys.platform == "win32":
                assert hashlib.sha256(text.encode()).hexdigest() == "413c6e49f27f9b9c7d88467a58096528e91e8477742224659eca1e00655e2740"
            if index == 0:
                reference = text
            else:
                assert reference == text
            print("PASS: schema 1.8 fixture report compatibility")
        for policy, args, expected in [("first", [], 0), ("choose", [], 2), ("choose", ["--data","item=id:2"], 0)]:
            sample["data"][0]["select"] = policy
            jsonschema.validate(sample, schema)
            package = tmp / "demo.jsee"
            package.write_text(json.dumps(sample))
            out = tmp / (policy + str(expected))
            result = subprocess.run(["dotnet", cli, "run", "--package", package, "--config", host, "--output", out, *args],
                                    env={**os.environ, "DEMO_DB": f"Data Source={db}"}, timeout=30)
            assert result.returncode == expected, (out / "diagnostics.json").read_text()
            report = out / "report.json"
            subprocess.run([sys.executable, root / "tools/validate_report.py", report], check=True)
            data = json.loads(report.read_text())["run"]
            assert len(data["data"]) == 1
            if expected == 0:
                assert len(data["attempts"]) == 2 and all(a["dataSources"] == {"item": 1} for a in data["attempts"])
                assert data["data"][0]["rowIndex"] == int(bool(args))
    finally:
        demo.terminate()
        demo.wait(timeout=10)
