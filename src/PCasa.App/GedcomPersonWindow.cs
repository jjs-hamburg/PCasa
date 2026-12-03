using System.Windows;
using System.Windows.Controls;
using PCasa.App.Data;
using PCasa.App.Services;

namespace PCasa.App;

internal sealed class GedcomPersonWindow : Window
{
    private sealed record Choice(GedcomDocument.Person Person,string Label);
    private readonly PersonRegister.Details _person;
    private readonly GedcomSettings _settings;
    private readonly Func<PersonRegister.Link,bool,Task> _writeLink;
    private PersonRegister.Link? _link;
    private GedcomDocument? _document;
    private Choice[] _all=Array.Empty<Choice>(),_suggestions=Array.Empty<Choice>();
    private readonly ListBox _list=new(){DisplayMemberPath="Label"};
    private readonly TextBox _search=new();
    private readonly CheckBox _suggested=new(){IsChecked=true};
    private readonly TextBlock _linked=new(){TextWrapping=TextWrapping.Wrap};
    private readonly TextBlock _file=new(){TextWrapping=TextWrapping.Wrap};
    private readonly StackPanel _info=new();
    private readonly TextBlock _results=new();
    private readonly Button _linkButton=new(),_unlink=new(),_reload=new();
    private bool _busy,_closed;
    private readonly CancellationTokenSource _lifetime=new();

