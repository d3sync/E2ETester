using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using E2ETester.Core;

namespace E2ETester.Desktop;

public sealed partial class MainViewModel
{
    internal async Task RunDataSmokeAsync(bool seeds = false)
    {
        await LoadDatabaseDemoAsync(workspacePath);
        var demo = DatabaseDemoPackage();
        var scenario = demo with
        {
            SchemaVersion = "1.9", Data = [new("item","fixture","Demo item",demo.Queries[0].Id,"choose") { RememberBy = ["id"] }],
            Cases = [new() { Id = "demo", Request = new() { Url = "/items/{{data.item.id}}" } }]
        };
        string? failure = null;
        async Task WindowAsync(string title, Func<Task> command, Action<Window> inspect)
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            var seen = false;
            timer.Tick += (_,_) =>
            {
                var dialog = System.Windows.Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.Title.StartsWith(title));
                if (dialog == null) return;
                timer.Stop();
                seen = true;
                try { inspect(dialog); }
                catch (Exception ex) { failure = ex.Message; dialog.Close(); }
            };
            timer.Start();
            try { await command(); }
            finally { timer.Stop(); }
            if (!seen || failure != null) throw new InvalidOperationException(failure ?? $"Missing {title}");
        }
        if (seeds)
        {
            await WindowAsync("OpenSearch connections",()=>SearchSetupAsync("demo"),window=>window.Close());
            var search = new SeedDefinition("search","openSearch","Sample","demo",null,"test",null)
            {
                Index="demo-events",Documents=[new("test-aabbccddeeff-item",System.Text.Json.JsonSerializer.SerializeToElement(new { seed="test" }))]
            };
            await WindowAsync("Review OpenSearch seed",() =>
            {
                SeedReview(new(search,"demo cluster · demo-events · existing index",DateTimeOffset.UtcNow,"","",
                    new("demo cluster","sample",true,"index"))).ShowDialog();
                return Task.CompletedTask;
            },window=>
            {
                var contents = (Panel)window.Content;
                if (!contents.Children.OfType<TextBox>().Single().Text.Contains("test-aabbccddeeff-item") ||
                    !contents.Children.OfType<TextBlock>().First().Text.Contains("demo cluster"))
                    throw new InvalidOperationException("OpenSearch destination or ID missing.");
                window.Close();
            });
            var profile = Database.Connections.Single(c => c.Alias == "demo-sqlite");
            profile.ReadOnlyCredentialsConfirmed = false;
            profile.AllowSeeding = true;
            LoadPackage(demo with
            {
                SchemaVersion = "1.9", Cases = [new() { Id="read", Seeds=["demo"], Request=new() { Url="/echo" } }],
                Seeds = [new("demo","database","Sample","demo-sqlite",DatabaseProvider.Sqlite,"demo",
                    [new("item","insert") { Table="demo_fixture", GeneratedKey="id",
                        Values=new() { ["name"]=System.Text.Json.JsonSerializer.SerializeToElement("sample"),
                                       ["enabled"]=System.Text.Json.JsonSerializer.SerializeToElement(1) } }])]
            });
            if (ReadinessState != "Blocked") throw new InvalidOperationException(ReadinessDetail);
            foreach (var confirm in new[]{ false,true })
            {
                await WindowAsync("Review database seed", () => WindowAsync("Seeds",SeedsAsync, window =>
                {
                    var buttons = ((Panel)window.Content).Children.OfType<WrapPanel>().Single();
                    buttons.Children.OfType<Button>().First().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }), window =>
                {
                    if (run?.SeedEvents?.Count > 0) throw new InvalidOperationException("Premature write.");
                    window.DialogResult = confirm;
                });
            }
            if (run?.SeedEvents?.Last().State != "applied" || ReadinessState != "Ready") throw new InvalidOperationException(Message + ReadinessDetail);
            await RestoreChangesAsync(false);
            if (run.SeedEvents.Last().State != "cleaned") throw new InvalidOperationException("Cleanup failed.");
            await WindowAsync("Add a database seed",AuthorSeedAsync,window => window.Close());
            return;
        }
        foreach (var expected in new[] { -1, 1 })
        {
            LoadPackage(scenario);
            if (ReadinessState != "Blocked" || ReadinessAction != OpenData) throw new InvalidOperationException(ReadinessDetail);
            await WindowAsync("Choose a row", ResolveSelectedDataAsync, dialog =>
            {
                var grid = ((Panel)dialog.Content).Children.OfType<DataGrid>().Single();
                if (grid.SelectedIndex != expected || run!.Data!.Single().RowIndex != null)
                    throw new InvalidOperationException("The choice must be preselected only after the first run, never confirmed automatically.");
                grid.SelectedIndex = 1;
                dialog.DialogResult = true;
            });
            if (ReadinessState != "Ready" || !DataHint.Contains("r1")) throw new InvalidOperationException(ReadinessDetail);
        }
        await WindowAsync("Run data", OpenDataAsync, dialog => dialog.Close());
        LoadPackage(scenario);
        await WindowAsync("Run data and bindings", AddDataAsync, dialog => dialog.Close());
        await WindowAsync("Saved searches and checks",SavedSearchesAsync,dialog=>
        {
            var footer=((Panel)dialog.Content).Children.OfType<StackPanel>().Single();
            var actions=footer.Children.OfType<WrapPanel>().Single().Children.OfType<Button>().Take(3);
            foreach (var action in actions) action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (package.Searches?.Count!=1 || SelectedCase?.Baseline.SearchChecks?.Count!=1)
                throw new InvalidOperationException("Failed to save a search and check.");
        });
    }
}
