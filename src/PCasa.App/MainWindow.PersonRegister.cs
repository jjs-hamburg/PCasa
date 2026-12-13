using System.Windows;
using System.Windows.Controls;
using PCasa.App.Data;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private string? _registryExactTagQuery;

    private async void PersonRegister_Click(object sender,RoutedEventArgs e)=>await OpenPeopleWorkspaceAsync();

    private async Task RenameRegisteredPersonAsync(long id)
    {
        try
        {
            var details=await _galleryCatalogReader.ReadAsync(token=>new PersonRegister(_database).Read(id,token));
            if(details is null||_shutdownStarted)return;
            var names=new PersonRegisterNamesWindow(details){Owner=this};
            if(names.ShowDialog()!=true)return;
            var tag=names.TagName;var given=names.GivenName;var family=names.FamilyName;
            bool selected=CurrentPersonViewId==id;
            await RunPersonGroupMutationAsync((ops,token)=>ops.RenamePerson(id,tag,given,family,token));
            await SyncCardDavAfterEditAsync(id,refreshView:false);
            if(_peopleRegister is not null)
            {
                if(selected&&CurrentPersonViewId==id)await _peopleRegister.SelectRegisteredPersonAsync(id);
                else await _peopleRegister.RefreshAsync();
            }
            _=RefreshPersonViewAsync();
        }
        catch(OperationCanceledException){}
        catch(Exception ex){if(!_shutdownStarted)PcasaDialog.Show(this,ex.Message,"PCasa",MessageBoxButton.OK,MessageBoxImage.Error);}
    }

    private async Task WritePersonExternalLinkAsync(long id,PersonRegister.Link link,bool remove,bool requireUnlinked=false)
    {
        var completion=await _scheduler.AdmitSessionWriteAsync("person:link:"+Guid.NewGuid().ToString("N"),
            token=>
            {
                var register=new PersonRegister(_database);
                if(remove)register.RemoveLink(id,link,token);
                else register.SetLink(id,link,token,requireUnlinked);
                var actual=register.Read(id,token,includeTagCount:false);
                if(actual is null||actual.Links.Contains(link)==remove)
                    throw new InvalidOperationException("Person link was not committed.");
                return Task.CompletedTask;
            });
        await completion;
        if(!_shutdownStarted){_personViewLoad?.Cancel();_=RefreshPersonViewAsync();}
    }

    private async Task OpenPersonDetailsAsync(long id)
    {
        if(_shutdownStarted)return;
        try
        {
            while(!_shutdownStarted)
            {
                var details=await _galleryCatalogReader.ReadAsync(token=>new PersonRegister(_database).Read(id,token));
                if(details is null||_shutdownStarted)return;
                CardDavSettings? cardDav=null;
                try{cardDav=CardDavSettings.Load();}
                catch(Exception ex){PCasaDiagnostics.Write("CardDAV.Settings",new InvalidOperationException(ex.GetType().Name));}
                GedcomSettings? gedcom=null;
                try{gedcom=GedcomSettings.Load();}
                catch(Exception ex){PCasaDiagnostics.Write("GEDCOM.Settings",new InvalidOperationException(ex.GetType().Name));}
                var visibleLinks=details.Links.Where(l=>l.Provider=="carddav"?cardDav?.SourceKey==l.SourceKey:
                    l.Provider=="gedcom"&&gedcom?.SourceKey==l.SourceKey).ToArray();
                var window=new PersonRegisterDetailsWindow(details with {Links=visibleLinks},cardDav is not null,gedcom is not null){Owner=this};
                if(window.ShowDialog()!=true)return;
                if(window.ShowImages)
                {
                    await ShowRegisteredPersonPhotosAsync(details.Tag);
                    return;
                }
                if(window.OpenCardDav&&cardDav is not null)
                {
                    var state=await Task.Run(()=>new PersonContactStore(_database).Read(id));
                    var contactWindow=new CardDavPersonWindow(details,cardDav,(link,remove)=>WritePersonExternalLinkAsync(id,link,remove))
                    {Owner=this,BirthDate=ContactProfile.Scalar(state.Values,"BDAY"),
                        SynchronizeAfterChange=()=>SyncCardDavAfterEditAsync(id)};
                    contactWindow.ShowDialog();
                    await SyncCardDavAfterEditAsync(id);
                    await RefreshPersonViewAsync();
                    continue;
                }
                if(window.OpenGedcom&&gedcom is not null)
                {
                    var genealogy=new GedcomPersonWindow(details,gedcom,(link,remove)=>WritePersonExternalLinkAsync(id,link,remove)){Owner=this};
                    genealogy.ShowDialog();
                    _=RefreshPersonViewAsync();
                    return;
                }
                var names=new PersonRegisterNamesWindow(details){Owner=this};
                if(names.ShowDialog()!=true)continue;
                var given=names.GivenName;var family=names.FamilyName;var tag=names.TagName;
                await RunPersonGroupMutationAsync((ops,token)=>
                {
                    token.ThrowIfCancellationRequested();
                    ops.RenamePerson(id,tag,given,family,token);
                });
                await SyncCardDavAfterEditAsync(id);
            }
        }
        catch(OperationCanceledException){}
        catch(Exception ex)
        {
            PCasaDiagnostics.Write("Face.PersonRegister",ex);
            if(!_shutdownStarted&&!Dispatcher.HasShutdownStarted)
                PcasaDialog.Show(this,ex.Message,"PCasa",MessageBoxButton.OK,MessageBoxImage.Error);
        }
    }

    private async Task ShowRegisteredPersonPhotosAsync(string tag)
    {
        // Use the ordinary gallery and the existing search scope; no new
        // image viewer. A register link searches one complete keyword.
        SearchTagsMode.IsChecked=true;
        SearchAllScope.IsChecked=true;
        InvertFilterToggle.IsChecked=false;
        GalleryViewFilterToggle.IsChecked=false;
        _registryExactTagQuery=tag;
        TagSearchBox.Text=tag;
        await ChangeGalleryAttributeFilterAsync("None",false,force:true);
        await ApplyTagFilterAsync(scrollToTop:true);
    }
}