    public GedcomPersonWindow(PersonRegister.Details person,GedcomSettings settings,
        Func<PersonRegister.Link,bool,Task> writeLink)
    {
        _person=person;_settings=settings;_writeLink=writeLink;
        _link=person.Links.FirstOrDefault(l=>l.Provider=="gedcom"&&l.SourceKey==settings.SourceKey);
        Title="GEDCOM – "+person.Tag;Width=850;Height=570;MinWidth=650;MinHeight=400;
        ShowInTaskbar=false;WindowStartupLocation=WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty,"PcasaPanelBrush");
        SetResourceReference(ForegroundProperty,"PcasaTextBrush");
        var root=new DockPanel{Margin=new Thickness(12)};Content=root;
        var top=new StackPanel{Margin=new Thickness(0,0,0,8)};
        DockPanel.SetDock(top,Dock.Top);root.Children.Add(top);
        _file.Text=GedcomSourceCache.ActiveFile(settings);top.Children.Add(_file);
        top.Children.Add(_linked);
        top.Children.Add(new TextBlock{Text=UiLanguage.T("Person suchen")});
        var searchRow=new DockPanel{Margin=new Thickness(0,8,0,0)};
        _suggested.Content=UiLanguage.T("Namensvorschläge");
        _suggested.Margin=new Thickness(8,0,0,0);
        DockPanel.SetDock(_suggested,Dock.Right);searchRow.Children.Add(_suggested);
        searchRow.Children.Add(_search);top.Children.Add(searchRow);top.Children.Add(_results);
        var actions=new WrapPanel{HorizontalAlignment=HorizontalAlignment.Right,Margin=new Thickness(0,8,0,0)};
        DockPanel.SetDock(actions,Dock.Bottom);root.Children.Add(actions);
        void Add(Button button,string title,Func<Task> run)
        {
            button.Content=UiLanguage.T(title);button.Margin=new Thickness(3);
            button.Padding=new Thickness(8,4,8,4);button.Click+=async (_,_)=>await RunAsync(run);
            actions.Children.Add(button);
        }
        Add(_reload,"Aktualisieren",()=>LoadAsync(true));
        Add(_linkButton,"Person verknüpfen",LinkAsync);
        Add(_unlink,"Verknüpfung entfernen",UnlinkAsync);
        actions.Children.Add(new Button{Content=UiLanguage.T("Schließen"),IsCancel=true,Margin=new Thickness(3)});
        var grid=new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
        grid.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
        grid.Children.Add(_list);
        var scroll=new ScrollViewer{Content=_info,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,
            Margin=new Thickness(12,0,0,0)};
        Grid.SetColumn(scroll,1);grid.Children.Add(scroll);root.Children.Add(grid);
        _search.TextChanged+=(_,_)=>Filter();
        _suggested.Checked+=(_,_)=>Filter();_suggested.Unchecked+=(_,_)=>Filter();
        _list.SelectionChanged+=(_,_)=>{ShowDetails();Sync();};
        Loaded+=async (_,_)=>await RunAsync(()=>LoadAsync(false));
        _list.MouseDoubleClick+=async (_,_)=>{if(_linkButton.IsEnabled)await RunAsync(async()=>{await LinkAsync();if(!_closed)DialogResult=true;});};
        Closed+=async (_,_)=>{_closed=true;await _lifetime.CancelAsync();};
        Sync();
    }

    private GedcomDocument.Person? Linked=>_link is null?null:_document?.Find(_link.ExternalId);

    private void Sync()
    {
        if(_closed)return;
        _linked.Text=UiLanguage.T("Verknüpfte Person")+": "+(_link is null?UiLanguage.T("Nicht verknüpft"):Linked?.Display??UiLanguage.T("Verknüpfte GEDCOM-Person nicht verfügbar."));
        _search.IsEnabled=_suggested.IsEnabled=_list.IsEnabled=!_busy;
        _reload.IsEnabled=!_busy;
        _unlink.IsEnabled=!_busy&&_link is not null;
        _linkButton.IsEnabled=!_busy&&_list.SelectedItem is Choice choice&&
            _document?.Find(choice.Person.ExternalId)==choice.Person&&choice.Person.ExternalId!=_link?.ExternalId;
    }

    private static string Label(GedcomDocument.Person person)
    {
        var dates=string.Join(" · ",new[]{person.Birth.Date.Length>0?"* "+PersonDateFormatting.Gedcom(person.Birth.Date,UiLanguage.Current.Code):"",
            person.Death.Date.Length>0?"† "+PersonDateFormatting.Gedcom(person.Death.Date,UiLanguage.Current.Code):""}.Where(s=>s.Length>0));
        return person.Display+(dates.Length==0?"":" · "+dates);
    }

    private void Filter()
    {
        if(_closed)return;
        var selected=(_list.SelectedItem as Choice)?.Person.ExternalId??_link?.ExternalId;
        var term=_search.Text.Trim();
        var source=_suggested.IsChecked==true?_suggestions:_all;
        var visible=source.Where(c=>term.Length==0||c.Label.Contains(term,StringComparison.CurrentCultureIgnoreCase)||
            c.Person.Names.Any(n=>n.Display.Contains(term,StringComparison.CurrentCultureIgnoreCase)||
                n.Nickname.Contains(term,StringComparison.CurrentCultureIgnoreCase))).ToArray();
        _list.ItemsSource=visible;
        _results.Text=string.Format(UiLanguage.T("Suchergebnisse: {0}"),visible.Length)+" / "+_all.Length;
        // Never preselect an unlinked suggestion.
        _list.SelectedItem=visible.FirstOrDefault(c=>c.Person.ExternalId==selected);
        ShowDetails();Sync();
    }

    private async Task RunAsync(Func<Task> run)
    {
        if(_busy||_closed)return;
        _busy=true;Sync();
        try{await run();}
        catch(OperationCanceledException)when(_lifetime.IsCancellationRequested){}
        catch(Exception ex)
        {
            PCasaDiagnostics.Write("GEDCOM.Person",new InvalidOperationException(ex.GetType().Name));
            if(!_closed)PcasaDialog.Show(this,UiLanguage.T("GEDCOM-Vorgang fehlgeschlagen."),
                "GEDCOM",MessageBoxButton.OK,MessageBoxImage.Error);
        }
        finally{_busy=false;Sync();}
    }

    private async Task LoadAsync(bool refresh)
    {
        var token=_lifetime.Token;
        var doc=await GedcomSourceCache.ReadAsync(_settings,refresh,token);
        var loaded=await Task.Run(()=>
        {
            var all=doc.People.Where(p=>doc.Find(p.ExternalId)==p).OrderBy(p=>p.Display,StringComparer.CurrentCultureIgnoreCase)
                .Select(p=>new Choice(p,Label(p))).ToArray();
            var suggestions=doc.Suggest(_person.Tag,_person.GivenName,_person.FamilyName,token)
                .Select(m=>new Choice(m.Person,Label(m.Person))).ToArray();
            return (doc,all,suggestions);
        },token);
        if(_closed)return;
        _document=loaded.doc;_all=loaded.all;_suggestions=loaded.suggestions;
        _file.Text=GedcomSourceCache.ActiveFile(_settings);
        if(_suggestions.Length==0||(_link is not null&&!_suggestions.Any(c=>c.Person.ExternalId==_link.ExternalId)))
            _suggested.IsChecked=false;
        Filter();
    }

    private async Task LinkAsync()
    {
        if(_list.SelectedItem is not Choice choice||_document?.Find(choice.Person.ExternalId)!=choice.Person)return;
        var link=new PersonRegister.Link("gedcom",_settings.SourceKey,choice.Person.ExternalId);
        await _writeLink(link,false);_link=link;Sync();
    }

    private async Task UnlinkAsync()
    {
        if(_link is not { } link)return;
        await _writeLink(link,true);_link=null;Sync();
    }

    private void ShowDetails()
    {
        _info.Children.Clear();
        var person=(_list.SelectedItem as Choice)?.Person??Linked;
        if(person is null||_document is null)return;
        void Text(string value,bool bold=false)
        {
            _info.Children.Add(new TextBlock{Text=value,TextWrapping=TextWrapping.Wrap,
                FontWeight=bold?FontWeights.SemiBold:FontWeights.Normal,Margin=new Thickness(0,0,0,4)});
        }
        Text(person.Display,true);
        foreach(var name in person.Names.Skip(1))Text(name.Display);
        foreach(var nick in person.Names.Select(n=>n.Nickname).Where(n=>n.Length>0).Distinct())
            Text(UiLanguage.T("Rufname")+" · "+nick);
        if(person.Birth.Date.Length>0||person.Birth.Place.Length>0)
            Text(UiLanguage.T("Geburt")+" · "+PersonDateFormatting.Gedcom(person.Birth.Date,UiLanguage.Current.Code)+" · "+person.Birth.Place);
        if(person.Death.Date.Length>0||person.Death.Place.Length>0)
            Text(UiLanguage.T("Tod")+" · "+PersonDateFormatting.Gedcom(person.Death.Date,UiLanguage.Current.Code)+" · "+person.Death.Place);
        var relations=_document.Relations(person);
        foreach(var group in relations.GroupBy(r=>r.Role))
        {
            Text(UiLanguage.T(group.Key switch {"parent"=>"Eltern","sibling"=>"Geschwister",
                "partner"=>"Partner","child"=>"Kinder",_=>group.Key}),true);
            foreach(var relation in group)
            {
                Text(Label(relation.Person)+(relation.Role is "parent" or "child"?" · "+UiLanguage.T(PersonDateFormatting.ParentageLabel(relation.Kind)):""));
                if(relation.Marriage is { } marriage&&(marriage.Date.Length>0||marriage.Place.Length>0))
                    Text(UiLanguage.T("Heirat")+" · "+PersonDateFormatting.Gedcom(marriage.Date,UiLanguage.Current.Code)+" · "+marriage.Place);
            }
        }
    }
}
