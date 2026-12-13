using System.Text.Json;
using E2ETester.Application;
using E2ETester.Core;

internal sealed class RunDataTests : IDatabaseExecutor
{
    private int calls;
    public Task<QueryResult> ExecuteAsync(QueryDefinition query, DatabaseConnectionProfile connection, CancellationToken token)
    {
        calls++;
        var result = new QueryResult();
        foreach (var id in query.Id == "many" ? new[] { 1, 2 } : new[] { 1 })
            result.Rows.Add(new() { ["id"] = JsonSerializer.SerializeToElement(id), ["empty"] = JsonSerializer.SerializeToElement<object?>(null), ["path"] = JsonSerializer.SerializeToElement("a/b") });
        return Task.FromResult(result);
    }

    public static async Task Typed(DatabaseConnectionProfile profile, Action<bool,string> check)
    {
        var query = new QueryDefinition { Id = "types", ConnectionRef = profile.Alias, Provider = profile.Provider,
            Sql = "SELECT @g AS gid, @n AS amount, @b AS flag, @dt AS stamp, @missing AS missing",
            Parameters = [new() { Name="g", Type=ParameterType.Guid, Value="1c12a940-c12c-4c43-bdc8-2e503b7ad801" },
                new() { Name="n", Type=ParameterType.Decimal, Value="12.34" }, new() { Name="b", Type=ParameterType.Boolean, Value="true" },
                new() { Name="dt", Type=ParameterType.DateTimeOffset, Value="2026-09-20T12:30:00+03:00" }, new() { Name="missing", IsNull=true }] };
        var run = new TestRun { Package = new() { SchemaVersion="1.9", Queries=[query], Data=[new("typed","fixture","Types",query.Id,"single")] } };
        var engine = new RunData(run,new(new E2ETester.Infrastructure.DatabaseExecutor()),[profile with { ReadOnlyCredentialsConfirmed=true }],_=>Task.CompletedTask);
        await engine.ResolveAsync(["typed"]);
        JsonElement Cell(string column) => ValueBindings.Resolve("{{data.typed."+column+"}}",null,run:run);
        check(Guid.Parse(Cell("gid").GetString()!) == Guid.Parse(query.Parameters[0].Value) &&
            decimal.Parse(ValueBindings.Text(Cell("amount")),System.Globalization.CultureInfo.InvariantCulture)==12.34m &&
            Cell("flag").ToString() is "True" or "1" && Cell("missing").ValueKind==JsonValueKind.Null &&
            DateTimeOffset.Parse(Cell("stamp").GetString()!,System.Globalization.CultureInfo.InvariantCulture,System.Globalization.DateTimeStyles.AssumeUniversal).UtcDateTime ==
                DateTimeOffset.Parse(query.Parameters[3].Value).UtcDateTime, $"{profile.Provider} run data preserves GUID, decimal, boolean, NULL and timestamp");
    }

