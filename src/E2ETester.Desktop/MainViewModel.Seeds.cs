using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using E2ETester.Application;
using E2ETester.Core;
using E2ETester.Infrastructure;

namespace E2ETester.Desktop;

public sealed partial class MainViewModel
{
    private bool seedPending;
    public bool HasSeeds => package.Seeds?.Count > 0;
    public AsyncCommand OpenSeeds { get; private set; } = null!;
    public AsyncCommand AddSeed { get; private set; } = null!;

    private SeedService SeedEngine(TestRun owner,SeedDefinition definition)
    {
        if (definition.Kind == "openSearch")
            return new(owner,SearchTarget(definition.ConnectionRef),new SeedWorkspace(workspacePath),coordinator.SaveAsync,ResolveSetupIdentity);
        var connection = Database.Connections.SingleOrDefault(c => c.Alias == definition.ConnectionRef && c.Provider == definition.Provider)
            ?? throw new InvalidOperationException($"Connect '{definition.ConnectionRef}' in Query Studio first.");
        var file = Path.Combine(workspacePath,"protected-hosts.txt");
        return SeedWorkspace.Create(workspacePath,owner,connection.Profile,coordinator.SaveAsync,ResolveSetupIdentity,
            File.Exists(file) ? File.ReadAllLines(file) : []);
    }

    private async Task RefreshSeedStateAsync()
    {
        seedPending = true;
        seedPending = (await new SeedWorkspace(workspacePath).LoadAsync()).Any(r => r.Pending);
        RefreshCommands();
    }

