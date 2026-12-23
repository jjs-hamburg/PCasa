using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using PCasa.App;
using PCasa.App.Data;

internal static class PersonRegisterFlow
{
    internal static void Run(MainWindow main)
    {
        if(main.FindName("GalleryAttributePeopleMenu") is not MenuItem {Visibility:Visibility.Visible}||
            main.FindName("PersonRegisterMenuItem") is not null)
            throw new Exception("Person filter must stay available; old Options register must disappear.");
        VerifyFolderMode(main);
        var root=Path.Combine(Path.GetTempPath(),"pcasa-register-smoke-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var db=new LocalDatabase(Path.Combine(root,"catalog.db"));
        db.Initialize();
        var folders=new FolderRepository(db);folders.Add(root);
        var owner=folders.GetAll().Single().Id;
        var catalog=new FaceCatalogRepository(db);
        catalog.SetFolderEnabled(owner,root,true);
        using(var c=db.OpenConnection())
        for(int i=1;i<=2;i++)
        {
            using var cmd=c.CreateCommand();
            cmd.CommandText="""
                INSERT INTO images(id,folder_id,local_path,canonical_path,file_name,extension,
                    file_size,modified_utc_ticks,width,height,thumbnail_path,indexed_utc)
                VALUES($id,$owner,$path,$path,$name,'.jpg',1,1,100,100,'','now')
                """;
            cmd.Parameters.AddWithValue("$id",i);cmd.Parameters.AddWithValue("$owner",owner);
            cmd.Parameters.AddWithValue("$path",Path.Combine(root,i+".jpg"));
            cmd.Parameters.AddWithValue("$name",i+".jpg");cmd.ExecuteNonQuery();
            var vector=Enumerable.Repeat(i==1?1f/16:-1f/16,256).ToArray();
            if(!catalog.TryComplete(catalog.TryBegin(i)!,"test",new byte[32],
                new[]{new FaceCatalogRepository.Observation(.1,.1,.5,.5,.9,vector)}))
                throw new Exception("Failed to seed recognized face.");
        }
        var ops=new FacePersonOperations(db);
        var people=ops.People(known:false);
        if(people.Count!=2)throw new Exception("Fixture needs two independent people.");
        var known=ops.Register("Anna","Anna",null,people[0].Id);
        var unknown=people[1].Id;
        // A person classified from existing metadata alone has no crop.
        new PersonTagOperations(db).Set("Zora",true);
        using(var c=db.OpenConnection())using(var cmd=c.CreateCommand())
        {
            cmd.CommandText="INSERT INTO image_tags VALUES(1,'Zora',1)";
            cmd.ExecuteNonQuery();
        }
        var tagOnly=ops.People(known:true).Single(p=>p.Tag=="Zora").Id;
        var host=new Window{Owner=main,Width=320,Height=600,ShowInTaskbar=false};
        var type=typeof(MainWindow).Assembly.GetType("PCasa.App.PersonRegisterPanel")!;
        var panel=(UserControl)Activator.CreateInstance(type,
            new object?[]{db,Array.Empty<long>(),false,host,false,null,true,0,null,true})!;
        host.Content=panel;
        const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic;
        var alphabet=(UniformGrid)type.GetField("_alphabet",flags)!.GetValue(panel)!;
        var tiles=(UniformGrid)type.GetField("_tiles",flags)!.GetValue(panel)!;
        var close=type.GetMethod("ClosePanel")!;
        Button Letter(string value)=>alphabet.Children.OfType<Button>().Single(b=>Equals(b.Content,value));
        try
        {
            host.Show();
            var load=(Task)type.GetMethod("RefreshAsync")!.Invoke(panel,null)!;
            PumpUntil(()=>load.IsCompleted,"Register refresh did not complete.");
            load.GetAwaiter().GetResult();
            if(!Letter("A").IsEnabled||alphabet.Children.OfType<Button>().Any(b=>Equals(b.Content,"?")))
                throw new Exception("Named register must not expose the old unknown-face queue.");
            // Alpha.145 separates view filters from workflows. Check both
            // the removal of the old entries and their new root commands.
            foreach(var name in new[]{"GalleryAttributeFacesUnknownMenu","GalleryAttributeFacesPendingMenu","GalleryAttributeFacesIgnoredMenu","GalleryAttributeResumeFacesMenu"})
                if(main.FindName(name) is not null)throw new Exception("Workflow still exposed as gallery filter: "+name);
            if(main.FindName("GalleryAttributeFacesMenu") is not MenuItem {Tag:"Faces"}||
                main.FindName("FaceRecognitionRootMenu") is not MenuItem faceMenu||
                !faceMenu.Items.OfType<MenuItem>().Select(item=>item.Tag).OfType<string>().ToHashSet()
                    .SetEquals(new[]{"Recognize","FacesUnknown","FacesPending","Faces","FacesIgnored"})||
                main.FindName("FaceOpenRequestsMenu") is not MenuItem requests||!faceMenu.Items.Contains(requests))
                throw new Exception("Face work menu must expose every workflow and open requests; retain the Faces view filter.");
            var allButton=Letter(PCasa.App.Services.UiLanguage.T("Alle"));
            if(!allButton.IsEnabled)throw new Exception("All-person directory missing.");
            allButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(()=>tiles.Children.OfType<ToggleButton>().Select(x=>x.Tag).ToHashSet().SetEquals(new object[]{known,tagOnly}),"All named people not rendered or review groups leaked.");
            IReadOnlyCollection<long> Selected()=>(IReadOnlyCollection<long>)type.GetProperty("Selection")!.GetValue(panel)!;
            var count=(TextBlock)type.GetField("_count",flags)!.GetValue(panel)!;
            if(new FacePersonFilter(db).ImagesWithFaces(filter:"FacesUnknown").Count!=1||
                new FacePersonFilter(db).ImagesWithFaces(filter:"FacesPending").Count!=1)
                throw new Exception("Removed register queue must remain discoverable by the face workflow queries.");
            var pickerType=typeof(MainWindow).Assembly.GetType("PCasa.App.FaceGroupNameWindow")!;
            var picker=(Window)Activator.CreateInstance(pickerType,new object?[]{db,"Anna",true})!;
            picker.Owner=host;
            picker.Loaded+=(_,_)=>picker.Dispatcher.BeginInvoke(new Action(()=>{
                var entry=(TextBox)pickerType.GetField("_tag",flags)!.GetValue(picker)!;
                if(entry.Text!="Anna"||entry.SelectedText!="Anna")
                    throw new Exception("Wrong-name correction must preselect the proposed tag.");
                picker.Close();
            }),DispatcherPriority.ContextIdle);
            picker.ShowDialog();
            var scroll=(ScrollViewer)type.GetField("_scroll",flags)!.GetValue(panel)!;
            if(scroll.Content is not Grid scrollContent||scrollContent.Children.OfType<Canvas>().SingleOrDefault() is not Canvas extent||!extent.Children.Contains(tiles))
                throw new Exception("Review must use a continuous scrolling tile surface.");
            // More than the previous 48-name page: every name belongs to
            // the same scroll extent, including classified tags without faces.
            for(int i=0;i<55;i++)new PersonTagOperations(db).Set($"Zora {i:D2}",true);
            var refresh=(Task)type.GetMethod("RefreshAsync")!.Invoke(panel,null)!;
            PumpUntil(()=>refresh.IsCompleted,"Expanded register refresh did not complete.");
            refresh.GetAwaiter().GetResult();
            Letter("Z").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var rowsField=type.GetField("_tileRows",flags)!;
            PumpUntil(()=>((Array)rowsField.GetValue(panel)!).Length==56,"Continuous person list stopped at old page boundary.");
            if(count.Text!=56.ToString("N0")||extent.Height<56*23)
                throw new Exception("Long person list total or scroll extent is wrong.");
            if(tiles.Children.Count>=56)throw new Exception("Off-screen people must not all have WPF controls.");
            var last=(Button)type.GetField("_last",flags)!.GetValue(panel)!;
            last.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(()=>scroll.VerticalOffset>0&&Math.Abs(scroll.VerticalOffset-scroll.ScrollableHeight)<1,
                "End navigation did not scroll through the continuous list.");
            var first=(Button)type.GetField("_first",flags)!.GetValue(panel)!;
            first.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(()=>scroll.VerticalOffset<1,"Start navigation did not return to beginning.");
            Letter("A").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(()=>tiles.Children.OfType<ToggleButton>().Any(),"Named face tile did not render.");
            tiles.Children.OfType<ToggleButton>().Single().IsChecked=true;
            if(!Selected().SequenceEqual(new[]{known}))throw new Exception("Known person tile was not selectable.");
            if(!Letter("Z").IsEnabled)throw new Exception("Classified tag-only person missing.");
            Letter("Z").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(()=>tiles.Children.OfType<ToggleButton>().Any(),"Tag-only person did not render.");
            tiles.Children.OfType<ToggleButton>().Single(x=>Equals(x.Tag,tagOnly)).IsChecked=true;
            if(!Selected().SequenceEqual(new[]{tagOnly}))
                throw new Exception("Register click must replace the transient name selection.");
            var add=(Task)type.GetMethod("AddNamedSelectionsAsync")!.Invoke(panel,new object[]{new[]{known,tagOnly}})!;
            PumpUntil(()=>add.IsCompleted,"Person list did not accept group drag.");
            add.GetAwaiter().GetResult();
            var named=(IReadOnlyCollection<long>)type.GetProperty("NamedSelection")!.GetValue(panel)!;
            if(!named.Contains(tagOnly)||!named.Contains(known))
                throw new Exception("Saved person selection must retain all dropped names.");
        }
        finally
        {
            close.Invoke(panel,null);host.Close();
        }
        // Simulate an in-progress operation without requiring a network or
        // a real address book: Closing must not veto an asynchronous read.
        var assembly=typeof(MainWindow).Assembly;
        var details=new PersonRegister(db).Read(known)!;
        var cardSettings=Activator.CreateInstance(assembly.GetType("PCasa.App.Services.CardDavSettings")!,
            new object[]{"https://contacts.example/dav/","test","unused","https://contacts.example/dav/book/","Test"})!;
        var gedSettings=Activator.CreateInstance(assembly.GetType("PCasa.App.Services.GedcomSettings")!,
            new object[]{Path.Combine(root,"test.ged")})!;
        Func<PersonRegister.Link,bool,Task> write=(_,_)=>Task.CompletedTask;
        foreach(var (name,settings) in new[]{("CardDavPersonWindow",cardSettings),("GedcomPersonWindow",gedSettings)})
        {
            var dialogType=assembly.GetType("PCasa.App."+name)!;
            var dialog=(Window)Activator.CreateInstance(dialogType,new[]{(object)details,settings,write})!;
            dialog.Owner=main;
            var busy=dialogType.GetField("_busy",flags)!;
            busy.SetValue(dialog,true);
            bool closed=false;dialog.Closed+=(_,_)=>closed=true;
            dialog.Show();dialog.Close();
            if(!closed)
            {
                busy.SetValue(dialog,false);dialog.Close();
                throw new Exception(name+" blocked closing during an active operation.");
            }
        }
        VerifyNamePicker(main,db);
        TestGedcomRefresh(root,db,known);
        VerifyGedcomGeometry();
        VerifyGedcomTypography();
        VerifyNameConflictChoice(details);
        VerifyGedcomNavigationAndFit(main);
        VerifyContactDropdown(main);
        Console.WriteLine("PASS: Real register alphabet, all people, named-only tiles, root face workflows and selection; view filters retained; busy person dialogs close; GEDCOM refresh retains links and last good source.");
    }

    private static void VerifyNamePicker(MainWindow main,LocalDatabase db)
    {
        var type=typeof(MainWindow).Assembly.GetType("PCasa.App.FaceGroupNameWindow")!;
        var dialog=(Window)Activator.CreateInstance(type,new object?[]{db,null,false})!;
        dialog.Owner=main;
        var root=(StackPanel)dialog.Content;
        var list=root.Children.OfType<ListBox>().Single();
        var ok=root.Children.OfType<StackPanel>().Last().Children.OfType<Button>().Single(b=>b.IsDefault);
        Exception? error=null;
        dialog.Loaded+=(_,_)=>Dispatcher.CurrentDispatcher.BeginInvoke(new Action(()=>
        {
            try
            {
                PumpUntil(()=>list.Items.Contains("Zora"),"Suggestions not available.");
                list.SelectedItem="Zora";
                if(!ok.IsEnabled)throw new Exception("Selected existing person cannot be accepted.");
                ok.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            catch(Exception ex){error=ex;dialog.Close();}
        }),DispatcherPriority.Background);
        var accepted=dialog.ShowDialog();
        if(error is not null)throw error;
        if(accepted!=true||!Equals(type.GetProperty("TagName")!.GetValue(dialog),"Zora"))
            throw new Exception("OK did not accept selected person.");
    }

    private static void VerifyContactDropdown(MainWindow main)
    {
        var combo=new ComboBox{ItemsSource=new[]{"Home","Work","Mobile"},SelectedIndex=0,Width=145};
        var host=new Window{Owner=main,Content=combo,Width=250,Height=130,ShowInTaskbar=false};
        try
        {
            host.Show();combo.ApplyTemplate();host.UpdateLayout();
            var toggle=(ToggleButton)combo.Template.FindName("OpenChoice",combo);
            var popup=(Popup)combo.Template.FindName("PART_Popup",combo);
            toggle.SetCurrentValue(ToggleButton.IsCheckedProperty,true);
            PumpUntil(()=>combo.IsDropDownOpen&&popup.IsOpen,"Contact dropdown did not open.");
            combo.SelectedIndex=2;
            if(!Equals(combo.SelectedItem,"Mobile"))throw new Exception("Contact type not selected.");
            combo.SetCurrentValue(ComboBox.IsDropDownOpenProperty,false);
            PumpUntil(()=>!popup.IsOpen&&toggle.IsChecked==false,"Contact dropdown did not close.");
        }
        finally{host.Close();}
    }

    private static void VerifyGedcomNavigationAndFit(MainWindow main)
    {
        const BindingFlags instance=BindingFlags.Instance|BindingFlags.NonPublic;
        var type=typeof(MainWindow);
        var navType=type.Assembly.GetType("PCasa.App.GedcomNavigationFocus")!;
        var nav=Activator.CreateInstance(navType,nonPublic:true)!;
        const string input="""
            0 HEAD
            1 GEDC
            2 VERS 5.5.1
            0 @A@ INDI
            1 NAME A /Example/
            1 _UID a
            0 @B@ INDI
            1 NAME B /Example/
            1 _UID b
            0 @F@ FAM
            1 HUSB @A@
            1 CHIL @B@
            0 TRLR
            """;
        var doc=PCasa.App.Services.GedcomDocument.Read(new StringReader(input));
        var b=doc.Find("uid:b")!;
        object? Resolve(long owner,string source,PCasa.App.Services.GedcomDocument document)=>
            navType.GetMethod("Resolve")!.Invoke(nav,new object[]{owner,source,"uid:a",document});
        if(!Equals(Resolve(1,"source",doc),doc.Find("uid:a")))
            throw new Exception("GEDCOM navigation must start at the linked person.");
        if(!Equals(navType.GetMethod("Navigate")!.Invoke(nav,new object[]{doc,b}),true)||
            !Equals(Resolve(1,"source",doc),b))
            throw new Exception("GEDCOM-only relative must become the focus without a catalog identity.");
        var updated=PCasa.App.Services.GedcomDocument.Read(new StringReader(input.Replace("@B@","@NEW@")));
        if(!Equals(Resolve(1,"source",updated),updated.Find("uid:b")))
            throw new Exception("GEDCOM focus must follow persistent identity across re-export.");
        if(!Equals(Resolve(2,"source",updated),updated.Find("uid:a")))
            throw new Exception("New PCasa person must reset GEDCOM focus.");
        var appearance=type.GetField("_appearance",instance)!.GetValue(main)!;
        var property=appearance.GetType().GetProperty("GedcomFitToScreen")!;
        var old=property.GetValue(appearance);
        try
        {
            property.SetValue(appearance,true);
            var serialized=System.Text.Json.JsonSerializer.Serialize(appearance,appearance.GetType());
            using var json=System.Text.Json.JsonDocument.Parse(serialized);
            if(!json.RootElement.GetProperty("GedcomFitToScreen").GetBoolean())
                throw new Exception("GEDCOM fit mode must persist independently of the gallery zoom.");
            var button=(Button)main.FindName("GedcomFitButton");
            var toolbar=type.GetMethod("SyncGedcomToolbar",instance)!;
            toolbar.Invoke(main,new object[]{true});
            if(button.Visibility!=Visibility.Visible||button.BorderThickness!=new Thickness(2))
                throw new Exception("Fit mode must visibly remain active when entering GEDCOM.");
            toolbar.Invoke(main,new object[]{false});
            if(button.Visibility!=Visibility.Collapsed||!Equals(property.GetValue(appearance),true))
                throw new Exception("Leaving GEDCOM must preserve fit mode.");
            toolbar.Invoke(main,new object[]{true});
            if(button.BorderThickness!=new Thickness(2))
                throw new Exception("Reentering GEDCOM must restore the active fit mode.");
            var slider=(Slider)main.FindName("ThumbnailSizeSlider");
            slider.Value=slider.Value>100?50:125;
            if(!Equals(property.GetValue(appearance),false)||button.BorderThickness!=new Thickness(1))
                throw new Exception("Manual GEDCOM zoom must disable automatic fit.");
        }
        finally
        {
            type.GetMethod("SyncGedcomToolbar",instance)!.Invoke(main,new object[]{false});
            property.SetValue(appearance,old);
        }
    }

    private static void VerifyNameConflictChoice(PersonRegister.Details details)
    {
        var type=typeof(MainWindow).Assembly.GetType("PCasa.App.PersonContactPanel")!;
        var person=details with {Tag="Anna Meyer",GivenName="Anna",FamilyName="Meyer"};
        var state=new PersonContactStore.State{CardConflicts=new[]{"N"},CardNameCandidate="Anna Müller"};
        string? savedName=null;HashSet<string>? savedChoices=null;
        Func<Dictionary<string,PCasa.App.Services.ContactValue[]>,string,string,Dictionary<string,string>,HashSet<string>,Task> save=
            (_,given,family,_,choices)=>
            {
                savedName=PersonName.Compose(given,family);savedChoices=choices;
                return Task.CompletedTask;
            };
        var form=(UserControl)Activator.CreateInstance(type,new object?[]{person,state,new Dictionary<string,string>(),null,"",save,(Action)(()=>{}),true,"Normal"})!;
        IEnumerable<T> Find<T>(DependencyObject root) where T:DependencyObject
        {
            if(root is T match)yield return match;
            foreach(var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
                foreach(var result in Find<T>(child))yield return result;
        }
        if(form.HorizontalAlignment!=HorizontalAlignment.Left)
            throw new Exception("Person entry card must be left aligned.");
        if(form.Resources["PcasaPanelBrush"] is not System.Windows.Media.SolidColorBrush gray||
           gray.Color!=System.Windows.Media.Color.FromRgb(220,221,222))
            throw new Exception("Contact card must own the darker neutral background.");
        ToggleButton Both()=>Find<ToggleButton>(form).Single(b=>b.Content is string text&&
            (text=="Beide Namen beibehalten"||text=="Keep both names"));
        Both().RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        if(((StackPanel)LogicalTreeHelper.GetParent(LogicalTreeHelper.GetParent(Both()))).Visibility!=Visibility.Collapsed||!Find<Button>(form).Any(b=>b.IsEnabled&&
            b.Content is string text&&(text=="Speichern"||text=="Save")))
            throw new Exception("Keep-both conflict must disappear immediately while save remains enabled.");
        Find<Button>(form).Single(b=>b.Content is string text&&(text=="Speichern"||text=="Save"))
            .RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        PumpUntil(()=>savedChoices is not null,"Name conflict choice was not submitted.");
        if(savedName!="Anna Meyer"||!savedChoices!.SetEquals(new[]{"N","N:both"}))
            throw new Exception("Keep-both form changed the local name or lost the explicit receipt.");
    }

    private static void VerifyGedcomTypography()
    {
        const BindingFlags flags=BindingFlags.NonPublic|BindingFlags.Static;
        var type=typeof(MainWindow);
        var font=new System.Windows.Media.FontFamily("Segoe UI");
        var fit=type.GetMethod("GedcomNameFontSize",flags)!;
        var text=type.GetMethod("GedcomNameText",flags)!;
        var names=new[]{"Anna Example","A very long first name and several additional family names Example"};
        double size=(double)fit.Invoke(null,new object[]{names,font})!;
        foreach(var name in names)
        {
            var block=(TextBlock)text.Invoke(null,new object[]{name,font,size})!;
            if(block.FontSize!=size||block.FontWeight!=FontWeights.Normal)
                throw new Exception("GEDCOM names do not share one fine, regular font size.");
        }
        if(size<7.5||size>10.5||size*.8>=size)throw new Exception("GEDCOM font size bounds.");
        var dates=type.GetMethod("GedcomDateText",flags)!;
        var absent=(TextBlock)dates.Invoke(null,new object[]{"*","",font,size})!;
        var death=(TextBlock)dates.Invoke(null,new object[]{"†","ABT 1952",font,size})!;
        if(absent.Text!=""||absent.MinHeight<=0||absent.MinHeight!=death.MinHeight||
            death.FontSize>=size||absent.FontSize!=death.FontSize)
            throw new Exception("Missing birth date must reserve the same first date row.");
    }

    private static void VerifyGedcomGeometry()
    {
        var type=typeof(MainWindow).Assembly.GetType("PCasa.App.GedcomFamilyGraph")!;
        var create=type.GetMethod("Create",BindingFlags.Public|BindingFlags.Static)!;
        var empty=new PCasa.App.Services.GedcomDocument.Event("","");
        PCasa.App.Services.GedcomDocument.Person P(string id)=>new(id,id,
            new[]{new PCasa.App.Services.GedcomDocument.Name(id,id,"","")},empty,empty);
        var focus=P("focus");var partner=P("partner");var other=P("other");var third=P("third");
        var kids=new[]{P("a"),P("b"),P("c")};var step=P("step");
        PCasa.App.Services.GedcomDocument.FamilyView F(PCasa.App.Services.GedcomDocument.Person p,
            PCasa.App.Services.GedcomDocument.Person[] children,
            PCasa.App.Services.GedcomDocument.Parentage kind=PCasa.App.Services.GedcomDocument.Parentage.Birth)
            =>new(false,new[]{focus,p},children,empty,children.Select(x=>
                new PCasa.App.Services.GedcomDocument.ChildRelation(x,kind)).ToArray());
        var first=F(partner,kids);
        var second=F(other,new[]{step},PCasa.App.Services.GedcomDocument.Parentage.Step);
        Canvas Layout(PCasa.App.Services.GedcomDocument.FamilyView[] families,double gap)
            =>(Canvas)create.Invoke(null,new object[]{focus,families,
                (Func<PCasa.App.Services.GedcomDocument.Person,FrameworkElement>)(p=>new Border{Tag=p.Xref}),gap})!;
        double X(Border b)=>Canvas.GetLeft(b)+b.Width/2;
        double Y(Border b)=>Canvas.GetTop(b);
        void Equal(double a,double b,string what)
        {if(Math.Abs(a-b)>.01)throw new Exception("GEDCOM geometry: "+what);}
        void Verify(Canvas canvas)
        {
            var nodes=canvas.Children.OfType<Border>().ToArray();
            if(canvas.Children.OfType<System.Windows.Shapes.Ellipse>().Any())
                throw new Exception("GEDCOM junction dots must not obscure bus geometry.");
            foreach(var group in nodes.GroupBy(Y))
            {
                var sorted=group.OrderBy(X).ToArray();
                for(int i=1;i<sorted.Length;i++)
                    if(X(sorted[i])-X(sorted[i-1])<sorted[i].Width)
                        throw new Exception("GEDCOM cards overlap.");
            }
            if(nodes.Any(n=>Canvas.GetLeft(n)<0||Canvas.GetLeft(n)+n.Width>canvas.Width||
                Y(n)<0||Y(n)+n.Height>canvas.Height))
                throw new Exception("GEDCOM card outside its canvas.");
        }
        var compact=Layout(new[]{first},4);Verify(compact);
        var cards=compact.Children.OfType<Border>().ToDictionary(b=>(string)b.Tag);
        Equal(X(cards["partner"])-X(cards["focus"]),134,"adjacent parents");
        Equal((X(cards["partner"])+X(cards["focus"]))/2,X(cards["b"]),"children centered below parents");
        Equal(X(cards["b"])-X(cards["a"]),X(cards["c"])-X(cards["b"]),"sibling symmetry");
        double minGap=Y(cards["b"])-Y(cards["focus"])-cards["focus"].Height;
        if(minGap<36)throw new Exception("GEDCOM minimum routing clearance missing.");
        var wide=Layout(new[]{first},70);Verify(wide);
        var wideCards=wide.Children.OfType<Border>().ToDictionary(b=>(string)b.Tag);
        Equal(X(wideCards["partner"])-X(wideCards["focus"]),200,"horizontal spacing");
        Equal(Y(wideCards["b"])-Y(wideCards["focus"])-wideCards["focus"].Height,70,"vertical spacing");
        var both=Layout(new[]{first,second},12);Verify(both);
        var bc=both.Children.OfType<Border>().ToDictionary(b=>(string)b.Tag);
        Equal((X(bc["partner"])+X(bc["focus"]))/2,X(bc["b"]),"first family center");
        Equal((X(bc["other"])+X(bc["focus"]))/2,X(bc["step"]),"second family center");
        if(!both.Children.OfType<System.Windows.Shapes.Path>().Any(p=>p.StrokeDashArray is {Count:>0}))
            throw new Exception("GEDCOM typed step-child leg lost.");
        var complex=Layout(new[]{first,second,F(third,new[]{P("extra")})},12);Verify(complex);
        if(complex.Children.OfType<Border>().Count(b=>Equals(b.Tag,"focus"))!=1)
            throw new Exception("Each GEDCOM person must appear exactly once.");
        var biological=new PCasa.App.Services.GedcomDocument.FamilyView(false,new[]{partner,third},
            new[]{step},empty,new[]{new PCasa.App.Services.GedcomDocument.ChildRelation(step,PCasa.App.Services.GedcomDocument.Parentage.Birth)});
        var stepOnly=new PCasa.App.Services.GedcomDocument.FamilyView(false,new[]{focus},
            new[]{step},empty,new[]{new PCasa.App.Services.GedcomDocument.ChildRelation(step,PCasa.App.Services.GedcomDocument.Parentage.Step)});
        var blended=Layout(new[]{first,stepOnly,biological},12);Verify(blended);
        var unique=blended.Children.OfType<Border>().ToArray();
        if(unique.Select(b=>b.Tag).Distinct().Count()!=unique.Length)
            throw new Exception("Blended GEDCOM duplicated a person.");
        var stepCard=unique.Single(b=>Equals(b.Tag,"step"));
        var incoming=blended.Children.OfType<System.Windows.Shapes.Path>().Where(p=>
            p.Data is System.Windows.Media.LineGeometry l&&Math.Abs(l.EndPoint.Y-Y(stepCard))<.01&&
            Math.Abs(l.EndPoint.X-X(stepCard))<=stepCard.Width/2).ToArray();
        if(incoming.Length!=3||incoming.Count(p=>p.StrokeDashArray is {Count:>0})!=1)
            throw new Exception("Blended GEDCOM must show all three independent parents, one dashed step leg.");
        var fit=typeof(MainWindow).GetMethod("GedcomFitZoom",BindingFlags.Static|BindingFlags.NonPublic)!;
        Equal((double)fit.Invoke(null,new object[]{1000d,400d,200d,200d})!,20,"fit width below old minimum");
        Equal((double)fit.Invoke(null,new object[]{400d,1000d,200d,100d})!,10,"fit height");
        var sibling=P("sibling");var parent1=P("parent1");var parent2=P("parent2");
        var ancestors=new PCasa.App.Services.GedcomDocument.FamilyView(true,new[]{parent1,parent2},
            new[]{focus,sibling},empty,new[]{
                new PCasa.App.Services.GedcomDocument.ChildRelation(focus,PCasa.App.Services.GedcomDocument.Parentage.Birth),
                new PCasa.App.Services.GedcomDocument.ChildRelation(sibling,PCasa.App.Services.GedcomDocument.Parentage.Adopted)});
        var threeRows=Layout(new[]{ancestors,first},12);Verify(threeRows);
        var tc=threeRows.Children.OfType<Border>().ToDictionary(b=>(string)b.Tag);
        Equal((X(tc["parent1"])+X(tc["parent2"]))/2,(X(tc["focus"])+X(tc["sibling"]))/2,"ancestor family center");
        if(Y(tc["parent1"])>=Y(tc["focus"])||Y(tc["focus"])>=Y(tc["a"]))
            throw new Exception("GEDCOM generation ordering lost.");
        var singleParent=new PCasa.App.Services.GedcomDocument.FamilyView(false,new[]{focus},kids,empty,
            kids.Select(x=>new PCasa.App.Services.GedcomDocument.ChildRelation(x,PCasa.App.Services.GedcomDocument.Parentage.Birth)).ToArray());
        var single=Layout(new[]{singleParent},12);Verify(single);
        var sc=single.Children.OfType<Border>().ToDictionary(b=>(string)b.Tag);
        Equal(X(sc["focus"]),X(sc["b"]),"single parent center");
        var isolated=Layout(Array.Empty<PCasa.App.Services.GedcomDocument.FamilyView>(),12);Verify(isolated);
        var lone=isolated.Children.OfType<Border>().Single();
        Equal(Y(lone),16,"empty generations removed");
        // Selected and ordinary cards use the exact same template and surface.
        var style=(Style)Application.Current.FindResource("PcasaGedcomCardStyle");
        var selected=new Button{Style=style,Tag="Active",Content="Selected",Width=130,Height=112};
        var ordinary=new Button{Style=style,Content="Other",Width=130,Height=112};
        foreach(var button in new[]{selected,ordinary})
        {button.ApplyTemplate();button.Measure(new Size(130,112));button.Arrange(new Rect(0,0,130,112));}
        var activeSurface=(Border)selected.Template.FindName("CardSurface",selected);
        var normalSurface=(Border)ordinary.Template.FindName("CardSurface",ordinary);
        if(activeSurface.Background is null||activeSurface.Effect is null||normalSurface.Effect is null||
            ((Border)selected.Template.FindName("SelectionFrame",selected)).Visibility!=Visibility.Visible||
            ((Border)ordinary.Template.FindName("SelectionFrame",ordinary)).Visibility!=Visibility.Collapsed)
            throw new Exception("GEDCOM selection must preserve card and shadow.");
    }

    private static void TestGedcomRefresh(string root,LocalDatabase db,long personId)
    {
        var folder=Path.Combine(root,"gedcom-refresh");
        Directory.CreateDirectory(folder);
        string Fixture(string date,string name,string uid)=>"0 HEAD\n1 GEDC\n2 VERS 5.5.1\n1 CHAR UTF-8\n1 DATE "+date+"\n0 @I1@ INDI\n1 NAME "+name+" /Example/\n1 _UID "+uid+"\n0 TRLR\n";
        var old=Path.Combine(folder,"Z-old.ged");
        var newer=Path.Combine(folder,"A-new.gedcom");
        var foreign=Path.Combine(folder,"unrelated.ged");
        var broken=Path.Combine(folder,"incomplete.ged");
        File.WriteAllText(old,Fixture("1 JAN 2024","Original","stable"));
        File.WriteAllText(newer,Fixture("1 JAN 2025","Renamed","stable"));
        File.SetLastWriteTimeUtc(newer,DateTime.UtcNow.AddDays(-10));
        File.WriteAllText(foreign,Fixture("1 JAN 2026","Foreign","unrelated"));
        File.WriteAllText(broken,"0 HEAD\n1 GEDC\n2 VERS 5.5.1\n1 DATE 1 FEB 2026\n");
        var assembly=typeof(MainWindow).Assembly;
        var settingsType=assembly.GetType("PCasa.App.Services.GedcomSettings")!;
        var cacheType=assembly.GetType("PCasa.App.Services.GedcomSourceCache")!;
        var legacy=Activator.CreateInstance(settingsType,new object[]{old})!;
        var settings=settingsType.GetMethod("ForFolder")!.Invoke(null,new[]{(object)folder,old,legacy})!;
        string Key(object cfg)=>(string)settingsType.GetProperty("SourceKey")!.GetValue(cfg)!;
        if(Key(settings)!=Key(legacy))throw new Exception("GEDCOM directory migration changed existing links.");
        var configPath=Path.Combine(folder,"test-config.json");
        var enabled=settingsType.GetProperty("Enabled")!;
        enabled.SetValue(settings,false);
        settingsType.GetMethod("SaveTo")!.Invoke(settings,new object[]{configPath});
        var disabled=settingsType.GetMethod("LoadConfigured")!.Invoke(null,new object[]{configPath})!;
        if((bool)enabled.GetValue(disabled)!||Key(disabled)!=Key(settings))
            throw new Exception("GEDCOM disable discarded its source identity.");
        enabled.SetValue(disabled,true);
        settingsType.GetMethod("SaveTo")!.Invoke(disabled,new object[]{configPath});
        if(Key(settingsType.GetMethod("LoadConfigured")!.Invoke(null,new object[]{configPath})!)!=Key(settings))
            throw new Exception("GEDCOM enable changed source identity.");
        enabled.SetValue(settings,true);
        var other=Activator.CreateInstance(settingsType,new object[]{foreign})!;
        const BindingFlags staticFlags=BindingFlags.Static|BindingFlags.NonPublic;
        var method=cacheType.GetMethod("ReadAsync",staticFlags)!;
        PCasa.App.Services.GedcomDocument Read(object cfg)=>
            ((Task<PCasa.App.Services.GedcomDocument>)method.Invoke(null,new object[]{cfg,true,CancellationToken.None})!).GetAwaiter().GetResult();
        var cacheFolder=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"PCasa","GEDCOM-cache");
        try
        {
            var doc=Read(settings);
            if(doc.Find("uid:stable")?.Display!="Renamed Example"||
                !Equals(cacheType.GetMethod("ActiveFile",staticFlags)!.Invoke(null,new[]{settings}),newer))
                throw new Exception("GEDCOM did not select the newest valid matching export by header.");
            File.Delete(old);File.Delete(newer);
            Read(other); // Drop the first source from the session cache.
            var restored=Read(settings);
            if(restored.Find("uid:stable")?.Display!="Renamed Example")
                throw new Exception("GEDCOM last-good snapshot not restored when source unavailable.");
            var register=new PersonRegister(db);
            register.SetLink(personId,new PersonRegister.Link("gedcom",Key(settings),"uid:stable"));
            var oldSource=register.GedcomSources().Single(x=>x.Key==Key(settings));
            var movedFolder=Path.Combine(root,"gedcom-relocated");
            Directory.CreateDirectory(movedFolder);
            var moved=Path.Combine(movedFolder,"moved.ged");
            File.WriteAllText(moved,Fixture("1 JAN 2025","Renamed","stable"));
            File.WriteAllText(Path.Combine(movedFolder,"newer-unrelated.ged"),Fixture("1 JAN 2026","Foreign","unrelated"));
            var relocated=settingsType.GetMethod("ForFolder")!.Invoke(null,new[]{(object)movedFolder,moved,settings})!;
            if(Key(relocated)!=Key(settings)||!Equals(settingsType.GetProperty("FilePath")!.GetValue(relocated),moved))
                throw new Exception("GEDCOM relocation changed its identity or retained the old anchor.");
            // Simulate restore onto another PC where the old profile/cache
            // does not exist and a path change already generated a new key.
            File.Delete(Path.Combine(cacheFolder,Key(settings)+".snapshot"));
            Read(other);
            var configure=cacheType.GetMethod("ConfigureAsync",staticFlags)!;
            object Configure(string directory,string? key,object? previous,string[] ids)
            {
                var operation=(Task)configure.Invoke(null,new object?[]{directory,key,previous,ids,CancellationToken.None})!;
                operation.GetAwaiter().GetResult();
                return operation.GetType().GetProperty("Result")!.GetValue(operation)!;
            }
            var wrong=Activator.CreateInstance(settingsType,new object[]{moved})!;
            if(Key(wrong)==Key(settings))throw new Exception("Test requires a replaced source key.");
            var recovered=Configure(movedFolder,oldSource.Key,wrong,oldSource.ExternalIds);
            if(Key(recovered)!=Key(settings)||Read(recovered).Find("uid:stable")?.Display!="Renamed Example"||
                !Equals(cacheType.GetMethod("ActiveFile",staticFlags)!.Invoke(null,new[]{recovered}),moved)||
                !register.LinkedPeople(Key(recovered)).TryGetValue("uid:stable",out var linked)||linked!=personId)
                throw new Exception("Restored GEDCOM link did not reconnect to its original person and source.");
            var foreignFolder=Path.Combine(root,"gedcom-foreign");
            Directory.CreateDirectory(foreignFolder);
            File.WriteAllText(Path.Combine(foreignFolder,"foreign.ged"),Fixture("1 JAN 2026","Foreign","unrelated"));
            try
            {
                Configure(foreignFolder,oldSource.Key,recovered,oldSource.ExternalIds);
                throw new Exception("Unrelated GEDCOM was accepted as the old tree.");
            }
            catch(InvalidDataException){}
            if(register.Read(personId)!.Links.Single(x=>x.Provider=="gedcom").SourceKey!=oldSource.Key)
                throw new Exception("Rejected relocation altered stored links.");
        }
        finally
        {
            foreach(var key in new[]{Key(settings),Key(other)})
                File.Delete(Path.Combine(cacheFolder,key+".snapshot"));
        }
    }

    private static void VerifyFolderMode(MainWindow main)
    {
        const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic;
        var type=typeof(MainWindow);var workspace=type.GetField("_peopleWorkspace",flags)!;
        var switching=type.GetField("_switchingWorkspaceMode",flags)!;
        var apply=type.GetMethod("ApplyFolderViewVisibility",flags)!;
        var check=(StackPanel)main.FindName("PeopleFolderSelectionRows");
        if(main.FindName("OnlyMatchingFoldersCheck") is not null)throw new Exception("Redundant folder filter checkbox still present.");
        var folders=(RadioButton)main.FindName("PeopleFoldersRadio");
        var register=(RadioButton)main.FindName("PeopleRegisterRadio");
        var savedWorkspace=workspace.GetValue(main);var savedSwitch=switching.GetValue(main);
        bool originalFolders=folders.IsChecked==true;
        try
        {
            switching.SetValue(main,true);
            workspace.SetValue(main,false);apply.Invoke(main,null);
            if(check.Visibility!=Visibility.Collapsed)throw new Exception("Person-only folder toggle leaks into normal gallery.");
            workspace.SetValue(main,true);folders.IsChecked=true;apply.Invoke(main,null);
            if(check.Visibility!=Visibility.Visible)throw new Exception("Selected-person mirror missing.");
            var render=type.GetMethod("RenderPeopleFolderSelection",flags)!;
            var rows=new[]{new FacePersonFilter.Tile(12,"Anna","Anna",0,0,0,0,0,76),
                new FacePersonFilter.Tile(13,"Berta","Berta",0,0,0,0,0,9)};
            render.Invoke(main,new object[]{rows});
            if(check.Children.Count!=2||check.Children.OfType<ToggleButton>().Any(x=>x.IsChecked!=true||x.IsHitTestVisible))
                throw new Exception("Selected person tiles are not mirrored with checked appearance.");
            register.IsChecked=true;apply.Invoke(main,null);
            if(check.Visibility!=Visibility.Collapsed)throw new Exception("Selected-person mirror visible inside register.");
            workspace.SetValue(main,false);apply.Invoke(main,null);
            if(check.Visibility!=Visibility.Collapsed)throw new Exception("Toggle leaks on returning to gallery.");
        }
        finally
        {
            workspace.SetValue(main,savedWorkspace);
            if(originalFolders)folders.IsChecked=true;else register.IsChecked=true;
            apply.Invoke(main,null);switching.SetValue(main,savedSwitch);
        }
    }

    private static void PumpUntil(Func<bool> ready,string error)
    {
        var deadline=DateTime.UtcNow.AddSeconds(15);
        while(!ready()&&DateTime.UtcNow<deadline)
        {
            var frame=new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background,new Action(()=>frame.Continue=false));
            Dispatcher.PushFrame(frame);
            Thread.Sleep(10);
        }
        if(!ready())throw new Exception(error);
    }
}