    public static async Task Run(RunCoordinator coordinator, string url, Action<bool,string> check)
    {
        var db = new RunDataTests();
        var package = new TestPackage
        {
            SchemaVersion = "1.9", BaseUrl = url,
            Queries = [new() { Id = "one" }, new() { Id = "many" }, new() { Id = "child", Parameters = [new() { Value = "{{data.a.id}}" }] }],
            Data = [new("a","fixture","Account","one","single"), new("b","fixture","Child","child","first"),
                new("bad","fixture","Ambiguous","many","single"), new("pick","fixture","Pick","many","choose") { RememberBy = ["id"] }],
            Cases = Enumerable.Range(1,5).Select(n => new TestCase { Id = "read"+n, Request = new() { Url = "/inspect?q={{data.a.path}}" }, Assertions = [new()] }).ToList()
        };
        var run = await coordinator.StartAsync(package,url);
        RunData Engine() => new(run,new(db),[new("local-db",DatabaseProvider.Sqlite,"local",true)], coordinator.SaveAsync);
        foreach (var test in package.Cases)
        {
            await Engine().ResolveAsync(RunData.Needs(package,test));
            await coordinator.ExecuteAsync(run,test,test.Request,test.Assertions,new("none",AuthKind.None),default);
            run = (await coordinator.ResumeAsync(run.Id))!;
        }
        check(db.calls == 1 && run.Data!.Count(r => r.Evidence != null) == 1 && run.Attempts.Count == 5,"Run data reused across five cases and journal restarts");
        var request = ValueBindings.Request(new() { Url="/{{data.a.path}}", SendBody=true, ContentType="application/json", Body="""{"n":"{{data.a.id}}","v":"{{data.a.empty}}"}""" },null,run);
        using var body = JsonDocument.Parse(request.Body);
        check(request.Url == "/a%2Fb" && body.RootElement.GetProperty("n").GetInt32()==1 && body.RootElement.GetProperty("v").ValueKind==JsonValueKind.Null,"Run data preserves JSON types and escapes paths");
        await Engine().ResolveAsync(["bad","b","pick"]);
        check(Engine().Current("bad")!.State=="blocked" && Reports.Json(run).Contains("2 rows"),"Ambiguous result recorded");
        check(Engine().Current("b")!.Evidence!.Query.Parameters.Single().Value=="1","Resolve parent before child");
        check(Engine().Current("pick")!.RowIndex is null,"Choice awaits confirmation");
        await Engine().SelectAsync("pick",null,new() { ["id"]="2" });
        check(Engine().Current("pick")!.RowIndex==1,"Choose by unique key");
        var ambiguous = package.Cases[0] with { Request = new() { Url = "/{{data.bad.id}}" } };
        try
        {
            await coordinator.ExecuteAsync(run,ambiguous,ambiguous.Request,ambiguous.Assertions,new("none",AuthKind.None),default);
            throw new Exception("Ambiguous query was sent.");
        }
        catch (InvalidOperationException) { check(run.Attempts.Count == 5,"Ambiguous data blocks sending"); }
        var echo = new TestCase { Id = "echo", Request = new() { Url="/echo", Method="POST", SendBody=true, Body="""{"number":42}""" }, Assertions=[new()] };
        var mixed = new TestCase { Id = "mixed", FixtureQueryId="many", FixtureRequired=true,
            Request = new() { Url="/echo", Method="POST", SendBody=true, Body="""{"a":"{{data.a.id}}","b":"{{fixture.id}}","c":"{{case.echo./number}}"}""" },
            Assertions=[new() { Kind=CheckKind.JsonEquals, Selector="/a", Expected="{{data.a.id}}" }, new() { Kind=CheckKind.JsonEquals, Selector="/b", Expected="2" },
                new() { Kind=CheckKind.JsonEquals, Selector="/c", Expected="42" }] };
        var combined = package with { Cases=[echo,mixed] };
        var mixedRun = await coordinator.StartAsync(combined,url);
        var mixedEngine = new RunData(mixedRun,new(db),[new("local-db",DatabaseProvider.Sqlite,"local",true)],coordinator.SaveAsync);
        await mixedEngine.ResolveAsync(["a","pick"]);
        await coordinator.ExecuteAsync(mixedRun,echo,echo.Request,echo.Assertions,new("none",AuthKind.None),default);
        var mixedAttempt = await coordinator.ExecuteAsync(mixedRun,mixed,mixed.Request,mixed.Assertions,new("none",AuthKind.None),default,
            DatabaseQueries.SelectFixture(mixedEngine.Current("pick")!.Evidence!,1));
        check(mixedAttempt.Verdict == Verdict.Pass && mixedAttempt.CaptureSources.ContainsKey("echo"), "Mixed fixture, case response and data reach the echo endpoint");
        var plan = new PreparationPlan { KeyJson = "\"{{data.a.id}}\"", ValueJson = "\"{{data.a.path}}\"" };
        var bound = await IdentityBindings.ResolveAsync(plan, _ => throw new Exception(),run);
        check(bound.KeyJson=="1" && bound.ValueJson=="\"a/b\"","Data resolves typed preparation keys and values");
        var delayed = new TestCase { Id = "delayed", Request = new() { Url = "/inspect" }, Assertions = [new()],
            DatabaseChecks = [new() { QueryId = "child", Kind = DatabaseCheckKind.ScalarEquals, Column = "id", ExpectedJson = "{{data.pick.id}}" }] };
        var delayedPackage = package with { Cases = [delayed], Queries = [.. package.Queries.Take(2),
            package.Queries[2] with { Parameters = [new() { Value = "{{data.pick.id}}" }] }] };
        var delayedRun = await coordinator.StartAsync(delayedPackage,url);
        var delayedEngine = new RunData(delayedRun,new(db),[new("local-db",DatabaseProvider.Sqlite,"local")],coordinator.SaveAsync);
        await delayedEngine.ResolveAsync(["pick"]);
        await delayedEngine.SelectAsync("pick",0);
        var original = await coordinator.ExecuteAsync(delayedRun,delayed,delayed.Request,delayed.Assertions,new("none",AuthKind.None),default);
        await delayedEngine.SelectAsync("pick",1);
        await coordinator.VerifyDatabaseAsync(delayedRun,original,new(db),[new("local-db",DatabaseProvider.Sqlite,"local")],default);
        check(original.Verdict == Verdict.Pass && original.DatabaseEvidence.Single().Query.Parameters.Single().Value == "1" &&
            original.DataSources!["pick"] == 1 && delayedEngine.Current("pick")!.Revision == 2, "Delayed verification uses the original revision");
        var failing = new RunData(delayedRun,new(db),[new("local-db",DatabaseProvider.Sqlite,"local")],_=>throw new IOException("Journal unavailable"));
        try { await failing.SelectAsync("pick",0); throw new Exception("Unrecorded selection accepted"); }
        catch (IOException) { check(delayedEngine.Current("pick")!.RowIndex == 1, "Failed journal save restores the current selection"); }
        await Engine().ResolveAsync(["a"],true);
        check(Engine().Current("b")!.State=="stale" && Engine().Current("a")!.Revision==2 && run.Attempts.All(x=>x.DataSources!["a"]==1),"Reload retains historical revisions");
        run.Package.Data![0] = run.Package.Data[0] with { StaleAfter = ["read1"] };
        await coordinator.ExecuteAsync(run,package.Cases[0],package.Cases[0].Request,package.Cases[0].Assertions,new("none",AuthKind.None),default);
        check(Engine().Current("a")!.State=="stale","Completing a listed case invalidates its fixture");
        await Engine().ResolveAsync(["a"]);
        check(Engine().Current("a")!.Revision==3,"Single reloads on first use after invalidation");
        await Engine().ResolveAsync(["b"]);
        check(Engine().Current("b")!.Revision==2,"Stale first-use child reloads");
        foreach (var invalid in new[] { package with { SchemaVersion="1.8" }, package with { SchemaVersion="1.8",Data=null },
            package with { Queries=[package.Queries[0] with { Sql="SELECT 1; DELETE FROM demo" }, ..package.Queries.Skip(1)] } })
        {
            try { PackageJson.Validate(invalid); throw new Exception("Invalid package accepted"); }
            catch (InvalidDataException) { check(true,"Reject old schema or unsafe fixture SQL"); }
        }
        package.Queries[0].Parameters.Add(new() { Value="{{data.b.id}}" });
        try { PackageJson.Validate(package); throw new Exception("Cycle accepted"); }
        catch (InvalidDataException ex) { check(ex.Message.Contains("a -> b -> a"),"Dependency cycle includes path"); }
    }
}
