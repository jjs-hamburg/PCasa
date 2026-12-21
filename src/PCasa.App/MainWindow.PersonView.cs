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
    private long? _loadingPersonViewId;
    private int _loadingPersonViewTab=-1;
    private bool _changingPersonTabs;
    private int _preferredPersonTab=1;
    private bool _gedcomToolbar,_switchingGedcomToolbar,_gedcomReflowQueued;
    private ContentControl? _gedcomGraphHost;
    private Func<FrameworkElement>? _rebuildGedcomGraph;
    private System.Windows.Threading.DispatcherTimer? _gedcomRefreshTimer;
    private GedcomDocument? _displayedGedcom;
    private bool _checkingGedcom,_gedcomDetached;
    private readonly GedcomNavigationFocus _gedcomNavigation=new();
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
        if(_contactPanel?.Dirty==true&&_contactPanelId==CurrentPersonViewId&&_preferredPersonTab==0&&!_viewerOpen)return;
        var requestedId=CurrentPersonViewId;
        // An unlinked relative can be the GEDCOM focus without pretending
        // that the previous catalog person is still selected.
        if(_gedcomDetached&&requestedId is null&&_peopleWorkspace&&PeopleRegisterVisible&&
            !FaceReviewActive&&!EmptyFaceReview&&!_viewerOpen&&_preferredPersonTab==2&&
            _personViewLoad is {IsCancellationRequested:false}&&_gedcomGraphHost is not null)return;
        _gedcomDetached=false;
        PersonOverviewTab.IsEnabled=true;PersonPhotosTab.IsEnabled=true;
        _gedcomNavigation.OwnerChanged(requestedId);
        if(!_viewerOpen&&requestedId is not null&&_loadingPersonViewId==requestedId&&_loadingPersonViewTab==_preferredPersonTab&&_personViewLoad is {IsCancellationRequested:false})return;
        _contactPanel=null;_contactPanelId=null;
        _personViewLoad?.Cancel();_personViewLoad?.Dispose();
        var token=(_personViewLoad=new CancellationTokenSource()).Token;
        _displayedGedcom=null;
        _gedcomGraphHost=null;_rebuildGedcomGraph=null;
        SyncGedcomToolbar(false);
        _gedcomRefreshTimer?.Stop();
        var id=requestedId;
        _loadingPersonViewId=id;_loadingPersonViewTab=_preferredPersonTab;
        PersonInformationPanel.Visibility=Visibility.Collapsed;
        PersonInformationContent.Content=null;
        if(id is null||_viewerOpen)
        {
            PersonViewTabs.Visibility=Visibility.Collapsed;
            _loadingPersonViewId=null;return;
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
            PersonInformationScroll.HorizontalScrollBarVisibility=PersonOverviewTab.IsChecked==true?ScrollBarVisibility.Disabled:ScrollBarVisibility.Auto;
            var content=new StackPanel{Margin=new Thickness(18),HorizontalAlignment=HorizontalAlignment.Stretch};
            PersonInformationContent.Content=content;
            if(PersonOverviewTab.IsChecked==true)
            {
                var header=new DockPanel{LastChildFill=true,Margin=new Thickness(0,0,0,18)};
                var portrait=new PersonTitlePortrait(_appearance.ShowThumbnailShadows==true?_appearance.ThumbnailShadowStrength:"Aus");
                var portraitPlaceholder=new TextBlock{Text=UiLanguage.T("Titelbild auswählen"),TextWrapping=TextWrapping.Wrap,
                    VerticalAlignment=VerticalAlignment.Center,TextAlignment=TextAlignment.Center,Margin=new Thickness(8)};
                var portraitFrame=new Grid();portraitFrame.Children.Add(portrait);portraitFrame.Children.Add(portraitPlaceholder);
                var portraitButton=new Button{Width=180,Height=240,Content=portraitFrame,Padding=new Thickness(2),Background=Brushes.Transparent,BorderThickness=new Thickness(0),
                    HorizontalContentAlignment=HorizontalAlignment.Stretch,VerticalContentAlignment=VerticalAlignment.Stretch,
                    Cursor=System.Windows.Input.Cursors.Hand,Margin=new Thickness(0,0,20,0)};
                var template=new ControlTemplate(typeof(Button));
                template.VisualTree=new FrameworkElementFactory(typeof(ContentPresenter));
                portraitButton.Template=template;
                portraitButton.HorizontalContentAlignment=HorizontalAlignment.Stretch;
                System.Windows.Automation.AutomationProperties.SetName(portraitButton,UiLanguage.T("Titelbild auswählen"));
                portraitButton.Click+=async (_,_)=>await ChoosePersonTitleImageAsync(id.Value,details.Tag);
                DockPanel.SetDock(portraitButton,Dock.Left);header.Children.Add(portraitButton);
                var actions=new StackPanel{Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Top,HorizontalAlignment=HorizontalAlignment.Right};
                DockPanel.SetDock(actions,Dock.Right);header.Children.Add(actions);
                void SourceButton(string label,bool linked,bool carddav)
                {
                    var button=new Button{Content=label+(linked?" ✓":""),Margin=new Thickness(4,0,0,0),Padding=new Thickness(10,4,10,4)};
                    button.Click+=async (_,_)=>await OpenPersonSourceAsync(id.Value,carddav);actions.Children.Add(button);
                }
                if(card is not null)SourceButton("CardDAV",cardLink is not null,true);
                if(ged is not null)SourceButton("GEDCOM",gedLink is not null,false);
                var identity=new StackPanel();header.Children.Add(identity);
                identity.Children.Add(new TextBlock{Text=details.Tag,FontSize=26,FontWeight=FontWeights.SemiBold,TextWrapping=TextWrapping.Wrap});
                var counts=new TextBlock{Margin=new Thickness(0,8,0,0)};identity.Children.Add(counts);
                // Names and contact fields share the integrated editor.
                content.Children.Add(header);
                var local=Task.Run(()=>
                {
                    var register=new PersonRegister(_database);
                    var photoCount=new FacePersonFilter(_database).ImageIds(new[]{id.Value},token,includePersonTags:true,registryDirectory:true).Count;
                    var state=new PersonContactStore(_database).Read(id.Value,token);
                    return (photoCount,bitmap:LoadPersonPortrait(register,id.Value,token,state,localOnly:true),state);
                },token);
                var (photoCount,bitmap,state)=await local;
                if(token.IsCancellationRequested)return;
                counts.Text=string.Format(UiLanguage.T("{0} Fotos"),photoCount);
                portrait.Source=bitmap;
                portraitPlaceholder.Visibility=bitmap is null?Visibility.Visible:Visibility.Collapsed;
                if(bitmap is null)
                {
                    var portraitState=state;
                    async Task FillPortraitAsync()
                    {
                        try
                        {
                            var filled=await FacePreviewReader.LoadMissingAsync(()=>LoadPersonPortrait(new PersonRegister(_database),id.Value,token,portraitState),token);
                            if(!token.IsCancellationRequested&&filled is not null&&portrait.Source is null)
                            {portrait.Source=filled;portraitPlaceholder.Visibility=Visibility.Collapsed;}
                        }
                        catch(OperationCanceledException){}
                        catch(Exception ex){PCasaDiagnostics.Write("Person.OverviewPortrait",ex);}
                    }
                    _=FillPortraitAsync();
                }
                // Display the actual remote snapshot without waiting for the
                // scheduler to commit it. The preview is never editable or
                // persisted as a user edit; the normal fenced sync owns writes.
                bool contactReady=cardLink is null||(state.Source==cardLink.SourceKey&&state.ExternalId==cardLink.ExternalId&&state.ReadVersion>0);
                bool previewAvailable=false;
                CardDavSourceCache.Snapshot? initialSnapshot=null;
                TextBlock? loading=null;
                if(card is not null&&cardLink is not null&&!contactReady)
                {
                    loading=new TextBlock{Text=UiLanguage.T("Kontakte werden geladen …"),Margin=new Thickness(0,4,0,8)};content.Children.Add(loading);
                    try
                    {
                        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);
                        deadline.CancelAfter(CardDavClient.ContactReadTimeout);
                        var snapshot=await CardDavSourceCache.ReadAsync(card,false,deadline.Token);
                        var entry=snapshot.Entries.FirstOrDefault(e=>e.Identity==cardLink.ExternalId);
                        if(entry is null)
                        {
                            snapshot=await CardDavSourceCache.ReadAsync(card,true,deadline.Token);
                            entry=snapshot.Entries.FirstOrDefault(e=>e.Identity==cardLink.ExternalId);
                        }
                        if(entry is not null)
                        {
                            var remote=entry.Card.ContactFields();
                            var preview=new Dictionary<string,ContactValue[]>(remote,StringComparer.Ordinal);
                            foreach(var key in ContactProfile.LocalOnlyGroups)
                                if(state.Values.TryGetValue(key,out var localValue))preview[key]=localValue;
                            if(ContactProfile.Scalar(preview,"DEATHDATE").Length==0&&entry.Card.DeathDate is string death)
                                ContactProfile.SetScalar(preview,"DEATHDATE",death);
                            state=state with {Values=preview,CardConflicts=Array.Empty<string>(),CardCandidates=remote};
                            var serverPhoto=PersonPhotoPreview.Load(ContactPhoto.Read(preview));
                            if(serverPhoto is not null){portrait.Source=serverPhoto;portraitPlaceholder.Visibility=Visibility.Collapsed;}
                            previewAvailable=true;
                            initialSnapshot=snapshot;
                        }
                    }
                    catch(OperationCanceledException)when(token.IsCancellationRequested){return;}
                    catch(Exception ex){PCasaDiagnostics.Write("CardDAV.FirstRead",new InvalidOperationException(ex.GetType().Name));}
                    if(token.IsCancellationRequested)return;
                    if(!previewAvailable)loading.Text=UiLanguage.T("Verknüpfter Kontakt nicht verfügbar.");
                    else content.Children.Remove(loading);
                }
                var genealogy=new Dictionary<string,string>();
                GedcomDocument.Person? genealogyPerson=null;
                if(ged is not null&&gedLink is not null)
                {
                    try
                    {
                        var doc=await GedcomSourceCache.ReadAsync(ged,false,token);
                        if(token.IsCancellationRequested)return;
                        _displayedGedcom=doc;genealogyPerson=doc.Find(gedLink.ExternalId);
                        genealogy=GenealogyValues(genealogyPerson);
                        if(contactReady)state=await FillGenealogyFieldsAsync(details,state,genealogy,cardLink,token);
                    }
                    catch(OperationCanceledException)when(token.IsCancellationRequested){return;}
                    catch(Exception ex){PCasaDiagnostics.Write("GEDCOM.Person",new InvalidOperationException(ex.GetType().Name));}
                }
                if(token.IsCancellationRequested)return;
                var baseline=state;
                var form=new PersonContactPanel(details,baseline,genealogy,genealogyPerson,
                    gedLink is null?"":gedLink.SourceKey+":"+gedLink.ExternalId,
                    (values,given,family,accepted,resolved)=>SavePersonContactAsync(details,baseline,values,given,family,accepted,resolved,token),
                    ()=>{_contactPanel?.MarkSaved();_=RefreshPersonViewAsync();},showContact:cardLink is not null,
                    shadowStrength:_appearance.ShowThumbnailShadows==true?_appearance.ThumbnailShadowStrength:"Aus");
                // Keep the card at its existing maximum width, but anchor it to the left.
                form.SetBinding(FrameworkElement.WidthProperty,new System.Windows.Data.Binding(nameof(ActualWidth)){Source=content});
                _contactPanel=form;_contactPanelId=id;content.Children.Add(form);
                form.IsEnabled=contactReady;
                if(previewAvailable&&card is not null&&cardLink is not null&&initialSnapshot is not null)
                {
                    try
                    {
                        // Cancel the view's wait on navigation, not the
                        // application-owned initial contact transaction.
                        await HydrateContactAsync(card,id.Value).WaitAsync(token);
                        var committed=await Task.Run(()=>new PersonContactStore(_database).Read(id.Value,token),token);
                        if(token.IsCancellationRequested)return;
                        if(committed.Source==cardLink.SourceKey&&committed.ExternalId==cardLink.ExternalId&&committed.ReadVersion>0)
                        {
                            _loadingPersonViewId=null;
                            await RefreshPersonViewAsync();
                            return;
                        }
                    }
                    catch(OperationCanceledException)when(token.IsCancellationRequested){return;}
                    catch(Exception ex){PCasaDiagnostics.Write("CardDAV.FirstCommit",new InvalidOperationException(ex.GetType().Name));}
                    if(!token.IsCancellationRequested&&loading is not null)
                    {
                        loading.Text=UiLanguage.T("CardDAV-Vorgang fehlgeschlagen.");
                        if(!content.Children.Contains(loading))content.Children.Insert(1,loading);
                    }
                }
            }
            else if(ged is not null&&gedLink is not null)
            {
                var status=new TextBlock{Text=UiLanguage.T("GEDCOM wird geladen …")};content.Children.Add(status);
                var doc=await GedcomSourceCache.ReadAsync(ged,false,token);
                if(token.IsCancellationRequested)return;
                _displayedGedcom=doc;
                var person=_gedcomNavigation.Resolve(id.Value,ged.SourceKey,gedLink.ExternalId,doc);
                if(person is null){status.Text=UiLanguage.T("Verknüpfte GEDCOM-Person nicht verfügbar.");return;}
                var linked=await Task.Run(()=>new PersonRegister(_database).LinkedPeople(ged.SourceKey,token),token);
                if(token.IsCancellationRequested)return;
                var images=new List<(long Id,Image Image)>();
                // Reuse portraits as long as this document/view is open.
                // An unlinked card stays within this view. A linked card
                // selects the corresponding registered person and GEDCOM tab.
                var loadedPortraits=new Dictionary<long,BitmapSource?>();
                var loadingPortraits=new HashSet<long>();
                async Task LoadVisiblePortraitsAsync()
                {
                    var ids=images.Select(i=>i.Id).Distinct().Where(pid=>!loadedPortraits.ContainsKey(pid)&&loadingPortraits.Add(pid)).ToArray();
                    if(ids.Length==0)return;
                    try
                    {
                        void Publish(long pid,BitmapSource? bitmap)
                        {
                            if(token.IsCancellationRequested)return;
                            loadedPortraits[pid]=bitmap;
                            foreach(var item in images.Where(item=>item.Id==pid))
                            {item.Image.Source=bitmap;item.Image.Visibility=bitmap is null?Visibility.Collapsed:Visibility.Visible;}
                        }
                        var portraits=await Task.Run(()=>
                        {
                            var register=new PersonRegister(_database);
                            return ids.ToDictionary(pid=>pid,pid=>LoadPersonPortrait(register,pid,token,localOnly:true));
                        },token);
                        if(token.IsCancellationRequested)return;
                        foreach(var (pid,bitmap) in portraits)if(bitmap is not null)Publish(pid,bitmap);
                        await Task.WhenAll(portraits.Where(pair=>pair.Value is null).Select(async pair=>
                        {
                            var filled=await FacePreviewReader.LoadMissingAsync(()=>LoadPersonPortrait(new PersonRegister(_database),pair.Key,token),token);
                            Publish(pair.Key,filled);
                        }));
                    }
                    catch(OperationCanceledException){}
                    catch(Exception ex){PCasaDiagnostics.Write("GEDCOM.Portraits",ex);}
                    finally{loadingPortraits.ExceptWith(ids);}
                }
                bool ViewCurrent()=>!token.IsCancellationRequested&&(CurrentPersonViewId==id||
                    (_gedcomDetached&&CurrentPersonViewId is null))&&
                    ReferenceEquals(_displayedGedcom,doc)&&PersonFamilyTab.IsChecked==true;
                bool navigating=false;
                async Task Navigate(GedcomDocument.Person target)
                {
                    if(navigating||!ViewCurrent()||_peopleRegister is null||!_gedcomNavigation.Navigate(doc,target))return;
                    if(doc.Find(target.ExternalId)==target&&linked.TryGetValue(target.ExternalId,out var catalogId))
                    {
                        navigating=true;
                        try
                        {
                            _gedcomDetached=false;_preferredPersonTab=2;
                            await _peopleRegister.SelectRegisteredPersonAsync(catalogId);
                            await _peopleSelectionTask;
                            if(CurrentPersonViewId==catalogId&&_gedcomGraphHost is null)await RefreshPersonViewAsync();
                        }
                        finally{navigating=false;}
                        return;
                    }
                    person=target;
                    _gedcomDetached=true;
                    PersonOverviewTab.IsEnabled=false;PersonPhotosTab.IsEnabled=false;
                    navigating=true;
                    try{await _peopleRegister.ClearSelectionAsync();}
                    finally{navigating=false;}
                    if(!ViewCurrent())return;
                    if(_gedcomGraphHost is not null&&_rebuildGedcomGraph is not null)
                        _gedcomGraphHost.Content=_rebuildGedcomGraph();
                    if(_appearance.GedcomFitToScreen)ScheduleGedcomFit();
                    else
                    {
                        PersonInformationScroll.ScrollToHorizontalOffset(0);
                        PersonInformationScroll.ScrollToVerticalOffset(0);
                    }
                }
                ContextMenu? CardMenu(GedcomDocument.Person p)
                {
                    // Ambiguous external identities are navigable but must
                    // never be used for a catalog association.
                    if(doc.Find(p.ExternalId)!=p)return null;
                    var menu=new ContextMenu();
                    void Add(string label,Func<Task> run)
                    {
                        var item=new MenuItem();
                        item.SetBinding(HeaderedItemsControl.HeaderProperty,UiLanguage.BindingFor(label));
                        item.Click+=async (_,_)=>{
                            if(!ViewCurrent())return;
                            try{await run();}
                            catch(OperationCanceledException){}
                            catch(Exception ex){PCasaDiagnostics.Write("GEDCOM.CardAction",ex);}
                        };
                        menu.Items.Add(item);
                    }
                    if(linked.TryGetValue(p.ExternalId,out var target))
                    {
                        Add("PCasa-Person öffnen",async ()=>
                        {
                            if(_peopleRegister is null)return;
                            _gedcomNavigation.Clear();
                            _preferredPersonTab=0;
                            await _peopleRegister.SelectRegisteredPersonAsync(target);
                            if(CurrentPersonViewId==target)
                            {
                                _personViewLoad?.Cancel();
                                await RefreshPersonViewAsync();
                            }
                        });
                        Add("Zuordnung ändern",async ()=>
                        {
                            var registered=await Task.Run(()=>new PersonRegister(_database).Read(target,token,includeTagCount:false),token);
                            if(!ViewCurrent()||registered is null||
                                !registered.Links.Contains(new PersonRegister.Link("gedcom",ged.SourceKey,p.ExternalId)))return;
                            new GedcomPersonWindow(registered,ged,(link,remove)=>WritePersonExternalLinkAsync(target,link,remove)){Owner=this}.ShowDialog();
                            if(!_shutdownStarted)await RefreshPersonViewAsync();
                        });
                    }
                    else Add("PCasa-Person zuordnen",()=>LinkGedcomRelativeAsync(ged,doc,p));
                    return menu;
                }
                double nameSize=10.5;
                var graphFont=FontFamily;
                FrameworkElement PersonCard(GedcomDocument.Person p)
                {
                    var layout=new Grid{Margin=new Thickness(2)};
                    layout.RowDefinitions.Add(new RowDefinition{Height=GridLength.Auto});
                    layout.RowDefinitions.Add(new RowDefinition{Height=new GridLength(1,GridUnitType.Star)});
                    if(linked.TryGetValue(p.ExternalId,out var personId))
                    {
                        var image=new Image{Height=50,Stretch=Stretch.Uniform};layout.Children.Add(image);
                        if(loadedPortraits.TryGetValue(personId,out var bitmap))
                        {image.Source=bitmap;image.Visibility=bitmap is null?Visibility.Collapsed:Visibility.Visible;}
                        else images.Add((personId,image));
                    }
                    // Every card in this graph uses the same name size,
                    // and a second uniform smaller size for both dates.
                    var name=GedcomNameText(p.Display,graphFont,nameSize);
                    name.MaxHeight=28;name.VerticalAlignment=VerticalAlignment.Center;
                    // Name and both reserved date lines form a single
                    // stack. The birth row is never replaced by death.
                    var caption=new StackPanel{VerticalAlignment=VerticalAlignment.Center};
                    caption.Children.Add(name);
                    caption.Children.Add(GedcomDateText("*",p.Birth.Date,graphFont,nameSize));
                    caption.Children.Add(GedcomDateText("†",p.Death.Date,graphFont,nameSize));
                    Grid.SetRow(caption,1);layout.Children.Add(caption);
                    // Identical surface, shadow, padding and size for every
                    // card. The focus is an overlay, not a different control.
                    bool selected=p.Xref==person.Xref;
                    var b=new Button{Content=layout,Padding=new Thickness(3),Tag=selected?"Active":null};
                    b.SetResourceReference(FrameworkElement.StyleProperty,"PcasaGedcomCardStyle");
                    if(!selected)b.Click+=async (_,_)=>{try{await Navigate(p);}catch(OperationCanceledException){}catch(Exception ex){PCasaDiagnostics.Write("GEDCOM.Navigate",ex);}};
                    b.ContextMenu=CardMenu(p);
                    return b;
                }
                _gedcomGraphHost=new ContentControl{HorizontalContentAlignment=HorizontalAlignment.Left};
                _rebuildGedcomGraph=()=>
                {
                    images.Clear();
                    var families=doc.GraphFamilies(person);
                    nameSize=GedcomNameFontSize(families.SelectMany(f=>f.Parents.Concat(f.Children))
                        .Append(person).DistinctBy(p=>p.Xref).Select(p=>p.Display),graphFont);
                    status.Text=families.Count==0?UiLanguage.T("Keine direkten Verwandten gefunden."):"";
                    var graph=GedcomFamilyGraph.Create(person,families,PersonCard,_appearance.GedcomSpacing);
                    _=LoadVisiblePortraitsAsync();
                    return graph;
                };
                _gedcomGraphHost.Content=_rebuildGedcomGraph();
                content.Children.Add(_gedcomGraphHost);
                SyncGedcomToolbar(true);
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
        finally
        {
            if(_personViewLoad?.Token==token)_loadingPersonViewId=null;
        }
    }

    private sealed class PersonTitlePortrait(string shadowStrength):FrameworkElement
    {
        private BitmapSource? _source;
        public BitmapSource? Source
        {
            get=>_source;
            set{_source=value;InvalidateVisual();}
        }
        protected override void OnRender(DrawingContext dc)
        {
            base.OnRender(dc);
            if(_source is null||ActualWidth<=16||ActualHeight<=16)return;
            const double frame=5;
            double reserve=shadowStrength=="Aus"?0:15;
            var width=ActualWidth-reserve-2*frame;
            var height=ActualHeight-reserve-2*frame;
            if(width<=0||height<=0)return;
            var scale=Math.Min(width/_source.PixelWidth,height/_source.PixelHeight);
            var w=_source.PixelWidth*scale;var h=_source.PixelHeight*scale;
            var rect=new Rect((ActualWidth-reserve-w)/2,(ActualHeight-reserve-h)/2,w,h);
            var outer=new Rect(rect.X-frame,rect.Y-frame,rect.Width+2*frame,rect.Height+2*frame);
            PCasa.App.Controls.BrowseGallerySurface.DrawThumbnailShadow(dc,outer,shadowStrength);
            dc.DrawRectangle(Brushes.White,null,outer);
            dc.DrawImage(_source,rect);
        }
    }

    private void SyncGedcomToolbar(bool active)
    {
        if(ThumbnailSizeSlider is null||ThumbnailSpacingSlider is null||active==_gedcomToolbar)return;
        _switchingGedcomToolbar=true;
        try
        {
            _gedcomToolbar=active;
            GedcomFitButton.Visibility=active?Visibility.Visible:Visibility.Collapsed;
            ThumbnailSizeSlider.Minimum=active?0.01:72;
            ThumbnailSizeSlider.Maximum=active?150:600;
            ThumbnailSizeSlider.Value=active?Math.Clamp(_appearance.GedcomZoom,0.01,150):Math.Clamp(_appearance.ThumbnailWidth,72,600);
            ThumbnailSpacingSlider.Minimum=active?4:0;
            ThumbnailSpacingSlider.Maximum=active?70:160;
            ThumbnailSpacingSlider.Value=active?Math.Clamp(_appearance.GedcomSpacing,4,70):Math.Clamp(_appearance.ThumbnailSpacing,0,160);
            ThumbnailSizeSlider.SetBinding(FrameworkElement.ToolTipProperty,UiLanguage.BindingFor(active?"Zoom":"Thumbnailgröße"));
            ThumbnailSpacingSlider.SetBinding(FrameworkElement.ToolTipProperty,UiLanguage.BindingFor(active?"Personenabstand":"Thumbnailabstand"));
            UpdateGedcomFitControls();
            if(active&&_appearance.GedcomFitToScreen)ScheduleGedcomFit();
            else ApplyGedcomZoom();
        }
        finally{_switchingGedcomToolbar=false;}
    }
    private void ApplyGedcomZoom()
    {
        if(_gedcomGraphHost is not null)
        {
            var zoom=Math.Clamp(_appearance.GedcomZoom,0.01,150)/100;
            _gedcomGraphHost.Margin=new Thickness(0);
            _gedcomGraphHost.HorizontalAlignment=HorizontalAlignment.Left;
            _gedcomGraphHost.LayoutTransform=new ScaleTransform(zoom,zoom);
        }
    }
    private void ScheduleGedcomReflow()
    {
        if(_gedcomReflowQueued)return;_gedcomReflowQueued=true;
        Dispatcher.BeginInvoke(new Action(()=>
        {
            _gedcomReflowQueued=false;
            if(_gedcomToolbar&&_gedcomGraphHost is not null&&_rebuildGedcomGraph is not null)
            {
                _gedcomGraphHost.Margin=new Thickness(0);
                _gedcomGraphHost.Content=_rebuildGedcomGraph();
                ScheduleGedcomFit();
            }
        }),System.Windows.Threading.DispatcherPriority.Render);
    }

    private static TextBlock GedcomDateText(string symbol,string raw,FontFamily font,double nameSize)
        =>new(){Text=string.IsNullOrWhiteSpace(raw)?"":symbol+" "+PersonDateFormatting.Gedcom(raw,UiLanguage.Current.Code),
            FontFamily=font,FontSize=nameSize*.8,FontWeight=FontWeights.Normal,
            MinHeight=nameSize*.8*1.25,TextTrimming=TextTrimming.CharacterEllipsis,TextAlignment=TextAlignment.Center};

    private static TextBlock GedcomNameText(string name,FontFamily font,double size)
        =>new(){Width=116,Text=name,FontFamily=font,FontSize=size,FontWeight=FontWeights.Normal,
            TextWrapping=TextWrapping.Wrap,TextTrimming=TextTrimming.CharacterEllipsis,TextAlignment=TextAlignment.Center};

    private static double GedcomNameFontSize(IEnumerable<string> names,FontFamily font)
    {
        var all=names.ToArray();
        // Font measurement uses the very same text properties and width
        // as the actual card. Fit long names by shrinking the graph's
        // common type size, never individual cards.
        for(double size=10.5;size>=7.5;size-=.5)
        {
            bool fits=true;
            foreach(var value in all)
            {
                var block=GedcomNameText(value,font,size);
                block.Measure(new Size(116,double.PositiveInfinity));
                if(block.DesiredSize.Height>28){fits=false;break;}
            }
            if(fits)return size;
        }
        return 7.5;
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
    private BitmapSource? LoadPersonPortrait(PersonRegister register,long id,CancellationToken token,PersonContactStore.State? contact=null,bool localOnly=false)
    {
        contact??=new PersonContactStore(_database).Read(id,token);
        if(PersonPhotoPreview.Load(ContactPhoto.Read(contact.Values)) is BitmapSource photo)return photo;
        var p=register.ReadPortrait(id,token);
        if(p is null)return null;
        using var reader=new FacePreviewReader(_database);
        return localOnly?reader.LoadLocalPortrait(p,token):reader.LoadPortrait(p,token);
    }

    private async Task OpenPersonSourceAsync(long id,bool carddav)
    {
        var details=await Task.Run(()=>new PersonRegister(_database).Read(id,includeTagCount:false));
        if(details is null||CurrentPersonViewId!=id)return;
        Task WriteLink(PersonRegister.Link link,bool remove)=>WritePersonExternalLinkAsync(id,link,remove);
        if(carddav)
        {
            var settings=CardDavSettings.Load();
            if(settings is not null)
            {
                var state=await Task.Run(()=>new PersonContactStore(_database).Read(id));
                new CardDavPersonWindow(details,settings,WriteLink){Owner=this,
                    BirthDate=ContactProfile.Scalar(state.Values,"BDAY"),
                    SynchronizeAfterChange=()=>SyncCardDavAfterEditAsync(id)}.ShowDialog();
            }
        }
        else
        {
            var settings=GedcomSettings.Load();
            if(settings is not null)new GedcomPersonWindow(details,settings,WriteLink){Owner=this}.ShowDialog();
        }
        if(carddav)await SyncCardDavAfterEditAsync(id);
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
        if(_checkingGedcom||_shutdownStarted||_contactPanel?.Dirty==true||_displayedGedcom is null||CurrentPersonViewId is null||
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
            var detached=_gedcomDetached;
            await WritePersonExternalLinkAsync(id,new("gedcom",settings.SourceKey,person.ExternalId),false,true);
            if(detached&&_peopleRegister is not null)
            {
                _preferredPersonTab=2;await _peopleRegister.SelectRegisteredPersonAsync(id);
            }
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
        if(_contactPanelId==personId&&_contactPanel?.Dirty==true)
        {
            PcasaDialog.Show(this,UiLanguage.T("Bitte zuerst die Personendaten speichern oder abbrechen."),"PCasa",MessageBoxButton.OK,MessageBoxImage.Warning);
            return;
        }
        if(_browseCacheRepository is null)return;
        var picker=new PersonPortraitPickerWindow(_database,_browseCacheRepository,
            _browseIndex,_photoFolders,name,_appearance.ThumbnailWidth,_appearance.Theme=="Light",
            _appearance.ShowThumbnailShadows==true?_appearance.ThumbnailShadowStrength:"Aus"){Owner=this};
        if(picker.ShowDialog()==true&&picker.SelectedImageId is long imageId&&CurrentPersonViewId==personId)
            await SetPersonTitleImageCoreAsync(personId,imageId,picker.SelectedPreview);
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
    private Task SetPersonTitleImageAsync(long personId,long imageId)
        =>SetPersonTitleImageCoreAsync(personId,imageId,null);

    private async Task SetPersonTitleImageCoreAsync(long personId,long imageId,BitmapSource? preview)
    {
        try
        {
            if(_contactPanelId==personId&&_contactPanel?.Dirty==true)
                throw new InvalidOperationException(UiLanguage.T("Bitte zuerst die Personendaten speichern oder abbrechen."));
            using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(_cardDavLifetime.Token);
            var token=lifetime.Token;
            var clock=System.Diagnostics.Stopwatch.StartNew();
            bool faceEnabled=FaceRecognitionEnabled;
            var detailsTask=Task.Run(()=>
            {
                if(!new PersonRegister(_database).CanSetPortrait(personId,imageId,token))
                    return (Info:(PhotoViewerImageInfo?)null,Face:(FacePersonOperations.Face?)null);
                var info=new PhotoViewerImageRepository(_database).Get(imageId);
                var face=faceEnabled?new FacePersonOperations(_database).ImageFaces(imageId)
                    .Where(f=>f.PersonId==personId&&f.State!=FaceAssignmentState.Ignored)
                    .OrderByDescending(f=>f.Width*f.Height).FirstOrDefault():null;
                return (Info:info,Face:face);
            },token);
            var fullTask=Task.Run(async ()=>
            {
                var details=await detailsTask.ConfigureAwait(false);
                return details.Info is null?null:PhotoViewerImageLoader.Load(details.Info,2400,token);
            },token);
            ContactValue photo;
            try
            {
                // Capture the already decoded picker bitmap before its cache
                // closes. Context-menu callers use the same local packed cache.
                preview??=await Task.Run(()=>
                {
                    using var reader=new FacePreviewReader(_database);
                    return reader.ReadLocalPhotoPreviews(new[]{imageId},token).GetValueOrDefault(imageId);
                },token);
                preview??=await fullTask;
                if(preview is null||CurrentPersonViewId!=personId)return;
                var crop=new PersonPhotoCropWindow(preview){Owner=this};
                crop.Loaded+=async (_,_) =>
                {
                    try
                    {
                        var details=await detailsTask;
                        if(token.IsCancellationRequested||!crop.IsVisible)return;
                        if(details.Info is null){crop.DialogResult=false;return;}
                        crop.ApplyInitialFace(details.Face);
                        var full=await fullTask;
                        if(!token.IsCancellationRequested&&crop.IsVisible&&full is not null)
                        {
                            crop.ReplaceSource(full);
                            PCasaDiagnostics.WriteMessage("Person.PortraitTiming",$"ImageId={imageId}; detailedPreviewMs={clock.ElapsedMilliseconds}.");
                        }
                    }
                    catch(OperationCanceledException){}
                    catch(Exception ex){PCasaDiagnostics.Write("Person.PortraitPreview",ex);}
                };
                PCasaDiagnostics.WriteMessage("Person.PortraitTiming",$"ImageId={imageId}; dialogReadyMs={clock.ElapsedMilliseconds}.");
                if(crop.ShowDialog()!=true||CurrentPersonViewId!=personId)return;
                var highResolution=await fullTask;
                if(highResolution is null||CurrentPersonViewId!=personId)return;
                var finalCrop=crop.CropFor(highResolution);
                photo=await Task.Run(()=>
                {
                    if(!new PersonRegister(_database).CanSetPortrait(personId,imageId,token))
                        throw new InvalidOperationException(UiLanguage.T("Keine Bilder ausgewählt."));
                    return ContactPhoto.Create(PersonPhotoPreview.EncodeCrop(highResolution,finalCrop,token));
                },token);
            }
            finally
            {
                lifetime.Cancel();
                _=fullTask.ContinueWith(t=>{_ = t.Exception;},TaskContinuationOptions.OnlyOnFaulted);
            }
            var commitToken=_cardDavLifetime.Token;
            await EnterContactGateAsync(true,commitToken);
            try
            {
                var store=new PersonContactStore(_database);
                var pair=await Task.Run(()=>(Details:new PersonRegister(_database).Read(personId,commitToken,includeTagCount:false),State:store.Read(personId,commitToken)),commitToken);
                if(pair.Details is null||CurrentPersonViewId!=personId||_contactPanelId==personId&&_contactPanel?.Dirty==true)return;
                var values=new Dictionary<string,ContactValue[]>(pair.State.Values,StringComparer.Ordinal){["PHOTO"]=new[]{photo}};
                // A new crop is a local edit, not an implicit authorization
                // to overwrite a previously unresolved remote photo.
                if(!await CommitContactAsync(personId,pair.State with {Values=values,LegacyPhotoChecked=true},pair.Details,null,SchedulerPriority.ManualAction,commitToken,ownsGate:true))
                    throw new InvalidOperationException(UiLanguage.T("Personendaten wurden zwischenzeitlich geändert."));
            }
            finally{_contactSyncGate.Release();}
            await SyncCardDavAfterEditAsync(personId,refreshView:false);
            if(CurrentPersonViewId==personId){_personViewLoad?.Cancel();await RefreshPersonViewAsync();}
        }
        catch(OperationCanceledException){}
        catch(Exception ex)
        {
            PCasaDiagnostics.Write("Person.TitleImage",ex);
            if(!_shutdownStarted)PcasaDialog.Show(this,ex.Message,"PCasa",MessageBoxButton.OK,MessageBoxImage.Warning);
        }
    }
}
