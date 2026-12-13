"""Build the additive 1.2 package contract while retaining historical schemas."""
import json
from pathlib import Path
root = Path(__file__).resolve().parents[1]
schema = json.loads((root / "schemas/test-package.v1.1.schema.json").read_text(encoding="utf-8-sig"))
schema["$id"] = "https://e2etester.local/schemas/test-package.v1.2.schema.json"
schema["title"] = "E2ETester package 1.2"
schema["properties"]["schemaVersion"] = {"const": "1.2"}
defs = schema["$defs"]
defs["assertion"]["properties"]["kind"] = {"enum": ["status", "bodyContains", "bodyNotEmpty", "jsonEquals", "headerEquals", "statusIn", "headerExists", "jsonExists", "jsonGreaterThan", "jsonLessThan", "jsonArrayCount", "durationLessThan"]}
defs["bodyPart"] = {"type": "object", "additionalProperties": False, "properties": {
    "name": {"type": "string", "minLength": 1}, "value": {"type": "string"}, "fileName": {"type": "string"}, "contentType": {"type": "string"},
    "binary": {"type": "boolean"}, "enabled": {"type": "boolean"}, "required": {"type": "boolean"}, "sensitive": {"type": "boolean"}}}
defs["request"]["properties"].update(bodyKind={"enum": ["text", "formUrlEncoded", "multipart", "binary"]}, parts={"type": "array", "maxItems": 1000, "items": {"$ref": "#/$defs/bodyPart"}}, useCookies={"type": "boolean"})
defs["request"]["properties"].update(httpVersion={"enum": ["1.1", "2.0", "3.0"]}, proxyUrl={"type": "string"}, clientCertificateThumbprint={"type": "string"}, followRedirects={"type": "boolean"}, maxRedirects={"type": "integer", "minimum": 0, "maximum": 10})
defs["databaseCheck"]["properties"]["kind"] = {"enum": ["rowCount", "scalarEquals", "scalarNotEquals", "scalarGreaterThan", "scalarLessThan", "rowExists", "rowAbsent"]}
defs["databaseCheck"]["properties"].update(pollTimeoutSeconds={"type": "integer", "minimum": 0, "maximum": 600}, pollIntervalMilliseconds={"type": "integer", "minimum": 100, "maximum": 60000})
(root / "schemas/test-package.v1.2.schema.json").write_text(json.dumps(schema, indent=2) + "\n", encoding="utf-8")

# Run fixtures are additive. Preserve every published version.
package = json.loads((root / "schemas/test-package.v1.8.schema.json").read_text(encoding="utf-8-sig"))
package["$id"] = "https://e2etester.local/schemas/test-package.v1.9.schema.json"
package["title"] = "E2ETester package 1.9"
package["properties"]["schemaVersion"] = {"const": "1.9"}
name = {"type": "string", "minLength": 1}
names = {"type": "array", "items": name, "uniqueItems": True}
package["$defs"]["dataDefinition"] = {
    "type": "object", "additionalProperties": False,
    "required": ["id", "kind", "title", "queryId", "select"],
    "properties": {
        "id": {"type": "string", "pattern": "^[A-Za-z0-9_-]+$"},
        "kind": {"const": "fixture"}, "title": name, "queryId": name,
        "select": {"enum": ["single", "first", "choose"]},
        "required": {"type": "boolean", "default": True},
        "resolve": {"enum": ["firstUse", "runStart"], "default": "firstUse"},
        "rememberBy": names, "staleAfter": names
    },
    "if": {"properties": {"select": {"enum": ["single", "first"]}}},
    "then": {"properties": {"rememberBy": {"maxItems": 0}}}
}
package["properties"]["data"] = {"type": "array", "maxItems": 1000, "items": {"$ref": "#/$defs/dataDefinition"}}
def seed_object(required, /, **properties):
    return {"type": "object", "additionalProperties": False, "required": required.split(), "properties": properties}

def seed_ref(key):
    return {"$ref": "#/$defs/" + key}

defs = package["$defs"]
parameters = {"type": "array", "items": seed_ref("parameter")}
positive = {"type": "integer", "minimum": 1}
columns = {"type": "object", "additionalProperties": seed_ref("seedValue")}
defs["seedValue"] = {"oneOf": [
    {"type": ["string", "boolean", "number", "null"]},
    seed_object("type value", type=defs["parameter"]["properties"]["type"], value={"type": ["string", "boolean", "number", "null"]})]}
defs["seedCheck"] = seed_object("queryId expect", queryId=name, expect={"enum": ["rowExists", "rowAbsent"]})
defs["seedSql"] = seed_object("sql parameters expectAffected", sql=name, parameters=parameters, expectAffected=positive)
text = {"type": "string"}
defs["seedStep"] = seed_object("id op", id=name, op={"enum": ["insert", "update", "sql"]}, table=text,
    values=columns, set=columns, key={"oneOf": [columns, names]}, generatedKey=text, rows=positive,
    restore={"enum": ["ifUnchanged", "always"]}, sql=text, parameters=parameters, expectAffected={"type": "integer"},
    cleanup=seed_ref("seedSql"), outputs=name)
