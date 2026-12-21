using System.Windows;
using System.Windows.Controls;
using PCasa.App.Data;
using PCasa.App.Services;

namespace PCasa.App;

internal sealed class CardDavPersonWindow : Window
{
    private sealed record Choice(CardDavSourceCache.Entry Entry)
    {
        public CardDavClient.Contact Contact=>Entry.Contact;
        public CardDavVCard Card=>Entry.Card;
        public string Identity=>Entry.Identity;
        public string Label=>Entry.Label;
    }
    private readonly PersonRegister.Details _person;
    private readonly CardDavSettings _settings;
    private readonly Func<PersonRegister.Link,bool,Task> _writeLink;
    public Func<Task>? SynchronizeAfterChange {get;init;}
    private PersonRegister.Link? _link;
    public string BirthDate {get;init;}="";
    private readonly List<Choice> _contacts=new();
    private readonly TextBox _search=new();
    private readonly ListBox _list=new(){DisplayMemberPath="Label",MinHeight=190};
    private readonly TextBlock _linked=new(){TextWrapping=TextWrapping.Wrap};
    private readonly TextBlock _status=new(){TextWrapping=TextWrapping.Wrap};
    private readonly TextBlock _results=new();
    private CardDavSourceCache.Snapshot? _snapshot;
    private readonly Button _linkButton=new(),_unlink=new(),_edit=new(),_create=new(),_reload=new();
    private readonly CancellationTokenSource _lifetime=new();
    private bool _busy,_closed;