internal sealed class PersonRegisterDetailsWindow : Window
{
    public bool ShowImages {get;private set;}
    public bool OpenCardDav {get;private set;}
    public bool OpenGedcom {get;private set;}
    public PersonRegisterDetailsWindow(PersonRegister.Details person,bool cardDavAvailable=false,bool gedcomAvailable=false)
    {
        Title=UiLanguage.T("Personenregister");
        Width=460;SizeToContent=SizeToContent.Height;
        ResizeMode=ResizeMode.NoResize;ShowInTaskbar=false;
        WindowStartupLocation=WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty,"PcasaPanelBrush");
        SetResourceReference(ForegroundProperty,"PcasaTextBrush");
        var root=new StackPanel{Margin=new Thickness(14)};
        Content=root;
        root.Children.Add(new TextBlock{Text=person.Tag,FontSize=20,FontWeight=FontWeights.SemiBold,
            TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,0,0,12)});
        void Row(string caption,string value)
        {
            var grid=new Grid{Margin=new Thickness(0,3,0,3)};
            grid.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
            grid.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
            grid.Children.Add(new TextBlock{Text=UiLanguage.T(caption),TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,0,6,0)});
            var text=new TextBlock{Text=value,TextWrapping=TextWrapping.Wrap};
            Grid.SetColumn(text,1);grid.Children.Add(text);
            root.Children.Add(grid);
        }
        Row("Vorname",person.GivenName??"–");
        Row("Nachname",person.FamilyName??"–");
        Row("Bilder mit Personentag",person.TaggedImages.ToString("N0"));
        Row("Bilder mit erkanntem Gesicht",person.RecognizedImages.ToString("N0"));
        Row("Bilder mit bestätigter Zuordnung",person.ConfirmedImages.ToString("N0"));
        if(cardDavAvailable||gedcomAvailable)
        {
            root.Children.Add(new Separator{Margin=new Thickness(0,8,0,8)});
            Row("Verknüpfungen",person.Links.Count.ToString("N0"));
            foreach(var provider in person.Links.GroupBy(l=>l.Provider))
                Row(provider.Key=="carddav"?"CardDAV":"GEDCOM",provider.Count().ToString("N0"));
        }
        var actions=new WrapPanel{HorizontalAlignment=HorizontalAlignment.Right,Margin=new Thickness(0,14,0,0)};
        var edit=new Button{Content=UiLanguage.T("Name bearbeiten"),Margin=new Thickness(3),Padding=new Thickness(8,4,8,4)};
        edit.Click+=(_,_)=>DialogResult=true;
        var show=new Button{Content=UiLanguage.T("Bilder anzeigen"),Margin=new Thickness(3),Padding=new Thickness(8,4,8,4),
            IsEnabled=person.TaggedImages>0};
        show.Click+=(_,_)=>{ShowImages=true;DialogResult=true;};
        actions.Children.Add(edit);actions.Children.Add(show);
        if(cardDavAvailable)
        {
            var cardDav=new Button{Content="CardDAV",Margin=new Thickness(3),Padding=new Thickness(8,4,8,4)};
            cardDav.Click+=(_,_)=>{OpenCardDav=true;DialogResult=true;};
            actions.Children.Add(cardDav);
        }
        if(gedcomAvailable)
        {
            var gedcom=new Button{Content="GEDCOM",Margin=new Thickness(3),Padding=new Thickness(8,4,8,4)};
            gedcom.Click+=(_,_)=>{OpenGedcom=true;DialogResult=true;};
            actions.Children.Add(gedcom);
        }
        actions.Children.Add(new Button{Content=UiLanguage.T("Schließen"),IsCancel=true,Margin=new Thickness(3),Padding=new Thickness(8,4,8,4)});
        root.Children.Add(actions);
    }
}

