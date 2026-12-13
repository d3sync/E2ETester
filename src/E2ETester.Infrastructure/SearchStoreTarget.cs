using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using E2ETester.Application;
using E2ETester.Core;

namespace E2ETester.Infrastructure;

public sealed partial class SearchStoreTarget(SearchConnection profile,string secret,IReadOnlyList<string> blocked) : ISearchStoreTarget
{
    public string Fingerprint => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(PackageJson.Write(profile))));
    private SearchClient Open(string index)
    {
        SearchClient.Writable(profile,blocked,index);
        return new(profile,secret,blocked);
    }

    private static async Task<JsonObject?> Metadata(SearchClient client,string index,CancellationToken token)
    {
        var data = await client.Send(HttpMethod.Get,SearchPlans.Concrete(index),token,missing:true);
        if (data == null) return null;
        if (data.Count != 1 || data[index] is not JsonObject record)
            throw new InvalidOperationException("Choose a concrete index instead of an alias or data stream.");
        return record;
    }
    private static string Uuid(JsonObject metadata) => metadata["settings"]!["index"]!["uuid"]!.GetValue<string>();

    public async Task<SearchReview> InspectAsync(SeedDefinition seed,CancellationToken token)
    {
        using var client = Open(seed.Index!);
        var cluster = await client.TestAsync(token);
        var index = await Metadata(client,seed.Index!,token);
        if (index == null && (seed.EnsureIndex == null || await Metadata(client,seed.EnsureIndex.CopyFrom,token) == null))
            throw new InvalidOperationException("Index is missing. Supply ensureIndex with an existing concrete source index.");
        return new(cluster.Name,cluster.Id,index != null,index == null ? null : Uuid(index));
    }

    private static async Task CheckCluster(SearchClient client,SeedRecovery entry,CancellationToken token)
    {
        var cluster = await client.TestAsync(token);
        if (cluster.Id != entry.ClusterId || cluster.Name != entry.Audit.Search!.Cluster)
            throw new InvalidOperationException("OpenSearch cluster changed. Check the original connection.");
    }

    private static async Task<bool> CheckIndex(SearchClient client,SeedRecovery entry,CancellationToken token,bool allowMissing=false)
    {
        await CheckCluster(client,entry,token);
        var index = await Metadata(client,entry.Definition.Index!,token);
        if (index == null && allowMissing) return false;
        if (index == null || Uuid(index) != entry.IndexId) throw new InvalidOperationException("Original OpenSearch index unavailable.");
        return true;
    }

    private static string Route(SeedDefinition seed) => string.IsNullOrEmpty(seed.Routing) ? "" : "?routing="+Uri.EscapeDataString(seed.Routing);

    public async Task ApplyAsync(SeedRecovery entry,Func<Task> persist,CancellationToken token)
    {
        var seed = entry.Definition;
        var index = seed.Index!;
        var audit = entry.Audit.Search!;
        using var client = Open(index);
        if (entry.IndexId == null)
        {
            await CheckCluster(client,entry,token);
            var copy = seed.EnsureIndex!;
            var source = await Metadata(client,copy.CopyFrom,token) ?? throw new InvalidOperationException("Source index missing.");
            var settings = source["settings"]!["index"]!.AsObject();
            foreach (var key in new[]{"uuid","creation_date","provided_name","version","history_uuid","creation_date_string","resize"})
                settings.Remove(key);
            var body = new { settings=new { index=settings }, mappings=source["mappings"], aliases=copy.Aliases!.ToDictionary(s=>s,_=>new {}) };
            entry.Audit.Transaction = "creating index";
            await persist();
            var created = await client.Send(HttpMethod.Put,index,token,body);
            if (created!["acknowledged"]?.GetValue<bool>() != true) throw new InvalidOperationException("Index creation unconfirmed.");
            audit.Created = true;
            entry.IndexId = Uuid((await Metadata(client,index,token))!);
            await persist();
        }
        await CheckIndex(client,entry,token);
        // Preserve pre-existing IDs even if the process dies before receiving individual bulk statuses.
        var existing = await client.Send(HttpMethod.Post,index+"/_mget"+Route(seed),token,
            new { ids=audit.Documents.Select(d=>d.Id).ToArray() });
        var before = existing!["docs"]!.AsArray();
        if (before.Count!=audit.Documents.Count || before.Any(d=>d?["found"]==null))
            throw new InvalidOperationException("Cannot check existing document IDs.");
        entry.ExistingDocumentIds = before.Where(d=>d!["found"]!.GetValue<bool>()).Select(d=>d!["_id"]!.ToString()).ToList();
        var lines = new StringBuilder();
        foreach (var doc in audit.Documents)
        {
            var action = new Dictionary<string,string> { ["_index"]=index, ["_id"]=doc.Id };
            if (!string.IsNullOrEmpty(seed.Routing)) action["routing"]=seed.Routing;
            lines.Append(JsonSerializer.Serialize(new { create=action })).Append('\n')
                .Append(JsonSerializer.Serialize(doc.Source)).Append('\n');
        }
        entry.Audit.Transaction = "bulk pending";
        await persist();
        var result = await client.Send(HttpMethod.Post,"_bulk?refresh="+seed.Refresh,token,lines.ToString());
        var items = result!["items"]!.AsArray();
        if (items.Count != audit.Documents.Count) throw new InvalidOperationException("Incomplete bulk response.");
        for (int n=0;n<items.Count;n++)
        {
            var item = items[n]!["create"]!;
            var doc = audit.Documents[n];
            if (item["_id"]?.ToString()!=doc.Id || item["_index"]?.ToString()!=index) throw new InvalidOperationException("Unexpected bulk item.");
            doc.Status = item["status"]!.GetValue<int>();
            doc.Sequence = item["_seq_no"]?.GetValue<long>();
        }
        if (audit.Documents.Any(d => d.Status != 201) || result["errors"]?.GetValue<bool>() == true)
        {
            entry.Audit.Transaction = "partial";
            throw new InvalidOperationException("Bulk create failed.");
        }
        entry.Audit.Transaction = "indexed";
        await persist();
    }

    private static int Total(JsonObject response)
    {
        var total = response["hits"]!["total"]!;
        if (total["relation"]?.ToString() != "eq") throw new InvalidOperationException("Incomplete search result.");
        return total["value"]!.GetValue<int>();
    }

    public async Task VerifyAsync(SeedRecovery entry,CancellationToken token)
    {
        if (entry.Definition.Verify is not {} verify) return;
        using var client = Open(entry.Definition.Index!);
        var body = JsonNode.Parse(verify.Search!.Value.GetRawText())!.AsObject();
        body["track_total_hits"] = true;
        body["size"] = 0;
        var result = await client.Send(HttpMethod.Post,entry.Definition.Index+"/_search"+Route(entry.Definition),token,body);
        var hits = Total(result!);
        entry.Audit.Search!.Hits = hits;
        if (hits != verify.ExpectHits) throw new InvalidOperationException("Search hit count mismatch.");
    }

    public async Task CleanupAsync(SeedRecovery entry,Func<Task> persist,CancellationToken token)
    {
        var seed = entry.Definition;
        using var client = Open(seed.Index!);
        if (entry.Audit.Transaction == "creating index") return; // No bulk request was started.
        var docs = entry.Audit.Search!.Documents;
        if (!await CheckIndex(client,entry,token,allowMissing:true))
        {
            foreach (var doc in docs.Where(d=>d.Cleanup.Length==0))
                doc.Cleanup=doc.Status is null or 201 ? "already absent (index missing)" : "not created";
            await persist();
            return;
        }
        foreach (var doc in docs)
        {
            if (doc.Status is not (null or 201) || doc.Status == null && entry.ExistingDocumentIds.Contains(doc.Id)) { doc.Cleanup="not created"; continue; }
            if (doc.Cleanup.Length != 0) continue;
            var path = seed.Index+"/_doc/"+doc.Id+Route(seed);
            var found = await client.Send(HttpMethod.Get,path,token,missing:true);
            if (found == null) doc.Cleanup="already absent";
            else
            {
                if (doc.Status == null && !JsonElement.DeepEquals(doc.Source,JsonSerializer.SerializeToElement(found["_source"])))
                    throw new InvalidOperationException("Unconfirmed bulk write. Inspect this document before cleanup.");
                var changed = doc.Sequence != null && found["_seq_no"]!.GetValue<long>() != doc.Sequence;
                var deleted = await client.Send(HttpMethod.Delete,path,token,missing:true);
                doc.Cleanup = deleted == null ? "already absent" : changed ? "deleted after modification" : "deleted";
            }
            await persist();
        }
        await client.Send(HttpMethod.Post,seed.Index+"/_refresh",token);
        var ids = docs.Where(d => d.Cleanup != "not created").Select(d => d.Id).ToArray();
        if (ids.Length == 0) return;
        var body = new { size=0,track_total_hits=true,query=new { @bool=new { filter=new object[] { Tagged(seed.TagField!,seed.Tag), new { ids=new { values=ids } } } } } };
        if (Total((await client.Send(HttpMethod.Post,seed.Index+"/_search"+Route(seed),token,body))!) != 0)
            throw new InvalidOperationException("Seed documents remain after cleanup.");
    }
}
