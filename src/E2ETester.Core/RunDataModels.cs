namespace E2ETester.Core;

public sealed record DataDefinition(string Id, string Kind, string Title, [property:System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? QueryId, string Select)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? SearchId { get; set; }
    public bool Required { get; init; } = true;
    public string Resolve { get; init; } = "firstUse";
    public List<string> RememberBy { get; init; } = [];
    public List<string> StaleAfter { get; init; } = [];
}

public sealed record DataRevision(string Id, int Revision, string Select, string Fingerprint)
{
    public DateTimeOffset Time { get; init; } = DateTimeOffset.UtcNow;
    public string State { get; set; } = "unresolved";
    public string Reason { get; set; } = "";
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string,System.Text.Json.JsonElement>? Outputs { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SearchEvidence? SearchEvidence { get; set; }
    [System.Text.Json.Serialization.JsonIgnore] public QueryResult? Result => SearchEvidence?.Result ?? Evidence?.Result;
    public QueryEvidence? Evidence { get; init; }
    public int? RowIndex { get; set; }
}
