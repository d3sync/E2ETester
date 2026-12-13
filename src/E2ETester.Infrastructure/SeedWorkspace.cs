using System.Security.Cryptography;
using System.Text;
using E2ETester.Application;
using E2ETester.Core;

namespace E2ETester.Infrastructure;

public sealed class SeedWorkspace(string workspace) : ISeedJournal
{
    public IDisposable Acquire()
    {
        var path = Directory.CreateDirectory(Path.Combine(workspace,"Seeds"));
        return new FileStream(Path.Combine(path.FullName,"journal.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
    }

    public async Task<List<SeedRecovery>> LoadAsync()
    {
        if (!OperatingSystem.IsWindows()) return [];
        var entries=await new ProtectedProfileStore(Path.Combine(workspace,"Seeds")).LoadAsync<List<SeedRecovery>>() ?? [];
        foreach (var entry in entries)
        {
            var audit=entry.Audit;
            if (audit.State is "verifying" or "cleaning" || audit.State=="pending" && audit.Transaction!="pending")
            {
                audit.State="uncertain";
                audit.Message="Interrupted operation. Check recorded keys and clean up before retrying.";
            }
        }
        return entries;
    }
    public Task SaveAsync(List<SeedRecovery> entries)
    {
        if (!OperatingSystem.IsWindows()) throw new InvalidOperationException("Windows user protection is required.");
        return new ProtectedProfileStore(Path.Combine(workspace,"Seeds")).SaveAsync(entries);
    }

    public static SeedService Create(string workspace,TestRun run,DatabaseConnectionProfile profile,
        Func<TestRun,Task> save,Func<string,Task<IdentitySession>> identity,IReadOnlyList<string>? protectedHosts=null)
        => new(run,new DatabaseSeedTarget(profile,run,identity,protectedHosts ?? []),new SeedWorkspace(workspace),save,identity);
}
