using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using E2ETester.Core;

namespace E2ETester.Application;

public static partial class SeedPlans
{
    private const string Name = @"[A-Za-z_][A-Za-z0-9_]*";
    private const string Table = Name + @"(?:\." + Name + ")?";
    private static readonly Regex Binding = new(@"^\{\{(?:(data|case|identity)\.([^.{}]+)\.([^{}]+)|now([+-]\d{1,5}[mh])?)\}\}$");
    public static string Fingerprint(SeedDefinition seed) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(PackageJson.Write(seed))));
    public static IEnumerable<string> Queries(SeedDefinition seed) =>
        (seed.Steps ?? []).Select(s => s.Outputs).Append(seed.Precheck?.QueryId).Append(seed.Verify?.QueryId).OfType<string>();
    public static IEnumerable<string> Dependencies(SeedDefinition seed,TestPackage package) =>
        Regex.Matches(PackageJson.Write(new { seed, inputs=package.Queries.Where(q=>Queries(seed).Contains(q.Id)).Select(q=>q.Parameters) }), @"\{\{(case|data)\.([^.{}]+)\.").Select(m =>
            m.Groups[1].Value == "case" ? "case:" + m.Groups[2].Value : m.Groups[2].Value).Where(id => id != seed.Id).Distinct();

    public static SeedAudit? Latest(TestRun run,string id) => run.SeedEvents?.LastOrDefault(e => e.SeedId == id);
    public static IEnumerable<string> Missing(TestRun run,TestCase test) =>
        (test.Seeds ?? []).Where(id => Latest(run,id)?.State != "applied");
    public static void Require(TestRun run, TestCase test)
    {
        if (Missing(run,test).FirstOrDefault() is {} id) throw new InvalidOperationException($"seed_required: Review and apply '{id}'.");
    }

    public static Dictionary<string,JsonElement> Key(SeedStep step) => step.Key is not {} key ? [] :
        key.ValueKind == JsonValueKind.Array ? key.EnumerateArray().ToDictionary(x => x.GetString()!,x => step.Values[x.GetString()!]) :
        key.EnumerateObject().ToDictionary(p => p.Name,p => p.Value);

    // A raw insert must project its cleanup key directly from the same bound parameter.
    public static (string Table,string Column,string Parameter) Raw(SeedStep step)
    {
        var flags = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        var insert = Regex.Match(step.Sql, $@"^\s*INSERT\s+INTO\s+({Table})\s*\(([^()]+)\)\s*(?:VALUES\s*\(([^()]+)\)|SELECT\s+(.+?)\s+FROM\s+{Table}(?:\s+WHERE\s+{Name}\s*=\s*@{Name})?)\s*;?\s*$", flags);
        var delete = Regex.Match(step.Cleanup!.Sql,$@"^\s*DELETE\s+FROM\s+({Table})\s+WHERE\s+({Name})\s*=\s*@({Name})\s*;?\s*$",flags);
        if (!insert.Success || !delete.Success || insert.Groups[1].Value != delete.Groups[1].Value ||
            step.Cleanup.ExpectAffected < 1 || step.Cleanup.Parameters?.Count != 1 || step.Parameters.Count == 0)
            throw new InvalidDataException("SQL seeds need a single parameterized INSERT and matching DELETE by one exact key.");
        var columns = insert.Groups[2].Value.Split(',',StringSplitOptions.TrimEntries);
        var fields = insert.Groups[insert.Groups[3].Success ? 3 : 4].Value.Split(',',StringSplitOptions.TrimEntries);
        var index = Array.IndexOf(columns,delete.Groups[2].Value);
        var parameter = delete.Groups[3].Value;
        if (index < 0 || columns.Length != fields.Length || columns.Any(v => !Regex.IsMatch(v,"^"+Name+"$")) ||
            fields.Any(v => !Regex.IsMatch(v,"^@?"+Name+"$")) || fields[index] != "@"+parameter ||
            step.Cleanup.Parameters[0].Name.TrimStart('@') != parameter ||
            step.Parameters.SingleOrDefault(p => p.Name.TrimStart('@') == parameter) != step.Cleanup.Parameters[0])
            throw new InvalidDataException("Use the same key parameter for insert and cleanup.");
        return (insert.Groups[1].Value,delete.Groups[2].Value,parameter);
    }

    // Checks run before write approval on the same connection. No function calls, batches or subqueries.
    private static bool SafeLookup(string sql)
    {
        const string literal = @"(?:@[A-Za-z_][A-Za-z0-9_]*|-?\d+(?:\.\d+)?|'(?:[^'\\]|'')*'|TRUE|FALSE|NULL)";
        const string column = @"(?:" + Name + @"|\*|1)(?:\s+AS\s+" + Name + @")?";
        const string predicate = Name + @"\s*(?:=\s*" + literal + @"|IS\s+(?:NOT\s+)?NULL)";
        return Regex.IsMatch(sql,@"\A\s*SELECT\s+" + column + @"(?:\s*,\s*" + column + @")*\s+FROM\s+" +
            Table + @"(?:\s+WHERE\s+" + predicate + @"(?:\s+AND\s+" + predicate + @")*)?\s*\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    }

    public static void Validate(TestPackage package)
    {
        var tests = package.Cases.Concat(package.GuidedActions ?? []);
        if (package.Seeds == null && !tests.Any(t => t.Seeds != null)) return;
        if (package.SchemaVersion != "1.9") throw new InvalidDataException("Seeds require schema 1.9.");
        var ids = new HashSet<string>((package.Data ?? []).Select(d => d.Id));
        foreach (var seed in package.Seeds ?? [])
        {
            if (!Regex.IsMatch(seed.Id ?? "",@"\A[A-Za-z0-9_-]+\z") || !ids.Add(seed.Id!) || seed.Kind is not ("database" or "openSearch") ||
                string.IsNullOrWhiteSpace(seed.ConnectionRef) || string.IsNullOrWhiteSpace(seed.Title) ||
                !Regex.IsMatch(seed.Tag ?? "",@"\A[A-Za-z0-9_-]{1,64}\z") || seed.Scope is not ("run" or "case") ||
                seed.Cleanup is not ("manual" or "onFinish"))
                throw new InvalidDataException("Invalid seed definition or duplicate data/seed ID.");
            foreach (var dependency in Dependencies(seed,package))
                if (dependency.StartsWith("case:") ? !package.Cases.Any(c => c.Id == dependency[5..]) :
                    !package.Seeds!.Any(s => s.Id == dependency) && package.Data?.Any(d => d.Id == dependency) != true)
                    throw new InvalidDataException($"Unknown seed dependency '{dependency}'.");
            if (seed.Kind == "openSearch")
            {
                SearchPlans.Validate(seed);
                continue;
            }
            if (seed.Provider == null || seed.Steps is not { Count: > 0 and <= 500 } || seed.Documents != null ||
                seed.Index != null || seed.EnsureIndex != null || seed.Refresh != null || seed.TagField != null || seed.Routing != null)
                throw new InvalidDataException("A database seed requires provider and steps, without search fields.");
            foreach (var check in new[]{seed.Precheck,seed.Verify}.OfType<SeedCheck>())
                if (check.Search != null || check.ExpectHits != null || check.Expect is not ("rowExists" or "rowAbsent") || string.IsNullOrEmpty(check.QueryId)) throw new InvalidDataException("Invalid seed check.");
            foreach (var id in Queries(seed))
            {
                var query = package.Queries.SingleOrDefault(q => q.Id == id && q.Provider == seed.Provider && q.ConnectionRef == seed.ConnectionRef);
                if (query == null || !SafeLookup(query.Sql))
                    throw new InvalidDataException("Seed checks and outputs need a single saved SELECT on the seed connection.");
            }
            var previous = new HashSet<string>();
            foreach (var step in seed.Steps)
            {
                var path = $"$.seeds[{package.Seeds!.IndexOf(seed)}].steps[{seed.Steps.IndexOf(step)}]";
                if (!Regex.IsMatch(step.Id ?? "",@"\A[A-Za-z0-9_-]+\z") || previous.Contains(step.Id!) || step.Op is not ("insert" or "update" or "sql"))
                    throw new InvalidDataException($"{path}: specify a unique step ID and operation.");
                if (step.Op == "sql")
                {
                    if (step.Cleanup == null) throw new PackageFieldValidationException(path+".cleanup","SQL steps require explicit cleanup.");
                    if (step.GeneratedKey.Length > 0 || step.Key != null || step.Set.Count > 0 || step.Values.Count > 0 || step.Table.Length > 0)
                        throw new InvalidDataException($"{path}: SQL steps cannot include structured write fields.");
                    if (step.Restore!="ifUnchanged") throw new InvalidDataException("SQL cleanup must check for external edits.");
                    if (step.ExpectAffected < 1) throw new InvalidDataException("SQL steps require expectAffected.");
                    DatabaseQueries.Validate(new() { Sql=step.Sql, Parameters=step.Parameters });
                    DatabaseQueries.Validate(new() { Sql=step.Cleanup.Sql, Parameters=step.Cleanup.Parameters });
                    if (IsSqlUpdate(step)) SqlUpdate(step,seed.Provider);
                    else
                    {
                        var shape=Raw(step);
                        if (seed.Provider==DatabaseProvider.PostgreSql &&
                            (shape.Table!=shape.Table.ToLowerInvariant() || shape.Column!=shape.Column.ToLowerInvariant()))
                            throw new InvalidDataException("Use lower-case PostgreSQL target identifiers in raw SQL.");
                    }
                }
                else
                {
                    if (step.Sql.Length > 0 || step.Parameters.Count > 0 || step.Cleanup != null || step.Outputs != null ||
                        step.Op == "update" && (step.Values.Count > 0 || step.GeneratedKey.Length > 0) || step.Op == "insert" && step.Set.Count > 0)
                        throw new InvalidDataException($"{path}: unexpected fields for {step.Op}.");
                    if (!Regex.IsMatch(step.Table,@"\A"+Table+@"\z") || step.Rows < 1 || step.Restore is not ("always" or "ifUnchanged"))
                        throw new InvalidDataException($"{path}: invalid table, restore policy or row count.");
                    if (step.Key is {} k && k.ValueKind != JsonValueKind.Object &&
                        (step.Op != "insert" || k.ValueKind != JsonValueKind.Array || k.EnumerateArray().Any(v => v.ValueKind != JsonValueKind.String || !step.Values.ContainsKey(v.GetString()!))))
                        throw new InvalidDataException($"{path}: invalid key.");
                    var key = Key(step);
                    if (step.Op == "insert" && (step.Values.Count == 0 || (step.GeneratedKey.Length == 0) == (key.Count == 0) ||
                        step.Values.ContainsKey(step.GeneratedKey) || key.Any(p => !step.Values.TryGetValue(p.Key,out var value) || !JsonElement.DeepEquals(p.Value,value))) ||
                        step.Op == "update" && (step.Set.Count == 0 || key.Count == 0 || step.Set.Keys.Intersect(key.Keys,StringComparer.OrdinalIgnoreCase).Any()))
                        throw new InvalidDataException($"{path}: specify insert values and one key strategy, or update key and set.");
                    foreach (var name in step.Values.Keys.Concat(step.Set.Keys).Concat(key.Keys).Concat(step.GeneratedKey.Length > 0 ? [step.GeneratedKey] : []))
                        if (!Regex.IsMatch(name,@"\A"+Name+@"\z")) throw new InvalidDataException($"{path}: invalid column name.");
                }
                foreach (Match m in Regex.Matches(PackageJson.Write(step),@"\{\{data\.([^.{}]+)\.([^.{}]+)\."))
                    if (m.Groups[1].Value == seed.Id && !previous.Contains(m.Groups[2].Value)) throw new InvalidDataException($"{path}: use outputs of earlier steps only.");
                previous.Add(step.Id!);
            }
        }
        foreach (var test in tests)
            if (test.Seeds?.Any(id => package.Seeds?.Any(s => s.Id == id) != true) == true)
                throw new InvalidDataException("Case references an unknown seed.");
    }

    public static async Task<SeedDefinition> ResolveAsync(SeedDefinition seed,TestRun run,DateTimeOffset now,Func<string,Task<IdentitySession>> identity)
    {
        if (seed.Kind == "openSearch") return await SearchPlans.ResolveAsync(seed,run,now,identity);
        var copy = PackageJson.Clone(seed);
        async Task<JsonElement> Resolve(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.Object)
            {
                if (!value.TryGetProperty("type",out var type) || !value.TryGetProperty("value",out var inner) || inner.ValueKind == JsonValueKind.Object)
                    throw new InvalidDataException("Specify a scalar or typed seed value.");
                return JsonSerializer.SerializeToElement(new { type = type.GetString(), value = await Resolve(inner) });
            }
            if (value.ValueKind == JsonValueKind.Array) throw new InvalidDataException("Seed values must be scalars.");
            if (value.ValueKind != JsonValueKind.String || !value.GetString()!.Contains("{{")) return value;
            var text = value.GetString()!;
            var m = Binding.Match(text);
            if (!m.Success) throw new InvalidDataException("Use a complete seed binding.");
            if (m.Groups[1].Value == "identity") return IdentityBindings.Claim(await identity(m.Groups[2].Value),m.Groups[3].Value);
            if (m.Groups[1].Value == "data" && m.Groups[2].Value == seed.Id) return value;
            if (m.Groups[1].Success) return ValueBindings.Resolve(text,null,run:run);
            var offset = m.Groups[4].Value;
            return JsonSerializer.SerializeToElement(now.AddMinutes(offset.Length == 0 ? 0 : int.Parse(offset[..^1]) * (offset[^1] == 'h' ? 60 : 1)));
        }
        foreach (var step in copy.Steps!.ToArray())
        {
            foreach (var map in new[] { step.Values,step.Set })
                foreach (var key in map.Keys.ToArray()) map[key] = await Resolve(map[key]);
            if (step.Key is { ValueKind: JsonValueKind.Object })
            {
                var keys = Key(step);
                foreach (var key in keys.Keys.ToArray()) keys[key] = await Resolve(keys[key]);
                copy.Steps![copy.Steps.IndexOf(step)] = step with { Key = JsonSerializer.SerializeToElement(keys) };
            }
            foreach (var parameter in step.Parameters.Concat(step.Cleanup?.Parameters ?? []).Where(p => !p.IsNull))
            {
                var cell = await Resolve(JsonSerializer.SerializeToElement(parameter.Value));
                parameter.Value = ValueBindings.Text(cell);
                parameter.IsNull = cell.ValueKind == JsonValueKind.Null;
            }
        }
        return copy;
    }
}