    public CardDavPersonWindow(PersonRegister.Details person,CardDavSettings settings,
        Func<PersonRegister.Link,bool,Task> writeLink)
    {
        _person=person;_settings=settings;_writeLink=writeLink;
        _link=person.Links.FirstOrDefault(l=>l.Provider=="carddav"&&l.SourceKey==settings.SourceKey);
        Title="CardDAV – "+person.Tag;
        Width=600;Height=520;MinWidth=480;MinHeight=380;ShowInTaskbar=false;
        WindowStartupLocation=WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty,"PcasaPanelBrush");
        SetResourceReference(ForegroundProperty,"PcasaTextBrush");
        var root=new DockPanel{Margin=new Thickness(12)};Content=root;
        var top=new StackPanel{Margin=new Thickness(0,0,0,8)};
        DockPanel.SetDock(top,Dock.Top);root.Children.Add(top);
        top.Children.Add(new TextBlock{Text=UiLanguage.T("Adressbuch")+": "+settings.AddressBookName,FontWeight=FontWeights.SemiBold});
        top.Children.Add(_linked);
        top.Children.Add(new TextBlock{Text=UiLanguage.T("Kontakt suchen"),Margin=new Thickness(0,8,0,3)});
        top.Children.Add(_search);top.Children.Add(_status);top.Children.Add(_results);
        var actions=new WrapPanel{HorizontalAlignment=HorizontalAlignment.Right,Margin=new Thickness(0,8,0,0)};
        DockPanel.SetDock(actions,Dock.Bottom);root.Children.Add(actions);
        void Add(Button button,string text,Func<Task> run)
        {
            button.Content=UiLanguage.T(text);button.Margin=new Thickness(3);
            button.Padding=new Thickness(6,4,6,4);button.Click+=async (_,_)=>await RunAsync(run);
            actions.Children.Add(button);
        }
        Add(_reload,"Aktualisieren",()=>LoadAsync(true));
        Add(_linkButton,"Kontakt verknüpfen",LinkAsync);
        Add(_unlink,"Verknüpfung entfernen",UnlinkAsync);
        Add(_edit,"Kontakt bearbeiten",EditAsync);
        Add(_create,"Kontakt anlegen",CreateAsync);
        actions.Children.Add(new Button{Content=UiLanguage.T("Schließen"),IsCancel=true,Margin=new Thickness(3)});
        root.Children.Add(_list);
        _search.TextChanged+=(_,_)=>Filter();
        _list.SelectionChanged+=(_,_)=>Sync();
        Loaded+=async (_,_)=>await RunAsync(()=>LoadAsync(false));
        _list.MouseDoubleClick+=async (_,e)=>
        {
            if(e.OriginalSource is not DependencyObject source||
               ItemsControl.ContainerFromElement(_list,source) is not ListBoxItem {Content:Choice choice})return;
            e.Handled=true;
            await RunAsync(()=>LinkChoiceAsync(choice,closeAfterLink:true));
        };
        Closed+=async (_,_)=>{_closed=true;await _lifetime.CancelAsync();};
        Sync();
    }

    private Choice? LinkedChoice=>_link is null?null:
        _contacts.SingleOrDefault(c=>string.Equals(c.Identity,_link.ExternalId,StringComparison.Ordinal));

    private void Sync()
    {
        if(_closed)return;
        _linked.Text=UiLanguage.T("Verknüpfter Kontakt")+": "+(_link is null?UiLanguage.T("Nicht verknüpft"):LinkedChoice?.Label??UiLanguage.T("Verknüpfter Kontakt nicht verfügbar."));
        _search.IsEnabled=_list.IsEnabled=!_busy;
        _reload.IsEnabled=!_busy;
        _linkButton.IsEnabled=!_busy&&_list.SelectedItem is Choice c&&c.Identity!=_link?.ExternalId;
        _unlink.IsEnabled=!_busy&&_link is not null;
        _edit.IsEnabled=!_busy&&LinkedChoice is not null;
        _create.IsEnabled=!_busy&&_link is null;
    }

    private void Filter()
    {
        if(_closed)return;
        var uid=(_list.SelectedItem as Choice)?.Identity??_link?.ExternalId;
        var term=_search.Text.Trim();
        _list.ItemsSource=_contacts.Where(c=>CardDavSourceCache.Matches(c.Entry,term)).ToArray();
        _results.Text=string.Format(UiLanguage.T("Suchergebnisse: {0}"),_list.Items.Count);
        _list.SelectedItem=(_list.ItemsSource as Choice[])?.FirstOrDefault(c=>c.Identity==uid);
        Sync();
    }

    private async Task RunAsync(Func<Task> run)
    {
        if(_busy||_closed)return;
        _busy=true;Sync();
        try{await run();}
        catch(OperationCanceledException)when(_closed||_lifetime.IsCancellationRequested){}
        catch(CardDavClient.ConflictException)
        {
            if(!_closed)_status.Text=UiLanguage.T("Der Kontakt wurde auf dem Server geändert. Bitte erneut laden.");
        }
        catch(Exception ex)
        {
            // Never log vCard data, request URIs, or credentials.
            PCasaDiagnostics.Write("CardDAV.Person",new InvalidOperationException(ex.GetType().Name));
            if(!_closed)_status.Text=UiLanguage.T("CardDAV-Vorgang fehlgeschlagen.")+" "+CardDavSourceCache.ErrorText(ex);
        }
        finally{_busy=false;Sync();}
    }

    private async Task LoadAsync(bool refresh=false)
    {
        if(_closed)return;
        _status.Text=UiLanguage.T("Kontakte werden geladen …");
        var token=_lifetime.Token;
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(CardDavClient.ContactReadTimeout);
        var readToken=deadline.Token;
        _snapshot=await Task.Run(()=>CardDavSourceCache.ReadAsync(_settings,refresh,readToken),readToken).WaitAsync(readToken);
        if(_closed)return;
        _contacts.Clear();_contacts.AddRange(_snapshot.Entries.Select(e=>new Choice(e)));
        _status.Text=string.Format(UiLanguage.T("Kontakte geladen: {0}; nicht lesbar oder mehrdeutig: {1}."),_snapshot.Entries.Length,_snapshot.Skipped);
        if(_link is null&&_search.Text.Length==0&&!refresh)_search.Text=_person.Tag;
        Filter();
    }

    private Task LinkAsync()=>_list.SelectedItem is Choice choice
        ?LinkChoiceAsync(choice,closeAfterLink:false):Task.CompletedTask;

    private async Task LinkChoiceAsync(Choice choice,bool closeAfterLink)
    {
        if(_link?.ExternalId!=choice.Identity)
        {
            var link=new PersonRegister.Link("carddav",_settings.SourceKey,choice.Identity);
            await _writeLink(link,false);
            _link=link;
        }
        // OpenPersonSourceAsync already synchronizes after ShowDialog
        // returns. Do not hold the modal open for remote synchronization.
        if(closeAfterLink)
        {
            if(!_closed)DialogResult=true;
            return;
        }
        Sync();
        if(SynchronizeAfterChange is not null)await SynchronizeAfterChange();
    }

    private async Task UnlinkAsync()
    {
        if(_link is not { } link)return;
        await _writeLink(link,true);
        _link=null;Sync();
    }

    private async Task EditAsync()
    {
        if(LinkedChoice is not { } choice)return;
        using var client=_settings.Connect();
        var current=await client.GetAsync(choice.Contact.Uri,_lifetime.Token);
        if(_closed)return;
        var card=CardDavVCard.Parse(current.VCard);
        if(CardDavSourceCache.Identity(current,card)!=_link?.ExternalId)throw new InvalidOperationException("Contact identity changed.");
        var editor=new CardDavContactEditor(card,_person){Owner=this};
        if(editor.ShowDialog()!=true)return;
        var edited=editor.Result!;
        if(edited==card.Edit(new Dictionary<int,string>()))return;
        // A user-authorized conditional PUT is not cancelled on dialog close.
        try{await client.UpdateAsync(current,edited,CancellationToken.None);}
        finally{CardDavSourceCache.Invalidate();}
        if(SynchronizeAfterChange is not null)await SynchronizeAfterChange();
        if(!_closed)await LoadAsync(true);
    }

    private async Task CreateAsync()
    {
        var editor=new CardDavContactEditor(null,_person){Owner=this};
        if(editor.ShowDialog()!=true)return;
        using var client=_settings.Connect();
        CardDavClient.Contact result;
        var payload=editor.Result!;
        if(ContactProfile.IsFullCalendarDate(BirthDate))
        {
            var fields=new Dictionary<string,ContactValue[]>();
            ContactProfile.SetScalar(fields,"BDAY",BirthDate);
            payload=CardDavVCard.Parse(payload).ApplyContactFields(fields);
        }
        try{result=await client.CreateAsync(_settings.BookUri,payload,CancellationToken.None);}
        finally{CardDavSourceCache.Invalidate();}
        var card=CardDavVCard.Parse(result.VCard);
        if(string.IsNullOrWhiteSpace(card.Uid))throw new InvalidOperationException("Created contact has no UID.");
        var link=new PersonRegister.Link("carddav",_settings.SourceKey,card.Uid);
        await _writeLink(link,false);
        _link=link;
        if(SynchronizeAfterChange is not null)await SynchronizeAfterChange();
        if(!_closed){_search.Clear();await LoadAsync(true);}
    }
}

