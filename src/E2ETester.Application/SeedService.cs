using System.Text.Json;
using E2ETester.Core;

namespace E2ETester.Application;

public interface ISeedJournal
{
    IDisposable Acquire();
    Task<List<SeedRecovery>> LoadAsync();
    Task SaveAsync(List<SeedRecovery> entries);
}

public interface ISeedTarget
{
    string Fingerprint { get; }
    Task ApplyAsync(SeedRecovery entry, Func<Task> persist, CancellationToken token);
    Task CleanupAsync(SeedRecovery entry, Func<Task> persist, CancellationToken token);
}

public interface ISearchStoreTarget : ISeedTarget
{
    Task<SearchReview> InspectAsync(SeedDefinition seed,CancellationToken token);
    Task VerifyAsync(SeedRecovery entry,CancellationToken token);
}
public sealed record SearchReview(string Cluster,string ClusterId,bool Exists,string? IndexId);

public interface IDatabaseSeedTarget : ISeedTarget
{
    string Destination { get; }
    Task<QueryEvidence> QueryAsync(QueryDefinition query,TestRun run,CancellationToken token);
}

public sealed record SeedPreview(SeedDefinition Definition, string Destination, DateTimeOffset At, string Fingerprint, string ConnectionFingerprint, SearchReview? Search = null);

