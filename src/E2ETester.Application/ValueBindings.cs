using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using E2ETester.Core;

namespace E2ETester.Application;

public static class ValueBindings
{
    private static readonly Regex Marker = new(@"\{\{([^{}]+)\}\}", RegexOptions.CultureInvariant);
    public static string Text(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();
    public static bool TryPointer(JsonElement root,string pointer,out JsonElement result)
    {
        result=root;
        foreach (var part in pointer.Split('/').Skip(1))
        {
            var key=part.Replace("~1","/").Replace("~0","~");
            if (result.ValueKind==JsonValueKind.Object && result.TryGetProperty(key,out var next)) result=next;
            else if (result.ValueKind==JsonValueKind.Array && int.TryParse(key,out var index) && index>=0 && index<result.GetArrayLength()) result=result[index];
            else return false;
        }
        return true;
    }

    public static JsonElement Resolve(string expression, FixtureSelection? fixture, string? responseBody = null, TestRun? run = null, Dictionary<string, string>? sources = null, IReadOnlyDictionary<string, string>? selectedAttempts = null)
    {
        var match = Marker.Match(expression);
        if (!match.Success || match.Length != expression.Length) throw new InvalidDataException("A typed binding must be a complete {{fixture.column}} or {{response./json/pointer}} expression.");
        var source = match.Groups[1].Value;
        if (source.StartsWith("case.", StringComparison.Ordinal))
        {
            var separator = source.IndexOf('.', 5);
            if (separator < 0) throw new InvalidDataException("Use {{case.case-id./json/pointer}}.");
            var id = source[5..separator];
            var explicitlySelected = selectedAttempts is not null && selectedAttempts.TryGetValue(id, out _);
            var attempt = explicitlySelected ? run?.Attempts.SingleOrDefault(a => a.CaseId == id && a.Id == selectedAttempts![id]) : run?.Attempts.LastOrDefault(a => a.CaseId == id);
            if (selectedAttempts is not null && !explicitlySelected)
                throw new InvalidOperationException($"No saved response can supply '{expression}'. Enter the verified value manually to run without this source case.");
            if (attempt is not { State: AttemptState.Completed, Response: { Truncated: false, ErrorCode: null, BodyEncoding: "text" } } || (!explicitlySelected && Outcomes.ForAttempt(attempt) != Verdict.Pass)) throw new InvalidOperationException($"Run source case '{id}' successfully before using its response.");
            if (sources is not null) sources[id] = attempt.Id;
            try { return Resolve("{{response." + source[(separator + 1)..] + "}}", null, attempt.Response.Body); }
            catch (JsonException) { throw new InvalidOperationException($"The saved response for '{id}' is not JSON and cannot supply this value. Choose a response containing the resource ID, find a saved resource, or enter the verified value manually."); }
        }
        JsonElement cell;
        if (source.StartsWith("data.", StringComparison.Ordinal))
        {
            var parts = source.Split('.', 3);
            if (parts.Length != 3 || run?.Package.SchemaVersion != "1.9") throw new InvalidDataException("Use {{data.id.column}} in schema 1.9.");
            var entry = RunData.Require(run, parts[1]);
            var row=entry.Outputs ?? entry.Result!.Rows[entry.RowIndex!.Value];
            if (entry.SearchEvidence != null && parts[2].StartsWith('/') &&
                TryPointer(JsonSerializer.SerializeToElement(row),parts[2],out cell)) return cell;
            if (!row.TryGetValue(parts[2], out cell))
                throw new InvalidOperationException($"Missing column '{parts[2]}' in run data '{parts[1]}'.");
        }
        else if (source.StartsWith("fixture.", StringComparison.Ordinal))
        {
            if (fixture is null || !fixture.Evidence.Result.Rows[fixture.RowIndex].TryGetValue(source[8..], out cell)) throw new InvalidOperationException($"Missing fixture value '{source}'. Select a fixture, enter a manual value, or disable the field.");
        }
        else if (source.StartsWith("response.", StringComparison.Ordinal))
        {
            if (responseBody is null) throw new InvalidOperationException("A complete API response is required for this parameter.");
            using var document = JsonDocument.Parse(responseBody);
            cell = document.RootElement;
            var pointer = source[9..];
            if (pointer.Length > 0 && !pointer.StartsWith('/')) throw new InvalidDataException("Response bindings use JSON Pointer.");
            if (!TryPointer(cell,pointer,out cell)) throw new InvalidOperationException($"Missing response value '{pointer}'.");
            cell = cell.Clone();
        }
        else throw new InvalidDataException($"Unknown binding '{source}'.");
        return cell;
    }

    public static RequestDefinition Request(RequestDefinition template, FixtureSelection? fixture, TestRun? run = null, IReadOnlyDictionary<string, string>? selectedAttempts = null, IReadOnlyDictionary<string, JsonElement>? manualValues = null)
    {
        var request = PackageJson.Clone(template);
        JsonElement ResolveValue(string expression) => manualValues is not null && manualValues.TryGetValue(expression, out var manual)
            ? manual : Resolve(expression, fixture, run: run, sources: request.CaptureSources, selectedAttempts: selectedAttempts);
        string Replace(string text, bool url = false) => Marker.Replace(text, m =>
        {
            var value = Text(ResolveValue(m.Value));
            return url ? Uri.EscapeDataString(value) : value;
        });
        request.Url = Replace(request.Url, true);
        if (request.Url.Contains("{{", StringComparison.Ordinal)) throw new InvalidDataException("An incomplete URL binding could not be resolved.");
        foreach (var f in request.Query.Concat(request.Headers).Where(f => f.Enabled)) f.Value = Replace(f.Value);
        if (request.SendBody && request.BodyKind is RequestBodyKind.FormUrlEncoded or RequestBodyKind.Multipart)
            foreach (var part in request.Parts.Where(p => p.Enabled && !p.Binary)) part.Value = Replace(part.Value);
        if (request.Query.Concat(request.Headers).Any(f => f.Enabled && f.Value.Contains("{{", StringComparison.Ordinal))) throw new InvalidDataException("An incomplete field binding could not be resolved.");
        if (request.SendBody && request.BodyKind == RequestBodyKind.Text && request.Body.Contains("{{", StringComparison.Ordinal))
        {
            if (!request.ContentType.Contains("json", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Body fixture bindings currently require JSON; use a complete binding as a JSON string value.");
            var node = JsonNode.Parse(request.Body);
            request.Body = Visit(node)?.ToJsonString(PackageJson.Options) ?? "null";
        }
        return request;

        JsonNode? Visit(JsonNode? node)
        {
            if (node is JsonValue val && val.TryGetValue<string>(out var text) && text.Contains("{{", StringComparison.Ordinal)) return JsonNode.Parse(ResolveValue(text).GetRawText());
            if (node is JsonObject obj) foreach (var p in obj.ToArray()) obj[p.Key] = Visit(p.Value?.DeepClone());
            if (node is JsonArray arr) for (var i = 0; i < arr.Count; i++) arr[i] = Visit(arr[i]?.DeepClone());
            return node;
        }
    }
    public static bool RequiresFixture(RequestDefinition request)
    {
        var values = request.Query.Concat(request.Headers).Where(f => f.Enabled).Select(f => f.Value).Append(request.Url);
        if (request.SendBody && request.BodyKind == RequestBodyKind.Text) values = values.Append(request.Body);
        if (request.SendBody && request.BodyKind is RequestBodyKind.Multipart or RequestBodyKind.FormUrlEncoded)
            values = values.Concat(request.Parts.Where(p => p.Enabled && !p.Binary).Select(p => p.Value));
        return values.Any(v => v.Contains("{{fixture.", StringComparison.Ordinal));
    }
    internal static IEnumerable<string> BindingValues(RequestDefinition request)
    {
        var values = request.Query.Concat(request.Headers).Where(f => f.Enabled).Select(f => f.Value).Append(request.Url);
        if (request.SendBody && request.BodyKind == RequestBodyKind.Text) values = values.Append(request.Body);
        if (request.SendBody && request.BodyKind is RequestBodyKind.Multipart or RequestBodyKind.FormUrlEncoded) values = values.Concat(request.Parts.Where(p => p.Enabled && !p.Binary).Select(p => p.Value));
        return values;
    }
    public static IEnumerable<string> CaseExpressions(RequestDefinition request, string caseId) =>
        Marker.Matches(string.Join("\n", BindingValues(request))).Select(m => m.Value)
            .Where(expression => expression.StartsWith("{{case." + caseId + ".", StringComparison.Ordinal)).Distinct();
    public static IEnumerable<string> Dependencies(RequestDefinition request)
    {
        return Regex.Matches(string.Join("\n", BindingValues(request)), @"\{\{case\.([^.{}]+)\.").Select(m => m.Groups[1].Value).Distinct();
    }
}
