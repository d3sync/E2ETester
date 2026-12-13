using System.Text.Json;

namespace E2ETester.Core;

public sealed record SearchDocument(string Id, JsonElement Source);
public sealed record EnsureIndex(string CopyFrom, [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] List<string>? Aliases);
public sealed record SearchItemAudit(string Id, JsonElement Source)
{
    public int? Status { get; set; }
    public long? Sequence { get; set; }
    public string Cleanup { get; set; } = "";
}
public sealed record SearchAudit(string Cluster, string Index, string? CopyFrom, List<SearchItemAudit> Documents)
{
    public bool Created { get; set; }
    public string Notice => "Cleanup retains the index. Consumer side effects are not undone.";
    public int? Hits { get; set; }
}

public sealed record SearchConnection(string Alias, string Url)
{
    public string Authentication { get; init; } = "none";
    public string Username { get; init; } = "";
    public string SecretEnvironmentVariable { get; init; } = "";
    public string CaFile { get; init; } = "";
    public string CertificateFingerprint { get; init; } = "";
    public bool AllowHttp { get; init; }
    public bool AllowSeeding { get; init; }
    public List<string> WritablePatterns { get; init; } = [];
}

public sealed record SearchDefinition(string Id, string ConnectionRef, string Index, JsonElement Body)
{
    public int TimeoutSeconds { get; init; } = 30;
    public int HitLimit { get; init; } = 100;
}

public sealed record SearchCheck(string SearchId, string Kind)
{
    public string Id { get; init; } = "";
    public string Pointer { get; init; } = "";
    public string ExpectedJson { get; init; } = "";
    public bool Required { get; init; } = true;
    public int PollTimeoutSeconds { get; init; }
    public int PollIntervalMilliseconds { get; init; } = 1000;
}

public sealed record SearchCheckPlan(SearchCheck Check, SearchDefinition Search);
public sealed record SearchEvidence(SearchDefinition Search, QueryResult Result)
{
    public string? CheckId { get; init; }
    public long? Total { get; init; }
    public JsonElement? Aggregations { get; init; }
    public CheckResult? Assessment { get; init; }
}