defs["seedStep"]["allOf"] = [
    {"if": {"properties": {"op": {"const": op}}}, "then": rule}
    for op, rule in [
        ("insert", {"required": ["table", "values"], "anyOf": [{"required": ["key"]},
            {"required": ["generatedKey"], "properties": {"generatedKey": name}}]}),
        ("update", {"required": ["table", "key", "set"], "properties": {"key": columns}}),
        ("sql", {"required": ["sql", "parameters", "cleanup", "expectAffected"], "properties": {"sql": name, "expectAffected": positive}})]]
defs["seed"] = seed_object("id title kind provider connectionRef tag steps", id=name, title=name, kind={"const": "database"},
    provider=defs["query"]["properties"]["provider"], connectionRef=name, tag={"pattern": "^[A-Za-z0-9_-]{1,64}$", "type": "string"},
    scope={"enum": ["case", "run"]}, cleanup={"enum": ["manual", "onFinish"]},
    precheck=seed_ref("seedCheck"), verify=seed_ref("seedCheck"),
    steps={"type": "array", "minItems": 1, "maxItems": 500, "items": seed_ref("seedStep")})
defs["seedDatabase"] = defs.pop("seed")
index_name = {"type": "string", "pattern": r"^(?:[a-z0-9]|\{\{now)[^*/,?#\\\s]*$"}
defs["seedDocument"] = seed_object("id source", id={"type": "string", "pattern": "^[A-Za-z0-9_-]{1,128}$"}, source={"type": "object"})
defs["seedEnsureIndex"] = seed_object("copyFrom", copyFrom=index_name, aliases=names)
defs["seedSearchVerify"] = seed_object("search expectHits", search={"type": "object"}, expectHits={"type": "integer", "minimum": 0})
defs["seedSearch"] = seed_object("id title kind connectionRef tag index documents",
    id=name, title=name, kind={"const": "openSearch"}, connectionRef=name, tag=defs["seedDatabase"]["properties"]["tag"],
    index=index_name, tagField=name, routing=text, refresh={"enum": ["true", "wait_for", "false"]},
    scope={"enum": ["case", "run"]}, cleanup={"enum": ["manual", "onFinish"]},
    ensureIndex=seed_ref("seedEnsureIndex"), verify=seed_ref("seedSearchVerify"),
    documents={"type": "array", "minItems": 1, "maxItems": 500, "items": seed_ref("seedDocument")})
defs["seed"] = {"oneOf": [seed_ref("seedDatabase"), seed_ref("seedSearch")]}
defs["case"]["properties"]["seeds"] = names
package["properties"]["seeds"] = {"type": "array", "items": seed_ref("seed")}
fixture = defs["dataDefinition"]
fixture["required"].remove("queryId")
fixture["properties"]["searchId"] = name
fixture["oneOf"] = [{"required": [key]} for key in ("searchId", "queryId")]
defs["search"] = seed_object("id connectionRef index body", id=name, connectionRef=name,
    index={"type": "string", "pattern": "^[a-z0-9*][a-z0-9._*-]{0,254}$"}, body={"type": "object"},
    timeoutSeconds={"type": "integer", "minimum": 1, "maximum": 600},
    hitLimit={"type": "integer", "minimum": 1, "maximum": 10000})
defs["searchCheck"] = seed_object("searchId kind", id=text, searchId=name,
    kind={"enum": ["hitCount", "hitExists", "hitAbsent", "valueEquals"]},
    pointer=text, expectedJson=text, required={"type": "boolean"},
    pollTimeoutSeconds={"type": "integer", "minimum": 0, "maximum": 600},
    pollIntervalMilliseconds={"type": "integer", "minimum": 100, "maximum": 60000})
defs["searchCheck"]["allOf"] = [
    {"if": {"properties": {"kind": {"enum": ["valueEquals", "hitCount"]}}}, "then": {"required": ["expectedJson"]}},
    {"if": {"properties": {"kind": {"const": "valueEquals"}}}, "then": {"required": ["pointer"], "properties": {"pointer": {"pattern": "^/"}}}}]
package["properties"]["searches"] = {"type": "array", "items": seed_ref("search")}
defs["case"]["properties"]["searchChecks"] = {"type": "array", "items": seed_ref("searchCheck")}
for folder in ("schemas", "skills/e2e-tester-author/references"):
    (root / folder / "test-package.v1.9.schema.json").write_text(json.dumps(package, indent=2) + "\n", encoding="utf-8")
