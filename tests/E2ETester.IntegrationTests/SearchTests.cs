using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using E2ETester.Application;
using E2ETester.Core;
using E2ETester.Infrastructure;

internal static class SearchTests
{
    private static TestPackage Sample() => PackageJson.Import("""
    {"schemaVersion":"1.9","id":"usage","title":"Usage",
     "seeds":[{"kind":"openSearch","id":"events","title":"Seed events","connectionRef":"demo","tag":"e2e",
        "index":"demo-{{now|yyyyMM}}","ensureIndex":{"copyFrom":"demo-template","aliases":["demo-view"]},
        "documents":[{"id":"one","source":{"qty":2,"dt":"{{now-5m}}","ts":"{{now|epochMillis}}","nested":[null,"month","{{now-1M|yyyyMM}}"]}}],
        "verify":{"search":{"query":{"term":{"seed.keyword":"e2e"}}},"expectHits":1}}],
     "cases":[{"id":"read","title":"Read","seeds":["events"],"request":{"url":"/{{data.events._index}}/{{data.events.one._id}}"}}]}
    """);

    public static async Task LocalAsync(Action<bool,string> check)
    {
        var pkg = Sample();
        var seed = pkg.Seeds![0];
        foreach (var name in new[] { "bad*", "one,two", ".hidden", "_all", "../x", "alias?x" })
        {
            pkg.Seeds[0]=seed with { Index=name };
            try { PackageJson.Validate(pkg); throw new Exception("Invalid index accepted."); }
            catch (InvalidDataException) { check(true,"OpenSearch rejects "+name); }
        }
        var now = new DateTimeOffset(2026,1,1,0,2,0,TimeSpan.Zero);
        var resolved = await SearchPlans.ResolveAsync(seed,new(),now,_=>throw new Exception());
        var source = resolved.Documents![0].Source;
        check(resolved.Index=="demo-202601" && source.GetProperty("nested")[2].GetString()=="202512" &&
            source.GetProperty("dt").GetDateTimeOffset()==now.AddMinutes(-5) && source.GetProperty("ts").GetInt64()==now.ToUnixTimeMilliseconds(),
            "OpenSearch fixed UTC clock, typed epoch and calendar rollover");

        using var key = RSA.Create(2048);
        var req = new CertificateRequest("CN=localhost",key,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        using var generated = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5),DateTimeOffset.UtcNow.AddHours(1));
        using var cert = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx),null);
        using var listener = new TcpListener(IPAddress.Loopback,0);
        listener.Start();
        var profile = new SearchConnection("demo","https://127.0.0.1:"+((IPEndPoint)listener.LocalEndpoint).Port);
        try { await new SearchStoreTarget(profile with { AllowSeeding=true,WritablePatterns=["other*"] },"",[]).InspectAsync(resolved,default); throw new Exception(); }
        catch (InvalidOperationException ex) { check(ex.Message.StartsWith("seeding_not_permitted") && !listener.Pending(),"OpenSearch pattern refusal before network"); }
        try { SearchClient.Writable(profile with { AllowSeeding=true,WritablePatterns=["demo*"] },["127.0.0.1"],"demo"); throw new Exception(); }
        catch (InvalidOperationException) { check(true,"OpenSearch protected host"); }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        async Task Serve()
        {
            for (int i=0;i<2;i++)
            {
                using var socket = await listener.AcceptTcpClientAsync(timeout.Token);
                await using var ssl = new SslStream(socket.GetStream());
                try
                {
                    await ssl.AuthenticateAsServerAsync(cert);
                    if (await ssl.ReadAsync(new byte[4096],timeout.Token)==0) continue;
                    var body = """{"cluster_name":"test","cluster_uuid":"abc","version":{"number":"1"}}""";
                    await ssl.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"+body));
                }
                catch (Exception) when (i==0) { }
            }
        }
        var server = Serve();
        using var untrusted = new SearchClient(profile,"",[]);
        try { await untrusted.TestAsync(timeout.Token); throw new Exception("Untrusted server accepted."); }
        catch (SearchCertificateException ex)
        {
            check(ex.Fingerprint==cert.GetCertHashString(HashAlgorithmName.SHA256),"OpenSearch reports rejected self-signed certificate");
            using var pinned = new SearchClient(profile with { CertificateFingerprint=ex.Fingerprint },"",[]);
            check((await pinned.TestAsync(timeout.Token)).Name=="test","OpenSearch accepts explicit SHA-256 pin");
        }
        await server;
    }

    public static async Task LiveAsync(string workspace,RunCoordinator coordinator,Action<bool,string> check,bool secure=false)
    {
        var port = ushort.Parse(Environment.GetEnvironmentVariable(secure ? "E2E_VALIDATION_PORTS" : "E2E_SEARCH_PORT")!);
        var profile = new SearchConnection("demo",(secure ? "https://localhost:" : "http://127.0.0.1:")+port)
            { AllowSeeding=true,WritablePatterns=["demo-*"] };
        var secret="";
        var handler=new HttpClientHandler { AllowAutoRedirect=false };
        using var client = new HttpClient(handler) { BaseAddress=new Uri(profile.Url) };
        if (secure)
        {
            var dir=Environment.GetEnvironmentVariable("E2E_CERT_DIR")!;
            secret=Environment.GetEnvironmentVariable("E2E_VALIDATION_PASSWORD")!;
            using var leaf=X509Certificate2.CreateFromPem(File.ReadAllText(Path.Combine(dir,"server.pem")));
            var fingerprint=leaf.GetCertHashString(HashAlgorithmName.SHA256);
            handler.ServerCertificateCustomValidationCallback=(_,cert,_,_)=>cert?.GetCertHashString(HashAlgorithmName.SHA256)==fingerprint;
            client.DefaultRequestHeaders.Authorization=new("Basic",Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:"+secret)));
            using var untrusted=new SearchClient(profile,"",[]);
            try { await untrusted.TestAsync(default); throw new Exception("Untrusted cluster accepted."); }
            catch (SearchCertificateException ex) { check(ex.Fingerprint==fingerprint,"TLS rejection identifies the disposable server"); }
            using var anonymous=new HttpClient(new HttpClientHandler { AllowAutoRedirect=false,
                ServerCertificateCustomValidationCallback=handler.ServerCertificateCustomValidationCallback });
            using var denied=await anonymous.GetAsync(profile.Url);
            check(denied.StatusCode==HttpStatusCode.Unauthorized,"OpenSearch security rejects anonymous access");
            profile=profile with { Username="admin",Authentication="basic",CertificateFingerprint=fingerprint };
            using var pinned=new SearchClient(profile,secret,[]);
            var cluster=await pinned.TestAsync(default);
            check(cluster.Name=="e2e-secure","Authenticated pinned TLS to secured OpenSearch "+cluster.Version);
            profile=profile with { CertificateFingerprint="",CaFile=Path.Combine(dir,"ca.pem") };
            using var trusted=new SearchClient(profile,secret,[]);
            check((await trusted.TestAsync(default)).Id==cluster.Id,"Private CA verifies the same cluster");
            using var mismatchHost=new SearchClient(profile with { Url="https://127.0.0.1:"+port },secret,[]);
            try { await mismatchHost.TestAsync(default); throw new Exception("CA accepted the wrong hostname."); }
            catch (SearchCertificateException ex) { check(ex.Fingerprint==fingerprint,"Private CA still enforces hostname"); }
        }
        async Task<JsonObject> Send(HttpMethod method,string path,string? body=null)
        {
            using var request = new HttpRequestMessage(method,path);
            if (body != null) request.Content=new StringContent(body,Encoding.UTF8,"application/json");
            using var response = await client.SendAsync(request);
            response.EnsureSuccessStatusCode();
            return JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        }
        for (int n=0;;n++)
        {
            try { if ((await Send(HttpMethod.Get,"/"))["cluster_name"]!.ToString()==(secure ? "e2e-secure" : "e2e-disposable")) break; }
            catch (HttpRequestException) when (n<90) { }
            if (n>=90) throw new Exception("Expected isolated OpenSearch.");
            await Task.Delay(1000);
        }
        await Send(HttpMethod.Put,"demo-template","""
        {"settings":{"number_of_replicas":0},"mappings":{"properties":{"seed":{"type":"text","fields":{"keyword":{"type":"keyword"}}},"qty":{"type":"long"}}}}
        """);
        var target = new SearchStoreTarget(profile,secret,[]);
        SeedService Service(TestRun run) => new(run,target,new SeedWorkspace(workspace),coordinator.SaveAsync,_=>throw new Exception());
        async Task<(TestRun Run,SeedAudit Audit)> Apply(TestPackage package)
        {
            var run = await coordinator.StartAsync(package,"http://localhost:5188");
            var service = Service(run);
            var preview = await service.PreviewAsync(package.Seeds![0],default);
            var result = await service.ApplyAsync(preview,Guid.NewGuid().ToString("N"),default);
            return (run,result);
        }
        var (first,audit) = await Apply(Sample());
        var index = audit.Search!.Index;
        var item = audit.Search.Documents.Single();
        check(audit.State=="applied" && audit.Search.Created && audit.Search.Hits==1 && item.Status==201 &&
            item.Id=="e2e-"+first.Id[..12]+"-one" && item.Source.GetProperty("seed").GetString()=="e2e","OpenSearch create, mapping copy, tag and term verification");
        check(ValueBindings.Request(first.Package.Cases[0].Request,null,first).Url=="/"+index+"/"+item.Id,"OpenSearch published index and ID");
        var original=(await new SeedWorkspace(workspace).LoadAsync()).Single(r=>r.Audit.OperationId==audit.OperationId);
        var absent=original with { Definition=original.Definition with { Index="demo-already-absent" } };
        await target.CleanupAsync(absent,()=>Task.CompletedTask,default);
        check(absent.Audit.Search!.Documents.All(d=>d.Cleanup.Contains("index missing")),"OpenSearch missing index is already clean on the original cluster");
        var readerProfile=profile with { AllowSeeding=false, WritablePatterns=[] };
        var readerPassword=secret;
        if (secure)
        {
            const string api="_plugins/_security/api/";
            readerPassword="Rx7!"+Guid.NewGuid().ToString("N");
            await Send(HttpMethod.Put,api+"roles/validation_reader",
                """{"cluster_permissions":["cluster_composite_ops_ro"],"index_permissions":[{"index_patterns":["demo-*"],"allowed_actions":["read"]}]}""");
            await Send(HttpMethod.Put,api+"internalusers/validation_reader",JsonSerializer.Serialize(new { password=readerPassword }));
            await Send(HttpMethod.Put,api+"rolesmapping/validation_reader","""{"users":["validation_reader"]}""");
            readerProfile=readerProfile with { Username="validation_reader" };
            using var write=new HttpRequestMessage(HttpMethod.Put,index+"/_create/permission-test")
                { Content=new StringContent("{}",Encoding.UTF8,"application/json") };
            write.Headers.Authorization=new("Basic",Convert.ToBase64String(Encoding.UTF8.GetBytes("validation_reader:"+readerPassword)));
            using var refusal=await client.SendAsync(write);
            check(refusal.StatusCode==HttpStatusCode.Forbidden,"Server enforces read-only fixture credentials");
        }
        var reads=new SearchReads(new SearchReader(_=>(readerProfile,readerPassword)));
        var search=new SearchDefinition("by-tag","demo","demo-view",JsonSerializer.Deserialize<JsonElement>(
            """{"query":{"term":{"seed.keyword":"e2e"}},"aggs":{"total":{"sum":{"field":"qty"}}}}"""));
        var readResult=await reads.ExecuteAsync(search,first,default);
        check(readResult.Total==1 && readResult.Result.Rows.Single()["_id"].GetString()==item.Id &&
            readResult.Aggregations?.GetProperty("total").GetProperty("value").GetDouble()==2,"OpenSearch read-only alias, hit projection and aggregation");
        var missingIndex=await reads.ExecuteAsync(search with { Index="demo-nonexistent-*" },first,default);
        check(SearchReads.Assess(new("by-tag","hitAbsent"),missingIndex).Verdict==Verdict.Inconclusive,
            "OpenSearch missing wildcard target cannot prove absence");
        var metadata = (await Send(HttpMethod.Get,index))[index]!;
        check(metadata["aliases"]!["demo-view"]!=null && metadata["mappings"]!["properties"]!["seed"]!["fields"]!["keyword"]!=null,"OpenSearch copied keyword field and alias");
        var pkg = Sample();
        pkg.Seeds![0]=pkg.Seeds[0] with { Verify=null };
        var (second,other)=await Apply(pkg);
        var id = other.Search!.Documents[0].Id;
        await Send(HttpMethod.Put,index+"/_doc/"+id+"?refresh=true","""{"seed":"e2e","qty":9}""");
        await Service(second).CleanupAsync(other.OperationId,default);
        check(id!=item.Id && second.SeedEvents!.Last().Search!.Documents[0].Cleanup.Contains("modification") &&
            (await target.FindAsync(pkg.Seeds[0],default)).Single().Id==item.Id,"OpenSearch changed sequence noted and other run preserved");
        var resumed = (await coordinator.ResumeAsync(first.Id))!;
        await Service(resumed).CleanupAsync(audit.OperationId,default);
        check((await target.FindAsync(pkg.Seeds[0],default)).Count==0 && (await Send(HttpMethod.Get,index))[index]!=null &&
            Reports.Json(resumed).Contains("deleted") && !Reports.Json(resumed).Contains(profile.Url),"OpenSearch recovery removes document, retains index, excludes URL");
        if (secure) check(!Reports.Json(resumed).Contains(secret),"Report excludes OpenSearch password");
        var mismatch = Sample();
        mismatch.Seeds![0] = mismatch.Seeds[0] with { Verify=mismatch.Seeds[0].Verify! with { ExpectHits=3 }, Routing="account-1" };
        var (unverified,rejected) = await Apply(mismatch);
        check(rejected.State=="verification_failed" && unverified.SeedEvents!.Last().State=="cleaned" &&
            (await target.FindAsync(pkg.Seeds[0],default)).Count==0,"OpenSearch routed verify failure cleans up");
        foreach (var invalid in new[]{ "demo-view", "demo-missing" })
        {
            try { await target.InspectAsync(pkg.Seeds[0] with { Index=invalid,EnsureIndex=null },default); throw new Exception("Invalid index accepted."); }
            catch (InvalidOperationException) { check(true,"OpenSearch refuses alias or missing target "+invalid); }
        }
        var partial = Sample();
        partial.Seeds![0].Documents!.Add(new("bad",JsonSerializer.SerializeToElement(new {qty="bad"})));
        var (failed,bulk)=await Apply(partial);
        check(bulk.State=="bulk_failed" && failed.SeedEvents!.Last().State=="cleaned" &&
            (await target.FindAsync(pkg.Seeds[0],default)).Count==0,"OpenSearch partial bulk compensation");
        var collision = await coordinator.StartAsync(pkg,"http://localhost:5188");
        var service = Service(collision);
        var preview = await service.PreviewAsync(pkg.Seeds[0],default);
        var path = index+"/_doc/"+preview.Definition.Documents![0].Id;
        await Send(HttpMethod.Put,path+"?refresh=true","""{"qty":11}""");
        var result = await service.ApplyAsync(preview,Guid.NewGuid().ToString("N"),default);
        check(result.Search!.Documents[0].Status==409 && (await Send(HttpMethod.Get,path))["_source"]!["qty"]!.GetValue<int>()==11,
            "OpenSearch collision preserved");
        var (last,leftover)=await Apply(pkg);
        var selected=(await target.FindAsync(pkg.Seeds[0],default)).Single();
        await target.DeleteSelectedAsync(pkg.Seeds[0],selected,default);
        await Service(last).CleanupAsync(leftover.OperationId,default);
        check(last.SeedEvents!.Last().Search!.Documents.Single().Cleanup=="already absent" && selected.Id==leftover.Search!.Documents[0].Id && (await target.FindAsync(pkg.Seeds[0],default)).Count==0,"OpenSearch explicit leftover removal");
    }
}
