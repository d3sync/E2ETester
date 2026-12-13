using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using E2ETester.Application;
using E2ETester.Core;

namespace E2ETester.Infrastructure;

public sealed partial class AgentWorkspace
{
    private sealed record EnvironmentEntry(string RunId, PreparationRecovery Recovery);
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private async Task<List<EnvironmentEntry>> EnvironmentEntries()
    {
        if (!OperatingSystem.IsWindows()) return [];
        return await new ProtectedProfileStore(Path.Combine(configuration.Workspace, "Preparation")).LoadAsync<List<EnvironmentEntry>>() ?? [];
    }
    private Task SaveEnvironment(List<EnvironmentEntry> entries)
    {
        if (!OperatingSystem.IsWindows()) throw new InvalidOperationException("preparation_not_permitted");
        return new ProtectedProfileStore(Path.Combine(configuration.Workspace, "Preparation")).SaveAsync(entries);
    }
    private IPreparationTarget EnvironmentTarget(PreparationRecovery entry)
    {
        var plan = entry.Plan;
        if (plan.Kind == PreparationKind.DatabaseValue)
        {
            var db = configuration.Databases.SingleOrDefault(d => d.Alias == plan.ConnectionRef && d.Provider == plan.Provider && d.AllowPreparation)
                ?? throw new InvalidOperationException("preparation_not_permitted");
            var connection = EnvironmentValue(db.ConnectionEnvironmentVariable) ?? "";
            if (connection.Length == 0 || Hash(connection) != entry.ConnectionFingerprint) throw new InvalidOperationException("preparation_target_changed");
            return new DatabasePreparationTarget(new(db.Alias, db.Provider, connection, false));
        }
        if (!configuration.AllowHttp) throw new InvalidOperationException("http_not_permitted");
        foreach (var request in new[] { plan.CaptureRequest, plan.UpdateRequest })
        {
            Target(RequestUrls.Resolve(entry.BaseUrl, request));
            if (request.FollowRedirects || request.ProxyUrl.Length > 0 || request.ClientCertificateThumbprint.Length > 0 || request.Headers.Any(h => h.Enabled && h.Name.Equals("Host", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("target_not_permitted");
        }
        return new ApiPreparationTarget(entry.BaseUrl, new HttpTransport(), (alias, _) => Identity(alias), evidence => entry.HttpEvidence.Add(evidence));
    }
    public async Task<object> ListPreparationsAsync()
    {
        await commands.WaitAsync();
        try { return (await EnvironmentEntries()).Select(e => new { e.RunId, operationId = e.Recovery.Id, e.Recovery.CaseId, e.Recovery.Status }).ToArray(); }
        finally { commands.Release(); }
    }
    // The caller supplies a stable ID. Once persisted, even uncertain writes cannot be replayed.
    public async Task<object> PrepareEnvironmentAsync(string runId, string caseId, string operationId, CancellationToken token)
    {
        await commands.WaitAsync(token);
        try
        {
            Idle();
            if (!configuration.AllowPreparation || !OperatingSystem.IsWindows()) throw new InvalidOperationException("preparation_not_permitted");
            if (!Guid.TryParse(operationId, out _)) throw new InvalidDataException("Use a UUID operation ID.");
            var entries = await EnvironmentEntries();
            var old = entries.SingleOrDefault(e => e.Recovery.Id == operationId);
            if (old is not null)
            {
                if (old.RunId != runId || old.Recovery.CaseId != caseId) throw new InvalidOperationException("stale_preparation");
                return new { operationId, state = old.Recovery.Status };
            }
            var run = await GetRunAsync(runId);
            if (run.FinishedAt is not null) throw new InvalidOperationException("run_finished");
            var test = run.Package.Cases.Single(c => c.Id == caseId);
            var plan = test.Preparation ?? throw new InvalidOperationException("preparation_required");
            Preparations.Validate(plan);
            if (!configuration.ApprovedPreparations.Any(p => PackageJson.Write(p) == PackageJson.Write(plan))) throw new InvalidOperationException("preparation_not_permitted");
            if (plan.RequireFreshLogin && plan.Kind == PreparationKind.ApiValue && new[] { plan.CaptureRequest.IdentityRef, plan.UpdateRequest.IdentityRef }.Contains(test.Request.IdentityRef)) throw new InvalidOperationException("preparation_not_permitted");
            var identity = await Identity(test.Request.IdentityRef);
            var template=plan;
            await ResolveCaseAsync(run, test);
            plan=await IdentityBindings.ResolveAsync(plan,Identity,run);
            if (PermissionIdentity.Matches(plan, identity))
            {
                try { await IdentityBindings.CheckSameAccountAsync(template,identity,Identity); return new { operationId, state = "identity_ready", identityRef = identity.Alias }; }
                catch(InvalidOperationException) { /* Prepare the source account, then sign in as that account for this role. */ }
            }
            if (entries.Any(e => e.Recovery.Status != "restored")) throw new InvalidOperationException("restoration_required");
            var db = configuration.Databases.SingleOrDefault(d => d.Alias == plan.ConnectionRef);
            var entry = new PreparationRecovery { Id = operationId, RunId = runId, CaseId = caseId, PackageId = run.Package.Id, BaseUrl = run.BaseUrl,
                IdentityRef = identity.Alias, PreviousTokenHash = Hash(identity.Secret), Plan = PackageJson.Clone(plan),
                ConnectionFingerprint = Hash(db is null ? "" : EnvironmentValue(db.ConnectionEnvironmentVariable) ?? "") };
            var target = EnvironmentTarget(entry);
            entry = entry with { OriginalJson = await target.ReadAsync(plan, token) };
            entries.Add(new(runId, entry));
            (run.PreparationLog ??= []).Add(Preparations.Audit(entry));
            await coordinator.SaveAsync(run);
            try { await Preparations.ApplyAsync(entry, target, () => SaveEnvironment(entries), token); }
            catch { run.PreparationLog.Add(Preparations.Audit(entry) with { Status = "apply_failed" }); await coordinator.SaveAsync(run); throw; }

            run.PreparationLog.Add(Preparations.Audit(entry));
            await coordinator.SaveAsync(run);
            return new { operationId, state = entry.Status, requiresFreshLogin = plan.RequireFreshLogin };
        }
        finally { commands.Release(); }
    }
    public async Task RestoreEnvironmentAsync(string runId, CancellationToken token, bool includeSeeds = true)
    {
        await commands.WaitAsync(token);
        try
        {
            Idle();
            var run = await GetRunAsync(runId);
            if (includeSeeds) await RestoreAllAsync(run,true,token);
            else await RestoreEnvironmentCoreAsync(run,token);
        }
        finally { commands.Release(); }
    }
    private async Task RestoreEnvironmentCoreAsync(TestRun run, CancellationToken token, DateTimeOffset? after = null)
    {
        var entries = await EnvironmentEntries();
        foreach (var item in entries.Where(e => e.RunId == run.Id && e.Recovery.Status != "restored" && (after == null || e.Recovery.StartedAt > after)).Reverse())
        {
            var entry = item.Recovery;
            try { await Preparations.RestoreAsync(entry, EnvironmentTarget(entry), () => SaveEnvironment(entries), token); }
            catch { (run.PreparationLog ??= []).Add(Preparations.Audit(entry) with { Status = "restoration_failed" }); await coordinator.SaveAsync(run); throw; }

            (run.PreparationLog ??= []).Add(Preparations.Audit(entry));
            await coordinator.SaveAsync(run);
        }
    }
    private async Task EnsureEnvironmentAsync(TestRun run, TestCase test, IdentitySession identity)
    {
        var pending = (await EnvironmentEntries()).Where(e => e.Recovery.Status != "restored" && !(e.Recovery.Status == "applied" && PermissionIdentity.IsPermissionPlan(e.Recovery.Plan))).ToList();
        var match = pending.SingleOrDefault(e => e.RunId == run.Id && e.Recovery.CaseId == test.Id);
        if (pending.Any(e => e != match)) throw new InvalidOperationException("restoration_required");
        if (test.Preparation is null) return;
        await IdentityBindings.CheckSameAccountAsync(test.Preparation,identity,Identity);
        test = test with { Preparation = await IdentityBindings.ResolveAsync(test.Preparation,Identity,run) };
        if (PermissionIdentity.IsPermissionPlan(test.Preparation))
        {
            if (PermissionIdentity.Matches(test.Preparation, identity)) return;
            throw new InvalidOperationException("authentication_required: named identity needs the expected permission claim and an unexpired JWT");
        }
        var entry = match?.Recovery;
        if (entry is null || entry.Status != "applied" || entry.BaseUrl != run.BaseUrl || PackageJson.Write(entry.Plan) != PackageJson.Write(test.Preparation)) throw new InvalidOperationException("preparation_required");
        _ = EnvironmentTarget(entry);
        if (!entry.Plan.RequireFreshLogin) return;
        if (identity.Alias != entry.IdentityRef || string.IsNullOrWhiteSpace(identity.Secret) || Hash(identity.Secret) == entry.PreviousTokenHash) throw new InvalidOperationException("authentication_required");
        if (entry.Plan.JwtClaim.Length == 0) return;
        try
        {
            var part = identity.Secret.Split('.')[1].Replace('-', '+').Replace('_', '/');
            using var jwt = JsonDocument.Parse(Convert.FromBase64String(part.PadRight((part.Length + 3) / 4 * 4, '=')));
            var claim = jwt.RootElement.GetProperty(entry.Plan.JwtClaim);
            if (!Preparations.Equal(claim.ValueKind == JsonValueKind.String ? claim.GetString()! : claim.GetRawText(), entry.Plan.ValueJson)) throw new InvalidDataException();
        }
        catch { throw new InvalidOperationException("authentication_required"); }
    }
}
