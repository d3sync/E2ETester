using System.IO;
using System.Windows;
using System.Windows.Controls;
using E2ETester.Application;
using E2ETester.Core;
using E2ETester.Infrastructure;
using Microsoft.Win32;

namespace E2ETester.Desktop;

public sealed partial class MainViewModel
{
    private sealed record LocalSearch(SearchConnection Profile,string Secret,bool Remember);
    private Dictionary<string,LocalSearch>? searchProfiles;
    public AsyncCommand OpenSearchSetup { get; private set; } = null!;
    private ProtectedProfileStore SearchStore => new(Path.Combine(workspacePath,"Search"));
    private string[] ProtectedHosts()
    {
        var path = Path.Combine(workspacePath,"protected-hosts.txt");
        return File.Exists(path) ? File.ReadAllLines(path) : [];
    }
    private Dictionary<string,LocalSearch> SearchProfiles => searchProfiles ??=
        Task.Run(() => SearchStore.LoadAsync<Dictionary<string,LocalSearch>>()).GetAwaiter().GetResult() ?? [];

    private SearchReads DesktopSearches() => new(new SearchReader(alias=>
    {
        var local=SearchProfiles[alias];
        return (local.Profile,local.Secret);
    }), connected:alias=>SearchProfiles.ContainsKey(alias));

    private SearchStoreTarget SearchTarget(string alias)
    {
        if (!SearchProfiles.TryGetValue(alias,out var saved)) throw new InvalidOperationException($"Connect '{alias}' under Tools → OpenSearch connections first.");
        return new(saved.Profile,saved.Secret,ProtectedHosts());
    }

    private Task SearchSetupAsync(string? requested)
    {
        var layout = new DockPanel { Margin=new(20) };
        var dialog = DataWindow("OpenSearch connections",layout,730);
        var panel = new StackPanel();
        var aliases = SearchProfiles.Keys.Concat((package.Seeds ?? []).Where(s=>s.Kind=="openSearch").Select(s=>s.ConnectionRef))
            .Concat((package.Searches ?? []).Select(s=>s.ConnectionRef)).Distinct().ToList();
        var alias = new ComboBox { IsEditable=true,ItemsSource=aliases };
        panel.Children.Add(new TextBlock { Text="Local alias" });
        panel.Children.Add(alias);
        T Field<T>(string label,T input) where T:Control
        {
            panel.Children.Add(new TextBlock { Text=label,Margin=new(0,8,0,3) });
            panel.Children.Add(input);
            return input;
        }
        var url = Field("Server URL",new TextBox());
        var auth = Field("Authentication",new ComboBox { ItemsSource=new[]{"none","basic","apiKey"} });
        var username = Field("Basic username",new TextBox());
        var password = Field("Password or API key",new PasswordBox());
        var ca = Field("Trusted CA file (PEM) · leave empty for system trust",new TextBox());
        var pin = Field("Pinned SHA-256 fingerprint · use instead of a CA file",new TextBox());
        var patterns = Field("Writable indices · separate patterns with commas",new TextBox());
        var http = new CheckBox { Content="I accept unencrypted HTTP outside loopback" };
        var allow = new CheckBox { Content="Allow seeding on this connection" };
        var remember = new CheckBox { Content="Remember with Windows user encryption" };
        foreach (var box in new[]{http,allow,remember}) { box.Margin=new(0,9,0,0); panel.Children.Add(box); }
        var status = new TextBlock { TextWrapping=TextWrapping.Wrap,Margin=new(0,10,0,10) };
        void Load(string name)
        {
            SearchProfiles.TryGetValue(name,out var saved);
            var p = saved?.Profile ?? new(name,"https://localhost:9200");
            url.Text=p.Url; auth.SelectedItem=p.Authentication; username.Text=p.Username; password.Password=saved?.Secret ?? "";
            ca.Text=p.CaFile; pin.Text=p.CertificateFingerprint; patterns.Text=string.Join(", ",p.WritablePatterns);
            http.IsChecked=p.AllowHttp; allow.IsChecked=p.AllowSeeding; remember.IsChecked=saved?.Remember ?? false;
            status.Text="";
        }
        alias.SelectionChanged += (_,_) => { if (alias.SelectedItem is string name) Load(name); };
        alias.Text=requested ?? aliases.FirstOrDefault() ?? "";
        Load(alias.Text);
        SearchConnection Read()
        {
            var profile = new SearchConnection(alias.Text.Trim(),url.Text.Trim())
            {
                Authentication=(string)auth.SelectedItem,Username=username.Text,CaFile=ca.Text.Trim(),CertificateFingerprint=pin.Text.Trim(),
                AllowHttp=http.IsChecked==true,AllowSeeding=allow.IsChecked==true,
                WritablePatterns=patterns.Text.Split(',',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries).ToList()
            };
            SearchClient.Validate(profile,ProtectedHosts());
            return profile;
        }
        var buttons = new WrapPanel();
        void ButtonFor(string label,Func<Task> action)
        {
            var button = new Button { Content=label };
            button.Click += async (_,_) =>
            {
                layout.IsEnabled=false;
                try { await action(); }
                catch (Exception ex) { status.Text=ex.Message; }
                finally { layout.IsEnabled=true; }
            };
            buttons.Children.Add(button);
        }
        ButtonFor("Test connection",async () =>
        {
            var p = Read();
            using var client = new SearchClient(p,password.Password,ProtectedHosts());
            try
            {
                var cluster = await client.TestAsync(default);
                status.Text=$"{cluster.Name} · version {cluster.Version}";
            }
            catch (SearchCertificateException ex)
            {
                if (MessageBox.Show(dialog,p.Url+"\n"+ex.Message+"\nAccept this server's certificate?", "Certificate review",
                    MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No)==MessageBoxResult.Yes)
                {
                    ca.Clear(); pin.Text=ex.Fingerprint;
                    status.Text="Pin selected. Test the connection again before saving.";
                }
                else status.Text=ex.Message;
            }
        });
        ButtonFor("Export template",async () =>
        {
            var p = Read();
            var file = new SaveFileDialog { Filter="JSON template|*.json",FileName="search-template.json" };
            if (file.ShowDialog(dialog)==true)
                await File.WriteAllTextAsync(file.FileName,PackageJson.Write(p with { AllowSeeding=false, AllowHttp=false,Username="",CaFile="",CertificateFingerprint="" }));
        });
        ButtonFor("Save connection",async () =>
        {
            var p = Read();
            var updated = new Dictionary<string,LocalSearch>(SearchProfiles) { [p.Alias]=new(p,password.Password,remember.IsChecked==true) };
            await SearchStore.SaveAsync(updated.Where(x=>x.Value.Remember).ToDictionary());
            searchProfiles=updated;
            dialog.DialogResult=true;
        });
        buttons.Children.Add(new Button { Content="Cancel",IsCancel=true });
        var footer = new StackPanel();
        footer.Children.Add(status); footer.Children.Add(buttons);
        DockPanel.SetDock(footer,Dock.Bottom); layout.Children.Add(footer);
        layout.Children.Add(new ScrollViewer { Content=panel,VerticalScrollBarVisibility=ScrollBarVisibility.Auto });
        dialog.ShowDialog();
        return Task.CompletedTask;
    }

