using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using E2ETester.Core;

namespace E2ETester.Application;

public interface ISearchReader
{
    Task<JsonElement> ReadAsync(SearchDefinition search,CancellationToken token);
}

public sealed class SearchReads(ISearchReader reader,Action<SearchDefinition>? authorize = null,Func<string,bool>? connected=null)
{
    public static string Fingerprint(SearchDefinition search) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(PackageJson.Write(search))));

    public static IEnumerable<string> Values(JsonElement node)
    {
        if (node.ValueKind == JsonValueKind.String) yield return node.GetString()!;
        if (node.ValueKind == JsonValueKind.Array)
            foreach (var child in node.EnumerateArray())
                foreach (var value in Values(child)) yield return value;
        if (node.ValueKind == JsonValueKind.Object)
            foreach (var field in node.EnumerateObject())
            {
                if (field.Name.Contains("{{")) throw new InvalidDataException("Search bindings belong in values only.");
                foreach (var value in Values(field.Value)) yield return value;
            }
    }

    public static void Validate(TestPackage package)
    {
        var cases = package.Cases.Concat(package.GuidedActions ?? []);
        if (package.Searches == null && !cases.Any(t=>t.SearchChecks != null) && package.Data?.Any(d=>d.SearchId != null)!=true) return;
        if (package.SchemaVersion!="1.9") throw new InvalidDataException("OpenSearch reads require schema 1.9.");
        var ids = new HashSet<string>();
        foreach (var search in package.Searches ?? [])
        {
            if (string.IsNullOrWhiteSpace(search.Id) || !ids.Add(search.Id) || string.IsNullOrWhiteSpace(search.ConnectionRef) ||
                !Regex.IsMatch(search.Index ?? "",@"\A[a-z0-9*][a-z0-9._*-]{0,254}\z") || search.Body.ValueKind!=JsonValueKind.Object ||
                search.TimeoutSeconds is <1 or >600 || search.HitLimit is <1 or >10000)
                throw new InvalidDataException("Use a unique search ID, connection alias, index or pattern, JSON object, timeout 1–600 and hit limit 1–10000.");
            if (search.Body.TryGetProperty("size",out var size) && !(size.ValueKind==JsonValueKind.String && size.GetString()!.StartsWith("{{")) &&
                (size.ValueKind!=JsonValueKind.Number || !size.TryGetInt32(out var n) || n<0))
                throw new InvalidDataException("Search size must be a non-negative integer.");
            foreach (var text in Values(search.Body))
            {
                foreach (Match match in Regex.Matches(text,@"\{\{case\.([^.{}]+)\."))
                    if (!package.Cases.Any(c=>c.Id==match.Groups[1].Value)) throw new InvalidDataException("Unknown source case in search.");
                var rest = Regex.Replace(text,@"\{\{(?:(?:identity|data|case)\.[^.{}]+\.[^{}]+|(?:response|fixture)\.[^{}]+|now(?:[+-]\d{1,5}[mhdM])?(?:\|[a-zA-Z0-9._:-]{1,64})?)\}\}","");
                if (rest.Contains("{{")) throw new InvalidDataException("Unsupported search binding.");
            }
        }
        foreach (var test in cases)
        {
            if (test.SearchChecks is not { Count: > 0 } checks) continue;
            if (test.Kind!=TestStepKind.Http || package.GuidedActions?.Contains(test)==true)
                throw new InvalidDataException("Search checks require an HTTP test case.");
            var names = new HashSet<string>();
            for (int i=0;i<checks.Count;i++)
            {
                var check=checks[i];
                if (!ids.Contains(check.SearchId) || !names.Add(CheckId(check,i)) ||
                    check.Kind is not ("hitCount" or "hitExists" or "hitAbsent" or "valueEquals") ||
                    check.PollTimeoutSeconds is <0 or >600 || check.PollIntervalMilliseconds is <100 or >60000 ||
                    check.Kind=="valueEquals" && (!check.Pointer.StartsWith('/') || Regex.IsMatch(check.Pointer,@"~(?![01])")))
                    throw new InvalidDataException("Invalid search check, reference, JSON pointer or polling limits.");
                if (check.Kind is "hitCount" or "valueEquals" && !RunData.IsBinding(check.ExpectedJson))
                {
                    try { ValidateExpected(check); }
                    catch (Exception ex) when (ex is JsonException or InvalidDataException)
                    {
                        throw new PackageFieldValidationException($"$.cases[{package.Cases.IndexOf(test)}].searchChecks[{i}].expectedJson",
                            ex is JsonException ? "Supply a JSON value or a complete data binding." : ex.Message);
                    }
                }
            }
        }
    }

    private static void ValidateExpected(SearchCheck check)
    {
        using var doc = JsonDocument.Parse(check.ExpectedJson);
        if (check.Kind=="hitCount" && (doc.RootElement.ValueKind!=JsonValueKind.Number || !doc.RootElement.TryGetInt64(out var n) || n<0))
            throw new InvalidDataException("hitCount requires a non-negative integer.");
    }

    private static string CheckId(SearchCheck check,int index) => check.Id.Length==0 ? (index+1).ToString() : check.Id;

    public static List<SearchCheckPlan>? Plans(TestRun run,TestCase test) => test.SearchChecks?.Select((check,i)=>
    {
        var frozen=check with { Id=CheckId(check,i), ExpectedJson=RunData.Expected(check.ExpectedJson,run) };
        if (check.Kind is "hitCount" or "valueEquals") ValidateExpected(frozen);
        return new SearchCheckPlan(frozen,PackageJson.Clone(run.Package.Searches!.Single(s=>s.Id==check.SearchId)));
    }).ToList();

    public void Authorize(SearchDefinition search) => authorize?.Invoke(search);

    public async Task<SearchEvidence> ExecuteAsync(SearchDefinition search,TestRun run,CancellationToken token,
        Func<string,Task<IdentitySession>>? identity=null,Attempt? attempt=null,DateTimeOffset? instant=null)
    {
        Authorize(search);
        var start=DateTimeOffset.UtcNow;
        if (connected?.Invoke(search.ConnectionRef)==false)
            return new(search,new() { StartedAt=start,ErrorCode="connection_required",
                Error=$"Connect '{search.ConnectionRef}' under OpenSearch connections." });
        var timer=System.Diagnostics.Stopwatch.StartNew();
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(search.TimeoutSeconds));
        try
        {
            var body=await SearchPlans.ResolveBodyAsync(search.Body,run,instant ?? start,
                identity ?? (_=>throw new InvalidOperationException()),attempt?.Fixture,
                attempt?.Response is { Truncated:false,ErrorCode:null } response ? response.Body : null);
            var obj=body!.AsObject();
            var size=obj["size"]?.GetValue<int>() ?? search.HitLimit;
            if (size<0) throw new InvalidDataException("Search size must be non-negative.");
            obj["size"]=Math.Min(search.HitLimit,size);
            obj["track_total_hits"]=true;
            var submitted=search with { Body=JsonSerializer.SerializeToElement(obj) };
            var raw=await reader.ReadAsync(submitted,timeout.Token);
            var hits=raw.GetProperty("hits");
            var total=hits.GetProperty("total");
            if (total.GetProperty("relation").GetString()!="eq" ||
                raw.TryGetProperty("timed_out",out var timed) && timed.GetBoolean() ||
                raw.TryGetProperty("terminated_early",out var early) && early.GetBoolean() ||
                raw.TryGetProperty("_shards",out var shards) &&
                (shards.GetProperty("failed").GetInt32()!=0 || shards.GetProperty("total").GetInt32()==0))
                throw new InvalidDataException("Incomplete search response.");
            var count=total.GetProperty("value").GetInt64();
            var rows=new List<Dictionary<string,JsonElement>>();
            foreach (var hit in hits.GetProperty("hits").EnumerateArray().Take(search.HitLimit))
            {
                var row=new Dictionary<string,JsonElement> { ["_id"]=hit.GetProperty("_id"),["_index"]=hit.GetProperty("_index") };
                if (hit.TryGetProperty("_source",out var source) && source.ValueKind==JsonValueKind.Object)
                {
                    row["_source"]=source;
                    foreach (var p in source.EnumerateObject()) row.TryAdd(p.Name,p.Value);
                }
                foreach (var p in hit.EnumerateObject()) row.TryAdd(p.Name,p.Value);
                rows.Add(row);
            }
            var result=new QueryResult { StartedAt=start,DurationMs=timer.ElapsedMilliseconds,Rows=rows,Truncated=rows.Count<count,
                Columns=rows.SelectMany(r=>r.Keys).Distinct().Select(k=>new DatabaseColumn(k,"JSON")).ToList() };
            return new(submitted,result) { Total=count,Aggregations=raw.TryGetProperty("aggregations",out var aggs)?aggs:null };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var code=token.IsCancellationRequested ? "cancelled" : ex is OperationCanceledException ? "timeout" : "search_unavailable";
            return new(search,new() { StartedAt=start,DurationMs=timer.ElapsedMilliseconds,ErrorCode=code,
                Error="Check the local search connection, bindings, permissions and response completeness." });
        }
    }

    public static CheckResult Assess(SearchCheck check,SearchEvidence evidence)
    {
        var id="search:"+check.Id;
        var expected=check.Kind switch { "hitExists"=>"true","hitAbsent"=>"false",_=>check.ExpectedJson };
        if (evidence.Result.ErrorCode!=null || evidence.Total==null)
            return new(id,check.Required,Verdict.Inconclusive,expected,evidence.Result.ErrorCode ?? "Pending",evidence.Result.Error ?? "Search pending.");
        JsonElement actual;
        if (check.Kind=="hitCount") actual=JsonSerializer.SerializeToElement(evidence.Total);
        else if (check.Kind!="valueEquals") actual=JsonSerializer.SerializeToElement(evidence.Total>0);
        else
        {
            var aggregation=check.Pointer=="/aggregations" || check.Pointer.StartsWith("/aggregations/",StringComparison.Ordinal);
            var root=aggregation ? JsonSerializer.SerializeToElement(new { aggregations=evidence.Aggregations }) :
                JsonSerializer.SerializeToElement(evidence.Result.Rows.FirstOrDefault());
            if ((aggregation && evidence.Aggregations==null) || !ValueBindings.TryPointer(root,check.Pointer,out actual))
                return new(id,check.Required,Verdict.Fail,expected,"Missing","Search pointer did not resolve.");
        }
        using var value=JsonDocument.Parse(expected);
        var pass=JsonElement.DeepEquals(actual,value.RootElement);
        return new(id,check.Required,pass ? Verdict.Pass : Verdict.Fail,expected,actual.GetRawText(),pass ? "Search matched." : "Search did not match.");
    }
}
