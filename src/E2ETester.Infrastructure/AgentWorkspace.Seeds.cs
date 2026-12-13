using E2ETester.Application;
using E2ETester.Core;

namespace E2ETester.Infrastructure;

public sealed partial class AgentWorkspace
{
    private SeedWorkspace SeedJournal => new(configuration.Workspace);

    private SeedService Seeds(TestRun run,SeedDefinition definition)
    {
        if (definition.Kind == "openSearch")
        {
            var profile = configuration.SearchConnections.SingleOrDefault(p => p.Alias == definition.ConnectionRef);
            if (!OperatingSystem.IsWindows() || !configuration.AllowSeeding || profile is not { AllowSeeding:true } ||
                !configuration.ApprovedSeeds.Contains(SeedPlans.Fingerprint(definition),StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException("seeding_not_permitted");
            return new(run,new SearchStoreTarget(profile,EnvironmentValue(profile.SecretEnvironmentVariable) ?? "",configuration.ProtectedHosts),
                SeedJournal,coordinator.SaveAsync,Identity);
        }
        var db = configuration.Databases.SingleOrDefault(d => d.Alias == definition.ConnectionRef && d.Provider == definition.Provider);
        if (!OperatingSystem.IsWindows() || !configuration.AllowSeeding || db is not { AllowSeeding: true } ||
            !configuration.ApprovedSeeds.Contains(SeedPlans.Fingerprint(definition),StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("seeding_not_permitted");
        foreach (var queryId in SeedPlans.Queries(definition)) QueryAllowed(run.Package.Queries.Single(q => q.Id == queryId));
        return SeedWorkspace.Create(configuration.Workspace,run,
            new(db.Alias,db.Provider,EnvironmentValue(db.ConnectionEnvironmentVariable) ?? "",false,true),
            coordinator.SaveAsync,Identity,configuration.ProtectedHosts);
    }

    private async Task RequireSeedsAsync(TestRun run,TestCase test)
    {
        SeedPlans.Require(run,test);
        if (test.Seeds is not { Count: > 0 }) return;
        var entries = await SeedJournal.LoadAsync();
        foreach (var id in test.Seeds)
        {
            var definition = run.Package.Seeds!.Single(s => s.Id == id);
            var service = Seeds(run,definition);
            service.RequireActive(entries,id);
        }
    }

    public async Task<object> ListSeedsAsync(string runId)
    {
        await commands.WaitAsync();
        try
        {
            var run = await GetRunAsync(runId);
            var records = await SeedJournal.LoadAsync();
            return (run.Package.Seeds ?? []).Select(seed =>
            {
                var last = records.LastOrDefault(r => r.RunId == runId && r.Definition.Id == seed.Id);
                return new { seed.Id,seed.Title,seed.Tag,seed.ConnectionRef,fingerprint=SeedPlans.Fingerprint(seed),
                    state=last?.Audit.State ?? "not applied",operationId=last?.Audit.OperationId,pending=last?.Pending ?? false };
            }).ToArray();
        }
        finally { commands.Release(); }
    }

    public async Task<object> SeedAsync(string runId,string seedId,string? operationId,CancellationToken token)
    {
        await commands.WaitAsync(token);
        try
        {
            Idle();
            var run = await GetRunAsync(runId);
            var definition = run.Package.Seeds!.Single(s => s.Id == seedId);
            var service = Seeds(run,definition);
            if (operationId != null)
            {
                operationId = Guid.Parse(operationId).ToString("N");
                var existing = (await SeedJournal.LoadAsync()).SingleOrDefault(e => e.Audit.OperationId == operationId);
                if (existing != null)
                {
                    if (existing.RunId != runId || existing.Definition.Id != seedId) throw new InvalidOperationException("Operation ID already in use.");
                    return existing.ApplyResult ?? existing.Audit;
                }
            }
            await DataEngine(run).ResolveAsync(SeedPlans.Dependencies(definition,run.Package).Where(id => !id.StartsWith("case:")),token:token);
            var preview = await service.PreviewAsync(definition,token);
            if (operationId == null) return new { preview.Definition,preview.Fingerprint,preview.At,preview.Destination };
            return await service.ApplyAsync(preview,operationId,token);
        }
        finally { commands.Release(); }
    }

    public async Task<object> CleanupSeedsAsync(string runId,CancellationToken token)
    {
        await commands.WaitAsync(token);
        try
        {
            Idle();
            await RestoreAllAsync(await GetRunAsync(runId),true,token);
            return new { cleaned = true };
        }
        finally { commands.Release(); }
    }

    private async Task RestoreAllAsync(TestRun run,bool explicitReview,CancellationToken token,TestCase? test = null,bool includeManual = false)
    {
        var records=await SeedJournal.LoadAsync();
        SeedService.Reconcile(run,records);
        var seeds = records.Where(r => r.Pending && r.RunId == run.Id &&
            (test == null || r.Definition.Scope == "case" && test.Seeds?.Contains(r.Definition.Id) == true)).OrderByDescending(r => r.Audit.StartedAt);
        foreach (var entry in seeds)
        {
            // Manual review delays this and older changes. It does not invalidate the HTTP attempt.
            if (test!=null && !includeManual && entry.Definition.Cleanup=="manual") break;
            await RestoreEnvironmentCoreAsync(run,token,entry.Audit.StartedAt);
            var definition = run.Package.Seeds!.Single(s => s.Id == entry.Definition.Id);
            await Seeds(run,definition).CleanupAsync(entry.Audit.OperationId,token,explicitReview || includeManual && entry.Audit.State == "applied");
        }
        if (test == null) await RestoreEnvironmentCoreAsync(run,token);
    }
}
