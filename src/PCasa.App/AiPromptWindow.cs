using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using PCasa.App.Controls;
using System.Windows.Controls.Primitives;
using PCasa.App.Services;
using PCasa.App.Services.Ai;

namespace PCasa.App;

internal sealed record AiSelection(AiImageRequest Request, string? PromptTitle, bool Generated, Guid? PromptId, Guid? GroupId,
    string? PromptTemplate=null, string? PromptDescription=null, AiProcessingMode Mode=AiProcessingMode.Individual, string[]? ReferencePaths=null);

internal sealed class AiPromptWindow : Window
{
    private readonly AiSettings _settings;
    private readonly AiPromptLibrary _library;
    private readonly AiImageClient? _client;
    private bool LibraryOnly => _client is null;
    private readonly StackPanel _models = new(), _groups = new(), _editor = new();
    private readonly StackPanel _parameters = new();
    private readonly TextBox _promptTitle=new(), _description=new(){TextWrapping=TextWrapping.Wrap,AcceptsReturn=true,MaxHeight=80,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
    private readonly TextBox _text = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 95 };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button _execute = new() { Content = "Ausführen", IsDefault = true };
    private readonly HashSet<Guid> _expanded;
    private AiProvider _provider;
    private string? _model, _aspect, _resolution, _quality;
    private AiPrompt? _selected;
    private Guid? _selectedGroup;
    private bool _generated, _draftOpen;
    private readonly int _targetCount;
    private readonly string[] _targetPaths;
    private AiProcessingMode _draftMode;
    private readonly StackPanel _modeControls=new(),_references=new();
    private readonly TextBlock _referenceNames=new(){TextWrapping=TextWrapping.Wrap};
    private string[] _referencePaths=[];
    private AiProcessingMode CurrentMode=>_draftOpen?_draftMode:_selected?.Mode??AiProcessingMode.Individual;
    private int _modelRevision;
    private bool _showPromptPreview;
    public AiSelection? Selection { get; private set; }

    public AiPromptWindow(AiPromptLibrary library) : this(new AiSettings([]),library,null) { }

    public AiPromptWindow(AiSettings settings, AiPromptLibrary library, AiImageClient? client)
        :this(settings,library,client,null) { }

