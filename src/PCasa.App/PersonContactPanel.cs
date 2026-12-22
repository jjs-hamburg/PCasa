using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Documents;
using PCasa.App.Data;
using PCasa.App.Services;

namespace PCasa.App;

// One editable contact mask; the stable catalog person ID owns every
// local field. The form never creates an identity from an external record.
internal sealed class PersonContactPanel : UserControl
{
    private readonly PersonRegister.Details _person;
    private readonly PersonContactStore.State _initial;
    private readonly Dictionary<string,string> _genealogy;
    private readonly GedcomDocument.Person? _genealogyPerson;
    private readonly string _genealogyIdentity;
    private readonly bool _showContact;
    private readonly Func<Dictionary<string,ContactValue[]>,string,string,Dictionary<string,string>,HashSet<string>,Task> _save;
    private readonly Action _cancel;
    private Dictionary<string,ContactValue[]> _values;
    private Dictionary<string,string> _accepted;
    private readonly HashSet<string> _resolved=new(StringComparer.Ordinal);
    private string? _nameChoice;
    private readonly List<ToggleButton> _nameChoices=new();
    private StackPanel? _nameConflictPanel;
    private readonly Dictionary<string,string> _selectedKinds=new(StringComparer.Ordinal);
    private readonly StackPanel _root=new();
    private Panel _section=null!;
    private readonly List<Action> _collect=new();
    private readonly Button _saveButton=new(){MinWidth=90,IsEnabled=false};
    private readonly Button _cancelButton=new(){MinWidth=90,IsEnabled=false,Margin=new Thickness(6,0,0,0)};
    private string _given,_family;
    private bool _building,_saving,_nameResolved;
    public bool Dirty{get;private set;}
    public PersonContactPanel(PersonRegister.Details person,PersonContactStore.State state,Dictionary<string,string> genealogy,
        GedcomDocument.Person? genealogyPerson,string genealogyIdentity,
        Func<Dictionary<string,ContactValue[]>,string,string,Dictionary<string,string>,HashSet<string>,Task> save,Action cancel,bool showContact=true,string shadowStrength="Aus")
    {
        _person=person;_initial=state;_genealogy=genealogy;_genealogyPerson=genealogyPerson;_genealogyIdentity=genealogyIdentity;
        _save=save;_cancel=cancel;_showContact=showContact;
        _values=new(state.Values,StringComparer.Ordinal);_accepted=new(state.AcceptedGedcom,StringComparer.Ordinal);
        var parts=PersonName.PartsForTag(person.Tag,person.GivenName,person.FamilyName);
        _given=parts.Given;_family=parts.Family;
        _nameResolved=PersonName.Consistent(person.Tag,person.GivenName,person.FamilyName)||
            string.IsNullOrWhiteSpace(person.GivenName)&&string.IsNullOrWhiteSpace(person.FamilyName);
        // The form owns its palette; a textured background or theme change
        // cannot change the contrast of labels and editable values.
        SolidColorBrush Color(byte r,byte g,byte b)=>new(System.Windows.Media.Color.FromRgb(r,g,b));
        Resources["PcasaTextBrush"]=Color(35,38,41);
        Resources["PcasaMutedTextBrush"]=Color(85,89,93);
        Resources["PcasaPanelBrush"]=Color(220,221,222);
        Resources["PcasaPanelAltBrush"]=Brushes.White;
        Resources["PcasaTopBrush"]=Color(225,227,229);
        Resources["PcasaDividerBrush"]=Color(166,170,174);
        Resources["PcasaHoverBrush"]=Color(216,231,243);
        Resources["PcasaSelectionBrush"]=Color(191,219,240);
        TextElement.SetForeground(_root,(Brush)Resources["PcasaTextBrush"]);
        // Buttons use the native control chrome rather than the application
        // template's statically bound, theme-specific depth gradient.
        foreach(var type in new[]{typeof(Button),typeof(ToggleButton)})
        {
            var style=new Style(type);
            style.Setters.Add(new Setter(Control.ForegroundProperty,Resources["PcasaTextBrush"]));
            style.Setters.Add(new Setter(Control.BackgroundProperty,Resources["PcasaTopBrush"]));
            style.Setters.Add(new Setter(Control.BorderBrushProperty,Resources["PcasaDividerBrush"]));
            style.Setters.Add(new Setter(Control.PaddingProperty,new Thickness(8,3,8,3)));
            Resources[type]=style;
        }
        var card=new Grid{Margin=new Thickness(0,0,shadowStrength=="Aus"?0:16,shadowStrength=="Aus"?0:16)};
        card.Children.Add(new ContactCardBackground(shadowStrength,(Brush)Resources["PcasaPanelBrush"]));
        _root.Margin=new Thickness(16);
        card.Children.Add(_root);
        Content=card;HorizontalAlignment=HorizontalAlignment.Left;HorizontalContentAlignment=HorizontalAlignment.Stretch;
        MaxWidth=_showContact?920:460;
        _saveButton.Content=UiLanguage.T("Speichern");_cancelButton.Content=UiLanguage.T("Abbrechen");
        _saveButton.Click+=async (_,_)=>await SaveAsync();
        _cancelButton.Click+=(_,_)=>{if(!_saving)_cancel();};
        Build();
    }
    private sealed class ContactCardBackground(string shadowStrength,Brush fill):FrameworkElement
    {
        protected override void OnRender(DrawingContext dc)
        {
            if(ActualWidth<=0||ActualHeight<=0)return;
            var bounds=new Rect(RenderSize);
            Controls.BrowseGallerySurface.DrawThumbnailShadow(dc,bounds,shadowStrength,12);
            dc.DrawRoundedRectangle(fill,null,bounds,12,12);
        }
    }

