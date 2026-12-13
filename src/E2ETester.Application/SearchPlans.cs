using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using E2ETester.Core;

namespace E2ETester.Application;

public static class SearchPlans
{
    private static readonly Regex Token = new(@"\{\{([^{}]+)\}\}");
    private static readonly Regex Time = new(@"\Anow(?:([+-]\d{1,5})([mhdM]))?(?:\|([a-zA-Z0-9._:-]{1,64}))?\z");

    public static string Concrete(string name) =>
        Regex.IsMatch(name, @"\A[a-z0-9][a-z0-9._-]{0,254}\z") ? name :
            throw new InvalidDataException("Specify one concrete, non-system index name.");

    private static JsonElement Clock(string expression, DateTimeOffset now)
    {
        var m = Time.Match(expression);
        if (!m.Success) throw new InvalidDataException("Invalid time expression.");
        var n = m.Groups[1].Success ? int.Parse(m.Groups[1].Value,CultureInfo.InvariantCulture) : 0;
        var utc = now.UtcDateTime;
        var at = new DateTimeOffset(m.Groups[2].Value switch
        {
            "M" => utc.AddMonths(n), "d" => utc.AddDays(n), "h" => utc.AddHours(n), _ => utc.AddMinutes(n)
        });
        return m.Groups[3].Value switch
        {
            "epochMillis" => JsonSerializer.SerializeToElement(at.ToUnixTimeMilliseconds()),
            "epochSeconds" => JsonSerializer.SerializeToElement(at.ToUnixTimeSeconds()),
            var format => JsonSerializer.SerializeToElement(at.UtcDateTime.ToString(format.Length == 0 ?
                "yyyy-MM-dd'T'HH:mm:ss.fff'Z'" : format.Length == 1 ? "%"+format : format,CultureInfo.InvariantCulture))
        };
    }

    private static string Index(string name,DateTimeOffset now) =>
        Concrete(Token.Replace(name,m => ValueBindings.Text(Clock(m.Groups[1].Value,now))));

    public static void Validate(SeedDefinition seed)
    {
        if (seed.Provider != null || seed.Steps != null || seed.Precheck != null || seed.Documents is not { Count: >= 1 and <= 500 } ||
            seed.Index == null || seed.Refresh is not (null or "true" or "wait_for" or "false") ||
            !Regex.IsMatch(seed.TagField ?? "seed",@"\A[A-Za-z][A-Za-z0-9_-]{0,63}\z") ||
            seed.Verify is {} v && (v.QueryId != null || v.Expect != null || v.Search is not { ValueKind: JsonValueKind.Object } || v.ExpectHits is null or < 0))
            throw new InvalidDataException("Invalid OpenSearch seed, verification or document count.");
        var now = DateTimeOffset.UtcNow;
        Index(seed.Index,now);
        if (seed.EnsureIndex is {} copy)
        {
            Index(copy.CopyFrom,now);
            foreach (var alias in copy.Aliases ?? []) Concrete(alias);
        }
        var ids = new HashSet<string>();
        foreach (var doc in seed.Documents)
        {
            if (!Regex.IsMatch(doc.Id ?? "",@"\A[A-Za-z0-9_-]{1,128}\z") || !ids.Add(doc.Id!) ||
                doc.Source.ValueKind != JsonValueKind.Object ||
                doc.Source.TryGetProperty(seed.TagField ?? "seed",out var field) && (field.ValueKind != JsonValueKind.String || field.GetString() != seed.Tag))
                throw new InvalidDataException("Use unique short document IDs, object sources and a consistent seed tag.");
            if (doc.Source.GetRawText().Contains("{{data."+seed.Id+".",StringComparison.Ordinal))
                throw new InvalidDataException("A document cannot use its own unpublished seed outputs.");
            Check(doc.Source);
        }
        static void Check(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.Object)
                foreach (var p in value.EnumerateObject())
                {
                    if (p.Name.Contains("{{")) throw new InvalidDataException("Bindings belong in values only.");
                    Check(p.Value);
                }
            if (value.ValueKind == JsonValueKind.Array) foreach (var item in value.EnumerateArray()) Check(item);
            if (value.ValueKind != JsonValueKind.String) return;
            var text = value.GetString()!;
            if (Token.Replace(text,"").Contains("{{")) throw new InvalidDataException("Incomplete document binding.");
            foreach (Match m in Token.Matches(text))
                if (!Time.IsMatch(m.Groups[1].Value) && !Regex.IsMatch(m.Groups[1].Value,@"\A(data|identity|case)\.[^.{}]+\..+\z"))
                    throw new InvalidDataException("Unsupported document binding.");
        }
    }

    public static async Task<JsonNode?> ResolveBodyAsync(JsonElement body,TestRun run,DateTimeOffset now,
        Func<string,Task<IdentitySession>> identity,FixtureSelection? fixture=null,string? responseBody=null)
    {
        async Task<JsonNode?> Resolve(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.Object)
            {
                var obj = new JsonObject();
                foreach (var p in value.EnumerateObject()) obj.Add(p.Name,await Resolve(p.Value));
                return obj;
            }
            if (value.ValueKind == JsonValueKind.Array)
            {
                var array = new JsonArray();
                foreach (var item in value.EnumerateArray()) array.Add(await Resolve(item));
                return array;
            }
            if (value.ValueKind != JsonValueKind.String) return JsonNode.Parse(value.GetRawText());
            var text = value.GetString()!;
            var result = new System.Text.StringBuilder();
            int offset = 0;
            foreach (Match m in Token.Matches(text))
            {
                var expression = m.Groups[1].Value;
                var parts = expression.Split('.',3);
                var cell = parts[0] == "identity" ? IdentityBindings.Claim(await identity(parts[1]),parts[2]) :
                    Time.IsMatch(expression) ? Clock(expression,now) : ValueBindings.Resolve(m.Value,fixture,responseBody,run);
                if (m.Length == text.Length) return JsonNode.Parse(cell.GetRawText());
                result.Append(text,offset,m.Index-offset).Append(ValueBindings.Text(cell));
                offset = m.Index+m.Length;
            }
            return JsonValue.Create(result.Append(text[offset..]).ToString());
        }
        return await Resolve(body);
    }

    public static async Task<SeedDefinition> ResolveAsync(SeedDefinition seed,TestRun run, DateTimeOffset now,Func<string,Task<IdentitySession>> identity)
    {
        var docs = new List<SearchDocument>();
        foreach (var doc in seed.Documents!)
        {
            var body = (await ResolveBodyAsync(doc.Source,run,now,identity))!.AsObject();
            body[seed.TagField ?? "seed"] = seed.Tag;
            docs.Add(new($"{seed.Tag}-{run.Id[..12]}-{doc.Id}",JsonSerializer.SerializeToElement(body)));
        }
        return seed with { Documents=docs, Index=Index(seed.Index!,now), Refresh=seed.Refresh ?? "true", TagField=seed.TagField ?? "seed",
            EnsureIndex=seed.EnsureIndex is {} copy ? new(Index(copy.CopyFrom,now),copy.Aliases ?? []) : null };
    }
}