    public AiPromptWindow(AiSettings settings, AiPromptLibrary library, AiImageClient? client,string[]? targetPaths)
    {
        _targetPaths=targetPaths??[];
        _targetCount=Math.Max(1,_targetPaths.Length);
        _settings = settings; _library = library; _client = client;
        _showPromptPreview=settings.ShowPromptPreview;
        _expanded = new(settings.ExpandedGroups ?? []);
        Title = LibraryOnly ? "PCasa – "+UiLanguage.T("Prompt-Editor") : "PCasa – KI-Bildbearbeitung";
        if(LibraryOnly)foreach(var group in library.AllGroups())_expanded.Add(group.Id);
        Width = settings.Width is double width && double.IsFinite(width) && width>=440
            ? Math.Min(width,Math.Max(440,SystemParameters.WorkArea.Width-30)) : 620;
        MinWidth = 440; MinHeight = 260; ResizeMode = ResizeMode.CanResizeWithGrip;
        SizeToContent = SizeToContent.Height;
        MaxHeight = Math.Max(350, SystemParameters.WorkArea.Height - 70);
        WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = false;
        if (settings.Left is double left && settings.Top is double top
            && left >= SystemParameters.VirtualScreenLeft && top >= SystemParameters.VirtualScreenTop
            && left < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 100
            && top < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 100)
        { WindowStartupLocation = WindowStartupLocation.Manual; Left = left; Top = top; }
        SetResourceReference(BackgroundProperty,"PcasaPanelBrush");
        SetResourceReference(ForegroundProperty,"PcasaTextBrush");
        var root = new StackPanel { Margin = new Thickness(12,8,12,8) };
        var layout=new Grid { Margin=new Thickness(0,0,5,8),ClipToBounds=true };
        layout.RowDefinitions.Add(new RowDefinition{Height=new GridLength(1,GridUnitType.Star)});
        layout.RowDefinitions.Add(new RowDefinition{Height=GridLength.Auto});
        Content=layout;
        var bottom=new StackPanel{Margin=new Thickness(12,0,12,4)};
        Grid.SetRow(bottom,1);layout.Children.Add(bottom);
        var scroll=new ScrollViewer { Content = root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled,ClipToBounds=true };
        layout.Children.Add(scroll);
        if(!LibraryOnly)
        {
        var task = Row(root,"Aufgabe");
        Radio(task,"task","Bild bearbeiten",true,()=>{_generated=false;RefreshParameters();UpdateExecute();});
        if(targetPaths is null)
            Radio(task,"task","Bild generieren",false,()=>{_generated=true;RefreshParameters();UpdateExecute();});
        else task.Children.Add(new TextBlock{Text=$"{_targetCount} Zielbild(er)",VerticalAlignment=VerticalAlignment.Center});
        var providers = Row(root,"Anbieter");
        var available = Enum.GetValues<AiProvider>().Where(p=>settings.For(p).Enabled &&
            settings.For(p).ProtectedKey.Length>0).ToArray();
        _provider = available.Contains(settings.LastProvider)?settings.LastProvider:available.First();
        foreach(var provider in available)
        {
            var pair=new StackPanel{Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(0,0,6,0)};
            Radio(pair,"provider",provider==AiProvider.OpenAI?"ChatGPT":"Gemini",provider==_provider,
                ()=>{if(_model is not null)_settings.Providers[_provider]=_settings.For(_provider) with {LastModel=_model};_provider=provider;_=LoadModelsAsync();});
            pair.Children.Add(AiBalanceButton.Create(this,provider));providers.Children.Add(pair);
        }
        root.Children.Add(_models); root.Children.Add(_parameters);
        root.Children.Add(new Separator());
        }
        root.Children.Add(_groups);
        if(!LibraryOnly)
        {
            _references.Children.Add(Button("Referenzbilder auswählen …",SelectReferences));
            _references.Children.Add(_referenceNames);
            root.Children.Add(_references);
        }
        var tools = new WrapPanel();
        tools.Children.Add(Button("+ Thema",()=>AddGroup(null)));
        tools.Children.Add(LibraryOnly?Button(UiLanguage.T("Neuer Prompt"),()=>
        {
            _selected=null;_selectedGroup=null;_draftOpen=false;_editor.Visibility=Visibility.Collapsed;
            ToggleEditor();RefreshGroups();
        }):Button("Prompt-Editor",ToggleEditor));
        tools.Children.Add(Button("Importieren",Import));
        tools.Children.Add(Button("Exportieren",()=>Export(_library)));
        tools.Children.Add(Button(UiLanguage.T("Standard-Prompts importieren"),()=>ImportStandardPrompts()));
        var toolFrame=new Border{Child=tools,Margin=new Thickness(0,7,0,4),
            Padding=new Thickness(3,5,3,3),BorderThickness=new Thickness(0,1,0,0)};
        toolFrame.SetResourceReference(Border.BackgroundProperty,"PcasaPanelAltBrush");
        toolFrame.SetResourceReference(Border.BorderBrushProperty,"PcasaDividerBrush");
        bottom.Children.Add(toolFrame);
        _editor.Visibility=Visibility.Collapsed;
        AddPromptFields(_editor,_promptTitle,_description,_text);
        _editor.Children.Add(_modeControls);
        var editorButtons=PromptSaveButtons(()=>SaveDraft(false),()=>SaveDraft(true),
            ()=>{_draftOpen=true;_editor.Visibility=Visibility.Collapsed;});
        editorButtons.SetBinding(VisibilityProperty,new System.Windows.Data.Binding(nameof(Visibility)){Source=_editor});
        editorButtons.Name="PromptSaveButtons";
        bottom.Children.Add(editorButtons);
        root.Children.Add(_editor);
        _text.Height=95;_text.VerticalScrollBarVisibility=ScrollBarVisibility.Auto;
        bottom.Children.Add(_status);
        var footer=new WrapPanel { HorizontalAlignment=HorizontalAlignment.Right };
        footer.Children.Add(Button(LibraryOnly?UiLanguage.T("Schließen"):"Abbrechen",()=>Close()));
        if(!LibraryOnly)footer.Children.Add(_execute);
        bottom.Children.Add(footer);
        _execute.Click+=(_,_)=>Accept();
        _text.TextChanged+=(_,_)=>UpdateExecute();
        Loaded+=async (_,_)=>{
            OfferStandardPrompts();
            if(!LibraryOnly)await LoadModelsAsync();
            if(settings.Height is double h && double.IsFinite(h) && h>=MinHeight)
            {SizeToContent=SizeToContent.Manual;Height=Math.Min(h,MaxHeight);}
        };
        scroll.SizeChanged+=(_,_)=>{if(SizeToContent==SizeToContent.Manual)_text.Height=Math.Clamp(scroll.ViewportHeight-125,95,Math.Max(95,scroll.ViewportHeight));};
        Closed+=(_,_)=>{_modelRevision++;if(!LibraryOnly)SaveSettings();};
        RefreshGroups();UpdateExecute();
    }

