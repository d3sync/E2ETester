using System.Net;
using System.Net.Sockets;
using E2ETester.Application;
using E2ETester.Core;
using E2ETester.Infrastructure;
using MySqlConnector;

internal static class ClusterTests
{
    internal static async Task RunAsync(string directory,RunCoordinator coordinator,Action<bool,string> check)
    {
        var ports=Environment.GetEnvironmentVariable("E2E_VALIDATION_PORTS")!.Split(',').Select(ushort.Parse).ToArray();
        check(ports.Distinct().Count()==3,"Three separate loopback ports");
        string Connection(int port,string database="") => new MySqlConnectionStringBuilder
        {
            Server="127.0.0.1",Port=(uint)port,UserID="root",Database=database,Pooling=database.Length==0,Pipelining=false,
            Password=Environment.GetEnvironmentVariable("E2E_VALIDATION_PASSWORD"),SslMode=MySqlSslMode.Required
        }.ConnectionString;
        async Task<string> Scalar(int port,string sql)
        {
            await using var db=new MySqlConnection(Connection(port));
            await db.OpenAsync();
            await using var command=new MySqlCommand(sql,db);
            return Convert.ToString(await command.ExecuteScalarAsync())!;
        }
        var members=new HashSet<string>();
        var clusters=new HashSet<string>();
        foreach (var port in ports)
        {
            var config=await Scalar(port,"SELECT CONCAT(@@wsrep_cluster_name,':',@@pxc_strict_mode,':',@@pxc_encrypt_cluster_traffic)");
            check(config=="e2e-validation:ENFORCING:1","Percona strict mode with encrypted replication ("+config+")");
            members.Add(await Scalar(port,"SELECT @@server_uuid"));
            Task<string> Status(string name)=>Scalar(port,"SELECT VARIABLE_VALUE FROM performance_schema.global_status WHERE VARIABLE_NAME='"+name+"'");
            clusters.Add(await Status("wsrep_cluster_state_uuid"));
            check(await Status("wsrep_cluster_size")=="3" && await Status("wsrep_cluster_status")=="Primary" &&
                await Status("wsrep_local_state_comment")=="Synced" && await Status("wsrep_ready")=="ON","Synced primary component member");
        }
        check(members.Count==3 && clusters.Count==1 && clusters.Single().Length>0,"Three unique members of one cluster "+await Scalar(ports[0],"SELECT VERSION()"));
        await Scalar(ports[0],"CREATE DATABASE validation");
        await Scalar(ports[0],"CREATE TABLE validation.recovery (id INT AUTO_INCREMENT PRIMARY KEY, label VARCHAR(50)) ENGINE=InnoDB");
        async Task Replicated(int expected)
        {
            foreach (var port in ports)
            {
                var count="";
                for (int attempt=0;attempt<50;attempt++)
                {
                    count=await Scalar(port,"SELECT COUNT(*) FROM validation.recovery WHERE label='lost-reply'");
                    if (count==expected.ToString()) break;
                    await Task.Delay(100);
                }
                check(count==expected.ToString(),$"Member on port {port} has expected recovery row count {expected}");
            }
        }
        var direct=new DatabaseConnectionProfile("cluster",DatabaseProvider.MySql,Connection(ports[0],"validation"),false,true);
        await SeedTests.Run(direct with { AllowSeeding=false },check);
        var package=PackageJson.Import("""
        {"schemaVersion":"1.9","id":"uncertain","title":"Lost reply",
         "seeds":[{"id":"probe","title":"Probe","kind":"database","connectionRef":"cluster","provider":"mySql","tag":"lost-reply",
            "steps":[{"id":"row","op":"insert","table":"recovery","values":{"label":"lost-reply"},"generatedKey":"id"}]}],
         "cases":[{"id":"uses","title":"Needs probe","seeds":["probe"],"request":{"url":"/check"}}]}
        """);
        var run=await coordinator.StartAsync(package,"http://localhost:5188");
        var seed=package.Seeds!.Single();
        var journal=new SeedWorkspace(directory);
        var id=Guid.NewGuid().ToString("N");
        using var listener=new TcpListener(IPAddress.Loopback,0);
        listener.Start();
        var profile=direct with { ConnectionString=Connection(((IPEndPoint)listener.LocalEndpoint).Port,"validation") };
        SeedService Service(TestRun owner)=>SeedWorkspace.Create(directory,owner,profile,coordinator.SaveAsync,_=>throw new Exception());
        using var budget=new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token=budget.Token;
        var cut=false;
        async Task Relay(bool loseReply)
        {
            using var front=await listener.AcceptTcpClientAsync(token);
            using var back=new TcpClient();
            await back.ConnectAsync(IPAddress.Loopback,ports[0],token);
            var app=front.GetStream();
            var server=back.GetStream();
            async Task Forward(NetworkStream from,NetworkStream to,bool downstream)
            {
                var buffer=new byte[32768];
                int length;
                while ((length=await from.ReadAsync(buffer,token))>0)
                {
                    // The transaction has no outstanding query when the protected commit marker is saved.
                    // Drop the first server reply after that marker. TLS stays end-to-end.
                    if (loseReply && downstream && (await journal.LoadAsync()).Any(e=>e.Audit.OperationId==id && e.Audit.Transaction=="committing"))
                    {
                        cut=true;
                        front.Client.LingerState=new LingerOption(true,0);
                        return;
                    }
                    await to.WriteAsync(buffer.AsMemory(0,length),token);
                }
            }
            var up=Forward(app,server,false);
            var down=Forward(server,app,true);
            var completed=await Task.WhenAny(up,down);
            await completed;
            front.Close();
            back.Close();
            try { await Task.WhenAll(up,down); } catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        }
        var service=Service(run);
        var preview=await service.PreviewAsync(seed,token);
        var relay=Relay(true);
        var result=await service.ApplyAsync(preview,id,token);
        await relay;
        check(cut && result.State=="uncertain" && result.Transaction=="uncertain","Lost commit reply leaves a real uncertain transaction");
        await Replicated(1);
        var resumed=(await coordinator.ResumeAsync(run.Id))!;
        var recovery=Service(resumed);
        check((await journal.LoadAsync()).Single(e=>e.Audit.OperationId==id).Pending &&
            SeedPlans.Missing(resumed,package.Cases.Single()).Contains(seed.Id),"Reloaded journal blocks dispatch");
        check((await recovery.ApplyAsync(preview,id,token)).State=="uncertain","Duplicate operation cannot repeat the insert");
        try { await recovery.CleanupAsync(id,token,false); throw new Exception("Unreviewed cleanup accepted."); }
        catch (InvalidOperationException ex) when (ex.Message.Contains("Review")) { check(true,"Explicit reconciliation required"); }
        relay=Relay(false);
        await recovery.CleanupAsync(id,token,true);
        await relay;
        await Replicated(0);
        check(resumed.SeedEvents!.Last().State=="cleaned" && !(await journal.LoadAsync()).Single(e=>e.Audit.OperationId==id).Pending,
            "Reviewed recovery closes the journal after replicated cleanup");
    }
}
