using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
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
        Func<Dictionary<string,ContactValue[]>,string,string,Dictionary<string,string>,HashSet<string>,Task> save,Action cancel,bool showContact=true)
    {
        _person=person;_initial=state;_genealogy=genealogy;_genealogyPerson=genealogyPerson;_genealogyIdentity=genealogyIdentity;
        _save=save;_cancel=cancel;_showContact=showContact;
        _values=new(state.Values,StringComparer.Ordinal);_accepted=new(state.AcceptedGedcom,StringComparer.Ordinal);
        var parts=PersonName.PartsForTag(person.Tag,person.GivenName,person.FamilyName);
        _given=parts.Given;_family=parts.Family;
        _nameResolved=PersonName.Consistent(person.Tag,person.GivenName,person.FamilyName)||
            string.IsNullOrWhiteSpace(person.GivenName)&&string.IsNullOrWhiteSpace(person.FamilyName);
        Content=_root;HorizontalAlignment=HorizontalAlignment.Stretch;HorizontalContentAlignment=HorizontalAlignment.Stretch;
        _saveButton.Content=UiLanguage.T("Speichern");_cancelButton.Content=UiLanguage.T("Abbrechen");
        _saveButton.Click+=async (_,_)=>await SaveAsync();
        _cancelButton.Click+=(_,_)=>{if(!_saving)_cancel();};
        Build();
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
    private void FieldRow(string label,TextBox box,Panel? parent=null)
    {
        var row=new Grid{Margin=new Thickness(0,1,0,1)};
        row.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
        row.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(2,GridUnitType.Star)});
        var caption=Caption(label);caption.TextWrapping=TextWrapping.Wrap;caption.VerticalAlignment=VerticalAlignment.Center;caption.Margin=new Thickness(0,0,8,0);
        row.Children.Add(caption);Grid.SetColumn(box,1);row.Children.Add(box);(parent??_section).Children.Add(row);
    }
    private static TextBlock Caption(string label)=>new(){Text=UiLanguage.T(label),FontWeight=FontWeights.SemiBold,Margin=new Thickness(0,4,0,1)};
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
    }

    private void NameConflictChoice()
    {
        _section.Children.Add(new TextBlock{Text="⚠ "+UiLanguage.T("Die Namen in PCasa und CardDAV unterscheiden sich. Welcher Name soll übernommen werden?"),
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
        _section.Children.Add(row);
    }

    private void Build()
    {
        _building=true;
        try
        {
            _root.Children.Clear();_collect.Clear();_nameChoices.Clear();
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
                Scalar("URL");CardConflict("URL");Scalar("NOTE",true);CardConflict("NOTE");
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
        var values=ContactProfile.Get(_values,key).ToList();
        var heading=new DockPanel{Margin=new Thickness(0,4,0,0)};
        var add=new Button{Content="+",Width=25,Height=23,HorizontalAlignment=HorizontalAlignment.Right};
        DockPanel.SetDock(add,Dock.Right);heading.Children.Add(add);heading.Children.Add(Caption(Label(key)));_section.Children.Add(heading);
        var rows=new StackPanel();_section.Children.Add(rows);
        var readers=new List<Func<ContactValue?>>();
        void Row(ContactValue item)
        {
            var outer=new DockPanel{Margin=new Thickness(0,0,0,4)};
            var remove=new Button{Content="×",Width=25,Height=25,VerticalAlignment=VerticalAlignment.Top,Margin=new Thickness(6,2,0,0)};
            DockPanel.SetDock(remove,Dock.Right);outer.Children.Add(remove);
            var body=new StackPanel();outer.Children.Add(body);rows.Children.Add(outer);
            var types=new[]{("HOME","Privat"),("WORK","Geschäftlich"),("CELL","Mobiltelefon"),("","Sonstige")}.Where(t=>key=="TEL"||t.Item1!="CELL").ToArray();
            var combo=new ComboBox{ItemsSource=types.Select(t=>UiLanguage.T(t.Item2)).ToArray(),SelectedIndex=Math.Max(0,Array.FindIndex(types,t=>t.Item1==Kind(item.Prefix))),Width=145,HorizontalAlignment=HorizontalAlignment.Left,Margin=new Thickness(0,2,0,3)};
            var oldKind=Kind(item.Prefix);
            var selectedKind=oldKind;
            // Keep the accepted selection in the row model, not in the
            // popup's transient selected-index state when the form collects.
            combo.SelectionChanged+=(_,_)=>{if(combo.SelectedIndex>=0&&combo.SelectedIndex<types.Length)
                {selectedKind=types[combo.SelectedIndex].Item1;Changed();}};
            body.Children.Add(combo);
            var parts=item.Parts.ToList();var fields=new List<TextBox>();
            if(key=="ADR")
            {
                while(parts.Count<7)parts.Add("");
                var names=new[]{"Postfach","Adresszusatz","Straße","Ort","Bundesland oder Region","Postleitzahl","Land"};
                for(int i=0;i<7;i++){var box=Input(parts[i]);FieldRow(names[i],box,body);fields.Add(box);}
            }
            else{var box=Input(parts.FirstOrDefault()??"");body.Children.Add(box);fields.Add(box);}
            bool removed=false;
            remove.Click+=(_,_)=>{removed=true;rows.Children.Remove(outer);Changed();};
            readers.Add(()=>
            {
                if(removed)return null;
                var next=fields.Select(f=>f.Text.Trim()).ToArray();
                if(next.All(string.IsNullOrWhiteSpace))return null;
                if(key=="ADR"&&parts.Count>7)next=next.Concat(parts.Skip(7)).ToArray();
                var kind=selectedKind;
                // Keep all original vCard parameters unless the user
                // deliberately changed the classification.
                var prefix=kind==oldKind?item.Prefix:ContactProfile.ChangeContactKind(item.Prefix,kind);
                return new ContactValue(prefix,next);
            });
        }
        foreach(var value in values)Row(value);
        if(values.Count==0)Row(new ContactValue(key,key=="ADR"?Enumerable.Repeat("",7).ToArray():new[]{""}));
        add.Click+=(_,_)=>{Row(new ContactValue(key,key=="ADR"?Enumerable.Repeat("",7).ToArray():new[]{""}));Changed();};
        _collect.Add(()=>
        {
            var next=readers.Select(r=>r()).Where(v=>v is not null).Cast<ContactValue>().ToArray();
            if(next.Length==0)_values.Remove(key);else _values[key]=next;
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
