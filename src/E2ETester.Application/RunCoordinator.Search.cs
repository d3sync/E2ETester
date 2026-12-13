using E2ETester.Core;

namespace E2ETester.Application;

public sealed partial class RunCoordinator
{
    private async Task VerifySearchesAsync(TestRun run,Attempt attempt,SearchReads searches,CancellationToken token,
        Func<string,Task<IdentitySession>>? identity)
    {
        var context = run with
        {
            Data=attempt.DataSources?.Select(pair=>run.Data!.Single(d=>d.Id==pair.Key && d.Revision==pair.Value) with { State="resolved" }).ToList(),
            Attempts=run.Attempts.TakeWhile(a=>a.Id!=attempt.Id).ToList()
        };
        var history=attempt.SearchEvidence ??= [];
        foreach (var plan in attempt.SearchPlans!)
        {
            if (token.IsCancellationRequested) break;
            var check=plan.Check;
            using var budget=CancellationTokenSource.CreateLinkedTokenSource(token);
            if (check.PollTimeoutSeconds>0) budget.CancelAfter(TimeSpan.FromSeconds(check.PollTimeoutSeconds));
            var now=DateTimeOffset.UtcNow;
            do
            {
                var pending=new SearchEvidence(plan.Search,new() { ErrorCode="running", Error="Search started." }) { CheckId=check.Id };
                history.Add(pending);
                Recalculate(attempt);
                try { await store.SaveAsync(run); }
                catch { history.RemoveAt(history.Count-1); Recalculate(attempt); throw; }
                var evidence=await searches.ExecuteAsync(plan.Search,context,budget.Token,identity,attempt,now);
                var assessment=SearchReads.Assess(check,evidence);
                history[^1]=evidence with { CheckId=check.Id,Assessment=assessment };
                Recalculate(attempt);
                try { await store.SaveAsync(run); }
                catch { history[^1]=pending; Recalculate(attempt); throw; }
                if (assessment.Verdict!=Verdict.Fail || check.PollTimeoutSeconds==0) break;
                try { await Task.Delay(check.PollIntervalMilliseconds,budget.Token); }
                catch (OperationCanceledException) { break; }
            } while (!budget.IsCancellationRequested);
        }
    }
}