    private static WrapPanel Row(Panel parent,string title)
    {
        var row=new WrapPanel{Margin=new Thickness(0,2,0,2)};
        row.Children.Add(new TextBlock{Text=title,Width=75,VerticalAlignment=VerticalAlignment.Center});
        parent.Children.Add(row);return row;
    }
    private static RadioButton Radio(Panel parent,string group,string title,bool selected,Action changed)
    {
        var radio=new RadioButton{GroupName=group,Content=title,IsChecked=selected,Margin=new Thickness(4,2,8,2)};
        radio.Checked+=(_,_)=>changed();parent.Children.Add(radio);return radio;
    }
    private static Button Button(string title,Action action)
    {
        var button=new Button{Content=title,Margin=new Thickness(2),Padding=new Thickness(7,3,7,3)};
        button.Click+=(_,_)=>action();return button;
    }
    private async Task LoadModelsAsync()
    {
        if(_client is null)return;
        int revision=++_modelRevision;
        var provider=_provider; _model=null;_models.Children.Clear();_parameters.Children.Clear();
        _status.Text="Bildmodelle werden ermittelt …";UpdateExecute();
        try
        {
            var models=await _client.ListModelsAsync(provider,_settings.For(provider).ReadKey(),default);
            if(revision!=_modelRevision)return;
            _model=models.Any(m=>m.Id==_settings.For(provider).LastModel)?_settings.For(provider).LastModel:models.FirstOrDefault()?.Id;
            var heading=new DockPanel{Margin=new Thickness(0,2,0,0)};
            heading.Children.Add(new TextBlock{Text="Modell",VerticalAlignment=VerticalAlignment.Center});
            var info=Button("i",ShowModelInfo);info.Background=System.Windows.Media.Brushes.ForestGreen;info.Foreground=System.Windows.Media.Brushes.White;info.Width=22;info.Height=22;info.Padding=new Thickness(0);info.HorizontalAlignment=HorizontalAlignment.Right;heading.Children.Add(info);
            _models.Children.Add(heading);
            var grid=new UniformGrid{Columns=2,Margin=new Thickness(0,1,0,2)};_models.Children.Add(grid);
            foreach(var m in models)
            {
                var label=new TextBlock{Text=m.Name,TextTrimming=TextTrimming.CharacterEllipsis,FontSize=12};
                var radio=Radio(grid,"model",m.Name,m.Id==_model,()=>{_model=m.Id;RefreshParameters();_status.Text=CostText();UpdateExecute();});
                radio.Content=label;radio.ToolTip=m.Id;radio.Margin=new Thickness(2,1,3,1);
            }
            RefreshParameters();
            _status.Text=models.Count==0?"Keine unterstützten Bildmodelle verfügbar.":CostText();
        }
        catch(Exception ex){if(revision==_modelRevision)_status.Text=ex.Message;}
        UpdateExecute();
    }
    private void RefreshParameters()
    {
        _parameters.Children.Clear();_aspect=_resolution=_quality=null;
        if(_model is null)return;
        // Only parameters supported by the selected API/model family.
        if(_provider==AiProvider.OpenAI)
        {
            var sizeRow=Row(_parameters,"Größe");_resolution="auto";_quality="auto";
            foreach(var size in new[]{"auto","1024x1024","1536x1024","1024x1536"})
                Radio(sizeRow,"size",size,size=="auto",()=>{_resolution=size;_status.Text=CostText();});
            var qualityRow=Row(_parameters,"Qualität");
            foreach(var quality in (_model.StartsWith("gpt-image-2.6-",StringComparison.Ordinal)||_model.StartsWith("gpt-image-2.5-",StringComparison.Ordinal)?new[]{"auto","low","medium","high","xhigh","max"}:new[]{"auto","low","medium","high"}))
                Radio(qualityRow,"quality",quality,quality=="auto",()=>{_quality=quality;_status.Text=CostText();});
        }
        else
        {
            var aspectRow=Row(_parameters,"Format");
            foreach(var aspect in new[]{"Auto","1:1","4:3","3:4","16:9","9:16"})
                Radio(aspectRow,"aspect",aspect,aspect=="Auto",()=>{_aspect=aspect=="Auto"?null:aspect;_status.Text=CostText();});
            var sizes=AiPricing.GeminiSizes(_model);
            if(sizes.Length==0)return;
            _resolution=sizes[0];
            var resolutionRow=Row(_parameters,"Größe");
            foreach(var size in sizes)
                Radio(resolutionRow,"resolution",size,size==_resolution,()=>{_resolution=size;_status.Text=CostText();});
        }
    }

