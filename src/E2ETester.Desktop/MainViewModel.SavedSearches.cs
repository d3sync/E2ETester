using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using E2ETester.Application;
using E2ETester.Core;

namespace E2ETester.Desktop;

public sealed partial class MainViewModel
{
    public AsyncCommand EditSearches { get; private set; } = null!;

    private Task SavedSearchesAsync()
    {
        if (SelectedCase is not {} editor) return Task.CompletedTask;
        var layout=new DockPanel { Margin=new(18) };
        var dialog=DataWindow("Saved searches and checks",layout,700);
        var editable=CanAuthor;
        var note=new TextBlock { Text=editable
            ? "Edit the package searches and this case’s checks as JSON arrays. Configure local aliases in Tools → OpenSearch connections."
            : "The run has started. Start a new run to edit searches and checks.", TextWrapping=TextWrapping.Wrap,Margin=new(0,0,0,12) };
        DockPanel.SetDock(note,Dock.Top);
        layout.Children.Add(note);
        var grid=new Grid();
        TextBox Section(string label,string text)
        {
            var index=grid.RowDefinitions.Count;
            grid.RowDefinitions.Add(new() { Height=GridLength.Auto });
            grid.RowDefinitions.Add(new());
            var caption=new TextBlock { Text=label,FontWeight=FontWeights.SemiBold,Margin=new(0,5,0,5) };
            Grid.SetRow(caption,index);
            grid.Children.Add(caption);
            var input=new TextBox { AcceptsReturn=true,IsReadOnly=!editable,Text=text,FontFamily=new("Consolas"),
                HorizontalScrollBarVisibility=ScrollBarVisibility.Auto,VerticalScrollBarVisibility=ScrollBarVisibility.Auto };
            Grid.SetRow(input,index+1);
            grid.Children.Add(input);
            return input;
        }
        var definitions=Section("Package searches",PackageJson.Write(package.Searches ?? []));
        var checks=Section("Checks for "+editor.Title,PackageJson.Write(editor.Baseline.SearchChecks ?? []));
        var footer=new StackPanel();
        var error=new TextBlock { TextWrapping=TextWrapping.Wrap,Margin=new(0,6,0,6) };
        var buttons=new WrapPanel();
        void Add(string label,Action action)
        {
            var button=new Button { Content=label,IsEnabled=editable };
            button.Click+=(_,_)=> { try { action(); error.Text=""; } catch(Exception ex) { error.Text=ex.Message; } };
            buttons.Children.Add(button);
        }
        Add("Add search",()=>
        {
            var searches=PackageJson.Read<List<SearchDefinition>>(definitions.Text);
            searches.Add(new("search-"+(searches.Count+1),"demo-search","demo-events-*",
                JsonSerializer.SerializeToElement(new { query=new { match_all=new {} } })));
            definitions.Text=PackageJson.Write(searches);
            definitions.ScrollToEnd();
        });
        Add("Add check",()=>
        {
            var search=PackageJson.Read<List<SearchDefinition>>(definitions.Text).LastOrDefault()
                ?? throw new InvalidOperationException("Add a search first.");
            var list=PackageJson.Read<List<SearchCheck>>(checks.Text);
            list.Add(new(search.Id,"hitExists"));
            checks.Text=PackageJson.Write(list);
            checks.ScrollToEnd();
        });
        Add("Save searches and checks",()=>
        {
            var next=PackageJson.Clone(CurrentPackage()) with { SchemaVersion="1.9",Searches=PackageJson.Read<List<SearchDefinition>>(definitions.Text) };
            var test=next.Cases.Single(c=>c.Id==editor.Baseline.Id);
            test.SearchChecks=PackageJson.Read<List<SearchCheck>>(checks.Text);
            PackageJson.Import(PackageJson.Write(next));
            package=package with { SchemaVersion="1.9",Searches=next.Searches };
            editor.Baseline.SearchChecks=test.SearchChecks;
            if (test.SearchChecks.Count>0) ShowAdvanced=true;
            RefreshCommands();
            dialog.DialogResult=true;
        });
        buttons.Children.Add(new Button { Content="Close",IsCancel=true });
        footer.Children.Add(error); footer.Children.Add(buttons);
        DockPanel.SetDock(footer,Dock.Bottom); layout.Children.Add(footer);
        layout.Children.Add(grid);
        dialog.ShowDialog();
        return Task.CompletedTask;
    }
}