public sealed class SeedService(TestRun run, ISeedTarget target, ISeedJournal journal,
    Func<TestRun,Task> save, Func<string,Task<IdentitySession>> identity)
{
    public void RequireActive(List<SeedRecovery> entries,string id)
    {
        var audit = SeedPlans.Latest(run,id);
        if (audit?.State != "applied" || !entries.Any(e => e.RunId == run.Id && e.Audit.OperationId == audit.OperationId &&
            e.Audit.State == "applied" && e.Fingerprint == target.Fingerprint))
            throw new InvalidOperationException("seed_required: Check the original connection and restore pending changes.");
    }

    private async Task CheckAsync(SeedCheck? check, TestRun context, CancellationToken token)
    {
        if (check == null) return;
        var query = context.Package.Queries.Single(q => q.Id == check.QueryId);
        var evidence = await ((IDatabaseSeedTarget)target).QueryAsync(query,context,token);
        var result = evidence.Result;
        if (result.ErrorCode != null || result.Truncated) throw new InvalidOperationException($"Seed check '{query.Id}' failed or was truncated.");
        if ((check.Expect == "rowExists") != (result.Rows.Count > 0))
            throw new InvalidOperationException($"Seed check '{query.Id}' expected {check.Expect}. Matched {result.Rows.Count} rows. First keys: {string.Join(", ",result.Rows.Take(5).Select(row => row.FirstOrDefault().Value.ToString()))}. Inspect this query and clean up recorded earlier runs.");
    }

    private bool Conflicts(SeedRecovery entry,SeedDefinition seed) =>
        entry.Pending && entry.Fingerprint == target.Fingerprint && entry.Definition.Id == seed.Id &&
        (seed.Kind != "openSearch" || entry.RunId == run.Id);

    // The protected journal is saved before the run snapshot. A crash can leave the latter behind.
    public static void Reconcile(TestRun run,IReadOnlyList<SeedRecovery> entries)
    {
        foreach (var audit in (run.SeedEvents ?? []).GroupBy(e=>e.OperationId).Select(g=>g.Last()).ToArray())
        {
            if (audit.State is "cleaned" or "acknowledged" or "failed") continue;
            var record=entries.SingleOrDefault(e=>e.RunId==run.Id && e.Audit.OperationId==audit.OperationId)
                ?? throw new InvalidOperationException($"Missing protected recovery record for seed '{audit.SeedId}'. Restore the original workspace before finishing.");
            if (!record.Pending)
            {
                run.SeedEvents!.Add(PackageJson.Clone(record.Audit));
                if (run.Data?.LastOrDefault(r=>r.Id==audit.SeedId) is {} output)
                {
                    output.State="stale";
                    output.Reason="Seed is no longer active.";
                }
                RunData.Invalidate(run,audit.SeedId,seedEvent:true);
            }
        }
    }

    public async Task<SeedPreview> PreviewAsync(SeedDefinition seed, CancellationToken token)
    {
        if (run.FinishedAt != null) throw new InvalidOperationException("run_finished");
        if ((await journal.LoadAsync()).Any(e => Conflicts(e,seed)))
            throw new InvalidOperationException("A previous operation for this seed needs cleanup.");
        var now = DateTimeOffset.UtcNow;
        var resolved = await SeedPlans.ResolveAsync(seed,run,now,identity);
        await CheckAsync(seed.Precheck,run,token);
        var review = target is ISearchStoreTarget search ? await search.InspectAsync(resolved,token) : null;
        var destination = review == null ? ((IDatabaseSeedTarget)target).Destination :
            $"{review.Cluster} · {resolved.Index} · " + (review.Exists ? "existing index" :
                $"CREATE from {resolved.EnsureIndex!.CopyFrom} · aliases {string.Join(", ",resolved.EnsureIndex.Aliases!)}");
        return new(resolved,destination,now,SeedPlans.Fingerprint(seed),target.Fingerprint,review);
    }

    private async Task RecordAsync(List<SeedRecovery> entries,SeedRecovery entry)
    {
        entry.Audit.At = DateTimeOffset.UtcNow;
        if (entry.ApplyResult?.State == entry.Audit.State) entry.ApplyResult.At = entry.Audit.At;
        await journal.SaveAsync(entries);
        (run.SeedEvents ??= []).Add(PackageJson.Clone(entry.Audit));
        await save(run);
    }

    private static void Publish(TestRun context, SeedRecovery entry)
    {
        var values = entry.Audit.Steps.SelectMany(step => step.Outputs.Select(p => (Name: step.Step.Id+"."+p.Key,p.Value)))
            .ToDictionary(p => p.Name,p => p.Value);
        var id = entry.Definition.Id;
        if (entry.Audit.Search is {} search)
        {
            values["_index"] = JsonSerializer.SerializeToElement(search.Index);
            var originals = context.Package.Seeds!.Single(s => s.Id == id).Documents!;
            for (var n=0;n<originals.Count;n++)
                values[originals[n].Id+"._id"] = JsonSerializer.SerializeToElement(search.Documents[n].Id);
        }
        RunData.Invalidate(context,id,seedEvent:true);
        if (values.Count == 0) return;
        var revision = (context.Data?.LastOrDefault(r => r.Id == id)?.Revision ?? 0)+1;
        (context.Data ??= []).Add(new(id,revision,"seedOutput",SeedPlans.Fingerprint(entry.Definition))
            { State="resolved", RowIndex=0, Outputs=values });
    }

    public async Task<SeedAudit> ApplyAsync(SeedPreview preview,string operationId,CancellationToken token)
    {
        operationId = Guid.Parse(operationId).ToString("N");
        using var lease = journal.Acquire();
        var entries = await journal.LoadAsync();
        if (entries.FirstOrDefault(e => e.Audit.OperationId == operationId) is {} prior)
        {
            if (prior.RunId != run.Id || prior.Definition.Id != preview.Definition.Id) throw new InvalidOperationException("Operation ID already in use.");
            return prior.ApplyResult ?? prior.Audit;
        }
        var original = run.Package.Seeds!.Single(s => s.Id == preview.Definition.Id);
        if (run.FinishedAt != null || preview.ConnectionFingerprint != target.Fingerprint || preview.Fingerprint != SeedPlans.Fingerprint(original) ||
            entries.Any(e => Conflicts(e,original)))
            throw new InvalidOperationException("Review this seed and connection again.");
        var definition = await SeedPlans.ResolveAsync(original,run,preview.At,identity);
        if (PackageJson.Write(definition) != PackageJson.Write(preview.Definition)) throw new InvalidOperationException("Seed parameters changed. Review again.");
        await CheckAsync(definition.Precheck,run,token);
        var audit = new SeedAudit(operationId,definition.Id,definition.Title,definition.Tag,definition.ConnectionRef,preview.At);
        if (preview.Search is {} review)
            audit.Search = new(review.Cluster,definition.Index!,definition.EnsureIndex?.CopyFrom,
                definition.Documents!.Select(d => new SearchItemAudit(d.Id,d.Source)).ToList());
        var entry = new SeedRecovery(run.Id,target.Fingerprint,definition,audit) { ClusterId=preview.Search?.ClusterId, IndexId=preview.Search?.IndexId };
        entries.Add(entry);
        await RecordAsync(entries,entry);
        try
        {
            await target.ApplyAsync(entry,() => journal.SaveAsync(entries),token);
        }
        catch (Exception)
        {
            if (audit.Search != null)
            {
                var partial = audit.Transaction == "partial";
                audit.State = audit.Transaction == "pending" ? "failed" : partial ? "bulk_failed" : "uncertain";
                audit.Message = partial ? "Bulk create failed. Removing successful items." :
                    audit.State == "failed" ? "Index validation failed." : "Check the recorded IDs before cleanup. Do not retry.";
                entry.ApplyResult = PackageJson.Clone(audit);
                await RecordAsync(entries,entry);
                if (partial) await CleanupCoreAsync(operationId,default,true);
                return entry.ApplyResult;
            }
            var uncertain = audit.Transaction is "committing" or "committed";
            audit.State = uncertain ? "uncertain" : "failed";
            audit.Transaction = uncertain ? "uncertain" : "rolled back";
            audit.Message = uncertain ? "Check and clean up recorded keys. Do not retry." : "Seed failed. No commit was attempted.";
            entry.ApplyResult = PackageJson.Clone(audit);
            await RecordAsync(entries,entry);
            return audit;
        }
        audit.State = "verifying";
        await RecordAsync(entries,entry);
        try
        {
            var context = PackageJson.Clone(run);
            Publish(context,entry);
            if (target is ISearchStoreTarget search) await search.VerifyAsync(entry,token);
            else await CheckAsync(definition.Verify, context,token);
            audit.Verification = definition.Verify == null ? "not requested" : "passed";
        }
        catch
        {
            audit.Verification = "failed";
            audit.State = "verification_failed";
            entry.ApplyResult = PackageJson.Clone(audit);
            await RecordAsync(entries,entry);
            await CleanupCoreAsync(operationId,default,true);
            return entry.ApplyResult;
        }
        Publish(run,entry);
        audit.State = "applied";
        entry.ApplyResult = PackageJson.Clone(audit);
        await RecordAsync(entries,entry);
        return audit;
    }

    public async Task AcknowledgeConflictAsync(string operationId)
    {
        using var lease = journal.Acquire();
        var entries = await journal.LoadAsync();
        var entry = entries.Single(e => e.RunId == run.Id && e.Audit.OperationId == operationId);
        if (entry.Audit.State != "conflict" || !entry.Audit.Steps.Any(s => s.Cleanup == "conflict") ||
            entry.Audit.Transaction != "committed" || entry.Fingerprint != target.Fingerprint)
            throw new InvalidOperationException("Only a confirmed row conflict can be acknowledged.");
        entry.Audit.State = "acknowledged";
        entry.Audit.Message = "Tester acknowledged a conflict. Cleanup was rolled back. Manual reconciliation required.";
        await RecordAsync(entries,entry);
    }

    public async Task CleanupAsync(string operationId,CancellationToken token,bool explicitReview = true)
    {
        using var lease = journal.Acquire();
        await CleanupCoreAsync(operationId,token,explicitReview);
    }

    private async Task CleanupCoreAsync(string operationId,CancellationToken token,bool explicitReview)
    {
        var entries = await journal.LoadAsync();
        var entry = entries.Single(e => e.RunId == run.Id && e.Audit.OperationId == operationId);
        if (!entry.Pending) return;
        if (entry.Fingerprint != target.Fingerprint) throw new InvalidOperationException("Restore the original seed connection.");
        var audit = entry.Audit;
        if (!explicitReview && (entry.Definition.Cleanup == "manual" || audit.State != "applied"))
            throw new InvalidOperationException($"Review and clean up seed '{entry.Definition.Id}' first.");
        if (run.Data?.LastOrDefault(r => r.Id == audit.SeedId) is {} output)
        {
            output.State = "stale";
            output.Reason = "Seed cleanup started.";
        }
        RunData.Invalidate(run,audit.SeedId,seedEvent:true);
        var noCommit = audit.Transaction == "pending";
        var cleaned = audit.State == "leftovers";
        audit.State = "cleaning";
        if (!cleaned) foreach (var step in audit.Steps) { step.Cleanup = ""; step.Replaced = null; }
        await RecordAsync(entries,entry);
        try
        {
            if (!noCommit && !cleaned) await target.CleanupAsync(entry,() => journal.SaveAsync(entries),token);
        }
        catch
        {
            foreach (var step in audit.Steps.Where(s => s.Cleanup is "deleted" or "restored" or "restored over changed values"))
                step.Cleanup = "cleanup not confirmed";
            audit.State = "conflict";
            audit.Message = "Cleanup conflict or uncertain result. Inspect the recorded keys before retrying.";
            await RecordAsync(entries,entry);
            throw new InvalidOperationException(audit.Message);
        }
        try { await CheckAsync(entry.Definition.Precheck,run,token); }
        catch
        {
            audit.State = "leftovers";
            audit.Message = "Cleanup committed but the precheck did not pass. Inspect leftovers.";
            await RecordAsync(entries,entry);
            throw new InvalidOperationException(audit.Message);
        }
        audit.State = "cleaned";
        audit.Message = noCommit ? "Interrupted before commit." : "Cleanup complete.";
        await RecordAsync(entries,entry);
    }
}
