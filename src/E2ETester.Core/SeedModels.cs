using System.Text.Json;
using System.Text.Json.Serialization;

namespace E2ETester.Core;

public sealed record SeedCheck(
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? QueryId = null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? Expect = null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] JsonElement? Search = null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] int? ExpectHits = null);

public sealed record SeedDefinition(string Id, string Kind, string Title, string ConnectionRef, [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] DatabaseProvider? Provider, string Tag,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] List<SeedStep>? Steps)
{
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? Index { get; init; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? TagField { get; init; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? Refresh { get; init; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? Routing { get; init; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public EnsureIndex? EnsureIndex { get; init; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public List<SearchDocument>? Documents { get; init; }
    public string Scope { get; init; } = "run";
    public string Cleanup { get; init; } = "onFinish";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public SeedCheck? Precheck { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public SeedCheck? Verify { get; init; }
}

public sealed record SeedSql(string Sql, List<QueryParameter> Parameters, int ExpectAffected);

public sealed record SeedStep(string Id, string Op)
{
    public string Table { get; init; } = "";
    public Dictionary<string,JsonElement> Values { get; init; } = [];
    public Dictionary<string,JsonElement> Set { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement? Key { get; init; }
    public string GeneratedKey { get; init; } = "";
    public int Rows { get; init; } = 1;
    public string Restore { get; init; } = "ifUnchanged";
    public string Sql { get; init; } = "";
    public List<QueryParameter> Parameters { get; init; } = [];
    public int ExpectAffected { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public SeedSql? Cleanup { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Outputs { get; init; }
}

public sealed record SeedStepAudit(SeedStep Step)
{
    public int Affected { get; set; }
    public Dictionary<string,JsonElement> Outputs { get; set; } = [];
    public List<Dictionary<string,JsonElement>> Keys { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<Dictionary<string,JsonElement>>? Replaced { get; set; }
    public string Cleanup { get; set; } = "";
}

public sealed record SeedAudit(string OperationId, string SeedId, string Title, string Tag, string ConnectionRef, DateTimeOffset StartedAt)
{
    public string State { get; set; } = "pending";
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public SearchAudit? Search { get; set; }
    public string Transaction { get; set; } = "pending";
    public string Verification { get; set; } = "";
    public string Message { get; set; } = "";
    public DateTimeOffset At { get; set; } = DateTimeOffset.UtcNow;
    public List<SeedStepAudit> Steps { get; init; } = [];
}

// Recovery-only payload. Keep database originals outside the portable journal.
public sealed record SeedCell(string Type, JsonElement Value);
public sealed record SeedUndo(string StepId, string Table, Dictionary<string,SeedCell> Key,
    Dictionary<string,SeedCell>? Original, Dictionary<string,SeedCell> Written);
public sealed record SeedRecovery(string RunId, string Fingerprint, SeedDefinition Definition, SeedAudit Audit)
{
    public List<string> ExistingDocumentIds { get; set; } = [];
    public string? ClusterId { get; init; }
    public string? IndexId { get; set; }
    public List<SeedUndo> Undo { get; init; } = [];
    public SeedAudit? ApplyResult { get; set; }
    [JsonIgnore] public bool Pending => Audit.State is not ("failed" or "cleaned" or "acknowledged");
}
