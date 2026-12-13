using System.Data;
using System.Windows;
using System.Windows.Controls;
using E2ETester.Application;
using E2ETester.Core;
using E2ETester.Infrastructure;

namespace E2ETester.Desktop;

public sealed partial class MainViewModel
{
    private bool loadingDataPackage;
    public AsyncCommand OpenData { get; }
    public AsyncCommand AddData { get; }
    public string DataHint => string.Join("\n", (run?.Data ?? []).GroupBy(r => r.Id).Select(g => g.Last())
        .Where(r => r.State == "resolved").Select(Describe));

    private static string Describe(DataRevision r) =>
        $"{r.Id} · r{r.Revision} · {r.State} {r.Reason} " +
        (r.RowIndex is int index ? $"· row {index} · " + string.Join(", ", (r.Outputs ?? r.Result!.Rows[index]).Select(p => $"{p.Key} = {ValueBindings.Text(p.Value)}")) : "");

    private async Task<RunData> DataEngineAsync()
    {
        if (run == null)
        {
            run = await coordinator.StartAsync(CurrentPackage() with { Cases = Cases.Select(c => c.ExecutionBaseline()).ToList() }, BaseUrl);
            NotifyRun();
        }
        if (run.BaseUrl != BaseUrl) throw new InvalidOperationException("Start a new run to change the base URL.");
        return new(run, new(new DatabaseExecutor()), Database.Connections.Select(c => c.Profile).ToList(), coordinator.SaveAsync, ResolveSetupIdentity, searches:DesktopSearches());
    }

    private async Task ResolveOpenedCaseAsync()
    {
        try { await ResolveSelectedDataAsync(); }
        catch (Exception ex) { Message = ex.Message; }
    }

    private async Task ResolveSelectedDataAsync()
    {
        if (package.Data is not { Count: > 0 } || SelectedCase == null || Busy) return;
        var scope = run?.Package ?? CurrentPackage();
        var ids = RunData.Needs(scope, SelectedCase.Definition()).Union(RunData.Needs(scope, SelectedCase.ExecutionBaseline())).ToArray();
        if (ids.Length == 0 && RunData.StartIds(package).Length == 0) return;
        Busy = true;
        try
        {
            var engine = await DataEngineAsync();
            var targets = ids.Concat(RunData.StartIds(run!.Package).Where(id => engine.Current(id)?.Revision == 0)).Distinct().ToArray();
            await ResolveWithChoicesAsync(engine, targets);
            foreach (var id in ids) RunData.Require(run, id);
        }
        finally { Busy = false; }
    }

    private async Task ResolveWithChoicesAsync(RunData engine, string[] ids, bool reload = false)
    {
        await engine.ResolveAsync(ids, reload);
        var needed = RunData.Dependencies(run!.Package, ids).ToHashSet();
        var visited = new HashSet<string>();
        while ((run!.Data ?? []).GroupBy(r => r.Id).Select(g => g.Last()).FirstOrDefault(r =>
            r is { State: "unresolved", Select: "choose", Result: not null } && needed.Contains(r.Id) && visited.Add(r.Id)) is {} choice)
        {
            if (!await ChooseAsync(engine, choice)) break;
            await engine.ResolveAsync(ids);
        }
    }

    private async Task<bool> ChooseAsync(RunData engine, DataRevision choice)
    {
        var definition = run!.Package.Data!.Single(d => d.Id == choice.Id);
        var key = "choice:" + TokenHash(PackageJson.Write(new[] { new Uri(run.BaseUrl).GetLeftPart(UriPartial.Authority), package.Id, choice.Id }));
        var result = choice.Result!;
        var selection = choice.RowIndex;
        if (selection == null && definition.RememberBy.Count > 0 && await store.LoadOperationAsync(key) is {} saved)
        {
            var previous = PackageJson.Read<Dictionary<string,string>>(saved);
            if (previous.Keys.SequenceEqual(definition.RememberBy)) selection = RunData.Match(result, previous);
        }
        var dialog = ChoiceWindow(definition.Title, result, selection, out var grid);
        if (dialog.ShowDialog() != true || grid.SelectedItem is not DataRowView row) return false;
        int index = (int)row[0];
        await engine.SelectAsync(choice.Id, index);
        if (definition.RememberBy.Count > 0 && definition.RememberBy.All(result.Rows[index].ContainsKey))
            await store.SaveOperationAsync(key, PackageJson.Write(definition.RememberBy.ToDictionary(k => k, k => ValueBindings.Text(result.Rows[index][k]))));
        return true;
    }

