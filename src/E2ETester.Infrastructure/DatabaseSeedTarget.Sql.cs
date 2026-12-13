using System.Data.Common;
using E2ETester.Application;
using E2ETester.Core;

namespace E2ETester.Infrastructure;

internal sealed partial class DatabaseSeedTarget
{
    private async Task SqlUpdate(DbTransaction tx,SeedRecovery entry,SeedStepAudit audit,Func<Task> persist,CancellationToken token)
    {
        var step=audit.Step;
        var shape=SeedPlans.SqlUpdate(step,Provider);
        var pk=await PrimaryKey(tx,shape.Table,token);
        if (pk.Intersect(shape.Changed,StringComparer.OrdinalIgnoreCase).Any())
            throw new InvalidDataException("A seed cannot update its own primary key.");
        var parameter=step.Parameters.Single(p=>p.Name.TrimStart('@')==shape.Parameter);
        var filter=new Dictionary<string,SeedCell> { [shape.Column]=Capture(DatabaseExecutor.ParameterValue(parameter).Value) };
        var rows=await Read(tx,shape.Table,filter,step.ExpectAffected,token);
        if (rows.Count!=step.ExpectAffected || rows.Count>1 && pk.Length==0)
            throw new InvalidOperationException("The locked target must match the declared update count.");
        foreach (var row in rows)
        {
            var keys=pk.Length>0 ? pk.ToDictionary(k=>k,k=>row[k]) : filter;
            var original=shape.Changed.ToDictionary(name=>name,name=>row[name]);
            foreach (var cell in original.Values) _=Original(cell);
            var undo=new SeedUndo(step.Id,shape.Table,keys,original,[]);
            entry.Undo.Add(undo);
            audit.Keys.Add(keys.ToDictionary(p=>p.Key,p=>p.Value.Value));
        }
        await persist();
        await using var cmd=Command(tx,step.Sql);
        foreach (var p in step.Parameters) Add(cmd,p);
        audit.Affected=await cmd.ExecuteNonQueryAsync(token);
        if (audit.Affected!=step.ExpectAffected) throw new InvalidOperationException("Unexpected SQL update count.");
        foreach (var undo in entry.Undo.Where(u=>u.StepId==step.Id))
        {
            var saved=(await Read(tx,shape.Table,undo.Key,1,token)).Single();
            foreach (var name in shape.Changed) undo.Written.Add(name,saved[name]);
        }
    }

    private void BindCleanup(DbCommand cmd,SeedStep step,SeedUndo undo)
    {
        var cleanup=step.Cleanup!;
        foreach (var parameter in cleanup.Parameters) Add(cmd,parameter);
        if (undo.Original!=null)
            foreach (var pair in undo.Original)
            {
                var name="original_"+pair.Key;
                if (cleanup.Sql.Contains("@"+name,StringComparison.Ordinal) && !cleanup.Parameters.Any(p=>p.Name.TrimStart('@')==name))
                    Add(cmd,Original(pair.Value),name:name);
            }
        // The declared predicate alone may also match rows created after the seed.
        cmd.CommandText=cleanup.Sql.TrimEnd().TrimEnd(';')+" AND "+Where(cmd,undo.Key);
    }
}
