using System.Text.Json;
using System.Text.RegularExpressions;
using E2ETester.Application;
using E2ETester.Core;

namespace E2ETester.Infrastructure;

public sealed class SearchReader(Func<string,(SearchConnection Profile,string Secret)> resolve) : ISearchReader
{
    public async Task<JsonElement> ReadAsync(SearchDefinition search,CancellationToken token)
    {
        if (!Regex.IsMatch(search.Index,@"\A[a-z0-9*][a-z0-9._*-]{0,254}\z"))
            throw new InvalidDataException("Invalid search index.");
        var (profile,secret)=resolve(search.ConnectionRef);
        if (profile.Alias!=search.ConnectionRef) throw new InvalidOperationException("Search alias mismatch.");
        using var client=new SearchClient(profile with { AllowSeeding=false },secret,[],search.TimeoutSeconds);
        var response=await client.Send(HttpMethod.Post,search.Index+"/_search?allow_partial_search_results=false&allow_no_indices=false&ignore_unavailable=false",token,search.Body);
        return JsonSerializer.SerializeToElement(response);
    }
}
