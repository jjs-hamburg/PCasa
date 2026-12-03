using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PCasa.App.Data;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private CancellationTokenSource? _personViewLoad;
    private bool _changingPersonTabs;
    private int _preferredPersonTab=1;
    private System.Windows.Threading.DispatcherTimer? _gedcomRefreshTimer;
    private GedcomDocument? _displayedGedcom;
    private bool _checkingGedcom;
    private long? CurrentPersonViewId=>_peopleWorkspace&&PeopleRegisterVisible&&!FaceReviewActive&&
        !EmptyFaceReview&&_peopleRegister?.RegistryTab==0&&_personFilterIds.Count==1
        ?_personFilterIds.First():null;

    private async void PersonViewTab_Changed(object sender,RoutedEventArgs e)
    {
        if(_changingPersonTabs||PersonInformationPanel is null||PersonPhotosTab is null||PersonFamilyTab is null)return;
        _preferredPersonTab=PersonFamilyTab.IsChecked==true?2:PersonOverviewTab.IsChecked==true?0:1;
        await RefreshPersonViewAsync();
    }

    private async Task RefreshPersonViewAsync()
    {
        if(PersonInformationPanel is null||PersonViewTabs is null||_shutdownStarted)return;
        _personViewLoad?.Cancel();_personViewLoad?.Dispose();
        var token=(_personViewLoad=new CancellationTokenSource()).Token;
        _displayedGedcom=null;
        _gedcomRefreshTimer?.Stop();
        var id=CurrentPersonViewId;
        PersonInformationPanel.Visibility=Visibility.Collapsed;
        PersonInformationContent.Content=null;
        if(id is null||_viewerOpen)
        {
            PersonViewTabs.Visibility=Visibility.Collapsed;return;
        }
        try
        {
            var details=await Task.Run(()=>new PersonRegister(_database).Read(id.Value,token,includeTagCount:false),token);
            if(token.IsCancellationRequested||CurrentPersonViewId!=id||_viewerOpen)return;
            if(details is null){PersonViewTabs.Visibility=Visibility.Collapsed;return;}
            CardDavSettings? card=null;GedcomSettings? ged=null;
            try{card=CardDavSettings.Load();}catch(Exception ex){PCasaDiagnostics.Write("CardDAV.Settings",new InvalidOperationException(ex.GetType().Name));}
            try{ged=GedcomSettings.Load();}catch(Exception ex){PCasaDiagnostics.Write("GEDCOM.Settings",new InvalidOperationException(ex.GetType().Name));}
            var gedLink=ged is null?null:details.Links.FirstOrDefault(l=>l.Provider=="gedcom"&&l.SourceKey==ged.SourceKey);
            var cardLink=card is null?null:details.Links.FirstOrDefault(l=>l.Provider=="carddav"&&l.SourceKey==card.SourceKey);
            PersonViewTabs.Visibility=Visibility.Visible;
            PersonFamilyTab.Visibility=gedLink is not null?Visibility.Visible:Visibility.Collapsed;
            _changingPersonTabs=true;
            try
            {
                if(_preferredPersonTab==2&&gedLink is not null)PersonFamilyTab.IsChecked=true;
                else if(_preferredPersonTab==0)PersonOverviewTab.IsChecked=true;
                else PersonPhotosTab.IsChecked=true;
            }
            finally{_changingPersonTabs=false;}
            if(PersonPhotosTab.IsChecked==true)return;
            if(gedLink is not null)StartGedcomRefreshTimer();
            PersonInformationPanel.Visibility=Visibility.Visible;
            var content=new StackPanel{Margin=new Thickness(18),HorizontalAlignment=HorizontalAlignment.Stretch};
            PersonInformationContent.Content=content;
            if(PersonOverviewTab.IsChecked==true)
            {
                var header=new DockPanel{LastChildFill=true,Margin=new Thickness(0,0,0,18)};
                var portrait=new Image{Stretch=Stretch.Uniform};
                var portraitPlaceholder=new TextBlock{Text=UiLanguage.T("Titelbild auswählen"),TextWrapping=TextWrapping.Wrap,
                    VerticalAlignment=VerticalAlignment.Center,TextAlignment=TextAlignment.Center,Margin=new Thickness(8)};
                var portraitFrame=new Grid();portraitFrame.Children.Add(portrait);portraitFrame.Children.Add(portraitPlaceholder);
                var portraitButton=new Button{Width=144,Height=192,Content=portraitFrame,Padding=new Thickness(2),
                    HorizontalContentAlignment=HorizontalAlignment.Stretch,VerticalContentAlignment=VerticalAlignment.Stretch,
                    Cursor=System.Windows.Input.Cursors.Hand,Margin=new Thickness(0,0,20,0)};
                System.Windows.Automation.AutomationProperties.SetName(portraitButton,UiLanguage.T("Titelbild auswählen"));
                portraitButton.Click+=async (_,_)=>await ChoosePersonTitleImageAsync(id.Value,details.Tag);
                DockPanel.SetDock(portraitButton,Dock.Left);header.Children.Add(portraitButton);
                var identity=new StackPanel();header.Children.Add(identity);
                identity.Children.Add(new TextBlock{Text=details.Tag,FontSize=26,FontWeight=FontWeights.SemiBold,TextWrapping=TextWrapping.Wrap});
                var counts=new TextBlock{Margin=new Thickness(0,8,0,0)};identity.Children.Add(counts);
                AddPersonAction(identity,"Name bearbeiten",()=>RenameRegisteredPersonAsync(id.Value));
                content.Children.Add(header);
                var columns=new Grid();columns.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
                columns.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
                var cardPanel=new StackPanel{Margin=new Thickness(0,0,12,0)};var gedPanel=new StackPanel{Margin=new Thickness(12,0,0,0)};
                columns.Children.Add(cardPanel);Grid.SetColumn(gedPanel,1);columns.Children.Add(gedPanel);content.Children.Add(columns);
                PersonSection(cardPanel,"CardDAV");PersonSection(gedPanel,"GEDCOM");
                AddPersonAction(cardPanel,"CardDAV",()=>OpenPersonSourceAsync(id.Value,true));
                AddPersonAction(gedPanel,"GEDCOM",()=>OpenPersonSourceAsync(id.Value,false));
                var cardState=new TextBlock{TextWrapping=TextWrapping.Wrap};cardPanel.Children.Add(cardState);
                var gedState=new TextBlock{TextWrapping=TextWrapping.Wrap};gedPanel.Children.Add(gedState);
                cardState.Text=card is null?UiLanguage.T("Nicht konfiguriert"):cardLink is null?UiLanguage.T("Nicht verknüpft"):UiLanguage.T("Kontakte werden geladen …");
                gedState.Text=ged is null?UiLanguage.T("Nicht konfiguriert"):gedLink is null?UiLanguage.T("Nicht verknüpft"):UiLanguage.T("GEDCOM wird geladen …");
                var local=Task.Run(()=>
                {
                    var register=new PersonRegister(_database);
                    var photoCount=new FacePersonFilter(_database).ImageIds(new[]{id.Value},token,includePersonTags:true,registryDirectory:true).Count;
                    return (photoCount,LoadPersonPortrait(register,id.Value,token));
                },token);
                var cardWork=PopulateCardAsync();var gedWork=PopulateGedAsync();
                var (photoCount,bitmap)=await local;
                if(token.IsCancellationRequested)return;
                counts.Text=string.Format(UiLanguage.T("{0} Fotos"),photoCount);
                portrait.Source=bitmap;
                portraitPlaceholder.Visibility=bitmap is null?Visibility.Visible:Visibility.Collapsed;
                await Task.WhenAll(cardWork,gedWork);
                async Task PopulateCardAsync()
                {
                    if(card is null||cardLink is null)return;
                    try
                    {
                        var snapshot=await CardDavSourceCache.ReadAsync(card,false,token);
                        if(token.IsCancellationRequested)return;
                        var entry=snapshot.Entries.FirstOrDefault(x=>x.Identity==cardLink.ExternalId);
                        cardState.Text=entry is null?UiLanguage.T("Verknüpfter Kontakt nicht verfügbar."):entry.Label;
                        if(entry is null)return;
                        foreach(var field in entry.Card.Fields.Where(f=>f.Name!="N"&&f.Name!="FN"))
                            PersonField(cardPanel,field.Name switch{"EMAIL"=>"E-Mail","TEL"=>"Telefon","ADR"=>"Adresse","ORG"=>"Organisation","BDAY"=>"Geburtstag","NOTE"=>"Notiz",_=>field.Label},field.Name=="BDAY"?PersonDateFormatting.CardDav(field.Value,UiLanguage.Current.Code):entry.Card.DisplayValue(field,UiLanguage.Current.Code));
                    }
                    catch(OperationCanceledException)when(token.IsCancellationRequested){}
                    catch(Exception ex){if(!token.IsCancellationRequested)cardState.Text=CardDavSourceCache.ErrorText(ex);}
                }
                async Task PopulateGedAsync()
                {
                    if(ged is null||gedLink is null)return;
                    try
                    {
                        var doc=await GedcomSourceCache.ReadAsync(ged,false,token);
                        if(token.IsCancellationRequested)return;
                        _displayedGedcom=doc;
                        var p=doc.Find(gedLink.ExternalId);
                        gedState.Text=p is null?UiLanguage.T("Verknüpfte GEDCOM-Person nicht verfügbar."):p.Display;
                        if(p is null)return;
                        foreach(var n in p.Names){PersonField(gedPanel,"Name",n.Display);PersonField(gedPanel,"Rufname",n.Nickname);}
                        PersonField(gedPanel,"Geburt",PersonEvent(p.Birth));PersonField(gedPanel,"Tod",PersonEvent(p.Death));
                        foreach(var r in doc.Relations(p).Where(r=>r.Role=="partner"&&r.Marriage is not null))
                            PersonField(gedPanel,"Heirat",r.Person.Display+" · "+PersonEvent(r.Marriage!));
                    }
                    catch(OperationCanceledException)when(token.IsCancellationRequested){}
                    catch(Exception){if(!token.IsCancellationRequested)gedState.Text=UiLanguage.T("GEDCOM-Datei konnte nicht gelesen werden.");}
                }
            }
            else if(ged is not null&&gedLink is not null)
            {
                PersonSection(content,details.Tag);
                var status=new TextBlock{Text=UiLanguage.T("GEDCOM wird geladen …")};content.Children.Add(status);
                var doc=await GedcomSourceCache.ReadAsync(ged,false,token);
                _displayedGedcom=doc;
                var person=doc.Find(gedLink.ExternalId);
                if(token.IsCancellationRequested)return;
                if(person is null){status.Text=UiLanguage.T("Verknüpfte GEDCOM-Person nicht verfügbar.");return;}
                var families=doc.ImmediateFamilies(person);
                var linked=await Task.Run(()=>new PersonRegister(_database).LinkedPeople(ged.SourceKey,token),token);
                if(token.IsCancellationRequested)return;
                status.Text=families.Count==0?UiLanguage.T("Keine direkten Verwandten gefunden."):"";
                var images=new List<(long Id,Image Image)>();
                FrameworkElement PersonCard(GedcomDocument.Person p)
                {
                    var stack=new StackPanel{Width=148,Margin=new Thickness(6)};
                    if(linked.TryGetValue(p.ExternalId,out var personId))
                    {
                        var image=new Image{Height=90,Stretch=Stretch.Uniform};stack.Children.Add(image);images.Add((personId,image));
                    }
                    stack.Children.Add(new TextBlock{Text=p.Display,FontWeight=FontWeights.SemiBold,TextWrapping=TextWrapping.Wrap,TextAlignment=TextAlignment.Center});
                    var dates=string.Join(" · ",new[]{p.Birth.Date.Length>0?"* "+PersonDateFormatting.Gedcom(p.Birth.Date,UiLanguage.Current.Code):"",p.Death.Date.Length>0?"† "+PersonDateFormatting.Gedcom(p.Death.Date,UiLanguage.Current.Code):""}.Where(s=>s.Length>0));
                    stack.Children.Add(new TextBlock{Text=dates,TextWrapping=TextWrapping.Wrap,TextAlignment=TextAlignment.Center});
                    if(linked.TryGetValue(p.ExternalId,out var target)&&target!=id)
                    {
                        var b=new Button{Content=stack,Margin=new Thickness(3),Padding=new Thickness(3)};
                        b.Click+=async (_,_)=>{if(_peopleRegister is not null)await _peopleRegister.SelectRegisteredPersonAsync(target);};return b;
                    }
                    if(p.ExternalId!=person.ExternalId&&!linked.ContainsKey(p.ExternalId)&&doc.Find(p.ExternalId)==p)
                    {
                        var b=new Button{Content=stack,Margin=new Thickness(3),Padding=new Thickness(3)};
                        b.Click+=async (_,_)=>await LinkGedcomRelativeAsync(ged,doc,p);return b;
                    }
                    var border=new Border{Child=stack,BorderThickness=new Thickness(p.ExternalId==person.ExternalId?2:1),Margin=new Thickness(3)};
                    border.SetResourceReference(Border.BorderBrushProperty,"PcasaDividerBrush");return border;
                }
                content.Children.Add(GedcomFamilyGraph.Create(person,families,PersonCard));
                var portraits=await Task.Run(()=>
                {
                    var register=new PersonRegister(_database);
                    return images.Select(i=>i.Id).Distinct().ToDictionary(p=>p,p=>LoadPersonPortrait(register,p,token));
                },token);
                if(token.IsCancellationRequested)return;
                foreach(var (pid,image) in images)
                {image.Source=portraits.GetValueOrDefault(pid);if(image.Source is null)image.Visibility=Visibility.Collapsed;}
            }
        }
        catch(OperationCanceledException){}
        catch(Exception ex)
        {
            if(!token.IsCancellationRequested)
            {
                PCasaDiagnostics.Write("Person.View",new InvalidOperationException(ex.GetType().Name));
                PersonInformationContent.Content=new TextBlock{Text=UiLanguage.T("Personendaten konnten nicht geladen werden."),Margin=new Thickness(18)};
            }
        }
    }

    private static void PersonSection(StackPanel panel,string title)
        =>panel.Children.Add(new TextBlock{Text=UiLanguage.T(title),FontSize=19,FontWeight=FontWeights.SemiBold,Margin=new Thickness(0,8,0,8)});
    private static void PersonField(StackPanel panel,string label,string value)
    {
        if(string.IsNullOrWhiteSpace(value))return;
        var row=new StackPanel{Margin=new Thickness(0,4,0,4)};
        row.Children.Add(new TextBlock{Text=UiLanguage.T(label),FontWeight=FontWeights.SemiBold});
        row.Children.Add(new TextBlock{Text=value,TextWrapping=TextWrapping.Wrap});panel.Children.Add(row);
    }
    private static string PersonEvent(GedcomDocument.Event e)=>string.Join(" · ",new[]{PersonDateFormatting.Gedcom(e.Date,UiLanguage.Current.Code),e.Place}.Where(x=>!string.IsNullOrWhiteSpace(x)));
    private void AddPersonAction(StackPanel panel,string label,Func<Task> action)
    {
        var b=new Button{Content=UiLanguage.T(label),HorizontalAlignment=HorizontalAlignment.Left,Margin=new Thickness(0,4,0,4),Padding=new Thickness(8,3,8,3)};
        b.Click+=async (_,_)=>{try{await action();}catch(OperationCanceledException){}catch(Exception ex){PCasaDiagnostics.Write("Person.Action",ex);}};
        panel.Children.Add(b);
    }
    private BitmapSource? LoadPersonPortrait(PersonRegister register,long id,CancellationToken token)
    {
        var p=register.ReadPortrait(id,token);
        if(p is null)return null;
        using var reader=new FacePreviewReader(_database);
        return reader.Load(p.ImageId,p.X,p.Y,p.Width,p.Height,token);
    }

    private async Task OpenPersonSourceAsync(long id,bool carddav)
    {
        var details=await Task.Run(()=>new PersonRegister(_database).Read(id,includeTagCount:false));
        if(details is null||CurrentPersonViewId!=id)return;
        Task WriteLink(PersonRegister.Link link,bool remove)=>WritePersonExternalLinkAsync(id,link,remove);
        if(carddav)
        {
            var settings=CardDavSettings.Load();
            if(settings is null){new CardDavOptionsWindow(null){Owner=this}.ShowDialog();settings=CardDavSettings.Load();}
            if(settings is not null)new CardDavPersonWindow(details,settings,WriteLink){Owner=this}.ShowDialog();
        }
        else
        {
            var settings=GedcomSettings.Load();
            if(settings is null){new GedcomOptionsWindow(null){Owner=this}.ShowDialog();settings=GedcomSettings.Load();}
            if(settings is not null)new GedcomPersonWindow(details,settings,WriteLink){Owner=this}.ShowDialog();
        }
        await RefreshPersonViewAsync();
    }
    private void StartGedcomRefreshTimer()
    {
        if(_gedcomRefreshTimer is null)
        {
            _gedcomRefreshTimer=new System.Windows.Threading.DispatcherTimer{Interval=TimeSpan.FromSeconds(10)};
            _gedcomRefreshTimer.Tick+=async (_,_)=>await CheckGedcomRefreshAsync();
            Closed+=(_,_)=>_gedcomRefreshTimer.Stop();
        }
        _gedcomRefreshTimer.Start();
    }
    private async Task CheckGedcomRefreshAsync()
    {
        if(_checkingGedcom||_shutdownStarted||_displayedGedcom is null||CurrentPersonViewId is null||
            PersonInformationPanel.Visibility!=Visibility.Visible)return;
        var previous=_displayedGedcom;var id=CurrentPersonViewId;var token=_personViewLoad?.Token??default;
        _checkingGedcom=true;
        try
        {
            var settings=GedcomSettings.Load();if(settings is null)return;
            var document=await GedcomSourceCache.ReadAsync(settings,false,token);
            if(!token.IsCancellationRequested&&id==CurrentPersonViewId&&ReferenceEquals(previous,_displayedGedcom)&&!ReferenceEquals(previous,document))
                await RefreshPersonViewAsync();
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PCasaDiagnostics.Write("GEDCOM.Refresh",new InvalidOperationException(ex.GetType().Name));}
        finally{_checkingGedcom=false;}
    }

    private async Task LinkGedcomRelativeAsync(GedcomSettings settings,GedcomDocument doc,GedcomDocument.Person person)
    {
        if(doc.Find(person.ExternalId)!=person)return;
        try
        {
            var choices=await Task.Run(()=>new PersonRegister(_database).UnlinkedGedcomPeople(settings.SourceKey));
            var dialog=new GedcomReverseLinkWindow(doc,person,choices){Owner=this};
            if(dialog.ShowDialog()!=true||dialog.SelectedPersonId is not long id)return;
            // Do not link a stale or ambiguous ID from a replaced export.
            var latest=await GedcomSourceCache.ReadAsync(settings,false,CancellationToken.None);
            if(latest.Find(person.ExternalId) is null)throw new InvalidOperationException("GEDCOM person no longer available.");
            await WritePersonExternalLinkAsync(id,new("gedcom",settings.SourceKey,person.ExternalId),false,true);
            await RefreshPersonViewAsync();
        }
        catch(OperationCanceledException){}
        catch(Exception ex)
        {
            PCasaDiagnostics.Write("GEDCOM.ReverseLink",new InvalidOperationException(ex.GetType().Name));
            if(!_shutdownStarted)PcasaDialog.Show(this,UiLanguage.T("GEDCOM-Vorgang fehlgeschlagen."),"GEDCOM",MessageBoxButton.OK,MessageBoxImage.Error);
        }
    }

    private async Task ChoosePersonTitleImageAsync(long personId,string name)
    {
        if(CurrentPersonViewId!=personId)return;
        var picker=new PersonPortraitPickerWindow(_database,personId,name){Owner=this};
        if(picker.ShowDialog()==true&&picker.SelectedImageId is long imageId&&CurrentPersonViewId==personId)
            await SetPersonTitleImageAsync(personId,imageId);
    }

    private async Task ShowPersonTitleActionAsync(ContextMenu menu,MenuItem item,long personId,long imageId)
    {
        try
        {
            bool available=await Task.Run(()=>new PersonRegister(_database).CanSetPortrait(personId,imageId));
            if(menu.IsOpen&&available)item.Visibility=Visibility.Visible;
        }
        catch(Exception ex){PCasaDiagnostics.Write("Person.TitleImage",ex);}
    }
    private async Task SetPersonTitleImageAsync(long personId,long imageId)
    {
        try
        {
            await RunPersonGroupMutationAsync((_,token)=>new PersonRegister(_database).SetPortrait(personId,imageId,token));
            if(CurrentPersonViewId==personId)await RefreshPersonViewAsync();
        }
        catch(Exception ex){PCasaDiagnostics.Write("Person.TitleImage",ex);}
    }
}
