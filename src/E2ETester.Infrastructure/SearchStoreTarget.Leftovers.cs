using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using E2ETester.Core;

namespace E2ETester.Infrastructure;

public sealed record SeededHit(string Index,string Id,string Date,string Tag,string Field,string? Routing,long Sequence,long Term);

public sealed partial class SearchStoreTarget
{
    private static object Term(string field,string tag) => new { term=new Dictionary<string,string> { [field]=tag } };
    private static object Tagged(string field,string tag) => new { @bool=new {
        should=new[] { Term(field,tag),Term(field+".keyword",tag) },minimum_should_match=1 } };

    public async Task<List<SeededHit>> FindAsync(SeedDefinition seed,CancellationToken token)
    {
        if (seed.ConnectionRef != profile.Alias || seed.Kind!="openSearch") throw new InvalidOperationException("Select the package connection.");
        SearchClient.Validate(profile,blocked);
        if (!profile.AllowSeeding || profile.WritablePatterns.Count == 0) throw new InvalidOperationException("No writable indices.");
        using var client = new SearchClient(profile,secret,blocked);
        var field = seed.TagField ?? "seed";
        var body = new { size=500,seq_no_primary_term=true,query=Tagged(field,seed.Tag) };
        var result = await client.Send(HttpMethod.Post,string.Join(",",profile.WritablePatterns)+"/_search?ignore_unavailable=true&allow_no_indices=true",token,body);
        var list = new List<SeededHit>();
        foreach (var hit in result!["hits"]!["hits"]!.AsArray())
        {
            var id = hit!["_id"]!.ToString();
            if (hit["_source"]?[field]?.ToString()!=seed.Tag ||
                !Regex.IsMatch(id,@"\A"+Regex.Escape(seed.Tag)+@"-[a-f0-9]{12}-[a-zA-Z0-9_-]{1,128}\z")) continue;
            var index = hit["_index"]!.ToString();
            SearchClient.Writable(profile,blocked,index);
            var source = hit["_source"]!;
            list.Add(new(index,id,(source["@timestamp"] ?? source["dt"] ?? source["date"])?.ToString() ?? "unknown",
                seed.Tag,field,hit["_routing"]?.ToString() ?? seed.Routing,hit["_seq_no"]!.GetValue<long>(),hit["_primary_term"]!.GetValue<long>()));
        }
        return list;
    }

    public async Task DeleteSelectedAsync(SeedDefinition seed,SeededHit hit,CancellationToken token)
    {
        if (seed.ConnectionRef != profile.Alias || seed.Kind!="openSearch" || seed.Tag!=hit.Tag || hit.Field!=(seed.TagField ?? "seed") ||
            !Regex.IsMatch(hit.Id,@"\A"+Regex.Escape(seed.Tag)+@"-[a-f0-9]{12}-[a-zA-Z0-9_-]{1,128}\z"))
            throw new InvalidOperationException("Invalid seed selection.");
        using var client = Open(hit.Index);
        if (await Metadata(client,hit.Index,token) == null) return;
        var path = hit.Index+"/_doc/"+hit.Id;
        var route = string.IsNullOrEmpty(hit.Routing) ? "" : "routing="+Uri.EscapeDataString(hit.Routing);
        var current = await client.Send(HttpMethod.Get,path+"?"+route,token,missing:true);
        if (current == null) return;
        if (current["_source"]?[hit.Field]?.ToString()!=hit.Tag) throw new InvalidOperationException("Seed tag changed.");
        await client.Send(HttpMethod.Delete,path+$"?refresh=true&if_seq_no={hit.Sequence}&if_primary_term={hit.Term}&"+route,token,missing:true);
    }
}