    private async Task FindSeededAsync(SeedDefinition seed)
    {
        var target = SearchTarget(seed.ConnectionRef);
        var definitions = package.Seeds!.Where(s=>s.Kind=="openSearch" && s.ConnectionRef==seed.ConnectionRef)
            .DistinctBy(s=>(s.Tag,s.TagField ?? "seed",s.Routing)).ToList();
        var hits = new List<SeededHit>();
        foreach (var definition in definitions) hits.AddRange(await target.FindAsync(definition,default));
        var panel = new DockPanel { Margin=new(18) };
        var dialog = DataWindow($"Find seeded documents · {seed.ConnectionRef}",panel);
        var grid = new DataGrid { ItemsSource=hits,IsReadOnly=true,SelectionMode=DataGridSelectionMode.Extended };
        var delete = new Button { Content="Delete selected documents",HorizontalAlignment=HorizontalAlignment.Right };
        delete.Click += (_,_) => { if (grid.SelectedItems.Count>0) dialog.DialogResult=true; };
        DockPanel.SetDock(delete,Dock.Bottom); panel.Children.Add(delete);
        var note = new TextBlock { Text="Up to 500 matches per tag. Deleting documents cannot undo consumer side effects.",Margin=new(0,0,0,12) };
        DockPanel.SetDock(note,Dock.Top); panel.Children.Add(note); panel.Children.Add(grid);
        if (dialog.ShowDialog()!=true) return;
        var selected = grid.SelectedItems.Cast<SeededHit>().ToArray();
        if (MessageBox.Show(PreparationOwner(),string.Join("\n",selected.Select(h=>h.Index+" / "+h.Id))+"\nDelete these documents?",
            "Confirm exact IDs",MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No)!=MessageBoxResult.Yes) return;
        foreach (var hit in selected) await target.DeleteSelectedAsync(
            definitions.First(s=>s.Tag==hit.Tag && (s.TagField ?? "seed")==hit.Field),hit,default);
        Message=$"Removed {selected.Length} selected documents.";
    }
}
