using System.Data.Common;
using System.Text.Json;
using E2ETester.Application;
using E2ETester.Core;
using MySqlConnector;

namespace E2ETester.Infrastructure;

internal sealed partial class DatabaseSeedTarget
{
    private static SeedStep ResolveOutputs(SeedRecovery entry,SeedStep template)
    {
        var step = PackageJson.Clone(template);
        var prefix = "{{data."+entry.Definition.Id+".";
        JsonElement Resolve(JsonElement cell)
        {
            if (cell.ValueKind == JsonValueKind.Object)
                return JsonSerializer.SerializeToElement(new { type = cell.GetProperty("type"), value = Resolve(cell.GetProperty("value")) });
            if (cell.ValueKind != JsonValueKind.String || !cell.GetString()!.StartsWith(prefix,StringComparison.Ordinal)) return cell;
            var parts = cell.GetString()![prefix.Length..^2].Split('.',2);
            return entry.Audit.Steps.Single(s => s.Step.Id == parts[0]).Outputs[parts[1]];
        }
        foreach (var map in new[] { step.Values,step.Set })
            foreach (var name in map.Keys.ToArray()) map[name] = Resolve(map[name]);
        if (step.Key is { ValueKind: JsonValueKind.Object })
            step = step with { Key = JsonSerializer.SerializeToElement(SeedPlans.Key(step).ToDictionary(p => p.Key,p => Resolve(p.Value))) };
        foreach (var p in step.Parameters.Concat(step.Cleanup?.Parameters ?? []).Where(p => !p.IsNull))
        {
            var value = Resolve(JsonSerializer.SerializeToElement(p.Value));
            p.Value = ValueBindings.Text(value);
            p.IsNull = value.ValueKind == JsonValueKind.Null;
        }
        return step;
    }

    public async Task ApplyAsync(SeedRecovery entry, Func<Task> persist, CancellationToken token)
    {
        Check(entry);
        await using var connection = DatabasePreparationTarget.OpenWritable(profile);
        await using var tx = await Begin(connection,token);
        foreach (var template in entry.Definition.Steps!)
        {
            var step = ResolveOutputs(entry,template);
            var audit = new SeedStepAudit(step);
            entry.Audit.Steps.Add(audit);
            await persist();
            if (step.Op == "update") await Update(tx,entry,audit,persist,token);
            else if (SeedPlans.IsSqlUpdate(step)) await SqlUpdate(tx,entry,audit,persist,token);
            else await Insert(tx,entry,audit,token);
            if (step.Outputs!=null) await PublishSqlOutputs(tx,entry,audit,token);
            await persist();
        }
        entry.Audit.Transaction = "committing";
        await persist();
        await tx.CommitAsync(token);
        entry.Audit.Transaction = "committed";
    }

