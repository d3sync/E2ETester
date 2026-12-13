using System.Text.Json;
using E2ETester.Application;
using E2ETester.Core;
using E2ETester.Infrastructure;

internal static class SeedTests
{
    public static async Task Run(DatabaseConnectionProfile writable, Action<bool,string> check)
    {
        if (!OperatingSystem.IsWindows()) return;
        var provider = writable.Provider;
        var profile = writable with { AllowSeeding = true };
        var workspace = Path.Combine(Path.GetTempPath(),"seed-tests",Guid.NewGuid().ToString("N"));
        using var store = new SqliteRunStore(workspace);
        var coordinator = new RunCoordinator(store,new HttpTransport());
        await using var connection = DatabasePreparationTarget.OpenWritable(profile);
        await connection.OpenAsync();
        async Task<object?> Sql(string sql)
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            return await cmd.ExecuteScalarAsync();
        }
        var key = provider switch { DatabaseProvider.MySql => "INT AUTO_INCREMENT", DatabaseProvider.SqlServer => "INT IDENTITY", DatabaseProvider.PostgreSql => "SERIAL", _ => "INTEGER" };
        await Sql($"CREATE TABLE seed_demo (id {key} PRIMARY KEY, label VARCHAR(100), parent_id INTEGER, amount DECIMAL(12,2))");
        // Multi-primary clusters distribute auto-increment IDs across nodes.
        await Sql(provider==DatabaseProvider.MySql
            ? "INSERT INTO seed_demo (id,label,amount) VALUES (1,'original',1.25),(2,'original',2.50)"
            : "INSERT INTO seed_demo (label,amount) VALUES ('original',1.25),('original',2.50)");
        var seed = PackageJson.Read<SeedDefinition>("""
        {"id":"orders","kind":"database","connectionRef":"db","title":"Test orders","tag":"demo","provider":"sqlite","steps":[
          {"id":"customer","op":"insert","table":"seed_demo","values":{"label":"demo"},"generatedKey":"id"},
          {"id":"order","op":"insert","table":"seed_demo","values":{"label":"demo-order","parent_id":"{{data.orders.customer.id}}"},"generatedKey":"id"},
          {"id":"edit","op":"update","table":"seed_demo","key":{"id":1},"set":{"label":"changed","amount":42.75}}
        ]}
        """) with { Provider=provider,ConnectionRef=profile.Alias };
        var test = new TestCase { Id="read", Seeds=["orders"], Request=new() { Url="/orders/{{data.orders.order.id}}" } };
        var package = new TestPackage { SchemaVersion="1.9", Seeds=[seed], Cases=[test] };
        var run = await coordinator.StartAsync(PackageJson.Import(PackageJson.Write(package)),"http://localhost:5188");
        SeedService Service(DatabaseConnectionProfile db) => SeedWorkspace.Create(workspace,run,db,coordinator.SaveAsync,_=>throw new Exception());
        async Task Reject(Func<Task> work,string reason)
        {
            try { await work(); }
            catch (InvalidOperationException ex) { check(ex.Message.Contains(reason),provider+" rejects "+reason); return; }
            throw new Exception("Expected rejection: "+reason);
        }
        await Reject(()=>Service(writable).PreviewAsync(seed,default),"Allow seeding");
        await Reject(()=>Service(profile with { ReadOnlyCredentialsConfirmed=true }).PreviewAsync(seed,default),"Allow seeding");
        async Task<SeedAudit> Apply() => await Service(profile).ApplyAsync(await Service(profile).PreviewAsync(run.Package.Seeds![0],default),Guid.NewGuid().ToString("N"),default);
        run.Package.Queries.Add(new() { Id="snapshot",ConnectionRef=profile.Alias,Provider=provider,Sql="SELECT id FROM seed_demo" });
        run.Package.Data=[new("snapshot","fixture","Snapshot","snapshot","first") { StaleAfter=["orders"] }];
        run.Data=[new("snapshot",1,"first","snapshot") { State="resolved" }];
        var applied = await Apply();
        var recovery=new SeedWorkspace(workspace);
        var entries=await recovery.LoadAsync();
        var interrupted=entries.Single(r=>r.Audit.OperationId==applied.OperationId);
        interrupted.Audit.State="pending";
        interrupted.Audit.Transaction="committing";
        await recovery.SaveAsync(entries);
        check((await recovery.LoadAsync()).Single(r=>r.Audit.OperationId==applied.OperationId).Audit.State=="uncertain",
            provider+" interrupted commit requires review");
        await Reject(()=>Service(profile).CleanupAsync(applied.OperationId,default,false),"Review and clean up");
        await Reject(()=> { SeedService.Reconcile(run,[]); return Task.CompletedTask; },"Missing protected recovery record");
        check(run.Data[0].State=="stale",provider+" seed invalidates saved fixture");
        check(applied.State=="applied" && Convert.ToInt32(await Sql("SELECT COUNT(*) FROM seed_demo WHERE parent_id IS NOT NULL"))==1,provider+" linked inserts");
        check(ValueBindings.Request(test.Request,null,run).Url=="/orders/"+applied.Steps[1].Outputs["id"],provider+" generated key in request");
        run = (await coordinator.ResumeAsync(run.Id))!;
        await Service(profile).CleanupAsync(applied.OperationId,default);
        check(Convert.ToInt32(await Sql("SELECT COUNT(*) FROM seed_demo"))==2 && Convert.ToDecimal(await Sql("SELECT amount FROM seed_demo WHERE id=1 AND label='original'"))==1.25m,provider+" recovery by key and two-column restore");
        run.Package.Seeds![0]=seed with { Steps=[seed.Steps![0],seed.Steps![1] with { Table="missing_seed_table" }] };
        check((await Apply()).State=="failed" && Convert.ToInt32(await Sql("SELECT COUNT(*) FROM seed_demo"))==2,provider+" failing second insert rolls back both");
        var bad = seed.Steps![2] with { Key=JsonSerializer.SerializeToElement(new { label="original" }) };
        run.Package.Seeds![0]=seed with { Steps=[seed.Steps![0],bad] };
        check((await Apply()).State=="failed" && Convert.ToInt32(await Sql("SELECT COUNT(*) FROM seed_demo"))==2,provider+" ambiguous key rolls back earlier insert");
        run.Package.Seeds[0]=seed;
        var raw = PackageJson.Read<SeedStep>("""
        {"id":"copy","op":"sql","sql":"INSERT INTO seed_demo (label, amount) SELECT @name, amount FROM seed_demo WHERE id = @source",
         "parameters":[{"name":"name","value":"demo-copy"},{"name":"source","type":"int64","value":"1"}],"expectAffected":2,
         "cleanup":{"sql":"DELETE FROM seed_demo WHERE label = @name","parameters":[{"name":"name","value":"demo-copy"}],"expectAffected":1}}
        """);
        run.Package.Seeds[0]=seed with { Steps=[raw] };
        SeedPlans.Validate(run.Package);
        check((await Apply()).State=="failed" && Convert.ToInt32(await Sql("SELECT COUNT(*) FROM seed_demo"))==2,provider+" wrong SQL count rolls back");
        run.Package.Seeds[0]=seed with { Steps=[raw with { Cleanup=null }] };
        try { SeedPlans.Validate(run.Package); throw new Exception("Missing cleanup accepted."); }
        catch (PackageFieldValidationException ex) { check(ex.FieldPath=="$.seeds[0].steps[0].cleanup",provider+" cleanup field path"); }
        run.Package.Queries.Add(new QueryDefinition { Id="copy",Provider=provider,ConnectionRef=profile.Alias,Sql="SELECT id FROM seed_demo WHERE label='demo-copy'" });
        run.Package.Seeds[0]=seed with { Steps=[raw with { ExpectAffected=1,Outputs="copy" }],Precheck=new("copy","rowAbsent"),Verify=new("copy","rowExists") };
        await Sql("INSERT INTO seed_demo (label) VALUES ('demo-copy')");
        await Reject(()=>Service(profile).PreviewAsync(run.Package.Seeds[0],default),"Matched 1 rows");
        await Sql("DELETE FROM seed_demo WHERE label='demo-copy'");
        var copied = await Apply();
        check(copied.State=="applied" && copied.Steps[0].Outputs.ContainsKey("id"),provider+" raw SQL output and verify");
        await Service(profile).CleanupAsync(copied.OperationId,default);
        run.Package.Seeds[0]=run.Package.Seeds[0] with { Verify=new("copy","rowAbsent") };
        var failed = await Apply();
        check(failed.State=="verification_failed" && Convert.ToInt32(await Sql("SELECT COUNT(*) FROM seed_demo"))==2,provider+" failed verify undoes committed changes");
        run.Package.Seeds[0]=seed with { Steps=[bad with { Rows=2 }] };
        var multi = await Apply();
        check(multi.State=="applied" && multi.Steps[0].Keys.Count==2,provider+" explicit row count records distinct primary keys");
        await Service(profile).CleanupAsync(multi.OperationId,default);
        var batch = raw with
        {
            Sql="INSERT INTO seed_demo (label, amount) SELECT @name, amount FROM seed_demo WHERE label = @source",
            Parameters=[raw.Parameters[0],new() { Name="source", Value="original" }],
            Cleanup=raw.Cleanup! with { ExpectAffected=2 }
        };
        run.Package.Seeds[0]=seed with { Steps=[batch] };
        SeedPlans.Validate(run.Package);
        var inserted = await Apply();
        check(inserted.State=="applied" && inserted.Steps[0].Keys.Count==2,provider+" SQL batch captures both exact keys");
        await Sql("UPDATE seed_demo SET label='external-copy' WHERE label='demo-copy'");
        await Reject(()=>Service(profile).CleanupAsync(inserted.OperationId,default),"conflict");
        await Sql("UPDATE seed_demo SET label='demo-copy' WHERE label='external-copy'");
        await Sql("INSERT INTO seed_demo (label,amount) VALUES ('demo-copy',12)");
        await Service(profile).CleanupAsync(inserted.OperationId,default);
        check(Convert.ToInt32(await Sql("SELECT COUNT(*) FROM seed_demo WHERE label='demo-copy' AND amount=12"))==1,provider+" SQL cleanup preserves later row with same label");
        await Sql("CREATE TABLE seed_source (id INTEGER PRIMARY KEY, label VARCHAR(100))");
        await Sql("INSERT INTO seed_source (id,label) VALUES (1,'joined')");
        var join = raw with
        {
            Sql=provider switch
            {
                DatabaseProvider.MySql => "UPDATE seed_demo AS t JOIN seed_source AS s ON t.id=s.id SET t.label=s.label WHERE t.id=@id",
                DatabaseProvider.SqlServer => "UPDATE t SET label=s.label FROM seed_demo AS t JOIN seed_source AS s ON t.id=s.id WHERE t.id=@id",
                _ => "UPDATE seed_demo AS t SET label=s.label FROM seed_source AS s WHERE t.id=s.id AND t.id=@id"
            },
            ExpectAffected=1, Parameters=[new() { Name="id",Type=ParameterType.Int64,Value="1" }],
            Cleanup=new("UPDATE seed_demo SET label=@original_label WHERE id=@id",[new() { Name="id",Type=ParameterType.Int64,Value="1" }],1)
        };
        run.Package.Seeds[0]=seed with { Steps=[join] };
        SeedPlans.Validate(run.Package);
        var joined=await Apply();
        check(joined.State=="applied" && (string?)await Sql("SELECT label FROM seed_demo WHERE id=1")=="joined",provider+" SQL join update applies");
        await Service(profile).CleanupAsync(joined.OperationId,default);
        check((string?)await Sql("SELECT label FROM seed_demo WHERE id=1")=="original",provider+" SQL join restores protected original");
        foreach (var unsafeStep in new[] {join with { Sql=join.Sql+"; DROP TABLE seed_demo" },join with { Cleanup=join.Cleanup! with { Sql="DELETE FROM seed_demo WHERE id=@id" } }})
        {
            run.Package.Seeds[0]=seed with { Steps=[unsafeStep] };
            try { SeedPlans.Validate(run.Package); throw new Exception("Unsafe SQL accepted."); }
            catch (InvalidDataException) { check(true,provider+" SQL update rejects batch or destructive cleanup"); }
        }
        var types = provider switch
        {
            DatabaseProvider.SqlServer => "flag BIT, gid UNIQUEIDENTIFIER, stamp DATETIMEOFFSET",
            DatabaseProvider.PostgreSql => "flag BOOLEAN, gid UUID, stamp TIMESTAMPTZ",
            DatabaseProvider.MySql => "flag TINYINT(1), gid CHAR(36), stamp DATETIME",
            _ => "flag INTEGER, gid TEXT, stamp TEXT"
        };
        await Sql($"CREATE TABLE seed_types (id INTEGER PRIMARY KEY, {types}, amount DECIMAL(12,2), note VARCHAR(40))");
        var yes = provider == DatabaseProvider.PostgreSql ? "TRUE" : "1";
        await Sql($"INSERT INTO seed_types VALUES (1,{yes},'c785771f-b3ab-45a1-8548-b935d0ccf551','2026-09-11 12:00:00',42.75,NULL)");
        var typed = PackageJson.Read<SeedStep>("""
        {"id":"types","table":"seed_types","op":"update","key":{"id":1},"set":{"flag":false,"gid":{"type":"guid","value":"3d6c93fa-ac5f-45cc-8d86-b57170f66128"},"stamp":{"type":"dateTimeOffset","value":"2026-09-22T11:11:11Z"},"amount":1.25,"note":"seeded"}}
        """);
        run.Package.Seeds[0]=seed with { Steps=[typed] };
        var changed = await Apply();
        check(changed.State=="applied" && !Reports.Json(run).Contains("c785771f",StringComparison.OrdinalIgnoreCase),provider+" typed update keeps originals private");
        await Service(profile).CleanupAsync(changed.OperationId,default);
        check(Convert.ToInt32(await Sql($"SELECT COUNT(*) FROM seed_types WHERE flag={yes} AND gid='c785771f-b3ab-45a1-8548-b935d0ccf551' AND stamp='2026-09-11 12:00:00' AND amount=42.75 AND note IS NULL"))==1,provider+" typed originals restored");
        run.Package.Seeds[0]=seed;
        var conflict = await Apply();
        await Sql("UPDATE seed_demo SET label='external' WHERE id=1");
        await Reject(()=>Service(profile).CleanupAsync(conflict.OperationId,default),"conflict");
        check((string?)await Sql("SELECT label FROM seed_demo WHERE id=1")=="external" && Reports.Json(run).Contains("conflict"),provider+" conflict preserved and reported");
        await Sql("UPDATE seed_demo SET label='changed' WHERE id=1");
        await Service(profile).CleanupAsync(conflict.OperationId,default);
        run.Package.Seeds[0]=seed with { Steps=[seed.Steps![2] with { Restore="always" }] };
        var forced = await Apply();
        await Sql("UPDATE seed_demo SET label='api-result' WHERE id=1");
        await Service(profile).CleanupAsync(forced.OperationId,default);
        check((string?)await Sql("SELECT label FROM seed_demo WHERE id=1")=="original" &&
            run.SeedEvents!.Last().Steps[0].Replaced!.Single()["label"].GetString()=="api-result",provider+" explicit overwrite records replaced value");
        run.Package.Seeds[0]=seed with { Steps=[seed.Steps![2]] };
        var reviewed = await Apply();
        await Sql("UPDATE seed_demo SET label='other' WHERE id=1");
        await Reject(()=>Service(profile).CleanupAsync(reviewed.OperationId,default),"conflict");
        await Service(profile).AcknowledgeConflictAsync(reviewed.OperationId);
        check(run.SeedEvents!.Last().State=="acknowledged" && (string?)await Sql("SELECT label FROM seed_demo WHERE id=1")=="other",provider+" acknowledgement preserves external edit");
    }
}