    private string CostText()
    {
        if(_model is null)return "";
        var per=AiPricing.OutputDescription(_provider,_model,_resolution,_quality)+$" (Stand {AiPricing.PriceDate})";
        if(_targetCount==1)return per;
        var price=AiPricing.ImageOutputUsd(_provider,_model,_resolution,_quality);
        return per+$" · {_targetCount} Anfragen; "+(price is decimal p?$"Bild-Ausgaben gesamt ca. {p*_targetCount:0.00000} USD + Eingaben/Text":"Gesamtkosten nicht zuverlässig vorab ermittelbar.");
    }
    private void ShowModelInfo()
    {
        if(_model is not { } model)return;
        var message=model+"\n\n"+AiModelCatalog.Description(_provider,model)+"\n\n"+CostText()+"\n\n"+
            (_provider==AiProvider.OpenAI?"Auflösungen und Qualitätsstufen siehe Auswahl.":"Auflösungen: "+string.Join(", ",AiPricing.GeminiSizes(model)))+"\n\n"+AiModelCatalog.Documentation(_provider);
        PcasaDialog.Show(this,message,"Modellinformationen",MessageBoxButton.OK,MessageBoxImage.Information);
    }
    private string CurrentText=>_draftOpen?_text.Text:_selected?.Text??"";
    private void UpdateExecute()
    {
        _references.Visibility=!LibraryOnly&&!_generated&&CurrentMode==AiProcessingMode.References?Visibility.Visible:Visibility.Collapsed;
        _execute.IsEnabled=_model is not null&&!string.IsNullOrWhiteSpace(CurrentText);
    }
    private void SelectReferences()
    {
        var picker=new OpenFileDialog{Multiselect=true,Filter="Bilder|*.jpg;*.jpeg;*.png;*.webp;*.tif;*.tiff;*.bmp;*.arw;*.dng|Alle Dateien|*.*"};
        if(picker.ShowDialog(this)!=true)return;
        var paths=picker.FileNames.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if(paths.Intersect(_targetPaths,StringComparer.OrdinalIgnoreCase).Any())
        {_status.Text="Zielbilder dürfen nicht gleichzeitig Referenzbilder sein.";return;}
        _referencePaths=paths;
        _referenceNames.Text=string.Join("\n",paths);
        _status.Text=CostText();
    }
    private static void AddModeFields(Panel panel,AiProcessingMode mode,Action<AiProcessingMode> set)
    {
        var row=Row(panel,"Modus");
        Radio(row,"processing","Einzeln",mode==AiProcessingMode.Individual,()=>set(AiProcessingMode.Individual));
        Radio(row,"processing","Gemeinsam",mode==AiProcessingMode.Series,()=>set(AiProcessingMode.Series));
        Radio(row,"processing","Mit Referenzen",mode==AiProcessingMode.References,()=>set(AiProcessingMode.References));
    }
    private static void AddPromptFields(Panel panel,TextBox title,TextBox description,TextBox text)
    {
        foreach(var field in new[]{(Label:"Name",Box:title),(Label:"Beschreibung (optional)",Box:description),(Label:"Prompt",Box:text)})
        {panel.Children.Add(new TextBlock{Text=UiLanguage.T(field.Label),Margin=new Thickness(0,3,0,1)});panel.Children.Add(field.Box);}
    }
    private void ToggleEditor()
    {
        if(_editor.Visibility==Visibility.Visible){_editor.Visibility=Visibility.Collapsed;return;}
        if(!_draftOpen){_promptTitle.Text=_selected?.Title??"";_description.Text=_selected?.Description??"";_text.Text=_selected?.Text??"";_draftMode=_selected?.Mode??AiProcessingMode.Individual;}
        _modeControls.Children.Clear();
        AddModeFields(_modeControls,_draftMode,mode=>{_draftMode=mode;UpdateExecute();});
        _draftOpen=true;_editor.Visibility=Visibility.Visible;_text.IsReadOnly=false;_text.Focus();UpdateExecute();
    }

    private void RefreshGroups()
    {
        _groups.Children.Clear();
        foreach(var g in _library.Groups)AddGroupView(_groups,g,0);
        UpdateExecute();
    }
    private void AddGroupView(Panel parent,AiPromptGroup group,int depth)
    {
        var header=Button((_expanded.Contains(group.Id)?"▾ ":"▸ ")+group.Title,()=>
        {if(!_expanded.Add(group.Id))_expanded.Remove(group.Id);RefreshGroups();});
        header.HorizontalContentAlignment=HorizontalAlignment.Left;
        header.Margin=new Thickness(depth*10,2,0,2);
        header.ContextMenu=Menu(
            ("Neues Unterthema",()=>AddGroup(group.Id)),
            ("Umbenennen",()=>{if(Ask("Thema",group.Title) is string name)Mutate(()=>_library.RenameGroup(group.Id,name));}),
            ("Exportieren",()=>Export(new([group]))),
            ("Auf oberste Ebene",()=>Mutate(()=>_library.MoveGroup(group.Id,null,_library.Groups.Count))),
            ("Löschen",()=>{if(Confirm(UiLanguage.Format("Thema „{0}“ einschließlich aller enthaltenen Prompts und Unterthemen wirklich löschen?",group.Title)))Mutate(()=>_library.RemoveGroup(group.Id));}));
        Drag(header,group.Id,true);
        header.AllowDrop=true;header.ToolTip=UiLanguage.T("Thema ziehen: sortieren; Umschalt+Ziehen: als Unterthema verschieben.");
        header.Drop+=(_,e)=>HandleDrop(e,group.Id);
        parent.Children.Add(header);
        if(!_expanded.Contains(group.Id))return;
        // Make the entire expanded section hit-testable, including blank
        // space and an empty theme. Tiles retain their precise insertion slot.
        var row=new WrapPanel{Margin=new Thickness(depth*10+12,0,0,2),
            Background=System.Windows.Media.Brushes.Transparent,MinHeight=22,AllowDrop=true};
        row.Drop+=(_,e)=>HandleDrop(e,group.Id);
        Drag(row,group.Id,true,backgroundOnly:true);
        foreach(var prompt in group.Prompts)
        {
            var tile=new PcasaCapsuleButton{Content=(prompt.Favorite?"★ ":"")+prompt.Title,IsSelected=_selected?.Id==prompt.Id,ToolTip=string.IsNullOrWhiteSpace(prompt.Description)?null:prompt.Description};
            tile.SetResourceReference(StyleProperty,"PcasaCapsuleButtonStyle");
            tile.FontSize=10.5;tile.Height=21;tile.Padding=new Thickness(7,0,7,2);
            tile.Margin=new Thickness(2,1,2,1);
            tile.Click+=(_,_)=>
            {
                if(!LibraryOnly&&_selected?.Id==prompt.Id){_selected=null;_selectedGroup=null;}
                else {_selected=prompt;_selectedGroup=group.Id;}
                _draftOpen=false;_editor.Visibility=Visibility.Collapsed;if(LibraryOnly)ToggleEditor();RefreshGroups();
            };
            tile.ContextMenu=Menu(
                ("Bearbeiten",()=>{_selected=prompt;_selectedGroup=group.Id;_draftOpen=false;_editor.Visibility=Visibility.Collapsed;ToggleEditor();RefreshGroups();}),
                ("Duplizieren",()=>Mutate(()=>_library.AddPrompt(group.Id,prompt.Title+" – Kopie",prompt.Text,prompt.Description,prompt.Mode))),
                ("Favorit",()=>Mutate(()=>_library.ReplacePrompt(prompt with { Favorite=!prompt.Favorite }))),
                ("Löschen",()=>{if(Confirm(UiLanguage.Format("Prompt „{0}“ wirklich löschen?",prompt.Title)))Mutate(()=>_library.RemovePrompt(prompt.Id));}));
            Drag(tile,prompt.Id,false);tile.AllowDrop=true;
            tile.Drop+=(_,e)=>HandleDrop(e,group.Id,group.Prompts.FindIndex(p=>p.Id==prompt.Id));
            row.Children.Add(tile);
        }
        parent.Children.Add(row);
        foreach(var child in group.Groups)AddGroupView(parent,child,depth+1);
    }
    private static WrapPanel PromptSaveButtons(Action save,Action copy,Action discard)
    {
        var buttons=new WrapPanel{HorizontalAlignment=HorizontalAlignment.Right};
        buttons.Children.Add(Button(UiLanguage.T("Speichern"),save));
        buttons.Children.Add(Button(UiLanguage.T("Als Kopie speichern"),copy));
        buttons.Children.Add(Button(UiLanguage.T("Nicht speichern"),discard));
        return buttons;
    }