    private async Task Insert(DbTransaction tx,SeedRecovery entry,SeedStepAudit audit,CancellationToken token)
    {
        var step = audit.Step;
        var raw = step.Op == "sql";
        var table = raw ? SeedPlans.Raw(step).Table : step.Table;
        var pk = await PrimaryKey(tx,table,token);
        await using var cmd = Command(tx);
        var generated = step.GeneratedKey.Length > 0;
        Dictionary<string,SeedCell> keys;
        if (raw)
        {
            var info = SeedPlans.Raw(step);
            foreach (var p in step.Parameters) Add(cmd,p);
            cmd.CommandText = step.Sql;
            keys = new() { [info.Column] = Capture(DatabaseExecutor.ParameterValue(step.Cleanup!.Parameters.Single()).Value) };
        }
        else
        {
            keys = Keys(SeedPlans.Key(step),tx);
            var columns = string.Join(",",step.Values.Keys.Select(Quote));
            var values = string.Join(",",step.Values.Values.Select(value => Bind(cmd,value)));
            var output = generated && Provider == DatabaseProvider.SqlServer ? " OUTPUT INSERTED."+Quote(step.GeneratedKey) : "";
            var returning = generated && Provider is DatabaseProvider.Sqlite or DatabaseProvider.PostgreSql ? " RETURNING "+Quote(step.GeneratedKey) : "";
            cmd.CommandText = $"INSERT INTO {Quote(table)} ({columns}){output} VALUES ({values}){returning}";
        }
        if (generated)
        {
            if (pk.Length != 1 || !string.Equals(pk[0],step.GeneratedKey,StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The generated key must be the primary key.");
            object? key;
            if (cmd is MySqlCommand mysql)
            {
                if (await mysql.ExecuteNonQueryAsync(token) != 1 || mysql.LastInsertedId == 0) throw new InvalidOperationException("No generated key.");
                key = mysql.LastInsertedId;
            }
            else key = await cmd.ExecuteScalarAsync(token);
            keys.Add(step.GeneratedKey,Capture(key ?? DBNull.Value));
            audit.Outputs[step.GeneratedKey] = keys[step.GeneratedKey].Value;
            audit.Affected = 1;
        }
        else
        {
            await Read(tx,table,keys,0,token);
            audit.Affected = await cmd.ExecuteNonQueryAsync(token);
            if (audit.Affected != (raw ? step.ExpectAffected : 1) || raw && step.Cleanup!.ExpectAffected != audit.Affected ||
                audit.Affected>1 && pk.Length==0) throw new InvalidOperationException("Unexpected insert count or missing primary key.");
        }
        var inserted=await Read(tx,table,keys,audit.Affected,token);
        if (inserted.Count!=audit.Affected) throw new InvalidOperationException("Inserted rows could not be identified.");
        foreach (var written in inserted)
        {
            // Find the row by stable identity even when a supplied label/key has been edited.
            var recorded=pk.Length>0 ? pk.ToDictionary(k=>k,k=>written[k]) : keys;
            audit.Keys.Add(recorded.ToDictionary(p=>p.Key,p=>p.Value.Value));
            entry.Undo.Add(new(step.Id,table,recorded,null,written));
        }
    }

    private async Task PublishSqlOutputs(DbTransaction tx,SeedRecovery entry,SeedStepAudit audit,CancellationToken token)
    {
        var step=audit.Step;
        if (step.Outputs is {} queryId)
        {
            var query = run.Package.Queries.Single(q => q.Id == queryId);
            await using var queryCmd = Command(tx,query.Sql);
            foreach (var p in query.Parameters)
            {
                var parameter = p with { };
                if (!p.IsNull && p.Value.StartsWith("{{"))
                {
                    var prefix="{{data."+entry.Definition.Id+".";
                    var parts=p.Value.TrimEnd('}').Split('.',4);
                    var value = p.Value.StartsWith(prefix,StringComparison.Ordinal) ?
                        entry.Audit.Steps.Single(s=>s.Step.Id==parts[2]).Outputs[parts[3]] :
                        p.Value.StartsWith("{{identity.",StringComparison.Ordinal) ?
                            IdentityBindings.Claim(await identity(parts[1]),p.Value.TrimEnd('}').Split('.',3)[2]) :
                            ValueBindings.Resolve(p.Value,null,run:run);
                    parameter.Value = ValueBindings.Text(value);
                    parameter.IsNull = value.ValueKind == JsonValueKind.Null;
                }
                Add(queryCmd,parameter);
            }
            await using var reader = await queryCmd.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) throw new InvalidOperationException("Missing SQL output.");
            for (var n=0;n<reader.FieldCount;n++) audit.Outputs.Add(reader.GetName(n),Capture(reader.GetValue(n)).Value);
            if (await reader.ReadAsync(token)) throw new InvalidOperationException("Ambiguous SQL output.");
        }
    }

    private async Task Update(DbTransaction tx,SeedRecovery entry,SeedStepAudit audit,Func<Task> persist,CancellationToken token)
    {
        var step = audit.Step;
        var pk = await PrimaryKey(tx,step.Table,token);
        if (pk.Intersect(step.Set.Keys,StringComparer.OrdinalIgnoreCase).Any()) throw new InvalidOperationException("Cannot update a primary key.");
        var filter = Keys(SeedPlans.Key(step),tx);
        var rows = await Read(tx,step.Table,filter,step.Rows,token);
        if (rows.Count != step.Rows || rows.Count > 1 && pk.Length == 0) throw new InvalidOperationException("Unexpected update cardinality.");
        foreach (var row in rows)
        {
            var keys = pk.Length > 0 ? pk.ToDictionary(k => k,k => row[k]) : filter;
            var original = step.Set.Keys.ToDictionary(k => k,k => row[k]);
            foreach (var cell in original.Values) _ = Original(cell);
            var undo = new SeedUndo(step.Id,step.Table,keys,original,[]);
            entry.Undo.Add(undo);
            audit.Keys.Add(keys.ToDictionary(p => p.Key,p => p.Value.Value));
            await persist();
            await using var cmd = Command(tx);
            var assignments = string.Join(",",step.Set.Select(p => $"{Quote(p.Key)}={Bind(cmd,p.Value)}"));
            cmd.CommandText = $"UPDATE {Quote(step.Table)} SET {assignments} WHERE {Where(cmd,keys)}";
            if (await cmd.ExecuteNonQueryAsync(token) != 1) throw new InvalidOperationException("Unexpected update count.");
            audit.Affected++;
            var saved = (await Read(tx,step.Table,keys,1,token)).Single();
            foreach (var name in original.Keys) undo.Written.Add(name,saved[name]);
        }
    }

    private static bool Matches(Dictionary<string,SeedCell> row,Dictionary<string,SeedCell> expected) =>
        expected.All(p => row.TryGetValue(p.Key,out var value) && value.Type == p.Value.Type && JsonElement.DeepEquals(value.Value,p.Value.Value));

    public async Task CleanupAsync(SeedRecovery entry,Func<Task> persist,CancellationToken token)
    {
        Check(entry);
        await using var connection = DatabasePreparationTarget.OpenWritable(profile);
        await using var tx = await Begin(connection,token);
        foreach (var undo in entry.Undo.AsEnumerable().Reverse())
        {
            var audit = entry.Audit.Steps.Single(s => s.Step.Id == undo.StepId);
            await PrimaryKey(tx,undo.Table,token);
            var current = (await Read(tx,undo.Table,undo.Key,1,token)).SingleOrDefault();
            if (current == null) { audit.Cleanup = "already absent"; continue; }
            if (undo.Original != null && Matches(current,undo.Original)) { audit.Cleanup = "already restored"; continue; }
            var changed = !Matches(current,undo.Written);
            if (changed && (undo.Original == null || audit.Step.Restore != "always" || entry.Audit.Transaction != "committed"))
            {
                audit.Cleanup = "conflict";
                throw new InvalidOperationException("Seed conflict.");
            }
            await using var cmd = Command(tx);
            if (undo.Original != null)
            {
                if (changed)
                    (audit.Replaced ??= []).Add(undo.Original.Keys.Where(k => !Matches(current,new() { [k]=undo.Original[k] }))
                        .ToDictionary(k => k,k => current[k].Value));
                if (audit.Step.Op=="sql") BindCleanup(cmd,audit.Step,undo);
                else
                {
                    var assignments = string.Join(",",undo.Original.Select(p => $"{Quote(p.Key)}={Add(cmd,Original(p.Value))}"));
                    cmd.CommandText = $"UPDATE {Quote(undo.Table)} SET {assignments} WHERE {Where(cmd,undo.Key)}";
                }
            }
            else if (audit.Step.Op == "sql")
            {
                BindCleanup(cmd,audit.Step,undo);
            }
            else cmd.CommandText = $"DELETE FROM {Quote(undo.Table)} WHERE {Where(cmd,undo.Key)}";
            audit.Cleanup = "pending";
            await persist();
            if (await cmd.ExecuteNonQueryAsync(token) != 1) throw new InvalidOperationException("Unexpected cleanup count.");
            var restored = (await Read(tx,undo.Table,undo.Key,1,token)).SingleOrDefault();
            if (undo.Original == null ? restored != null : restored == null || !Matches(restored,undo.Original))
                throw new InvalidOperationException("Cleanup verification failed.");
            audit.Cleanup = changed ? "restored over changed values" : undo.Original == null ? "deleted" : "restored";
            await persist();
        }
        await tx.CommitAsync(token);
    }
}
