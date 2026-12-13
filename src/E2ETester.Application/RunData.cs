using System.Text.Json;
using System.Text.RegularExpressions;
using E2ETester.Core;

namespace E2ETester.Application;

public sealed class RunData(TestRun run, DatabaseQueries queries, IReadOnlyList<DatabaseConnectionProfile> connections,
    Func<TestRun, Task> save, Func<string, Task<IdentitySession>>? identity = null, Action<QueryDefinition>? authorize = null, SearchReads? searches = null)
{
    private static readonly Regex Binding = new(@"\{\{data\.([A-Za-z0-9_-]+)\.([^{}]+)\}\}");
    public static bool IsBinding(string value)
    {
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"') value = value[1..^1];
        return Binding.Match(value) is { Success: true } match && match.Value == value;
    }
    public static string Expected(string value, TestRun? run, bool plain = false)
    {
        if (!IsBinding(value)) return value;
        var cell = ValueBindings.Resolve(value.Trim('"'), null, run: run);
        return plain ? ValueBindings.Text(cell) : cell.GetRawText();
    }

    private static IEnumerable<string> Ids(IEnumerable<string> values) =>
        values.SelectMany(v => Binding.Matches(v).Select(m => m.Groups[1].Value)).Distinct();

    private static IEnumerable<string> Parameters(QueryDefinition query) => query.Parameters.Where(p => !p.IsNull).Select(p => p.Value);
    private static SearchDefinition Search(TestPackage package,DataDefinition d) =>
        package.Searches?.SingleOrDefault(s=>s.Id==d.SearchId) ?? throw new InvalidDataException($"Missing search '{d.SearchId}'.");
    private static IEnumerable<string> Inputs(TestPackage package,DataDefinition d) => d.SearchId!=null ?
        SearchReads.Values(Search(package,d).Body) : Parameters(package.Queries.Single(q=>q.Id==d.QueryId));
    public static string Fingerprint(TestPackage package,DataDefinition d) => d.SearchId!=null ?
        SearchReads.Fingerprint(Search(package,d)) : DatabaseQueries.Fingerprint(package.Queries.Single(q=>q.Id==d.QueryId));

    private static IEnumerable<string> Values(TestPackage package, TestCase test)
    {
        var values = ValueBindings.BindingValues(test.Request).Concat(test.Assertions.Select(a => a.Expected))
            .Concat(test.DatabaseChecks.Select(c => c.ExpectedJson))
            .Concat((test.SearchChecks ?? []).Select(c=>c.ExpectedJson))
            .Concat((package.Searches ?? []).Where(s=>test.SearchChecks?.Any(c=>c.SearchId==s.Id)==true).SelectMany(s=>SearchReads.Values(s.Body)));
        if (test.Preparation is {} plan) values = values.Append(plan.KeyJson).Append(plan.ValueJson);
        return values.Concat(package.Queries.Where(q => q.Id == test.FixtureQueryId || test.DatabaseChecks.Any(c => c.QueryId == q.Id)).SelectMany(Parameters));
    }

    public static string[] Needs(SearchDefinition search) => Ids(SearchReads.Values(search.Body)).ToArray();
    public static string[] Needs(TestPackage package, TestCase test) => Ids(Values(package, test)).ToArray();
    public static bool MatchesPreparation(PreparationPlan template, PreparationPlan applied, TestRun? run)
    {
        var resolved = template with { KeyJson = Expected(template.KeyJson, run),
            ValueJson = IsBinding(template.ValueJson) ? Expected(template.ValueJson, run) : applied.ValueJson };
        return PackageJson.Write(resolved) == PackageJson.Write(applied);
    }

    public static IEnumerable<string> Dependencies(TestPackage package, IEnumerable<string> ids)
    {
        var pending = new Queue<string>(ids);
        var visited = new HashSet<string>();
        while (pending.TryDequeue(out var id))
        {
            if (!visited.Add(id)) continue;
            yield return id;
            var definition = package.Data?.SingleOrDefault(d => d.Id == id);
            if (definition != null)
                foreach (var parent in Ids(Inputs(package,definition))) pending.Enqueue(parent);
        }
    }

    public static string[] StartIds(TestPackage package) => (package.Data ?? []).Where(d => d.Resolve == "runStart").Select(d => d.Id).ToArray();
    public static IEnumerable<string> Warnings(TestPackage package) =>
        (package.Data ?? []).Where(d => d.SearchId==null && d.Select == "first" && !Regex.IsMatch(package.Queries.Single(q => q.Id == d.QueryId).Sql, @"\border\s+by\b", RegexOptions.IgnoreCase))
            .Select(d => $"Add ORDER BY to query '{d.QueryId}' for a deterministic first row.")
            .Concat((package.Data ?? []).Where(d=>d.SearchId!=null && d.Select=="first" && !Search(package,d).Body.TryGetProperty("sort",out _))
                .Select(d=>$"Add a sort to search '{d.SearchId}' for a deterministic first hit."))
            .Concat(package.Queries.Where(q => package.SchemaVersion != "1.9" &&
                    Parameters(q).Any(v => v.StartsWith("{{identity.", StringComparison.Ordinal)))
                .Select(q => $"Query '{q.Id}' requires package schema 1.9 to resolve identity parameters."));

    public static void Validate(TestPackage package)
    {
        var definitions = package.Data ?? [];
        var values = package.Cases.SelectMany(c => Values(package, c)).Concat(package.Queries.SelectMany(Parameters)).Concat((package.Searches ?? []).SelectMany(s=>SearchReads.Values(s.Body))).ToArray();
        // Legacy packages can carry unused query templates. DatabaseQueries gates claim resolution at execution.
        if (package.SchemaVersion != "1.9" && (package.Data is not null || values.Any(v => v.Contains("{{data."))))
            throw new InvalidDataException("Run data requires package schema 1.9.");
        if (package.SchemaVersion != "1.9") return;
        if (definitions.Count > 1000) throw new InvalidDataException("A package supports up to 1,000 data entries.");
        if (definitions.Select(d => d.Id).Distinct().Count() != definitions.Count) throw new InvalidDataException("Duplicate data id.");
        foreach (var value in values.Where(v => v.Contains("{{data.")))
            if (Binding.Replace(value, "").Contains("{{data.")) throw new InvalidDataException("Use {{data.id.column}}.");
        foreach (var id in Ids(values))
            if (!definitions.Any(d => d.Id == id) && package.Seeds?.Any(s => s.Id == id) != true) throw new InvalidDataException($"Unknown data entry '{id}'.");
        foreach (var value in package.Cases.SelectMany(c => c.Assertions.Select(a => a.Expected)
            .Concat(c.DatabaseChecks.Select(b => b.ExpectedJson)).Concat((c.SearchChecks ?? []).Select(b=>b.ExpectedJson)).Concat(c.Preparation is {} p ? [p.KeyJson,p.ValueJson] : []))
            .Concat(package.Queries.SelectMany(Parameters)))
            if (value.Contains("{{data.") && !IsBinding(value)) throw new InvalidDataException("A data binding must occupy the whole value.");
        foreach (var value in package.Queries.SelectMany(Parameters))
            if (value.Contains("{{data.") && !value.StartsWith("{{data.")) throw new InvalidDataException("Use an unquoted parameter binding.");
            else if (value.Contains("{{identity.") && !Regex.IsMatch(value, @"\A\{\{identity\.([^{}.]+)\.([^{}]+)\}\}\z"))
                throw new InvalidDataException("Use a complete {{identity.alias.claim}} parameter.");
        var graph = new Dictionary<string, IEnumerable<string>>();
        foreach (var d in definitions)
        {
            if (!Regex.IsMatch(d.Id ?? "", @"\A[A-Za-z0-9_-]+\z") || d.Kind != "fixture" || string.IsNullOrWhiteSpace(d.Title) ||
                d.Select is not ("first" or "single" or "choose") || d.Resolve is not ("runStart" or "firstUse") ||
                d.RememberBy.Distinct().Count() != d.RememberBy.Count || d.RememberBy.Any(string.IsNullOrWhiteSpace) ||
                d.StaleAfter.Any(id => !package.Cases.Any(c => c.Id == id) && package.Seeds?.Any(s => s.Id == id) != true) ||
                d.RememberBy.Count > 0 && d.Select != "choose") throw new InvalidDataException($"Invalid fixture definition '{d.Id}'.");
            if ((d.QueryId==null)==(d.SearchId==null)) throw new InvalidDataException("A fixture needs exactly one queryId or searchId.");
            if (d.SearchId!=null)
            {
                var inputs=Inputs(package,d).ToArray();
                if (inputs.Any(v=>v.Contains("{{response.") || v.Contains("{{fixture.")))
                    throw new InvalidDataException("A search fixture requires named sources.");
                graph.Add(d.Id!,Ids(inputs).Concat(inputs.SelectMany(v=>Regex.Matches(v,@"\{\{case\.([^.{}]+)\.").Select(m=>"case:"+m.Groups[1].Value))));
                continue;
            }
            var query = package.Queries.SingleOrDefault(q => q.Id == d.QueryId) ?? throw new InvalidDataException($"Missing query '{d.QueryId}'.");
            if (!Regex.IsMatch(query.Sql, @"^\s*SELECT\b", RegexOptions.IgnoreCase) ||
                Regex.IsMatch(query.Sql.TrimEnd().TrimEnd(';'), @";|/\*|--|\b(INTO|UPDATE|DELETE|INSERT|EXECUTE?|MERGE|DROP|ALTER|CREATE|GRANT|TRUNCATE|CALL|REPLACE|NEXTVAL|SETVAL|OUTFILE)\b", RegexOptions.IgnoreCase))
                throw new InvalidDataException($"Automatic fixture '{d.Id}' requires one read-only SELECT.");
            var deps = Ids(Parameters(query)).ToList();
            foreach (var parameter in Parameters(query))
            {
                if (parameter.StartsWith("{{fixture.") || parameter.StartsWith("{{response.")) throw new InvalidDataException("Run fixtures need a named case or data source.");
                if (!parameter.StartsWith("{{case.")) continue;
                var source = parameter.Split('.')[1];
                if (!package.Cases.Any(c => c.Id == source)) throw new InvalidDataException($"Unknown source case '{source}'.");
                deps.Add("case:" + source);
            }
            graph.Add(d.Id!, deps);
        }
        foreach (var seed in package.Seeds ?? []) graph.Add(seed.Id, SeedPlans.Dependencies(seed,package));
        foreach (var test in package.Cases)
        {
            var searchCases=(package.Searches ?? []).Where(s=>test.SearchChecks?.Any(c=>c.SearchId==s.Id)==true)
                .SelectMany(s=>SearchReads.Values(s.Body)).SelectMany(v=>Regex.Matches(v,@"\{\{case\.([^.{}]+)\.").Select(m=>"case:"+m.Groups[1].Value));
            graph.Add("case:" + test.Id, Needs(package, test).Concat(test.Seeds ?? []).Concat(searchCases)
                .Concat(ValueBindings.Dependencies(test.Request).Select(id => "case:" + id)));
        }
        var seen = new HashSet<string>();
        var path = new List<string>();
        void Visit(string id)
        {
            if (path.Contains(id)) throw new InvalidDataException("Dependency cycle: " + string.Join(" -> ", path.Skip(path.IndexOf(id)).Append(id)));
            if (!seen.Add(id)) return;
            path.Add(id);
            foreach (var child in graph.GetValueOrDefault(id) ?? []) Visit(child);
            path.RemoveAt(path.Count - 1);
        }
        foreach (var id in graph.Keys) Visit(id);
    }

    public DataRevision? Current(string id) => run.Data?.LastOrDefault(r => r.Id == id);
    public static DataRevision Require(TestRun run, string id)
    {
        var entry = run.Data?.LastOrDefault(r => r.Id == id);
        return entry is { State: "resolved", RowIndex: not null } ? entry :
            throw new InvalidOperationException($"Run data '{id}': {entry?.Reason ?? "Resolve before sending."}");
    }

    public static void Invalidate(TestRun run, string cause, bool reload = false, bool seedEvent = false)
    {
        var changed = new HashSet<string>();
        if (reload) changed.Add(cause);
        foreach (var d in run.Package.Data ?? [])
            if ((!reload && d.StaleAfter.Contains(cause)) || (seedEvent && Ids(Inputs(run.Package,d)).Contains(cause))) changed.Add(d.Id);
        if (changed.Count == 0) return;
        int previous;
        do
        {
            previous = changed.Count;
            foreach (var d in run.Package.Data!)
                if (Ids(Inputs(run.Package,d)).Any(changed.Contains)) changed.Add(d.Id);
        } while (previous != changed.Count);
        foreach (var id in changed.Where(id => !reload || id != cause))
            if (run.Data?.LastOrDefault(r => r.Id == id) is { Revision: > 0 } entry)
            {
                entry.State = "stale";
                entry.Reason = $"Changed by {cause}. Reload {id}.";
            }
    }

    public async Task ResolveAsync(IEnumerable<string> ids, bool reload = false, CancellationToken token = default)
    {
        if (run.FinishedAt is not null) throw new InvalidOperationException("run_finished");
        var visited = new HashSet<string>();
        var requested = ids.ToHashSet();
        async Task Resolve(string id)
        {
            if (!visited.Add(id)) return;
            if (run.Package.Seeds?.Any(s => s.Id == id) == true) return;
            var d = run.Package.Data?.SingleOrDefault(d => d.Id == id) ?? throw new InvalidDataException($"Unknown data entry '{id}'.");
            var old = Current(id);
            var force = reload && requested.Contains(id);
            if (!force && (old?.State is "resolved" or "blocked" || old?.State == "unresolved" && old.Result != null ||
                old?.State == "stale" && (d.Resolve != "firstUse" || d.Select == "choose"))) return;
            var query = d.SearchId==null ? run.Package.Queries.Single(q => q.Id == d.QueryId) : null;
            if (query!=null) authorize?.Invoke(query);
            else searches?.Authorize(Search(run.Package,d));
            var parents = Ids(Inputs(run.Package,d)).ToList();
            foreach (var parent in parents) await Resolve(parent);
            var next = new DataRevision(id, old is { State: "unresolved", Result: null, Revision: > 0 } ? old.Revision : (old?.Revision ?? 0) + 1, d.Select, Fingerprint(run.Package,d));
            try
            {
                foreach (var parent in parents) Require(run, parent);
                if (query==null)
                {
                    if (searches==null) throw new InvalidOperationException("Configure the search connection.");
                    var evidence=await searches.ExecuteAsync(Search(run.Package,d),run,token,identity);
                    if (evidence.Result.ErrorCode=="connection_required") throw new InvalidOperationException(evidence.Result.Error);
                    next=next with { SearchEvidence=evidence, State="blocked" };
                }
                else
                {
                    var connection = connections.SingleOrDefault(c => c.Alias == query.ConnectionRef && c.Provider == query.Provider);
                    if (connection is null || string.IsNullOrWhiteSpace(connection.ConnectionString) ||
                        connection.Provider != DatabaseProvider.Sqlite && !connection.ReadOnlyCredentialsConfirmed)
                        throw new InvalidOperationException($"Connect '{query.ConnectionRef}' with read-only credentials.");
                    var evidence = await queries.ExecuteAsync(query, connection, token, run: run, identity: identity);
                    next = next with { Evidence = evidence, State = "blocked" };
                }
                var result = next.Result!;
                var count = result.Rows.Count;
                if (result.ErrorCode != null) next.Reason = $"{result.ErrorCode}: {result.Error}";
                else if (result.Truncated) next.Reason = $"Truncated result{(next.SearchEvidence?.Total is long total ? $" ({total} hits)" : "")}. Raise the capture limit or narrow the query.";
                else if (count == 0)
                {
                    var seeds=(run.Package.Seeds ?? []).Where(s=>d.StaleAfter.Contains(s.Id) || parents.Contains(s.Id)).Select(s=>s.Title).ToArray();
                    next.Reason = "0 rows. The fixture does not exist." + (seeds.Length==0 ? "" : " Check seed: "+string.Join(", ",seeds)+".");
                }
                else if (d.Select == "single" && count != 1) next.Reason = $"{count} rows match. Identify exactly one row.";
                else if (d.Select == "choose") { next.State = "unresolved"; next.Reason = "Choose a row."; }
                else { next.State = "resolved"; next.RowIndex = 0; }
            }
            catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or JsonException)
            {
                next.Reason = ex.Message;
            }
            if (old?.State == "unresolved" && old.Result is null && next.Result is null && old.Reason == next.Reason) return;
            await PersistAsync(() =>
            {
                if (old?.Revision > 0 && old.Revision != next.Revision) Invalidate(run, id, true);
                run.Data?.RemoveAll(r => r.Id == id && (r.Revision == 0 || r.Revision == next.Revision));
                (run.Data ??= []).Add(next);
            });
        }
        foreach (var id in requested) await Resolve(id);
    }

    private async Task PersistAsync(Action update)
    {
        var original = run.Data;
        run.Data = original?.Select(entry => entry with { }).ToList();
        try { update(); await save(run); }
        catch { run.Data = original; throw; }
    }

    public static int? Match(QueryResult result, Dictionary<string,string> keys)
    {
        if (keys.Count == 0) return null;
        var matches = Enumerable.Range(0,result.Rows.Count).Where(i => keys.All(k =>
            result.Rows[i].TryGetValue(k.Key,out var value) && ValueBindings.Text(value) == k.Value)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    public async Task SelectAsync(string id, int? index, Dictionary<string,string>? keys = null)
    {
        if (run.FinishedAt != null) throw new InvalidOperationException("run_finished");
        if (Current(id) is not { Select: "choose", State: "unresolved" or "resolved", Result: {} result } entry)
            throw new InvalidOperationException("Resolve this choice first.");
        if (keys != null && index != null) throw new InvalidOperationException("Select by index or keys.");
        index ??= Match(result, keys ?? []);
        if (index is null) throw new InvalidOperationException("Select exactly one matching row.");
        if (result.ErrorCode!=null || result.Truncated) throw new InvalidOperationException("Reload a complete result first.");
        if (index<0 || index>=result.Rows.Count) throw new InvalidOperationException("Invalid row index.");
        if (entry.Evidence != null) _ = DatabaseQueries.SelectFixture(entry.Evidence,index.Value);
        if (entry.RowIndex == index) return;
        await PersistAsync(() =>
        {
            var selected = entry with { RowIndex = index, State = "resolved", Reason = "" };
            if (entry.RowIndex != null)
            {
                Invalidate(run,id,true);
                run.Data!.Add(selected with { Revision = entry.Revision + 1, Time = DateTimeOffset.UtcNow });
            }
            else run.Data![run.Data.FindLastIndex(r => r.Id == id)] = selected;
        });
    }
}