    private static ContextMenu Menu(params (string Title,Action Run)[] items)
    {
        var menu=new ContextMenu();
        foreach(var (title,action) in items)
        {var item=new MenuItem{Header=title};item.Click+=(_,_)=>action();menu.Items.Add(item);}
        return menu;
    }
    private static void Drag(UIElement item,Guid id,bool group,bool backgroundOnly=false)
    {
        Point start=default;bool pressed=false;
        item.PreviewMouseLeftButtonDown+=(_,e)=>
        {
            // The row's tunneling event also sees clicks on its children.
            // Only empty section space starts a theme drag there.
            pressed=!backgroundOnly||ReferenceEquals(e.OriginalSource,item);
            if(pressed)start=e.GetPosition(item);
        };
        item.PreviewMouseLeftButtonUp+=(_,_)=>pressed=false;
        item.PreviewMouseMove+=(_,e)=>
        {
            if(!pressed||e.LeftButton!=MouseButtonState.Pressed){pressed=false;return;}
            var point=e.GetPosition(item);
            if(Math.Abs(point.X-start.X)<SystemParameters.MinimumHorizontalDragDistance&&
                Math.Abs(point.Y-start.Y)<SystemParameters.MinimumVerticalDragDistance)return;
            pressed=false;
            DragDrop.DoDragDrop(item,new DataObject(group?"PCasa.AiGroup":"PCasa.AiPrompt",id.ToString()),DragDropEffects.Move);
        };
    }
    private void HandleDrop(DragEventArgs e,Guid group,int? index=null)
    {
        if(e.Handled)return;
        if(e.Data.GetData("PCasa.AiPrompt") is string p&&Guid.TryParse(p,out var prompt))
            Mutate(()=>
            {
                var destination=_library.FindGroup(group).Prompts;
                int target=index??destination.Count;
                int previous=destination.FindIndex(p=>p.Id==prompt);
                if(previous>=0&&previous<target)target--;
                _library.MovePrompt(prompt,group,target);
            });
        else if(e.Data.GetData("PCasa.AiGroup") is string g&&Guid.TryParse(g,out var source)&&source!=group)
            Mutate(()=>{if((e.KeyStates&DragDropKeyStates.ShiftKey)!=0)
                _library.MoveGroup(source,group,_library.FindGroup(group).Groups.Count);
                else _library.MoveGroupBefore(source,group);});
        e.Handled=true;
    }
    private void Mutate(Action action)
    {
        try
        {
            action();_library.Save(AiSettings.LibraryPath);
            if(_selected is not null&&!_library.AllGroups().SelectMany(g=>g.Prompts).Any(p=>p.Id==_selected.Id))
            {_selected=null;_selectedGroup=null;_draftOpen=false;_editor.Visibility=Visibility.Collapsed;}
            else if(_selected is not null)
            {var group=_library.AllGroups().Single(g=>g.Prompts.Any(p=>p.Id==_selected.Id));_selectedGroup=group.Id;_selected=group.Prompts.Single(p=>p.Id==_selected.Id);}
            RefreshGroups();
        }
        catch(Exception ex){_status.Text=ex.Message;}
    }
    private void AddGroup(Guid? parent)
    {
        if(Ask("Neues Thema","") is string title)
            Mutate(()=>{var g=_library.AddGroup(title,parent);_expanded.Add(g.Id);if(parent is Guid id)_expanded.Add(id);});
    }
    private void SaveDraft(bool copy)
    {
        try
        {
            var stored=StoreDraft(this,_library,_selected,_selectedGroup,_promptTitle.Text,_description.Text,_text.Text,copy,_draftMode);
            if(stored is not { } target)return;
            _selected=target.Prompt;_selectedGroup=target.Group;_expanded.Add(target.Group);
            _draftOpen=false;_editor.Visibility=Visibility.Collapsed;RefreshGroups();
        }
        catch(Exception ex){_status.Text=ex.Message;}
    }