    private async Task RestoreChangesAsync(bool explicitReview,TestCase? test = null)
    {
        var previous = Busy;
        Busy = true;
        try
        {
            var records=await new SeedWorkspace(workspacePath).LoadAsync();
            if (run!=null) SeedService.Reconcile(run,records);
            var pending = records.Where(r => r.Pending && (explicitReview || r.RunId == run?.Id) &&
                (test == null || r.RunId == run?.Id && r.Definition.Scope == "case" && test.Seeds?.Contains(r.Definition.Id) == true))
                .OrderByDescending(r => r.Audit.StartedAt).ToArray();
            if (explicitReview && pending.Length > 0)
            {
                var operations = pending.Select(r => (Time:r.Audit.StartedAt, Title:$"Seed · {r.Definition.Title} · {r.Definition.ConnectionRef} · {r.Definition.Tag} · {r.Audit.State}\n"+
                    (r.Audit.Search is {} search ? search.Index+" · "+string.Join(", ",search.Documents.Take(5).Select(doc=>doc.Id)) :
                        string.Join(", ",r.Audit.Steps.SelectMany(step=>step.Keys).Take(5).Select(key=>JsonSerializer.Serialize(key))))))
                    .Concat(preparations.Where(p => p.Status != "restored").Select(p => (Time:p.StartedAt,Title:"Preparation · "+p.Plan.Title)));
                if (MessageBox.Show(PreparationOwner(),string.Join("\n",operations.OrderByDescending(o => o.Time).Select(o => o.Title))+
                    "\n\nCheck recorded keys and restore these changes, newest first?", "Restore changes", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            }
            foreach (var record in pending)
            {
                if (test!=null && !explicitReview && record.Definition.Cleanup=="manual") break;
                await RestorePreparationsAsync(record.Audit.StartedAt);
                var owner = run?.Id == record.RunId ? run : await coordinator.ResumeAsync(record.RunId) ?? throw new InvalidOperationException("Reopen the original workspace for cleanup.");
                var service = SeedEngine(owner,record.Definition);
                if (explicitReview && record.Audit.State == "conflict" && record.Audit.Transaction == "committed" &&
                    record.Audit.Steps.Any(s => s.Cleanup == "conflict"))
                {
                    var keys = PackageJson.Write(record.Audit.Steps.Select(s => new { s.Step.Id,s.Keys }).ToList());
                    var choice = MessageBox.Show(PreparationOwner(),$"{record.Definition.Title} · {record.Definition.ConnectionRef}\n{keys}\n"+
                        "Retry cleanup? Yes checks these keys again. No acknowledges the conflict and leaves ALL steps for manual cleanup. Cancel keeps the run blocked.",
                        "Review cleanup conflict", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning,MessageBoxResult.Cancel);
                    if (choice == MessageBoxResult.Cancel) return;
                    if (choice == MessageBoxResult.No)
                    {
                        await service.AcknowledgeConflictAsync(record.Audit.OperationId);
                        continue;
                    }
                }
                await service.CleanupAsync(record.Audit.OperationId,default,explicitReview);
            }
            if (test == null) await RestorePreparationsAsync();
        }
        finally { Busy = previous; await RefreshSeedStateAsync(); }
    }

    private Window SeedReview(SeedPreview preview)
    {
        var panel = new DockPanel { Margin = new(20) };
        var dialog = DataWindow(preview.Search == null ? "Review database seed" : "Review OpenSearch seed",panel,620);
        var heading = new TextBlock { Text=$"{preview.Definition.Title} · {preview.Definition.Tag}\n{preview.Definition.ConnectionRef} · {preview.Destination}",
            FontWeight=FontWeights.Bold, FontSize=17, TextWrapping=TextWrapping.Wrap, Margin=new(0,0,0,12) };
        DockPanel.SetDock(heading,Dock.Top);
        panel.Children.Add(heading);
        var bottom = new StackPanel();
        DockPanel.SetDock(bottom,Dock.Bottom);
        bottom.Children.Add(new TextBlock { Margin=new(0,10,0,10), TextWrapping=TextWrapping.Wrap,
            Text=preview.Search != null ? "Cleanup deletes only the recorded documents. The index remains. Consumer side effects are not undone." : "Later API calls are outside the database transaction. Cleanup removes inserted rows by key and restores updated columns. Generated keys resolve during the transaction." });
        var buttons = new WrapPanel { HorizontalAlignment=HorizontalAlignment.Right };
        var apply = new Button { Content="Apply seed", Style=(Style)dialog.FindResource("Primary") };
        apply.Click += (_,_) => dialog.DialogResult = true;
        buttons.Children.Add(new Button { Content="Cancel", IsCancel=true });
        buttons.Children.Add(apply);
        bottom.Children.Add(buttons);
        panel.Children.Add(bottom);
        panel.Children.Add(new TextBox { IsReadOnly=true, FontFamily=new("Consolas"), Text=PackageJson.Write(new { seed=preview.Definition, queries=package.Queries.Where(q => SeedPlans.Queries(preview.Definition).Contains(q.Id)).ToList() }),
            VerticalScrollBarVisibility=ScrollBarVisibility.Auto, HorizontalScrollBarVisibility=ScrollBarVisibility.Auto });
        return dialog;
    }

    private async Task SeedsAsync()
    {
        if (!HasSeeds) { Message="Add a seed under Edit package."; return; }
        var definitions = package.Seeds!;
        var panel = new DockPanel { Margin=new(18) };
        var dialog = DataWindow("Seeds",panel);
        var list = new ListBox();
        foreach (var definition in definitions)
        {
            var last = run == null ? null : SeedPlans.Latest(run,definition.Id);
            list.Items.Add(new TextBlock { Text=$"{definition.Title} · {definition.Tag} · {last?.State ?? "not applied"}\n{definition.ConnectionRef} · {definition.Scope} · {definition.Steps?.Count ?? definition.Documents!.Count} items\n{last?.Message}",
                TextWrapping=TextWrapping.Wrap, Margin=new(6) });
        }
        list.SelectedIndex=Math.Max(0,definitions.FindIndex(s => SelectedCase?.Baseline.Seeds?.Contains(s.Id) == true));
        var buttons = new WrapPanel { Margin=new(0,12,0,0) };
        string action = "";
        foreach (var label in new[] { "Review and apply", "Clean up changes", "Connect", "Find seeded documents" })
        {
            var button = new Button { Content=label, IsEnabled=label!="Review and apply" || run?.FinishedAt == null };
            button.Click += (_,_) => { action=label; dialog.DialogResult=true; };
            buttons.Children.Add(button);
        }
        DockPanel.SetDock(buttons,Dock.Bottom);
        panel.Children.Add(buttons);
        panel.Children.Add(list);
        if (dialog.ShowDialog()!=true || list.SelectedIndex < 0) return;
        var selected = definitions[list.SelectedIndex];
        if (action=="Connect")
        {
            if (selected.Kind=="openSearch") await SearchSetupAsync(selected.ConnectionRef);
            else OpenDatabase.Execute(null);
            return;
        }
        if (action=="Find seeded documents")
        {
            if (selected.Kind=="openSearch") await FindSeededAsync(selected);
            else Message = "Select an OpenSearch seed first.";
            return;
        }
        if (action=="Clean up changes") { await RestoreChangesAsync(true); return; }
        var seed = definitions[list.SelectedIndex];
        Busy = true;
        try
        {
            var engine = await DataEngineAsync();
            var needs = SeedPlans.Dependencies(seed,run!.Package).Where(id => !id.StartsWith("case:")).ToArray();
            await ResolveWithChoicesAsync(engine,needs);
            var service = SeedEngine(run!,seed);
            SeedPreview preview;
            try { preview=await service.PreviewAsync(seed,default); }
            catch (InvalidOperationException ex) when (seedPending)
            {
                if (MessageBox.Show(PreparationOwner(),ex.Message+"\n\nReview recorded changes for cleanup?", "Seed review",
                    MessageBoxButton.YesNo, MessageBoxImage.Warning)==MessageBoxResult.Yes) await RestoreChangesAsync(true);
                return;
            }
            if (SeedReview(preview).ShowDialog()!=true) return;
            var result = await service.ApplyAsync(preview,Guid.NewGuid().ToString("N"),default);
            Message = $"Seed {seed.Title} · {result.State} · {result.Message}";
        }
        finally { Busy=false; await RefreshSeedStateAsync(); }
    }

    private Task AuthorSeedAsync()
    {
        if (SelectedCase == null || Database.Connections.Count == 0) { Message="Select a case and add a connection in Query Studio first."; return Task.CompletedTask; }
        var layout = new DockPanel { Margin=new(18) };
        var dialog = DataWindow("Add a database seed",layout,680);
        var panel = new StackPanel();
        TextBox Input(string label,string value,bool multiline=false)
        {
            panel.Children.Add(new TextBlock { Text=label,Margin=new(0,8,0,3) });
            var box = new TextBox { Text=value,AcceptsReturn=multiline,MinHeight=multiline?65:26,TextWrapping=TextWrapping.Wrap };
            panel.Children.Add(box);
            return box;
        }
        panel.Children.Add(new TextBlock { Text="Local connection" });
        var connection = new ComboBox { ItemsSource=Database.Connections, SelectedItem=Database.SelectedConnection ?? Database.Connections[0] };
        panel.Children.Add(connection);
        var id = Input("Seed ID","demo");
        var title = Input("Title","Test data");
        var tag = Input("Tag to include in inserted values","demo");
        var stepId = Input("Step ID","row");
        var op = new ComboBox { ItemsSource=new[] { "insert","update","sql" },Margin=new(0,10,0,0) };
        panel.Children.Add(op);
        var table = Input("Table","");
        var generated = Input("Generated primary key · leave empty for an explicit key","id");
        var key = Input("Key JSON · object for updates, column array for inserts","");
        var values = Input("Columns and values as JSON","{}",true);
        var fill = new Button { Content="Seed a row like the selected Query Studio row", IsEnabled=Database.SelectedRow != null && Database.LastEvidence != null };
        fill.Click += (_,_) => values.Text=PackageJson.Write(Database.LastEvidence!.Result.Rows[(int)Database.SelectedRow!["__rowIndex"]]);
        panel.Children.Add(fill);
        var count = Input("Expected affected rows","1");
        var restore = new CheckBox { Content="Always restore changed columns, even after external edits" };
        panel.Children.Add(restore);
        var sql = Input("Parameterized INSERT or keyed UPDATE","",true);
        var outputs = Input("Optional saved query ID for SQL outputs","");
        var parameters = Input("Parameters as JSON","[]",true);
        var cleanup = Input("Cleanup as JSON with sql, parameters and expectAffected","{}",true);
        void Visible(TextBox input,bool show)
        {
            input.Visibility=show?Visibility.Visible:Visibility.Collapsed;
            panel.Children[panel.Children.IndexOf(input)-1].Visibility=input.Visibility;
        }
        op.SelectionChanged += (_,_) =>
        {
            Visible(table,op.SelectedIndex!=2);
            Visible(generated,op.SelectedIndex==0);
            Visible(key,op.SelectedIndex!=2);
            Visible(values,op.SelectedIndex!=2);
            fill.Visibility=generated.Visibility;
            Visible(count,op.SelectedIndex!=0);
            restore.Visibility=op.SelectedIndex==1?Visibility.Visible:Visibility.Collapsed;
            foreach (var box in new[] {sql,outputs,parameters,cleanup}) Visible(box,op.SelectedIndex==2);
        };
        op.SelectedIndex=0;
        var error = new TextBlock { TextWrapping=TextWrapping.Wrap,Margin=new(0,10,0,6) };
        var save = new Button { Content="Add step and require seed for selected case" };
        save.Click += (_,_) =>
        {
            try
            {
                var db = (ConnectionEditor)connection.SelectedItem;
                var step = new SeedStep(stepId.Text,(string)op.SelectedItem)
                {
                    Table=op.SelectedIndex==2?"":table.Text,
                    GeneratedKey=op.SelectedIndex==0?generated.Text:"",
                    Key=op.SelectedIndex==2 || string.IsNullOrWhiteSpace(key.Text)?null:PackageJson.Read<JsonElement>(key.Text),
                    Values=op.SelectedIndex==0?PackageJson.Read<Dictionary<string,JsonElement>>(values.Text):[],
                    Set=op.SelectedIndex==1?PackageJson.Read<Dictionary<string,JsonElement>>(values.Text):[],
                    Sql=op.SelectedIndex==2?sql.Text:"",
                    Parameters=op.SelectedIndex==2?PackageJson.Read<List<QueryParameter>>(parameters.Text):[],
                    Cleanup=op.SelectedIndex==2?PackageJson.Read<SeedSql>(cleanup.Text):null,
                    Rows=op.SelectedIndex==1?int.Parse(count.Text):1,
                    Restore=op.SelectedIndex==1 && restore.IsChecked==true?"always":"ifUnchanged",
                    Outputs=op.SelectedIndex==2 && !string.IsNullOrWhiteSpace(outputs.Text)?outputs.Text.Trim():null,
                    ExpectAffected=op.SelectedIndex==2?int.Parse(count.Text):0
                };
                var next = PackageJson.Clone(CurrentPackage()) with { SchemaVersion="1.9" };
                next.Seeds ??= [];
                var seed = next.Seeds.SingleOrDefault(s => s.Id == id.Text);
                if (seed == null) next.Seeds.Add(seed = new(id.Text,"database",title.Text,db.Alias,db.Provider,tag.Text,[]));
                if (seed.ConnectionRef!=db.Alias || seed.Provider!=db.Provider) throw new InvalidDataException("A seed uses one connection.");
                seed.Steps!.Add(step);
                var test = next.Cases.Single(c => c.Id == SelectedCase.Baseline.Id);
                test.Seeds = (test.Seeds ?? []).Append(seed.Id).Distinct().ToList();
                PackageJson.Validate(next);
                package = package with { SchemaVersion="1.9",Seeds=next.Seeds };
                SelectedCase.Baseline.Seeds=test.Seeds;
                NotifyRun();
                dialog.DialogResult=true;
            }
            catch (Exception ex) { error.Text=ex.Message; }
        };
        var footer = new StackPanel();
        footer.Children.Add(error); footer.Children.Add(save);
        DockPanel.SetDock(footer,Dock.Bottom);
        layout.Children.Add(footer);
        layout.Children.Add(new ScrollViewer { Content=panel, VerticalScrollBarVisibility=ScrollBarVisibility.Auto });
        dialog.ShowDialog();
        return Task.CompletedTask;
    }
}
