using E2ETester.Application;
using E2ETester.Core;

namespace E2ETester.Infrastructure;

public sealed partial class AgentWorkspace
{
    private RunData DataEngine(TestRun run) => new(run, new(new DatabaseExecutor()), Databases(), coordinator.SaveAsync, Identity, QueryAllowed, Searches());

    private async Task ResolveCaseAsync(TestRun run, TestCase test)
    {
        foreach (var check in test.SearchChecks ?? [])
            SearchAllowed(run.Package.Searches!.Single(s=>s.Id==check.SearchId));
        await ResolveInputsAsync(run,RunData.Needs(run.Package,test),default);
    }

    private async Task ResolveInputsAsync(TestRun run,string[] ids,CancellationToken token)
    {
        foreach (var id in RunData.Dependencies(run.Package, ids))
        {
            if (run.Package.Seeds?.FirstOrDefault(s => s.Id == id) is {} seed) { _ = Seeds(run,seed); continue; }
            var definition = run.Package.Data!.Single(d => d.Id == id);
            AuthorizeFixture(run.Package,definition);
        }
        await DataEngine(run).ResolveAsync(ids,token:token);
        foreach (var id in ids) RunData.Require(run, id);
    }

    public async Task<object> DataAsync(string runId, string[]? ids = null, bool reload = false,
        string? choose = null, int? rowIndex = null, Dictionary<string,string>? keys = null,
        bool list = false, CancellationToken token = default)
    {
        await commands.WaitAsync(token);
        try
        {
            Idle();
            var run = await GetRunAsync(runId);
            var engine = DataEngine(run);
            var definitions = run.Package.Data ?? [];
            var targets = choose != null ? [choose] : ids ?? definitions.Select(d => d.Id).Concat((run.Data ?? []).Where(r => r.Outputs != null).Select(r => r.Id)).Distinct().ToArray();
            foreach (var id in targets)
            {
                if (run.Package.Seeds?.FirstOrDefault(s => s.Id == id) is {} seed) { _ = Seeds(run,seed); continue; }
                var definition = definitions.Single(d => d.Id == id);
                AuthorizeFixture(run.Package,definition);
            }
            if (choose != null) await engine.SelectAsync(choose, rowIndex, keys);
            else if (!list) await engine.ResolveAsync(targets,reload,token);
            return targets.Select(id =>
            {
                var entry = engine.Current(id) ?? throw new InvalidOperationException("Data has not been published yet.");
                return new { id, entry.State, entry.Reason, entry.Revision, entry.RowIndex,
                    values = entry.State == "resolved" && entry.RowIndex is int index ? entry.Outputs ?? entry.Result!.Rows[index] : null,
                    rows = entry is { Select: "choose", State: "unresolved" } ? entry.Result?.Rows : null };
            }).ToArray();
        }
        finally { commands.Release(); }
    }
}