    private static (AiPrompt Prompt,Guid Group)? StoreDraft(Window owner,AiPromptLibrary library,AiPrompt? selected,Guid? group,string title,string? description,string text,bool copy,AiProcessingMode mode)
    {
        if(string.IsNullOrWhiteSpace(text))return null;
        AiPrompt result;Guid targetGroup;
        if(!copy&&selected is not null&&group is Guid existing)
        {
            result=selected with {Title=string.IsNullOrWhiteSpace(title)?selected.Title:title.Trim(), Description=description,Text=text,Mode=mode};targetGroup=existing;
            library.ReplacePrompt(result);
        }
        else
        {
            var accepted=ChoosePromptTarget(owner,library,title,group);
            if(accepted is not { } target)return null;
            result=library.AddPrompt(target.Group,target.Title,text,description,mode);targetGroup=target.Group;
        }
        library.Save(AiSettings.LibraryPath);
        return (result,targetGroup);
    }

    internal static void EditExecutedPrompt(Window owner,AiSelection selection)
    {
        AiPromptLibrary library;
        try{library=AiPromptLibrary.Load(AiSettings.LibraryPath);}
        catch(Exception ex){PcasaDialog.Show(owner,ex.Message,UiLanguage.T("Prompt-Editor"),MessageBoxButton.OK,MessageBoxImage.Error);return;}
        var selected=library.AllGroups().SelectMany(g=>g.Prompts).FirstOrDefault(p=>p.Id==selection.PromptId);
        var dialog=new Window{Title=UiLanguage.T("Prompt-Editor"),Owner=owner,Width=520,MinWidth=440,MinHeight=240,
            MaxHeight=Math.Max(260,SystemParameters.WorkArea.Height-70),SizeToContent=SizeToContent.Height,
            ResizeMode=ResizeMode.CanResizeWithGrip,WindowStartupLocation=WindowStartupLocation.CenterOwner,ShowInTaskbar=false};
        dialog.SetResourceReference(BackgroundProperty,"PcasaPanelBrush");dialog.SetResourceReference(ForegroundProperty,"PcasaTextBrush");
        var layout=new DockPanel{Margin=new Thickness(10)};
        dialog.Content=layout;
        var panel=new StackPanel();
        var title=new TextBox{Text=selection.PromptTitle??""};
        var description=new TextBox{Text=selection.PromptDescription??selected?.Description??"",AcceptsReturn=true,TextWrapping=TextWrapping.Wrap,MaxHeight=80,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
        var editor=new TextBox{Text=selection.PromptTemplate??selection.Request.Prompt,AcceptsReturn=true,TextWrapping=TextWrapping.Wrap,Height=130,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};AddPromptFields(panel,title,description,editor);
        var mode=selection.Mode;
        AddModeFields(panel,mode,value=>mode=value);
        void Save(bool copy)
        {
            try
            {
                var currentGroup=selected is null?null:library.AllGroups().FirstOrDefault(g=>g.Prompts.Any(p=>p.Id==selected.Id))?.Id;
                if(StoreDraft(dialog,library,selected,currentGroup,title.Text,description.Text,editor.Text,copy,mode) is null)return;
                dialog.DialogResult=true;
            }
            catch(Exception ex){PcasaDialog.Show(dialog,ex.Message,dialog.Title,MessageBoxButton.OK,MessageBoxImage.Error);}
        }
        var actions=PromptSaveButtons(()=>Save(false),()=>Save(true),()=>dialog.Close());
        DockPanel.SetDock(actions,Dock.Bottom);layout.Children.Add(actions);
        layout.Children.Add(new ScrollViewer{Content=panel,VerticalScrollBarVisibility=ScrollBarVisibility.Auto});
        dialog.ShowDialog();
    }
    internal static (Guid Group,string Title)? ChoosePromptTarget(Window owner,AiPromptLibrary library,string title,Guid? selected=null)
    {
        var dialog=new Window{Title="Prompt speichern",Width=440,SizeToContent=SizeToContent.Height,MaxHeight=SystemParameters.WorkArea.Height-70,
            Owner=owner,WindowStartupLocation=WindowStartupLocation.CenterOwner,ShowInTaskbar=false};
        dialog.SetResourceReference(BackgroundProperty,"PcasaPanelBrush");dialog.SetResourceReference(ForegroundProperty,"PcasaTextBrush");
        var panel=new StackPanel{Margin=new Thickness(12)};dialog.Content=new ScrollViewer{Content=panel,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
        var name=new TextBox{Text=title};panel.Children.Add(name);Guid? target=selected;
        foreach(var group in library.AllGroups())
            Radio(panel,"target",group.Title,group.Id==selected,()=>target=group.Id);
        var newGroup=new TextBox{Margin=new Thickness(0,4,0,4)};
        panel.Children.Add(new TextBlock{Text="Oder neues Thema:"});panel.Children.Add(newGroup);
        panel.Children.Add(Button("Speichern",()=>
        {
            if(string.IsNullOrWhiteSpace(name.Text))return;
            if(!string.IsNullOrWhiteSpace(newGroup.Text))target=library.AddGroup(newGroup.Text).Id;
            if(target is not null)dialog.DialogResult=true;
        }));
        return dialog.ShowDialog()==true&&target is Guid id?(id,name.Text.Trim()):null;
    }
    private string? Ask(string title,string initial)
    {
        var dialog=new Window{Title=title,Width=380,SizeToContent=SizeToContent.Height,Owner=this,
            WindowStartupLocation=WindowStartupLocation.CenterOwner,ShowInTaskbar=false};
        dialog.SetResourceReference(BackgroundProperty,"PcasaPanelBrush");dialog.SetResourceReference(ForegroundProperty,"PcasaTextBrush");
        var panel=new StackPanel{Margin=new Thickness(10)};dialog.Content=panel;
        var box=new TextBox{Text=initial};panel.Children.Add(box);
        panel.Children.Add(Button("Übernehmen",()=>{if(!string.IsNullOrWhiteSpace(box.Text))dialog.DialogResult=true;}));
        return dialog.ShowDialog()==true?box.Text.Trim():null;
    }
    private bool Confirm(string message)=>PcasaDialog.Show(this,message,Title,MessageBoxButton.YesNo,MessageBoxImage.Question)==MessageBoxResult.Yes;
    private void OfferStandardPrompts()
    {
        var marker=AiSettings.LibraryPath+".standard-offered";
        try
        {
            var seriesMarker=AiSettings.LibraryPath+".series-offered";
            if(File.Exists(marker))
            {
                if(File.Exists(seriesMarker))return;
                // Existing prompt libraries keep their changes and deletions.
                // Offer just the eight new templates once; the normal import
                // action remains available to restore any user-deleted entry.
                var supplied=AiStandardPrompts.Create().Groups.Single(g=>g.Title=="Mehrfachverarbeitung");
                if(supplied.Prompts.Any(p=>!_library.AllGroups().SelectMany(g=>g.Prompts).Any(existing=>existing.Id==p.Id))&&
                    Confirm("Neue Standard-Prompts für die Mehrbildverarbeitung importieren? Eigene Prompts bleiben unverändert.")&&
                    !ImportStandardPrompts(seriesOnly:true))return;
                File.WriteAllText(seriesMarker,"1");
                return;
            }
            if(Confirm(UiLanguage.T("Möchten Sie die mitgelieferten Standard-Prompts importieren? Eigene Prompts bleiben unverändert."))&&!ImportStandardPrompts())return;
            Directory.CreateDirectory(AiSettings.Profile);
            File.WriteAllText(marker,"1");
            File.WriteAllText(seriesMarker,"1");
        }
        catch(Exception ex){_status.Text=ex.Message;}
    }

    private bool ImportStandardPrompts(bool seriesOnly=false)
    {
        try
        {
            var added=AiStandardPrompts.ImportInto(_library,seriesOnly);
            _library.Save(AiSettings.LibraryPath);
            foreach(var group in _library.AllGroups())_expanded.Add(group.Id);
            RefreshGroups();
            if(LibraryOnly)_status.Text=UiLanguage.Format("{0} Standard-Prompts hinzugefügt.",added);
            return true;
        }
        catch(Exception ex){_status.Text=ex.Message;return false;}
    }

    private void Import()
    {
        var picker=new OpenFileDialog{Filter="Prompt-Bibliothek (*.json)|*.json"};
        if(picker.ShowDialog(this)==true)Mutate(()=>_library.Import(AiPromptLibrary.Load(picker.FileName)));
    }
    private void Export(AiPromptLibrary library)
    {
        var picker=new SaveFileDialog{Filter="Prompt-Bibliothek (*.json)|*.json",FileName="PCasa-Prompts.json"};
        if(picker.ShowDialog(this)==true)try{library.Save(picker.FileName);}catch(Exception ex){_status.Text=ex.Message;}
    }
    private void Accept()
    {
        if(_model is null||string.IsNullOrWhiteSpace(CurrentText))return;
        var mode=CurrentMode;
        var references=mode==AiProcessingMode.References?_referencePaths:[];
        try
        {
            if(_generated&&mode!=AiProcessingMode.Individual)throw new ArgumentException("Mehrbild-Prompts benötigen vorhandene Zielbilder.");
            AiSeriesPlan.ValidateSelection(mode,_provider,_model,_targetCount,references.Length);
        }
        catch(ArgumentException ex){_status.Text=ex.Message;return;}
        var template=CurrentText;
        var values=AiPromptParameters.EmptyValues(template);
        if(values.Count>0&&!AskParameters(template,values))return;
        var expanded=AiPromptParameters.Expand(template,values);
        var request=new AiImageRequest(_provider,_model,expanded,null,_aspect,_resolution,_quality);
        Selection=new(request,_draftOpen&&!string.IsNullOrWhiteSpace(_promptTitle.Text)?_promptTitle.Text.Trim():_selected?.Title,_generated,_selected?.Id,_selectedGroup,template,_draftOpen?_description.Text:_selected?.Description,mode,references);
        DialogResult=true;
    }
    private bool AskParameters(string template,Dictionary<string,string> values)
    {
        var dialog=new Window{Title=UiLanguage.T("Prompt-Parameter"),Width=480,SizeToContent=SizeToContent.Height,
            MaxHeight=SystemParameters.WorkArea.Height-70,Owner=this,WindowStartupLocation=WindowStartupLocation.CenterOwner,ShowInTaskbar=false};
        dialog.SetResourceReference(BackgroundProperty,"PcasaPanelBrush");dialog.SetResourceReference(ForegroundProperty,"PcasaTextBrush");
        var panel=new StackPanel{Margin=new Thickness(10)};
        var layout=new DockPanel{Margin=new Thickness(10)};
        panel.Margin=new Thickness(0);
        dialog.Content=layout;
        var inputs=new Dictionary<string,TextBox>(StringComparer.Ordinal);
        foreach(var (name,value) in values)
        {
            panel.Children.Add(new TextBlock{Text=name,Margin=new Thickness(0,2,0,1)});
            var input=new TextBox{Text=value,TextWrapping=TextWrapping.Wrap,AcceptsReturn=true,MaxHeight=100,
                VerticalScrollBarVisibility=ScrollBarVisibility.Auto,Margin=new Thickness(0,0,0,3)};
            inputs[name]=input;panel.Children.Add(input);
        }
        panel.Children.Add(new Separator());
        var show=new CheckBox{Content=UiLanguage.Current.Code=="en"?"Show prompt":"Prompt zeigen",IsChecked=_showPromptPreview};
        panel.Children.Add(show);
        var preview=new TextBlock{TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,2,0,5),
            Visibility=_showPromptPreview?Visibility.Visible:Visibility.Collapsed};
        panel.Children.Add(preview);
        void ChangePreview(){_showPromptPreview=show.IsChecked==true;preview.Visibility=_showPromptPreview?Visibility.Visible:Visibility.Collapsed;}
        show.Checked+=(_,_)=>ChangePreview();show.Unchecked+=(_,_)=>ChangePreview();
        var actions=new WrapPanel{HorizontalAlignment=HorizontalAlignment.Right};
        var confirm=new Button{Content=UiLanguage.T("Ausführen"),IsDefault=true,Margin=new Thickness(2)};
        actions.Children.Add(new Button{Content=UiLanguage.T("Abbrechen"),IsCancel=true,Margin=new Thickness(2)});
        actions.Children.Add(confirm);
        DockPanel.SetDock(actions,Dock.Bottom);layout.Children.Add(actions);
        layout.Children.Add(new ScrollViewer{Content=panel,VerticalScrollBarVisibility=ScrollBarVisibility.Auto});
        void Refresh()
        {
            var current=inputs.ToDictionary(p=>p.Key,p=>p.Value.Text,StringComparer.Ordinal);
            // The optional preview is the exact prompt that will be sent,
            // including deliberately omitted placeholder values.
            preview.Text=AiPromptParameters.Expand(template,current);
            confirm.IsEnabled=!string.IsNullOrWhiteSpace(preview.Text);
        }
        foreach(var input in inputs.Values)input.TextChanged+=(_,_)=>Refresh();
        confirm.Click+=(_,_)=>{if(confirm.IsEnabled)dialog.DialogResult=true;};
        dialog.Loaded+=(_,_)=>inputs.Values.First().Focus();
        Refresh();
        if(dialog.ShowDialog()!=true)return false;
        foreach(var (name,input) in inputs)values[name]=input.Text;
        return true;
    }

    private void SaveSettings()
    {
        try
        {
            if(_model is not null)_settings.Providers[_provider]=_settings.For(_provider) with {LastModel=_model};
            (_settings with {LastProvider=_provider,ExpandedGroups=_expanded.ToArray(),Left=Left,Top=Top,Width=ActualWidth,Height=ActualHeight,ShowPromptPreview=_showPromptPreview}).Save();
        }
        catch(Exception ex){PCasaDiagnostics.Write("AI.Settings",ex);}
    }
}
