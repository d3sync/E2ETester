using E2ETester.Application;
using E2ETester.Core;

namespace E2ETester.Infrastructure;

public sealed partial class AgentWorkspace
{
    private void SearchAllowed(SearchDefinition search)
    {
        if (!configuration.AllowSavedSearches || !configuration.SavedSearches.Any(s=>
            s.Id==search.Id && SearchReads.Fingerprint(s)==SearchReads.Fingerprint(search)))
            throw new InvalidOperationException("search_not_permitted");
    }

    private SearchReads Searches() => new(new SearchReader(alias=>
    {
        var profile=configuration.SearchConnections.Single(p=>p.Alias==alias);
        return (profile,EnvironmentValue(profile.SecretEnvironmentVariable) ?? "");
    }), SearchAllowed,alias=>configuration.SearchConnections.Any(p=>p.Alias==alias));

    private void AuthorizeFixture(TestPackage package,DataDefinition definition)
    {
        if (definition.SearchId!=null) SearchAllowed(package.Searches!.Single(s=>s.Id==definition.SearchId));
        else QueryAllowed(package.Queries.Single(q=>q.Id==definition.QueryId));
    }

    public async Task<SearchEvidence> SearchAsync(string runId,string searchId,CancellationToken token)
    {
        await commands.WaitAsync(token);
        try
        {
            Idle();
            var run=await GetRunAsync(runId);
            var search=run.Package.Searches!.Single(s=>s.Id==searchId);
            SearchAllowed(search);
            if (run.FinishedAt==null) await ResolveInputsAsync(run,RunData.Needs(search),token);
            return await Searches().ExecuteAsync(search,run,token,Identity);
        }
        finally { commands.Release(); }
    }
}