internal sealed class PersonRegisterNamesWindow : Window
{
    private readonly TextBox _tag=new();
    public string TagName=>_tag.Text.Trim();
    private readonly TextBox _given=new();
    private readonly TextBox _family=new();
    public string GivenName=>_given.Text.Trim();
    public string FamilyName=>_family.Text.Trim();

    public PersonRegisterNamesWindow(PersonRegister.Details person)
    {
        Title=UiLanguage.T("Name bearbeiten");
        Width=380;SizeToContent=SizeToContent.Height;
        ResizeMode=ResizeMode.NoResize;ShowInTaskbar=false;
        WindowStartupLocation=WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty,"PcasaPanelBrush");
        SetResourceReference(ForegroundProperty,"PcasaTextBrush");
        var root=new StackPanel{Margin=new Thickness(12)};
        Content=root;
 
        void Field(string caption,TextBox input,string? value)
        {
            root.Children.Add(new TextBlock{Text=UiLanguage.T(caption),Margin=new Thickness(0,0,0,3)});
            input.Text=value??"";input.Margin=new Thickness(0,0,0,8);
            root.Children.Add(input);
        }
        Field("Name",_tag,person.Tag);
        Field("Vorname",_given,person.GivenName);
        Field("Nachname",_family,person.FamilyName);
        bool updating=false;
        void FromFull()
        {
            if(updating)return;updating=true;
            try
            {
                var value=_tag.Text.Trim();var comma=value.IndexOf(',');
                if(comma>=0){_family.Text=value[..comma].Trim();_given.Text=value[(comma+1)..].Trim();return;}
                var words=value.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries);
                var familyWords=Math.Max(1,_family.Text.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries).Length);
                var count=Math.Min(familyWords,Math.Max(0,words.Length-1));
                _given.Text=string.Join(" ",words.Take(words.Length-count));
                _family.Text=string.Join(" ",words.Skip(words.Length-count));
            }
            finally{updating=false;}
        }
        void FromParts()
        {
            if(updating)return;updating=true;
            try{_tag.Text=string.Join(" ",new[]{_given.Text.Trim(),_family.Text.Trim()}.Where(x=>x.Length>0));}
            finally{updating=false;}
        }
        _tag.TextChanged+=(_,_)=>FromFull();
        _given.TextChanged+=(_,_)=>FromParts();_family.TextChanged+=(_,_)=>FromParts();
        var actions=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right};
        actions.Children.Add(new Button{Content=UiLanguage.T("Abbrechen"),IsCancel=true,MinWidth=85,Margin=new Thickness(0,0,6,0)});
        var ok=new Button{Content=UiLanguage.T("OK"),IsDefault=true,MinWidth=65};
        void Validate()
        {
            ok.IsEnabled=TagName.Length>0&&PersonName.Consistent(TagName,GivenName,FamilyName);
        }
        _tag.TextChanged+=(_,_)=>Validate();_given.TextChanged+=(_,_)=>Validate();_family.TextChanged+=(_,_)=>Validate();
        if(string.IsNullOrWhiteSpace(GivenName)&&string.IsNullOrWhiteSpace(FamilyName))FromFull();
        Validate();ok.Click+=(_,_)=>{if(ok.IsEnabled)DialogResult=true;};
        actions.Children.Add(ok);root.Children.Add(actions);
    }
}