    private static Window DataWindow(string title, Panel panel, int height = 490)
    {
        var window = new Window { Title = title, Owner = System.Windows.Application.Current.MainWindow, Width = 820,
            Height = height, MinHeight = 330, MinWidth = 540, WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = panel };
        window.SetResourceReference(Window.BackgroundProperty, "Canvas");
        window.SetResourceReference(Window.ForegroundProperty, "Ink");
        return window;
    }

    internal static Window ChoiceWindow(string title, QueryResult result, int? selected, out DataGrid grid)
    {
        var panel = new DockPanel { Margin = new(18) };
        var dialog = DataWindow("Choose a row · " + title, panel);
        var rows = new DataGrid { IsReadOnly = true, AutoGenerateColumns = false, SelectionMode = DataGridSelectionMode.Single,
            ItemsSource = DatabaseViewModel.GridRows(result), SelectedIndex = selected ?? -1 };
        for (int i = 0; i < result.Columns.Count; i++)
            rows.Columns.Add(new DataGridTextColumn { Header = result.Columns[i].Name, Binding = new System.Windows.Data.Binding("c" + i) });
        var confirm = new Button { Content = "Use selected row", HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0,12,0,0) };
        confirm.Click += (_,_) => { if (rows.SelectedItem != null) dialog.DialogResult = true; };
        DockPanel.SetDock(confirm,Dock.Bottom);
        panel.Children.Add(confirm);
        panel.Children.Add(rows);
        grid = rows;
        return dialog;
    }

    private async Task OpenDataAsync()
    {
        if (package.Data is not { Count: > 0 } && run?.Data?.Count is not > 0) { Message = "Add run data under Edit package."; return; }
        Busy = true;
        try
        {
            var engine = await DataEngineAsync();
            if (run!.FinishedAt == null)
                await engine.ResolveAsync(RunData.StartIds(package).Where(id => engine.Current(id)?.Revision == 0));
            var entries = (run.Package.Data ?? []).Select(d=>(d.Id,d.Title))
                .Concat((run.Package.Seeds ?? []).Where(s=>engine.Current(s.Id)!=null).Select(s=>(s.Id,s.Title))).ToList();
            var selected = Math.Max(0,entries.FindIndex(d=>engine.Current(d.Id)?.State!="resolved"));
            while (true)
            {
                var panel = new DockPanel { Margin = new(18) };
                var window = DataWindow("Run data", panel);
                var actions = new WrapPanel { Margin = new(0,12,0,0) };
                DockPanel.SetDock(actions, Dock.Bottom);
                panel.Children.Add(actions);
                var list = new ListBox { HorizontalContentAlignment = HorizontalAlignment.Stretch };
                ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
                foreach (var d in entries)
                {
                    var declared=run.Package.Cases.Where(c=>RunData.Needs(run.Package,c).Contains(d.Id)).Select(c=>c.Title);
                    var used = run.Attempts.Where(a => a.DataSources?.ContainsKey(d.Id) == true).Select(a => $"{a.CaseTitle} r{a.DataSources![d.Id]}");
                    list.Items.Add(new TextBlock { Text = $"{d.Title}\n{Describe(engine.Current(d.Id)!)}\nCases {string.Join(", ", declared)} · Used by {string.Join(", ", used.Distinct())}",
                        TextWrapping = TextWrapping.Wrap, Margin = new(6) });
                }
                list.SelectedIndex = selected;
                panel.Children.Add(list);
                string action = "";
                foreach (var label in new[] { "Resolve", "Reload", "Choose another row", "Show evidence", "Connect" })
                {
                    var button = new Button { Content = label, IsEnabled = run.FinishedAt == null || label == "Show evidence" };
                    if (label!="Show evidence")
                    {
                        void Refresh() => button.IsEnabled = run.FinishedAt==null && list.SelectedIndex>=0 &&
                            list.SelectedIndex<(run.Package.Data?.Count ?? 0) &&
                            (label!="Choose another row" || engine.Current(entries[list.SelectedIndex].Id) is
                                { Select:"choose", Result.Truncated:false, State:"resolved" or "unresolved" });
                        list.SelectionChanged+=(_,_)=>Refresh();
                        Refresh();
                    }
                    button.Click += (_,_) => { if (list.SelectedIndex >= 0) { action = label; window.DialogResult = true; } };
                    actions.Children.Add(button);
                }
                if (window.ShowDialog() != true) return;
                selected = list.SelectedIndex;
                var entry = engine.Current(entries[selected].Id)!;
                if (action == "Connect")
                {
                    Busy=false;
                    if (run.Package.Data![selected].SearchId is {} searchId)
                        await SearchSetupAsync(run.Package.Searches!.Single(s=>s.Id==searchId).ConnectionRef);
                    else OpenDatabase.Execute(null);
                    return;
                }
                if (action == "Show evidence")
                    new TextDocumentWindow("Run data evidence", (entry.Id, PackageJson.Write(new {
                        revisions=run.Data!.Where(r=>r.Id==entry.Id), seeds=run.SeedEvents?.Where(e=>e.SeedId==entry.Id)
                    }))) { Owner = PreparationOwner() }.ShowDialog();
                else if (action == "Choose another row")
                {
                    if (entry is { Select: "choose", Result: not null, State: "resolved" or "unresolved" }) await ChooseAsync(engine, entry);
                    else MessageBox.Show("Resolve a choose entry first.");
                }
                else await ResolveWithChoicesAsync(engine, [entry.Id], action == "Reload");
            }
        }
        finally { Busy = false; }
    }

    private Task AddDataAsync()
    {
        var panel = new StackPanel { Margin = new(20) };
        var window = DataWindow("Run data and bindings", panel, 460);
        var sources = Database.Queries.Select(q=>(q.Id,Label:q.Title,Search:false))
            .Concat((package.Searches ?? []).Select(s=>(s.Id,Label:"OpenSearch · "+s.Id,Search:true))).ToArray();
        var query = new ComboBox { ItemsSource=sources.Select(s=>s.Label), SelectedIndex = 0 };
        var id = new TextBox();
        var policy = new ComboBox { ItemsSource = new[] { "single", "first", "choose" }, SelectedIndex = 0 };
        var entries = new ComboBox { ItemsSource = package.Data, DisplayMemberPath = "Id", SelectedIndex = 0 };
        var column = new ComboBox { IsEditable = true };
        void Columns() => column.ItemsSource = entries.SelectedItem is DataDefinition entry ?
            entry.SearchId!=null ? new[] { "_id","_index","/_source/" } : Database.ColumnsFor(entry.QueryId!) : Array.Empty<string>();
        entries.SelectionChanged += (_,_) => Columns();
        Columns();
        var add = new Button { Content = "Add fixture", Margin = new(0,8,0,12) };
        var insert = new Button { Content = "Append binding to selected case URL", Margin = new(0,8,0,0) };
        foreach (var control in new FrameworkElement[] { new TextBlock { Text = "Saved query or search" },query,new TextBlock { Text = "Entry ID" },id,
            new TextBlock { Text = "Selection" },policy,add,new TextBlock { Text = "Entry" },entries,new TextBlock { Text = "Column · choose from the current query result or type a name" },column,insert })
            panel.Children.Add(control);
        add.Click += (_,_) =>
        {
            if (query.SelectedIndex<0) { MessageBox.Show("Save a query or search first."); return; }
            var q=sources[query.SelectedIndex];
            var definition = new DataDefinition(id.Text.Trim(),"fixture",q.Label,q.Search ? null : q.Id,(string)policy.SelectedItem)
                { SearchId=q.Search ? q.Id : null };
            var next = CurrentPackage() with { SchemaVersion = "1.9", Data = [.. package.Data ?? [], definition] };
            try { PackageJson.Validate(next); }
            catch (Exception ex) { MessageBox.Show(ex.Message); return; }
            package = package with { SchemaVersion = "1.9", Data = next.Data };
            entries.ItemsSource = package.Data;
            entries.SelectedItem = definition;
            foreach (var warning in RunData.Warnings(next)) MessageBox.Show(warning);
            RefreshCommands();
        };
        insert.Click += (_,_) =>
        {
            if (SelectedCase == null || entries.SelectedItem is not DataDefinition entry || string.IsNullOrWhiteSpace(column.Text)) return;
            SelectedCase.Url += "{{data." + entry.Id + "." + column.Text.Trim() + "}}";
            window.DialogResult = true;
        };
        window.ShowDialog();
        return Task.CompletedTask;
    }
}