internal sealed class CardDavContactEditor : Window
{
    private readonly Dictionary<int,TextBox> _fields=new();
    private readonly TextBox _given=new(),_family=new(),_display=new(),_email=new(),_phone=new();
    public string? Result{get;private set;}
    public CardDavContactEditor(CardDavVCard? card,PersonRegister.Details person)
    {
        Title=card is null?UiLanguage.T("Kontakt anlegen"):UiLanguage.T("Kontakt bearbeiten");
        Width=530;Height=600;MinHeight=350;ShowInTaskbar=false;
        WindowStartupLocation=WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty,"PcasaPanelBrush");
        SetResourceReference(ForegroundProperty,"PcasaTextBrush");
        var root=new DockPanel{Margin=new Thickness(12)};Content=root;
        var actions=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right};
        DockPanel.SetDock(actions,Dock.Bottom);root.Children.Add(actions);
        actions.Children.Add(new Button{Content=UiLanguage.T("Abbrechen"),IsCancel=true,MinWidth=85,Margin=new Thickness(3)});
        var save=new Button{Content=UiLanguage.T("Speichern"),IsDefault=true,MinWidth=85,Margin=new Thickness(3)};
        actions.Children.Add(save);
        var form=new StackPanel();
        root.Children.Add(new ScrollViewer{Content=form,VerticalScrollBarVisibility=ScrollBarVisibility.Auto});
        void Field(string label,TextBox input,string value,bool readOnly=false)
        {
            form.Children.Add(new TextBlock{Text=label,TextWrapping=TextWrapping.Wrap});
            input.Text=value;input.IsReadOnly=readOnly;input.Margin=new Thickness(0,3,0,8);
            form.Children.Add(input);
        }
        if(card is null)
        {
            Field(UiLanguage.T("Name"),_display,person.Tag);
            Field(UiLanguage.T("Vorname"),_given,person.GivenName??"");
            Field(UiLanguage.T("Nachname"),_family,person.FamilyName??"");
        }
        else
        {
            if(card.NameParts is { } parts)
            {
                Field(UiLanguage.T("Vorname"),_given,parts.Given);
                Field(UiLanguage.T("Nachname"),_family,parts.Family);
            }
            foreach(var field in card.Fields)
            {
                if(field.Name=="N"&&card.NameParts is not null)continue;
                var box=new TextBox();
                var display=field.Editable?field.Value:field.Name=="BDAY"?PersonDateFormatting.CardDav(field.Value,UiLanguage.Current.Code):card.DisplayValue(field,UiLanguage.Current.Code);
                Field(field.Label,box,display,!field.Editable);
                if(!field.Editable){box.TextWrapping=TextWrapping.Wrap;box.AcceptsReturn=true;}
                if(field.Editable)_fields.Add(field.Index,box);
            }
        }
        Field(UiLanguage.T(card is null?"E-Mail":"Weitere E-Mail"),_email,"");
        Field(UiLanguage.T(card is null?"Telefon":"Weitere Telefonnummer"),_phone,"");
        save.Click+=(_,_)=>{
            try
            {
                Result=card is null?CardDavVCard.Create(_display.Text.Trim(),_given.Text.Trim(),_family.Text.Trim(),_email.Text.Trim(),_phone.Text.Trim()):
                    card.Edit(_fields.ToDictionary(p=>p.Key,p=>p.Value.Text),
                        card.NameParts is null?null:_given.Text,card.NameParts is null?null:_family.Text,
                        _email.Text.Trim(),_phone.Text.Trim());
                DialogResult=true;
            }
            catch(ArgumentException)
            {
                PcasaDialog.Show(this,UiLanguage.T("Ungültiger Name."),"CardDAV",MessageBoxButton.OK,MessageBoxImage.Warning);
            }
        };
    }
}
