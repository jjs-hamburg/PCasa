using System.Globalization;
using System.IO;
using PCasa.App.Data;
using PCasa.App.Models;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using PCasa.App;
using PCasa.App.Services;

internal static class FolderPathDisplayFlow
{
    internal static void Run(MainWindow main)
    {
        // A genuine Shell directory data object must expose both Windows
        // FileDrop and our internal virtual identity, without originals.
        var staging=Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),"pcasa-shell-test-"+Guid.NewGuid().ToString("N")));
        try
        {
            var album=new DirectoryInfo(Path.Combine(staging.FullName,"NeverCreatedExportRoot", "Album"));
            FolderTreeCopyService.EnsureUnlinkedDirectory(album.FullName);
            FolderTreeCopyService.EnsureUnlinkedDirectory(album.FullName);
            if(!album.Exists)throw new Exception("First export failed to create its own nested output directory.");
            int copies=0;
            Action prepare=()=>{copies++;File.WriteAllText(Path.Combine(album.FullName,"copy.jpg"),"independent copy");};
            var type=typeof(MainWindow).Assembly.GetType("PCasa.App.Services.ShellFolderDrag",true)!;
            var id=Guid.NewGuid().ToString("N");
            using var shell=(IDisposable)Activator.CreateInstance(type,album.FullName,new DataObject("PCasa.VirtualFolderId",id),prepare)!;
            var data=(DataObject)type.GetProperty("Data")!.GetValue(shell)!;
            if(!data.GetDataPresent(DataFormats.FileDrop,false)||!Equals(data.GetData("PCasa.VirtualFolderId",false),id)||copies!=0)
                throw new Exception("Internal virtual drag or format query prematurely copied originals.");
            if(data.GetData(DataFormats.FileDrop) is not string[] paths||paths.Length!=1||
                !string.Equals(paths[0],album.FullName,StringComparison.OrdinalIgnoreCase)||
                !Equals(data.GetData("PCasa.VirtualFolderId",false),id)||
                (bool)type.GetProperty("ConfirmedMove")!.GetValue(shell)!)
                throw new Exception("Native virtual directory drag has no correct FileDrop/internal identity or fabricated move receipt.");
            if(copies!=1||data.GetData(DataFormats.FileDrop) is not string[]||copies!=1||
                !File.Exists(Path.Combine(album.FullName,"copy.jpg")))
                throw new Exception("Native directory drag did not prepare a verified copy exactly once.");
        }
        finally{staging.Delete(true);}
        var cursorType=typeof(MainWindow).Assembly.GetType("PCasa.App.Services.VirtualFolderDragFeedback",true)!;
        var loadCursor=cursorType.GetMethod("LoadRequired",BindingFlags.Static|BindingFlags.NonPublic)!;
        foreach(var name in new[]{"copy","move","none"})
        {
            using var cursor=(System.Runtime.InteropServices.SafeHandle?)loadCursor.Invoke(null,new object[]{name});
            if(cursor is null||cursor.IsInvalid)throw new Exception("Missing or invalid folder drag feedback cursor: "+name);
        }
        var externalEffect=typeof(MainWindow).GetMethod("ExplorerTreePreferredEffect",BindingFlags.Static|BindingFlags.NonPublic)!;
        var both=DragDropEffects.Copy|DragDropEffects.Move;
        DragDropEffects External(string[] paths,DragDropKeyStates keys,bool right=false)
            =>(DragDropEffects)externalEffect.Invoke(null,new object[]{paths,@"C:\Target",keys,both,right})!;
        if(External(new[]{@"C:\Album",@"C:\image.jpg"},DragDropKeyStates.None)!=DragDropEffects.Move||
            External(new[]{@"C:\Album",@"D:\image.jpg"},DragDropKeyStates.None)!=DragDropEffects.Copy||
            External(new[]{@"C:\Album"},DragDropKeyStates.ControlKey)!=DragDropEffects.Copy||
            External(new[]{@"D:\Album"},DragDropKeyStates.ShiftKey)!=DragDropEffects.Move||
            External(new[]{@"C:\Album"},DragDropKeyStates.ControlKey|DragDropKeyStates.ShiftKey)!=DragDropEffects.None||
            External(new[]{@"C:\Album"},DragDropKeyStates.None,true)!=DragDropEffects.Copy)
            throw new Exception("Explorer tree drop does not respect Windows modifier or right drag policy.");
        var kind=cursorType.GetMethod("CursorKind",BindingFlags.Static|BindingFlags.NonPublic)!;
        foreach(var (effect,expected) in new[]{(DragDropEffects.None,"none"),(DragDropEffects.Copy,"copy"),
            (DragDropEffects.Move,"move"),(DragDropEffects.Copy|DragDropEffects.Scroll,"copy")})
            if(!Equals(kind.Invoke(null,new object[]{effect,false}),expected))throw new Exception("Incorrect native drag feedback effect.");
        if(!Equals(kind.Invoke(null,new object[]{DragDropEffects.None,true}),"copy")||
            !Equals(kind.Invoke(null,new object[]{DragDropEffects.Move,true}),"move"))
            throw new Exception("Provisional Explorer feedback must not show a prohibited cursor or override a negotiated move.");
        var convertedRoot=(string)typeof(MainWindow).GetProperty("ConvertedVirtualFolderRoot",BindingFlags.Static|BindingFlags.NonPublic)!.GetValue(null)!;
        var hierarchy=typeof(MainWindow).GetMethod("GetFolderPathHierarchy",BindingFlags.Static|BindingFlags.NonPublic)!;
        var projected=(IReadOnlyList<(string DisplayName,string FullPath)>)hierarchy.Invoke(null,new object[]{Path.Combine(convertedRoot,"Album","Child")})!;
        if(projected.Count!=3||projected[0].FullPath!=convertedRoot||projected[1].DisplayName!="Album"||projected[2].DisplayName!="Child")
            throw new Exception("Converted physical folder duplicated the drive tree or lost its hierarchy.");
        var culture=CultureInfo.GetCultureInfo("de-DE");
        const string path=@"S:\Orte\Malediven (2014)";
        if(FolderPathDisplay.Format("Malediven (2014) (1.234)",path,true,culture)!=path+" (1.234)"||
            FolderPathDisplay.Format("Malediven (2014)",path,true,culture)!=path||
            FolderPathDisplay.Format("Malediven (2014) (1.234)",path,false,culture)!="Malediven (2014) (1.234)")
            throw new Exception("Path presentation lost a count or mistook a literal folder name for a count.");
        var tree=(TreeView)main.FindName("FoldersTree")!;
        var flat=(TreeView)main.FindName("FlatFoldersTree")!;
        var button=(Button)main.FindName("FolderTreeToggleButton")!;
        var change=typeof(MainWindow).GetMethod("FolderTreeToggle_Click",BindingFlags.Instance|BindingFlags.NonPublic)!;
        var old=FolderPathDisplay.GetShowFullPaths(tree);
        var selected=tree.SelectedItem;
        var flatSelected=flat.SelectedItem;
        IEnumerable<TreeViewItem> Nodes(ItemsControl root)
        {
            foreach(var item in root.Items.OfType<TreeViewItem>())
            {
                yield return item;
                foreach(var child in Nodes(item))yield return child;
            }
        }
        var nodes=Nodes(tree).Concat(Nodes(flat)).ToArray();
        var expanded=nodes.Select(n=>n.IsExpanded).ToArray();
        var headers=nodes.Select(n=>n.Header).ToArray();
        try
        {
            change.Invoke(main,new object[]{button,new RoutedEventArgs()});
            if(FolderPathDisplay.GetShowFullPaths(tree)==old||
               FolderPathDisplay.GetShowFullPaths(flat)==old)
                throw new Exception("Both views must switch the path-label flag immediately.");
            if(!nodes.SequenceEqual(Nodes(tree).Concat(Nodes(flat)))||
                !expanded.SequenceEqual(nodes.Select(n=>n.IsExpanded))||
                !headers.SequenceEqual(nodes.Select(n=>n.Header))||
                !ReferenceEquals(tree.SelectedItem,selected)||!ReferenceEquals(flat.SelectedItem,flatSelected))
                throw new Exception("Path display must never rebuild, expand or select a folder.");
        }
        finally
        {
            if(FolderPathDisplay.GetShowFullPaths(tree)!=old)
                change.Invoke(main,new object[]{button,new RoutedEventArgs()});
        }
        var insert=typeof(MainWindow).GetMethod("InsertPhysicalFolderRow",BindingFlags.Instance|BindingFlags.NonPublic)!;
        var tagType=typeof(MainWindow).Assembly.GetType("PCasa.App.Models.FolderTreeTag",true)!;
        TreeViewItem PhysicalRow(string name)=>new(){Header=name+" (7)",Tag=Activator.CreateInstance(tagType,new object?[]{Path.Combine(staging.FullName,name),null})};
        var parent=new TreeViewItem();
        var a=PhysicalRow("A");var z=PhysicalRow("Z");var m=PhysicalRow("M");
        parent.Items.Add(a);parent.Items.Add(z);
        insert.Invoke(main,new object[]{parent,m});
        if(!parent.Items.Cast<TreeViewItem>().SequenceEqual(new[]{a,m,z}))
            throw new Exception("New physical folder was not inserted alphabetically.");
        VerifyNewProfileDefaults();
        VerifyInlineRenameKeyboard(main);
        VerifyCustomFavoriteProjection(main);
        VerifyVirtualRootPlacement(main);
        VerifyVirtualScopeVisibility(main);
        BackupRestoreOptionsFlow.Run();
        Console.WriteLine("PASS: Full path labels are a pure presentation flag; expansion and selection unchanged.");
    }

    private static void VerifyVirtualScopeVisibility(MainWindow main)
    {
        const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic;
        var type=typeof(MainWindow);
        var appearance=type.GetField("_appearance",flags)!.GetValue(main)!;
        var hide=appearance.GetType().GetProperty("HideCollapsedFolders")!;
        var virtualId=type.GetField("_virtualFolderId",flags)!;
        var favorite=type.GetField("_virtualFavoriteFolder",flags)!;
        var hidden=type.GetMethod("GetHiddenFolderIdsFor",flags)!;
        var flat=appearance.GetType().GetProperty("FlatFolderView")!;
        var collapsed=type.GetField("_collapsedTreePathsForFlat",flags)!;
        var priorFlat=flat.GetValue(appearance);var priorCollapsed=collapsed.GetValue(main);
        var path=Path.Combine(Path.GetTempPath(),"pcasa-mask-parent");
        var child=Path.Combine(path,"child");
        var scope=new[]{new PhotoFolderSummary(987654,1,child,child,"child",1)};
        var gap=type.GetMethod("VirtualRootGapPlacement",BindingFlags.Static|BindingFlags.NonPublic)!;
        var prior=hide.GetValue(appearance);var priorVirtual=virtualId.GetValue(main);var priorFavorite=favorite.GetValue(main);
        try
        {
            hide.SetValue(appearance,true);flat.SetValue(appearance,true);
            collapsed.SetValue(main,new HashSet<string>(StringComparer.OrdinalIgnoreCase){FolderExclusionRules.Normalize(path)});
            virtualId.SetValue(main,null);favorite.SetValue(main,null);
            if(!((IReadOnlySet<long>)hidden.Invoke(main,new object[]{scope})!).Contains(987654))
                throw new Exception("Test must exercise a genuinely hidden physical source folder.");
            virtualId.SetValue(main,"test");favorite.SetValue(main,null);
            if(!((IReadOnlySet<long>)hidden.Invoke(main,new object[]{scope})!).Contains(987654))
                throw new Exception("Integrated virtual view must retain physical collapse mask.");
            virtualId.SetValue(main,null);favorite.SetValue(main,1L);
            if(!((IReadOnlySet<long>)hidden.Invoke(main,new object[]{scope})!).Contains(987654))
                throw new Exception("Integrated favorites must retain physical collapse mask.");
            object? Place(double y,bool expanded=false)=>gap.Invoke(null,new object[]{y,20d,expanded});
            if(!Equals(Place(2),"Before")||Place(10) is not null||!Equals(Place(19),"After")||Place(19,true) is not null)
                throw new Exception("Virtual root placement accepted a row body or child target.");
        }
        finally {hide.SetValue(appearance,prior);virtualId.SetValue(main,priorVirtual);favorite.SetValue(main,priorFavorite);flat.SetValue(appearance,priorFlat);collapsed.SetValue(main,priorCollapsed);}
    }

    private static void VerifyNewProfileDefaults()
    {
        var initialize=typeof(MainWindow).GetMethod("InitializeNewProfileDefaults",BindingFlags.Static|BindingFlags.NonPublic)!;
        var root=Path.Combine(Path.GetTempPath(),"pcasa-defaults-"+Guid.NewGuid().ToString("N"));
        try
        {
            var personal=Path.Combine(root,"personal");var shared=Path.Combine(root,"shared");
            initialize.Invoke(null,new object[]{personal,shared});
            using(var doc=System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(personal,"appearance.json"))))
            {
                var value=doc.RootElement;
                foreach(var name in new[]{"HideCollapsedFolders","HideCollapsedInFlatView","ShowThumbnailShadows","AnimatedGifs","GroupFaceReview","GedcomFitToScreen","DynamicGalleryScrolling","ConfirmVirtualImageDeletion"})
                    if(!value.GetProperty(name).GetBoolean())throw new Exception("New profile default not enabled: "+name);
                if(value.GetProperty("ThumbnailShadowStrength").GetString()!="Normal"||
                    value.GetProperty("VirtualFolderDisplayMode").GetString()!="Top")
                    throw new Exception("Incorrect new appearance options.");
            }
            var slideshow=System.Text.Json.JsonSerializer.Deserialize<SlideshowSettings>(File.ReadAllText(Path.Combine(personal,"slideshow-settings.json")))!;
            var undo=System.Text.Json.JsonSerializer.Deserialize<UndoOptions>(File.ReadAllText(Path.Combine(shared,"undo-options.json")))!;
            if(slideshow.Transition!="cube"||slideshow.GalleryPercent!=95||slideshow.BorderWidth!=7||
                undo.MaximumVersionsPerImage!=3||undo.MaximumBytes!=20L*1024*1024*1024)
                throw new Exception("Incorrect new slideshow/Undo defaults.");
            File.WriteAllText(Path.Combine(personal,"appearance.json"),"{}");
            File.Delete(Path.Combine(shared,"undo-options.json"));
            initialize.Invoke(null,new object[]{personal,shared});
            if(File.ReadAllText(Path.Combine(personal,"appearance.json"))!="{}"||File.Exists(Path.Combine(shared,"undo-options.json")))
                throw new Exception("Existing profile received new settings.");
            File.Delete(Path.Combine(personal,"appearance.json"));
            File.WriteAllText(Path.Combine(shared,"pcasa.db"),"existing");
            initialize.Invoke(null,new object[]{personal,shared});
            if(File.Exists(Path.Combine(personal,"appearance.json"))||File.Exists(Path.Combine(shared,"undo-options.json")))
                throw new Exception("Existing catalog received new defaults.");
        }
        finally{if(Directory.Exists(root))Directory.Delete(root,true);}
    }

    private static void VerifyVirtualRootPlacement(MainWindow main)
    {
        const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic;
        var type=typeof(MainWindow);
        var appearance=type.GetField("_appearance",flags)!.GetValue(main)!;
        var enabled=appearance.GetType().GetProperty("VirtualFoldersEnabled")!;
        var position=appearance.GetType().GetProperty("VirtualFolderPosition")!;
        var anchor=appearance.GetType().GetProperty("VirtualFolderAnchorPath")!;
        var placement=appearance.GetType().GetProperty("VirtualFolderAnchorPlacement")!;
        var displayMode=appearance.GetType().GetProperty("VirtualFolderDisplayMode")!;
        var settings=new[]{enabled,position,anchor,placement,displayMode};
        var prior=settings.Select(p=>p.GetValue(appearance)).ToArray();
        var hasFolders=type.GetField("_virtualHasFolders",flags)!;
        var hadFolders=hasFolders.GetValue(main);
        var place=type.GetMethod("PlaceVirtualRoot",flags)!;
        var flatIndex=type.GetMethod("FlatVirtualRootIndex",flags)!;
        var physicalTag=type.Assembly.GetType("PCasa.App.Models.FolderTreeTag",true)!;
        var basePath=Path.TrimEndingDirectorySeparator(Path.GetTempPath());
        var firstPath=Path.Combine(basePath,"pcasa-placement-"+Guid.NewGuid().ToString("N"));
        var secondPath=firstPath+"-second";
        TreeViewItem Physical(string path)=>new(){Header=path,Tag=Activator.CreateInstance(physicalTag,new object?[]{path,null})};
        var id=Guid.NewGuid().ToString("N");
        var folders=new[]{new VirtualFolderRepository.Folder(id,null,"Album")};
        TreeViewItem[] Rows(ItemsControl root)=>root.Items.OfType<TreeViewItem>().Where(r=>r.Tag?.GetType().Name!="FolderSectionDividerTag").ToArray();
        bool IsVirtual(TreeViewItem row)=>row.Tag?.GetType().Name=="VirtualFolderTag";
        void Verify(string mode,string relation,int expectedIndex,bool child=false,bool visible=true,bool missing=false)
        {
            enabled.SetValue(appearance,visible);position.SetValue(appearance,mode);
            anchor.SetValue(appearance,missing?firstPath+"-missing":firstPath);
            placement.SetValue(appearance,relation);
            var tree=new TreeView();var first=Physical(firstPath);var second=Physical(secondPath);
            tree.Items.Add(first);tree.Items.Add(second);
            place.Invoke(main,new object[]{tree,folders});
            if(!Rows(tree).Where(row=>!IsVirtual(row)).SequenceEqual(new[]{first,second}))
                throw new Exception("Virtual root placement changed physical tree order or identity.");
            var rows=Rows(child?first:tree);
            if(!visible)
            {
                if(rows.Any(IsVirtual)||Rows(first).Any(IsVirtual))
                    throw new Exception("Virtual folder option did not hide the root.");
                return;
            }
            if(rows.Length<=expectedIndex||!IsVirtual(rows[expectedIndex])||
               !IsVirtual(Rows(rows[expectedIndex]).Single()))
                throw new Exception("Virtual root placement lost its hierarchy.");
            if(folders[0].Id!=id||folders[0].ParentId is not null||Directory.Exists(firstPath))
                throw new Exception("Moving virtual root edited virtual or physical content.");
            int flatExpected=mode=="Top"?0:mode=="Bottom"||missing?2:relation=="Before"?0:1;
            if((int)flatIndex.Invoke(main,new object[]{new List<TreeViewItem>{first,second}})!=flatExpected)
                throw new Exception("Flat virtual root placement diverged from selected setting.");
        }
        try
        {
            displayMode.SetValue(appearance,"Free");
            Verify("Top","After",0);
            Verify("Bottom","Before",2);
            Verify("Free","Before",0);
            Verify("Free","After",1);
            Verify("Free","Child",1);
            Verify("Free","Child",2,missing:true);
            Verify("Top","After",0,visible:false);
            Verify("Top","After",0); // Re-enable without losing hierarchy.
            var convertedPath=(string)type.GetProperty("ConvertedVirtualFolderRoot",BindingFlags.Static|BindingFlags.NonPublic)!.GetValue(null)!;
            var withConverted=new TreeView();
            var converted=Physical(convertedPath);
            converted.Items.Add(Physical(Path.Combine(convertedPath,"Album")));
            withConverted.Items.Add(converted);withConverted.Items.Add(Physical(firstPath));
            place.Invoke(main,new object[]{withConverted,Array.Empty<VirtualFolderRepository.Folder>()});
            if(!ReferenceEquals(Rows(withConverted).First(),converted)||!Rows(withConverted).Any(IsVirtual))
                throw new Exception("Converted physical root must stay first and the empty virtual root must remain visible.");
            var positionsProperty=appearance.GetType().GetProperty("VirtualAlbumPlacements")!;
            var originalPositions=positionsProperty.GetValue(appearance);
            try
            {
                var secondId=Guid.NewGuid().ToString("N");var nestedId=Guid.NewGuid().ToString("N");
                var independent=new[]{folders[0],new VirtualFolderRepository.Folder(secondId,null,"Second"),
                    new VirtualFolderRepository.Folder(nestedId,id,"Child")};
                positionsProperty.SetValue(appearance,new Dictionary<string,VirtualAlbumPlacement>
                {
                    [id]=new("After",firstPath,null,1),
                    [secondId]=new("Child",secondPath,null,2)
                });
                var tree=new TreeView();var first=Physical(firstPath);var second=Physical(secondPath);
                tree.Items.Add(first);tree.Items.Add(second);place.Invoke(main,new object[]{tree,independent});
                var rows=Rows(tree);
                if(rows.Length!=3||!ReferenceEquals(rows[0],first)||!IsVirtual(rows[1])||
                    !ReferenceEquals(rows[2],second)||!IsVirtual(Rows(rows[1]).Single())||
                    !IsVirtual(Rows(second).Single()))
                    throw new Exception("Independent album placement lost the physical order or virtual hierarchy.");
                if(Directory.Exists(firstPath)||Directory.Exists(secondPath))throw new Exception("Virtual placement created a physical directory.");
                var mode=appearance.GetType().GetProperty("VirtualFolderDisplayMode")!;
                var priorMode=mode.GetValue(appearance);
                try
                {
                    foreach(var display in new[]{"Top","Bottom","Free"})
                    {
                        mode.SetValue(appearance,display);
                        var model=new TreeView();var a=Physical(firstPath);var b=Physical(secondPath);
                        model.Items.Add(a);model.Items.Add(b);place.Invoke(main,new object[]{model,independent});
                        var projected=Rows(model);
                        if(display=="Free")
                        {
                            if(!IsVirtual(projected[1])||!IsVirtual(Rows(b).Single()))
                                throw new Exception("Free positions lost after grouped mode.");
                        }
                        else
                        {
                            var grouped=display=="Top"?projected[0]:projected[^1];
                            if(!IsVirtual(grouped)||Rows(grouped).Count(IsVirtual)!=2)
                                throw new Exception("Grouped mode failed to collect independent virtual folders.");
                        }
                    }
                }
                finally{mode.SetValue(appearance,priorMode);}
                var serialized=System.Text.Json.JsonSerializer.Serialize(positionsProperty.GetValue(appearance));
                var restored=System.Text.Json.JsonSerializer.Deserialize<Dictionary<string,VirtualAlbumPlacement>>(serialized)!;
                if(restored[id].Kind!="After"||restored[secondId].AnchorPath!=secondPath)
                    throw new Exception("Individual virtual positions did not round-trip.");
            }
            finally{positionsProperty.SetValue(appearance,originalPositions);}

        }
        finally
        {
            for(int i=0;i<settings.Length;i++)settings[i].SetValue(appearance,prior[i]);
            hasFolders.SetValue(main,hadFolders);
        }
        Console.WriteLine("PASS: virtual folder root placement is presentation only, including hidden and flat views.");
    }

    private static void VerifyCustomFavoriteProjection(MainWindow main)
    {
        const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic;
        var type=typeof(MainWindow);
        var field=type.GetField("_favoriteFolders",flags)!;
        var prior=field.GetValue(main);
        var appearance=type.GetField("_appearance",flags)!.GetValue(main)!;
        var append=type.GetMethod("AppendCustomVirtualFavorites",flags)!;
        var adopt=type.GetMethod("AdoptVirtualFavoriteContainer",flags)!;
        var remove=type.GetMethod("RemoveCustomVirtualFavoriteProjection",flags)!;
        var tagType=type.Assembly.GetType("PCasa.App.Models.FolderTreeTag",true)!;
        object PhysicalTag(string path,long? id=null)=>Activator.CreateInstance(tagType,new object?[]{path,id})!;
        var parent=Path.TrimEndingDirectorySeparator(Path.GetTempPath());
        var target=Path.Combine(parent,"pcasa-virtual-"+Guid.NewGuid().ToString("N"));
        const string nas=@"\\pcasa-test.invalid\readonly";
        var definitions=new Dictionary<long,FavoriteRepository.Folder>
        {
            [long.MaxValue-1]=new(long.MaxValue-1,"Virtual","-Best",Path.Combine(target,"A-Best"),false,"Custom",target)
                {SourcePath=nas+@"\A"},
            [long.MaxValue-2]=new(long.MaxValue-2,"Virtual","-Best",Path.Combine(target,"B-Best"),false,"Custom",target)
                {SourcePath=nas+@"\B"}
        };
        TreeViewItem[] Rows(ItemsControl root)=>root.Items.OfType<TreeViewItem>().ToArray();
        void CheckAlbums(ItemsControl group)
        {
            var rows=Rows(group);
            if(rows.Length!=2||!rows.Select(r=>r.Header as string).SequenceEqual(new[]{"A-Best","B-Best"})||
                rows.Any(r=>r.Tag?.GetType().Name!="VirtualFavoriteTag"||r.AllowDrop))
                throw new Exception("Virtual favorite leaves lost their identity or order.");
        }
        try
        {
            var conversion=type.GetMethod("FavoriteConversionParent",flags)!;
            if(!Equals(conversion.Invoke(main,new object[]{definitions[long.MaxValue-1]}),target))
                throw new Exception("Custom favorite conversion did not use the configured parent.");
            // Neither definition ID is present in the transient photo-folder
            // projection. No real destination exists or is scanned.
            field.SetValue(main,definitions);
            var tree=new TreeView();
            var physical=new TreeViewItem{Header="Pictures",Tag=PhysicalTag(parent),IsExpanded=false};
            tree.Items.Add(physical);
            append.Invoke(main,new object[]{tree,false});
            if(Rows(tree).Length!=1||!ReferenceEquals(Rows(tree)[0],physical)||physical.IsExpanded)
                throw new Exception("Custom projection duplicated or expanded a real destination ancestor.");
            var group=Rows(physical).Single();
            if(group.Tag?.GetType().Name!="VirtualFavoriteContainerTag"||group.AllowDrop||
                !Equals(group.Header,Path.GetFileName(target)))
                throw new Exception("Empty custom destination was not placed under its real ancestor.");
            CheckAlbums(group);
            var temporary=new TreeViewItem{Header=group.Header,Tag=PhysicalTag(target)};
            adopt.Invoke(main,new object[]{physical,temporary,target});
            physical.Items.Add(temporary);
            if(Rows(physical).Length!=1)throw new Exception("Explorer duplicated a virtual ancestor.");
            CheckAlbums(temporary);
            physical.Items.Remove(temporary);
            remove.Invoke(main,new object[]{tree});
            append.Invoke(main,new object[]{tree,false});
            CheckAlbums(Rows(physical).Single());

            // Unmonitored drive/path: build a UI-only hierarchy even with
            // no physical catalog nodes. Flat view uses the same definitions.
            var emptyTree=new TreeView();
            append.Invoke(main,new object[]{emptyTree,false});
            var ancestor=Rows(emptyTree).Single();
            while(ancestor.Tag?.GetType().Name=="VirtualFavoriteContainerTag"&&Rows(ancestor).Length==1)
                ancestor=Rows(ancestor).Single();
            CheckAlbums(ancestor);
            var flat=new TreeView();
            append.Invoke(main,new object[]{flat,true});
            if(Rows(flat).Length!=2||Rows(flat).Any(row=>row.Header is not string h||!h.EndsWith(target,StringComparison.Ordinal)))
                throw new Exception("Custom virtual destinations are missing in flat view.");
            if(Directory.Exists(target))throw new Exception("Virtual projection created a physical directory.");
            var offlineRoot=nas+@"\_Favoriten";
            definitions.Clear();
            definitions[long.MaxValue-3]=new(long.MaxValue-3,"Virtual","-Best",
                Path.Combine(offlineRoot,"A-Best"),false,"Custom",offlineRoot){SourcePath=nas+@"\A"};
            var offlineTree=new TreeView();
            append.Invoke(main,new object[]{offlineTree,false});
            var offlineDrive=Rows(offlineTree).Single();
            var offlineGroup=Rows(offlineDrive).Single();
            if(!Equals(offlineGroup.Header,"_Favoriten")||!Equals(Rows(offlineGroup).Single().Header,"A-Best"))
                throw new Exception("Offline UNC target did not retain the virtual destination hierarchy.");
            var add=type.GetMethod("AddFolderWithFavorite",flags)!;
            foreach(var placement in new[]{"Parallel","Subdirectory"})
            {
                const long sourceId=long.MaxValue-4;
                definitions.Clear();
                definitions[sourceId]=new(sourceId,"Virtual","-Best",null,false,placement){SourcePath=nas+@"\A"};
                var definition=definitions[sourceId];
                var placements=(Dictionary<string,VirtualAlbumPlacement>)appearance.GetType().GetProperty("VirtualAlbumPlacements")!.GetValue(appearance)!;
                string key="favorite:"+sourceId;
                if(!Equals(conversion.Invoke(main,new object[]{definition}),placement=="Parallel"?nas:nas+@"\A"))
                    throw new Exception("Favorite conversion ignored its original placement.");
                try
                {
                    foreach(var kind in new[]{"Before","After","Child"})
                    {
                        placements[key]=new VirtualAlbumPlacement(kind,nas+@"\Anchor");
                        if(!Equals(conversion.Invoke(main,new object[]{definition}),kind=="Child"?nas+@"\Anchor":nas))
                            throw new Exception("Favorite conversion ignored its moved placement.");
                    }
                }
                finally{placements.Remove(key);}
                var standardTree=new TreeView();
                var sourceRow=new TreeViewItem{Header="A",Tag=PhysicalTag(nas+@"\A",sourceId)};
                add.Invoke(main,new object[]{standardTree,sourceRow});
                var favorite=placement=="Subdirectory"?Rows(sourceRow).Single():Rows(standardTree)[1];
                if(!Equals(favorite.Header,"A-Best")||favorite.Tag?.GetType().Name!="VirtualFavoriteTag")
                    throw new Exception("Existing virtual placement regressed.");
                var bind=type.GetMethod("BindFavoriteProjection",flags)!.Invoke(main,new object[]{standardTree,Rows(standardTree)});
                var shortcuts=(TreeViewItem)type.GetMethod("BuildFavoriteShortcutRoot",flags)!.Invoke(main,new object?[]{null,bind})!;
                var alias=Rows(shortcuts).Single();
                if(alias.Tag?.GetType().Name!="FavoriteShortcutTag"||!Equals(alias.Header,"A-Best")||
                    !ReferenceEquals(alias.Tag.GetType().GetProperty("Target")!.GetValue(alias.Tag),favorite))
                    throw new Exception("Favorite shortcut must reference the actual normal row.");
                var mode=appearance.GetType().GetProperty("VirtualFolderDisplayMode")!;
                var legacyPosition=appearance.GetType().GetProperty("VirtualFolderPosition")!;
                var prevMode=mode.GetValue(appearance);
                var prevPosition=legacyPosition.GetValue(appearance);
                try
                {
                    // In Free mode the legacy virtual root can be on the
                    // opposite edge from the favorite overview. Both section
                    // boundaries then need a divider. Set the legacy position
                    // explicitly instead of depending on the test profile.
                    foreach(var (display,legacy,withConverted) in new[]{
                        ("Top","Bottom",false),("Bottom","Top",false),
                        ("Free","Top",false),("Free","Bottom",false),
                        ("Bottom","Top",true)})
                    {
                        mode.SetValue(appearance,display);
                        legacyPosition.SetValue(appearance,legacy);
                        var model=new TreeView();
                        TreeViewItem? converted=null;
                        if(withConverted)
                        {
                            var convertedPath=(string)type.GetProperty("ConvertedVirtualFolderRoot",BindingFlags.Static|BindingFlags.NonPublic)!.GetValue(null)!;
                            converted=new TreeViewItem{Header="Converted",Tag=PhysicalTag(convertedPath)};
                            model.Items.Add(converted);
                        }
                        var placedPhysical=new TreeViewItem{Header="A",Tag=PhysicalTag(nas+@"\A",sourceId)};
                        add.Invoke(main,new object[]{model,placedPhysical});
                        type.GetMethod("PlaceVirtualRoot",flags)!.Invoke(main,new object[]{model,Array.Empty<VirtualFolderRepository.Folder>()});
                        var virtualRoot=Rows(model).Single(r=>r.Tag?.GetType().Name=="VirtualFolderTag");
                        if(Rows(virtualRoot).Any(r=>r.Tag?.GetType().Name=="VirtualFavoriteTag"))
                            throw new Exception("Favorite was incorrectly placed inside the general virtual root.");
                        var actual=placement=="Subdirectory"?Rows(placedPhysical).Single():Rows(model).Single(r=>r.Tag?.GetType().Name=="VirtualFavoriteTag");
                        var shortcutRoot=Rows(model).Single(r=>r.Tag?.GetType().Name=="FavoriteShortcutsRootTag");
                        var tag=Rows(shortcutRoot).Single().Tag;
                        if(!ReferenceEquals(tag.GetType().GetProperty("Target")!.GetValue(tag),actual))
                            throw new Exception("Favorite binding changed with grouped mode.");
                        var all=model.Items.OfType<TreeViewItem>().ToArray();
                        var dividers=all.Where(r=>r.Tag?.GetType().Name=="FolderSectionDividerTag").ToArray();
                        int physicalIndex=Array.IndexOf(all,placedPhysical),shortcut=Array.IndexOf(all,shortcutRoot),virtualIndex=Array.IndexOf(all,virtualRoot);
                        bool freeSplit=display=="Free"&&legacy=="Bottom";
                        bool topOverview=display!="Bottom";
                        bool bottomOverview=display=="Bottom"||freeSplit;
                        bool topBoundary=topOverview||withConverted;
                        int expectedCount=(topBoundary?1:0)+(bottomOverview?1:0);
                        if(dividers.Length!=expectedCount||dividers.Any(d=>d.IsEnabled||d.IsHitTestVisible))
                            throw new Exception($"Invalid separator count for {display}/{legacy}, converted={withConverted}: {dividers.Length}, expected {expectedCount}.");
                        if(topBoundary&&Array.IndexOf(all,dividers[0])!=physicalIndex-1)
                            throw new Exception("Upper separator must immediately precede the physical tree.");
                        if(bottomOverview&&Array.IndexOf(all,dividers[^1])!=(display=="Bottom"?shortcut:virtualIndex)-1)
                            throw new Exception("Lower separator must immediately precede the lower overview.");
                        if(freeSplit?!(shortcut<physicalIndex&&physicalIndex<virtualIndex):virtualIndex!=shortcut+1)
                            throw new Exception("Favorite and virtual overview placement changed.");
                        if((display=="Bottom"&&shortcut<=physicalIndex)||(topOverview&&shortcut>=physicalIndex)||
                            (converted is not null&&!ReferenceEquals(all[0],converted)))
                            throw new Exception("Overview or converted root is on the wrong side of the physical tree.");
                    }
                }
                finally{mode.SetValue(appearance,prevMode);legacyPosition.SetValue(appearance,prevPosition);}
            }
            // Two same-named folders must not be resolved by caption. The
            // physical target may not yet have a photo-folder ID (empty).
            definitions.Clear();
            const long physicalId=long.MaxValue-5;
            var targetPath=nas+@"\A-Best";
            definitions[physicalId]=new(physicalId,"Physical","-Best",targetPath,true){SourcePath=nas+@"\A"};
            var physicalTree=new TreeView();
            var decoy=new TreeViewItem{Header="A-Best",Tag=PhysicalTag(nas+@"\Other\A-Best",long.MaxValue-6)};
            var exact=new TreeViewItem{Header="A-Best",Tag=PhysicalTag(targetPath)};
            physicalTree.Items.Add(decoy);physicalTree.Items.Add(exact);
            var physicalBind=type.GetMethod("BindFavoriteProjection",flags)!.Invoke(main,new object[]{physicalTree,Rows(physicalTree)});
            var physicalShortcuts=(TreeViewItem)type.GetMethod("BuildFavoriteShortcutRoot",flags)!.Invoke(main,new object?[]{null,physicalBind})!;
            var physicalAlias=Rows(physicalShortcuts).Single().Tag;
            if(!ReferenceEquals(physicalAlias.GetType().GetProperty("Target")!.GetValue(physicalAlias),exact))
                throw new Exception("Physical favorite shortcut did not bind to its exact actual folder.");
            physicalTree.Items.Remove(exact);
            var staleBind=type.GetMethod("BindFavoriteProjection",flags)!.Invoke(main,new object[]{physicalTree,Rows(physicalTree)});
            if(type.GetMethod("BuildFavoriteShortcutRoot",flags)!.Invoke(main,new object?[]{physicalShortcuts,staleBind}) is not null)
                throw new Exception("A stale physical favorite still appears as a dead shortcut.");




        }
        finally{field.SetValue(main,prior);}
        Console.WriteLine("PASS: virtual favorite folders use their chosen empty or unmonitored destination without filesystem writes.");
    }

    private static void VerifyInlineRenameKeyboard(MainWindow main)
    {
        const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic;
        var type=typeof(MainWindow);
        // No filesystem mutation needed: Enter on an unchanged name must
        // close the edit even when another control owns keyboard focus.
        var field=type.GetField("_inlineFolderRename",flags)!;
        var prior=field.GetValue(main);
        var sessionType=type.GetNestedType("InlineFolderRename",BindingFlags.NonPublic)!;
        var grid=new Grid();
        var label=new TextBlock{Visibility=Visibility.Hidden};
        var editor=new TextBox{Text="Rename test"};
        grid.Children.Add(label);grid.Children.Add(editor);
        var session=Activator.CreateInstance(sessionType,BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic,
            null,new object[]{new TreeViewItem(),label,editor,grid,@"C:\Rename test"},null)!;
        try
        {
            field.SetValue(main,session);
            var key=new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,
                PresentationSource.FromVisual(main)!,0,System.Windows.Input.Key.Enter)
                {RoutedEvent=System.Windows.Input.Keyboard.PreviewKeyDownEvent};
            type.GetMethod("PhotoViewerWindow_PreviewKeyDown",flags)!.Invoke(main,new object[]{main,key});
            if(!key.Handled||field.GetValue(main) is not null||grid.Children.Contains(editor)||label.Visibility!=Visibility.Visible)
                throw new Exception("Return must finish the inline rename independently of the editor focus.");
        }
        finally{field.SetValue(main,prior);}
    }
}

