using System.Text.Json;
using E2ETester.Application;
using E2ETester.Core;
using E2ETester.Infrastructure;

internal sealed class SearchReadTests : ISearchReader, IHttpTransport
{
    private int sends, polls;
    private readonly List<SearchDefinition> requests=[];
    public Task<ResponseSnapshot> SendAsync(RequestDefinition request,Uri uri,IdentitySession identity,CancellationToken token)
    {
        sends++;
        return Task.FromResult(new ResponseSnapshot { StatusCode=200, Body="""{"number":42}""" });
    }
    public Task<JsonElement> ReadAsync(SearchDefinition search,CancellationToken token)
    {
        requests.Add(search);
        var empty=search.Id=="none" || search.Id=="poll" && ++polls==1;
        var hit=new { _index="events-1", _id="abc",_source=new { qty=42,device=new { name="alpha" } } };
        return Task.FromResult(JsonSerializer.SerializeToElement(new {
            timed_out=search.Id=="timeout",
            hits=new { total=new { relation="eq", value=empty ? 0 : search.Id=="many" ? 5 : 1 }, hits=empty ? Array.Empty<object>() : new object[]{hit} },
            aggregations=new { sum=new { value=42 } }
        }));
    }

    public static async Task Run(string directory,Action<bool,string> check)
    {
        using var store=new SqliteRunStore(Path.Combine(directory,"search-reads"));
        var fake=new SearchReadTests();
        var coordinator=new RunCoordinator(store,fake);
        var reader=new SearchReads(fake);
        var package=PackageJson.Import("""
        {"schemaVersion":"1.9","id":"read","title":"Read",
         "searches":[
          {"id":"one","index":"events-*","connectionRef":"demo","body":{"query":{"match_all":{}}}},
          {"id":"many","index":"events","connectionRef":"demo","body":{"size":500},"hitLimit":1},
          {"id":"none","index":"events","connectionRef":"demo","body":{}},
          {"id":"timeout","index":"events","connectionRef":"demo","body":{}},
          {"id":"poll","index":"events","connectionRef":"demo","body":{"query":{"term":{"qty":"{{data.item.qty}}"}},"other":["{{response./number}}","{{now}}"]}}],
         "data":[{"id":"item","title":"Item","kind":"fixture","searchId":"one","select":"single","staleAfter":["post"]},
          {"id":"pick","title":"Pick","kind":"fixture","searchId":"one","select":"choose"},
          {"id":"ambiguous","title":"Multiple","kind":"fixture","searchId":"many","select":"single"}],
         "cases":[{"id":"post","title":"Send","request":{"url":"/echo/{{data.item./_source/device/name}}"},"assertions":[{"expected":"200"}],
         "searchChecks":[
          {"kind":"hitExists","searchId":"poll","pollTimeoutSeconds":3,"pollIntervalMilliseconds":100},
          {"kind":"hitCount","searchId":"many","expectedJson":"5"},
          {"kind":"hitAbsent","searchId":"none"},
          {"kind":"valueEquals","searchId":"one","pointer":"/_source/qty","expectedJson":"{{data.item.qty}}"},
          {"kind":"valueEquals","searchId":"one","pointer":"/aggregations/sum/value","expectedJson":"42"}]}]}
        """);
        var run=await coordinator.StartAsync(package,"http://localhost:5188");
        var invalidCount=PackageJson.Clone(package);
        invalidCount.Cases[0].SearchChecks![1]=invalidCount.Cases[0].SearchChecks![1] with { ExpectedJson="oops" };
        try { PackageJson.Validate(invalidCount); throw new Exception("Invalid search count accepted."); }
        catch (PackageFieldValidationException ex) { check(ex.Message.Contains("$.cases[0].searchChecks[1].expectedJson"),"Search count diagnostics identify the field"); }
        var offline=new RunData(run,new(new DatabaseExecutor()),[],coordinator.SaveAsync,searches:new SearchReads(fake,connected:_=>false));
        await offline.ResolveAsync(["item"]);
        check(offline.Current("item")!.Reason.Contains("Connect 'demo'") && fake.requests.Count==0,"Missing search connection can be resolved without a failed request");
        var engine=new RunData(run,new(new DatabaseExecutor()),[],coordinator.SaveAsync,searches:reader);
        await engine.ResolveAsync(["item","pick","ambiguous"]);
        check(engine.Current("ambiguous")!.State=="blocked" && engine.Current("ambiguous")!.Result!.Truncated,"Search single rejects partial hit sets");
        var truncated = package with { Searches=[package.Searches![1]],Data=[new("limited","fixture","Limited",null,"choose") { SearchId="many" }],Cases=[new() { Request=new() { Url="/read" } }] };
        var limitedRun=await coordinator.StartAsync(truncated,"http://localhost:5188");
        var limitedEngine=new RunData(limitedRun,new(new DatabaseExecutor()),[],coordinator.SaveAsync,searches:reader);
        await limitedEngine.ResolveAsync(["limited"]);
        check(limitedEngine.Current("limited")!.State=="blocked","Truncated search pages cannot be chosen as fixtures");
        await engine.SelectAsync("pick",null,new() { ["_id"]="abc" });
        check(ValueBindings.Resolve("{{data.pick._index}}",null,run:run).GetString()=="events-1" &&
            fake.requests.Last().Body.GetProperty("size").GetInt32()==1,"Search choose by ID and enforced hit limit");
        var test=package.Cases[0];
        var attempt=await coordinator.ExecuteAsync(run,test,test.Request,test.Assertions,new("none",AuthKind.None),default);
        check(attempt.Request.Url=="/echo/alpha" && attempt.Verdict==Verdict.Inconclusive && engine.Current("item")!.State=="stale",
            "Search nested fixture and pending required checks");
        await coordinator.VerifyDatabaseAsync(run,attempt,new(new DatabaseExecutor()),[],default,searches:reader);
        var polls=fake.requests.Where(s=>s.Id=="poll").ToList();
        check(fake.sends==1 && polls.Count==2 && polls[0].Body.GetRawText()==polls[1].Body.GetRawText() &&
            polls[0].Body.GetProperty("query").GetProperty("term").GetProperty("qty").GetInt32()==42 &&
            polls[0].Body.GetProperty("other")[0].GetInt32()==42,"Search polls without resending and uses typed frozen data and response");
        check(attempt.Verdict==Verdict.Pass && attempt.SearchEvidence!.Count==6 &&
            attempt.SearchEvidence[0].Assessment!.Verdict==Verdict.Fail && Reports.Create(run).Summary.HadFailures,
            "Search hit count, existence, absence, value and aggregation outcomes retain poll history");
        var resumed=await coordinator.ResumeAsync(run.Id);
        check(resumed!.Attempts[0].Verdict==Verdict.Pass && resumed.Attempts[0].SearchEvidence!.Count==6,"Search evidence survives restart");
        var incomplete=await reader.ExecuteAsync(package.Searches![3],run,default);
        check(SearchReads.Assess(new("timeout","hitAbsent"),incomplete).Verdict==Verdict.Inconclusive,"Timed-out search cannot prove absence");
        foreach (var invalid in new[]{package with { SchemaVersion="1.8" },package with { Searches=[] },
            package with { Data=[package.Data![0] with { QueryId="sql" }] },
            package with { Searches=[package.Searches[0] with { Body=JsonSerializer.Deserialize<JsonElement>("""{"{{data.item.qty}}":0}""") },..package.Searches.Skip(1)] }})
        {
            try { PackageJson.Validate(invalid); throw new Exception("Search validation accepted invalid package."); }
            catch (InvalidDataException) { check(true,"Search contract rejects invalid version, reference, source or binding key"); }
        }
    }
}
