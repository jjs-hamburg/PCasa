using System.Windows;
using System.Windows.Controls;
using PCasa.App.Data;
using PCasa.App.Services;

namespace PCasa.App;

internal sealed class GedcomReverseLinkWindow : Window
{
    private readonly PersonRegister.LinkCandidate[] _all;
    private readonly ListBox _list=new(){DisplayMemberPath="Name"};
    private readonly TextBox _search=new();
    private readonly Button _link=new(){MinWidth=110,IsEnabled=false,IsDefault=true};
    public long? SelectedPersonId{get;private set;}
    public GedcomReverseLinkWindow(GedcomDocument doc,GedcomDocument.Person person,IReadOnlyList<PersonRegister.LinkCandidate> candidates)
    {
        Title=UiLanguage.T("Person verknüpfen")+" – "+person.Display;
        Width=500;Height=570;MinHeight=300;MinWidth=350;ShowInTaskbar=false;WindowStartupLocation=WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty,"PcasaPanelBrush");SetResourceReference(ForegroundProperty,"PcasaTextBrush");
        // Rank name suggestions; never select one without the user's action.
        _all=candidates.Select(c=>(Candidate:c,Score:Score(c,person))).OrderByDescending(x=>x.Score)
            .ThenBy(x=>x.Candidate.Name,StringComparer.CurrentCultureIgnoreCase).Select(x=>x.Candidate).ToArray();
        var root=new DockPanel{Margin=new Thickness(12)};Content=root;
        var top=new StackPanel{Margin=new Thickness(0,0,0,8)};
        DockPanel.SetDock(top,Dock.Top);root.Children.Add(top);
        top.Children.Add(new TextBlock{Text=UiLanguage.T("PCasa-Person auswählen"),FontWeight=FontWeights.SemiBold});
        top.Children.Add(new TextBlock{Text=UiLanguage.T("Person suchen"),Margin=new Thickness(0,6,0,3)});
        top.Children.Add(_search);
        var footer=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right};
        DockPanel.SetDock(footer,Dock.Bottom);root.Children.Add(footer);
        _link.Content=UiLanguage.T("Person verknüpfen");_link.Margin=new Thickness(3);footer.Children.Add(_link);
        footer.Children.Add(new Button{Content=UiLanguage.T("Abbrechen"),IsCancel=true,MinWidth=85,Margin=new Thickness(3)});
        root.Children.Add(_list);
        _search.TextChanged+=(_,_)=>Filter();
        _list.SelectionChanged+=(_,_)=>_link.IsEnabled=_list.SelectedItem is PersonRegister.LinkCandidate;
        _link.Click+=(_,_)=>Accept();_list.MouseDoubleClick+=(_,_)=>Accept();
        Filter();
    }
    private static int Score(PersonRegister.LinkCandidate c,GedcomDocument.Person p)
    {
        var words=c.Name.Split(' ',StringSplitOptions.RemoveEmptyEntries);
        int score=0;
        foreach(var n in p.Names)
        {
            if(string.Equals(c.Name,n.Display,StringComparison.CurrentCultureIgnoreCase))score=Math.Max(score,100);
            if(c.Family.Length>0&&string.Equals(c.Family,n.Family,StringComparison.CurrentCultureIgnoreCase))
                score=Math.Max(score,50+words.Count(w=>n.Display.Contains(w,StringComparison.CurrentCultureIgnoreCase))*5);
            else score=Math.Max(score,words.Count(w=>n.Display.Contains(w,StringComparison.CurrentCultureIgnoreCase))*5);
        }
        return score;
    }
    private void Filter()
    {
        var words=_search.Text.Split(' ',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries);
        _list.ItemsSource=_all.Where(c=>words.All(w=>c.Name.Contains(w,StringComparison.CurrentCultureIgnoreCase))).ToArray();
        _list.SelectedItem=null;
    }
    private void Accept()
    {
        if(_list.SelectedItem is PersonRegister.LinkCandidate c){SelectedPersonId=c.Id;DialogResult=true;}
    }
}