    public void MarkSaved(){Dirty=false;_saveButton.IsEnabled=false;_cancelButton.IsEnabled=false;}
    private void Changed()
    {
        if(_building)return;
        Dirty=true;_saveButton.IsEnabled=!_saving;_cancelButton.IsEnabled=!_saving;
    }
    private void Collect(){foreach(var read in _collect)read();}
    private void Rebuild(){Collect();Build();Changed();}
    private static string Label(string key)=>key switch
    {
        "N"=>"Name","ORG"=>"Firma","TITLE"=>"Position","EMAIL"=>"E-Mail","TEL"=>"Telefon","ADR"=>"Adresse",
        "URL"=>"Website","BDAY"=>"Geburtstag","BIRTHPLACE"=>"Geburtsort","DEATHDATE"=>"Sterbedatum","DEATHPLACE"=>"Sterbeort","NOTE"=>"Notizen",_=>key
    };
    private TextBox Input(string value,bool multiline=false)
    {
        var box=new TextBox{Text=value,Margin=new Thickness(0,2,0,5),MinWidth=60,MinHeight=25};
        if(multiline){box.AcceptsReturn=true;box.TextWrapping=TextWrapping.Wrap;box.MinHeight=55;box.VerticalScrollBarVisibility=ScrollBarVisibility.Auto;}
        box.TextChanged+=(_,_)=>Changed();return box;
    }
    private void FieldRow(string label,FrameworkElement box,Panel? parent=null,bool reserved=false)
    {
        var row=new Grid{Margin=new Thickness(0,1,reserved?0:31,1)};
        row.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(120)});
        row.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(2,GridUnitType.Star)});
        var caption=Caption(label);caption.TextWrapping=TextWrapping.Wrap;caption.VerticalAlignment=VerticalAlignment.Center;caption.Margin=new Thickness(0,0,8,0);
        row.Children.Add(caption);Grid.SetColumn(box,1);row.Children.Add(box);(parent??_section).Children.Add(row);
    }
    private static TextBlock Caption(string label)=>new(){Text=UiLanguage.T(label),FontWeight=FontWeights.Normal,Margin=new Thickness(0,4,0,1)};
    private static string Display(string key,string value)=>key is "BDAY" or "DEATHDATE"
        ?(ContactProfile.IsFullCalendarDate(value)?PersonDateFormatting.CardDav(value,UiLanguage.Current.Code):PersonDateFormatting.Gedcom(value,UiLanguage.Current.Code))
        :value;
    private static string ReadDate(string current,string original)
    {
        if(current==Display("BDAY",original))return original;
        if(current.Trim().Length==0)return "";
        // A date may be a year, month/year, interval, approximate date
        // or a textual genealogical expression. Keep it as entered when
        // it cannot be normalized to an exact calendar day.
        return ContactProfile.NormalizeDate(current);
    }
    private void Choice(string description,string left,string right,Action useLeft,Action useRight)
    {
        _section.Children.Add(new TextBlock{Text="⚠ "+description,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,3,0,2)});
        var row=new WrapPanel{Margin=new Thickness(0,0,0,6)};
        void Add(string text,Action action)
        {
            var b=new Button{Content=text,Margin=new Thickness(0,0,5,0),Padding=new Thickness(6,3,6,3)};
            b.Click+=(_,_)=>{try{Collect();action();Build();Changed();}catch(Exception ex){PcasaDialog.Show(Window.GetWindow(this),ex.Message,"PCasa",MessageBoxButton.OK,MessageBoxImage.Warning);}};
            row.Children.Add(b);
        }
        Add(left,useLeft);Add(right,useRight);_section.Children.Add(row);
    }
    private void ClearNameChoice()
    {
        if(_nameChoice is null)return;
        _nameChoice=null;_resolved.Remove("N");_resolved.Remove("N:both");
        foreach(var b in _nameChoices)b.IsChecked=false;
        if(_nameConflictPanel is not null)_nameConflictPanel.Visibility=Visibility.Visible;
    }

    private void NameConflictChoice()
    {
        var conflictPanel=new StackPanel{Visibility=_resolved.Contains("N")?Visibility.Collapsed:Visibility.Visible};
        _nameConflictPanel=conflictPanel;
        conflictPanel.Children.Add(new TextBlock{Text="⚠ "+UiLanguage.T("Die Namen in PCasa und CardDAV unterscheiden sich. Welcher Name soll übernommen werden?"),
            TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,3,0,2)});
        var row=new WrapPanel{Margin=new Thickness(0,0,0,6)};
        void Add(string choice,string label)
        {
            var b=new ToggleButton{Content=label,IsChecked=_nameChoice==choice,Margin=new Thickness(0,0,5,3),
                Padding=new Thickness(6,3,6,3)};
            b.Click+=(_,_) =>
            {
                try
                {
                    Collect();
                    _nameChoice=choice;
                    _resolved.Add("N");_resolved.Remove("N:both");
                    if(choice=="both")_resolved.Add("N:both");
                    (_given,_family)=choice=="remote"?PersonName.PartsForTag(_initial.CardNameCandidate):
                        PersonName.PartsForTag(_person.Tag,_person.GivenName,_person.FamilyName);
                    _nameResolved=true;
                    Build();Changed();
                }
                catch(Exception ex){PcasaDialog.Show(Window.GetWindow(this),ex.Message,"PCasa",MessageBoxButton.OK,MessageBoxImage.Warning);}
            };
            _nameChoices.Add(b);row.Children.Add(b);
        }
        Add("local","PCasa: "+_person.Tag);
        Add("remote","CardDAV: "+_initial.CardNameCandidate);
        Add("both",UiLanguage.T("Beide Namen beibehalten"));
        conflictPanel.Children.Add(row);_section.Children.Add(conflictPanel);
    }

    private void Build()
    {
        _building=true;
        try
        {
            _root.Children.Clear();_collect.Clear();_nameChoices.Clear();_nameConflictPanel=null;
            var columns=new Grid();
            columns.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
            columns.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
            var left=new StackPanel{Margin=new Thickness(0,0,12,0)};
            var right=new StackPanel{Margin=new Thickness(12,0,0,0)};
            Grid.SetColumn(right,1);columns.Children.Add(left);columns.Children.Add(right);_root.Children.Add(columns);
            _section=left;
            var given=Input(_given);FieldRow("Vorname",given);
            var family=Input(_family);FieldRow("Nachname",family);
            given.TextChanged+=(_,_)=>{if(!_building){_nameResolved=true;ClearNameChoice();}};
            family.TextChanged+=(_,_)=>{if(!_building){_nameResolved=true;ClearNameChoice();}};
            _collect.Add(()=>{_given=given.Text.Trim();_family=family.Text.Trim();});
            if(!_nameResolved)
            {
                var other=PersonName.Compose(_person.GivenName,_person.FamilyName);
                Choice(UiLanguage.T("Namensangaben stimmen nicht überein."),
                    _person.Tag,other,
                    ()=>{(_given,_family)=PersonName.PartsForTag(_person.Tag);_nameResolved=true;},
                    ()=>{_given=_person.GivenName??"";_family=_person.FamilyName??"";_nameResolved=true;});
            }
            if(_showContact&&_initial.CardConflicts.Contains("N"))
                NameConflictChoice();
            Scalar("BDAY");GenealogyConflict("BDAY");
            Scalar("DEATHDATE");GenealogyConflict("DEATHDATE");
            if(_showContact)
            {
                CardConflict("BDAY");
                Organisation();CardConflict("ORG");
                Scalar("TITLE");CardConflict("TITLE");
                Multi("EMAIL");CardConflict("EMAIL");Multi("TEL");CardConflict("TEL");
                _section=right;
                Multi("ADR");CardConflict("ADR");
                Scalar("URL");CardConflict("URL");Scalar("NOTE",true);CardConflict("NOTE");CardConflict("PHOTO");
            }
            else
            {
                right.Visibility=Visibility.Collapsed;
                columns.ColumnDefinitions[1].Width=new GridLength(0);
            }
            var buttons=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right,Margin=new Thickness(0,10,0,8)};
            // Detach reusable buttons before rebuilding their containing row.
            if(_saveButton.Parent is Panel old)old.Children.Remove(_saveButton);
            if(_cancelButton.Parent is Panel oldCancel)oldCancel.Children.Remove(_cancelButton);
            buttons.Children.Add(_saveButton);buttons.Children.Add(_cancelButton);_root.Children.Add(buttons);
            _saveButton.IsEnabled=Dirty&&!_saving;_cancelButton.IsEnabled=Dirty&&!_saving;
        }
        finally{_building=false;}
    }
    private void Scalar(string key,bool multiline=false)
    {
        var existing=ContactProfile.Get(_values,key);var original=ContactProfile.Scalar(_values,key);
        var box=Input(Display(key,original),multiline);FieldRow(Label(key),box);
        _collect.Add(()=>
        {
            string value=key is "BDAY" or "DEATHDATE"?ReadDate(box.Text,original):box.Text.Trim();
            if(value==original)return;
            if(value.Length==0){if(existing.Length<=1)_values.Remove(key);else _values[key]=existing.Skip(1).ToArray();}
            else _values[key]=new[]{new ContactValue(existing.FirstOrDefault()?.Prefix??key,new[]{value})}.Concat(existing.Skip(1)).ToArray();
        });
        if(key is "BDAY" or "DEATHDATE")
        {
            var raw=key=="BDAY"?_genealogyPerson?.Birth.Date:_genealogyPerson?.Death.Date;
            if(!string.IsNullOrWhiteSpace(raw)&&!_genealogy.ContainsKey(key))
                _section.Children.Add(new TextBlock{Text="GEDCOM: "+PersonDateFormatting.Gedcom(raw,UiLanguage.Current.Code),TextWrapping=TextWrapping.Wrap});
        }
    }
    private void Organisation()
    {
        var existing=ContactProfile.Get(_values,"ORG");var value=existing.FirstOrDefault();
        var parts=value?.Parts??Array.Empty<string>();
        string At(int i)=>i<parts.Length?parts[i]:"";
        var company=Input(At(0));FieldRow("Firma",company);
        var department=Input(At(1));FieldRow("Abteilung",department);
        _collect.Add(()=>
        {
            if(company.Text==At(0)&&department.Text==At(1))return;
            var p=parts.ToList();while(p.Count<2)p.Add("");p[0]=company.Text.Trim();p[1]=department.Text.Trim();
            if(p.All(string.IsNullOrWhiteSpace)){if(existing.Length<=1)_values.Remove("ORG");else _values["ORG"]=existing.Skip(1).ToArray();}
            else _values["ORG"]=new[]{new ContactValue(value?.Prefix??"ORG",p.ToArray())}.Concat(existing.Skip(1)).ToArray();
        });
    }
    private static string Kind(string prefix)
    {
        return ContactProfile.ContactKind(prefix);
    }
    private void Multi(string key)
    {
        // The combo selects a category, not the type of the current value.
        // Keep the entire vCard group in the draft; switching views never
        // rewrites the prefixes, deletes hidden rows or marks the form dirty.
        var values=ContactProfile.Get(_values,key).ToList();
        var types=new[]{("HOME","Privat"),("WORK","Geschäftlich"),("CELL","Mobiltelefon"),("","Sonstige")}.Where(t=>key=="TEL"||t.Item1!="CELL").ToArray();
        string Category(string prefix)
        {
            var kind=Kind(prefix);
            return types.Any(t=>t.Item1==kind)?kind:"";
        }
        var active=_selectedKinds.GetValueOrDefault(key,values.Count==0?"HOME":Category(values[0].Prefix));
        if(!types.Any(t=>t.Item1==active))active=types[0].Item1;
        var heading=new DockPanel{Margin=new Thickness(0,4,0,0)};
        var add=new Button{Content="+",Width=25,Height=23,HorizontalAlignment=HorizontalAlignment.Right};
        DockPanel.SetDock(add,Dock.Right);heading.Children.Add(add);heading.Children.Add(Caption(Label(key)));_section.Children.Add(heading);
        var combo=new ComboBox{ItemsSource=types.Select(t=>UiLanguage.T(t.Item2)).ToArray(),SelectedIndex=Array.FindIndex(types,t=>t.Item1==active),HorizontalAlignment=HorizontalAlignment.Stretch,Margin=new Thickness(0,2,0,3)};
        FieldRow("Typ",combo);
        var rows=new StackPanel();_section.Children.Add(rows);
        var readers=new List<(int Index,Func<ContactValue?> Read)>();
        void Row(ContactValue item,int index)
        {
            var outer=new DockPanel{Margin=new Thickness(0,0,0,4)};
            var remove=new Button{Width=25,Height=25,VerticalAlignment=VerticalAlignment.Top,Margin=new Thickness(6,2,0,0)};
            remove.SetResourceReference(FrameworkElement.StyleProperty,"PcasaSearchClearButtonStyle");
            DockPanel.SetDock(remove,Dock.Right);outer.Children.Add(remove);
            var body=new StackPanel();outer.Children.Add(body);rows.Children.Add(outer);
            var parts=item.Parts.ToList();var fields=new List<TextBox>();
            if(key=="ADR")
            {
                while(parts.Count<7)parts.Add("");
                var names=new[]{"Postfach","Adresszusatz","Straße","Ort","Bundesland oder Region","Postleitzahl","Land"};
                for(int i=0;i<7;i++){var box=Input(parts[i]);FieldRow(names[i],box,body,reserved:true);fields.Add(box);}
            }
            else{var box=Input(parts.FirstOrDefault()??"");FieldRow("",box,body,reserved:true);fields.Add(box);}
            bool removed=false;
            remove.Click+=(_,_)=>{removed=true;rows.Children.Remove(outer);Changed();};
            readers.Add((index,()=>
            {
                if(removed)return null;
                var next=fields.Select(f=>f.Text.Trim()).ToArray();
                if(next.All(string.IsNullOrWhiteSpace))return null;
                if(key=="ADR"&&parts.Count>7)next=next.Concat(parts.Skip(7)).ToArray();
                // Preserve exact original spelling and parameters for an
                // unedited row, including custom labels and group identifiers.
                if(fields.Select(f=>f.Text).SequenceEqual(parts.Take(fields.Count)))return item;
                return new ContactValue(item.Prefix,next);
            }));
        }
        ContactValue Empty()=>new(ContactProfile.ChangeContactKind(key,active),key=="ADR"?Enumerable.Repeat("",7).ToArray():new[]{""});
        void CollectRows()
        {
            // Replace visible entries at their original positions. Hidden
            // categories and the relative order of unchanged entries survive.
            var changes=readers.Where(r=>r.Index>=0).ToDictionary(r=>r.Index,r=>r.Read());
            var next=values.Select((v,i)=>changes.TryGetValue(i,out var changed)?changed:v)
                .Concat(readers.Where(r=>r.Index<0).Select(r=>r.Read()))
                .Where(v=>v is not null).Cast<ContactValue>().ToList();
            values=next;
        }
        void ShowRows()
        {
            rows.Children.Clear();readers.Clear();
            for(int i=0;i<values.Count;i++)
                if(Category(values[i].Prefix)==active)Row(values[i],i);
            if(readers.Count==0)Row(Empty(),-1);
        }
        ShowRows();
        combo.SelectionChanged+=(_,_) =>
        {
            if(combo.SelectedIndex<0||combo.SelectedIndex>=types.Length)return;
            var next=types[combo.SelectedIndex].Item1;
            if(next==active)return;
            CollectRows();active=next;_selectedKinds[key]=active;ShowRows();
        };
        add.Click+=(_,_)=>{Row(Empty(),-1);Changed();};
        _collect.Add(()=>
        {
            CollectRows();
            if(values.Count==0)_values.Remove(key);else _values[key]=values.ToArray();
            // A rebuild follows Collect; otherwise keep row indexes current.
            ShowRows();
        });
    }
    private void GenealogyConflict(string key)
    {
        if(!_genealogy.TryGetValue(key,out var external))return;
        var local=ContactProfile.Scalar(_values,key);
        if(local.Length==0||local==external)return;
        var receiptKey=_genealogyIdentity+":"+key;
        if(_accepted.GetValueOrDefault(receiptKey)==ContactProfile.GedcomReceipt(local,external))return;
        Choice(UiLanguage.T("Abweichende GEDCOM-Angabe"),
            (_showContact?"PCasa / CardDAV: ":"PCasa: ")+Display(key,local),"GEDCOM: "+Display(key,external),
            ()=>_accepted[receiptKey]=ContactProfile.GedcomReceipt(ContactProfile.Scalar(_values,key),external),
            ()=>{ContactProfile.SetScalar(_values,key,external);_accepted.Remove(receiptKey);});
    }
    private void CardConflict(string key)
    {
        if(!_initial.CardConflicts.Contains(key)||_resolved.Contains(key))return;
        var remote=ContactProfile.Get(_initial.CardCandidates,key);
        if(key=="PHOTO")
        {
            var photos=new WrapPanel();
            void Preview(string label,ContactValue[] items)
            {
                var column=new StackPanel{Margin=new Thickness(0,0,8,0)};
                column.Children.Add(new TextBlock{Text=label});
                var bitmap=PersonPhotoPreview.Load(items.Select(ContactPhoto.Read).FirstOrDefault(b=>b is not null));
                if(bitmap is not null)column.Children.Add(new Image{Source=bitmap,Width=72,Height=96,Stretch=System.Windows.Media.Stretch.Uniform});
                else column.Children.Add(new TextBlock{Text=UiLanguage.T(items.Length==0?"Kein Foto":"Vorschau nicht verfügbar")});
                photos.Children.Add(column);
            }
            Preview("PCasa",ContactProfile.Get(_values,key));Preview("CardDAV",remote);
            _section.Children.Add(photos);
            Choice(UiLanguage.T("Gleichzeitige Änderungen in PCasa und CardDAV."),
                "PCasa","CardDAV",()=>_resolved.Add(key),()=>{if(remote.Length==0)_values.Remove(key);else _values[key]=remote;_resolved.Add(key);});
            return;
        }
        string Describe(ContactValue[] items)=>string.Join(" · ",items.SelectMany(i=>i.Parts).Where(v=>!string.IsNullOrWhiteSpace(v)));
        Choice(UiLanguage.T("Gleichzeitige Änderungen in PCasa und CardDAV."),
            "PCasa: "+Describe(ContactProfile.Get(_values,key)),"CardDAV: "+Describe(remote),
            ()=>_resolved.Add(key),()=>{if(remote.Length==0)_values.Remove(key);else _values[key]=remote;_resolved.Add(key);});
    }
    private async Task SaveAsync()
    {
        if(_saving||!Dirty)return;
        try
        {
            Collect();
            if(!_nameResolved)throw new InvalidOperationException(UiLanguage.T("Namensangaben stimmen nicht überein."));
            _saving=true;_root.IsEnabled=false;
            await _save(new(_values,StringComparer.Ordinal),_given,_family,new(_accepted,StringComparer.Ordinal),new(_resolved,StringComparer.Ordinal));
            MarkSaved();
        }
        catch(OperationCanceledException){}
        catch(Exception ex){PcasaDialog.Show(Window.GetWindow(this),ex.Message,"PCasa",MessageBoxButton.OK,MessageBoxImage.Error);}
        finally{_saving=false;_root.IsEnabled=true;_saveButton.IsEnabled=Dirty;_cancelButton.IsEnabled=Dirty;}
    }
}
