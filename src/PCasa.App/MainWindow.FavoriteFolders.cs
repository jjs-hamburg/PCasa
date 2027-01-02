using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using PCasa.App.Data;
using PCasa.App.Models;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private Dictionary<long,FavoriteRepository.Folder> _favoriteFolders=new();
    private sealed record VirtualFavoriteTag(long SourceId,string Name);
    // A shortcut is bound to the exact normal row during projection, never
    // resolved by name or path inside the selection event.
    private sealed record FavoriteShortcutTag(long SourceId,TreeView Owner,TreeViewItem? Target);
    private sealed record FavoriteShortcutsRootTag;
    private sealed record FolderSectionDividerTag;

    private TreeViewItem? BuildFavoriteShortcutRoot(TreeViewItem? previous,
        Func<FavoriteRepository.Folder,FavoriteShortcutTag> bind)
    {
        var definitions=_favoriteFolders.Values.Where(f=>f.Mode=="Physical"&&f.Created||
            f.Mode=="Virtual"&&_appearance.VirtualFoldersEnabled)
            .OrderBy(f=>f.DisplayName,StringComparer.CurrentCultureIgnoreCase).ThenBy(f=>f.SourceId).ToArray();
        // An old physical export definition is not proof of an existing
        // folder. Keep valid physical shortcuts, but never offer dead ones.
        var aliases=definitions.Select(f=>(Tag:bind(f),Name:f.DisplayName,Mode:f.Mode))
            .Where(a=>a.Mode=="Virtual"||a.Tag.Target is not null).ToArray();
        if(aliases.Length==0)return null;
        var root=previous??new TreeViewItem{Tag=new FavoriteShortcutsRootTag(),
            Header=UiLanguage.T("Favoritenordner"),IsExpanded=true,
            HeaderTemplate=(DataTemplate)FindResource("VirtualFavoriteHeaderTemplate")};
        if(root.Items.OfType<TreeViewItem>().Select(row=>(row.Tag as FavoriteShortcutTag,row.Header as string))
            .SequenceEqual(aliases.Select(a=>((FavoriteShortcutTag?)a.Tag,(string?)a.Name))))return root;
        root.Items.Clear();
        foreach(var alias in aliases)
            root.Items.Add(new TreeViewItem{Tag=alias.Tag,Header=alias.Name,
                HeaderTemplate=(DataTemplate)FindResource("VirtualFavoriteHeaderTemplate")});
        return root;
    }

    private static IEnumerable<TreeViewItem> FavoriteProjectionRows(IEnumerable<TreeViewItem> rows)
    {
        foreach(var row in rows)
        {
            if(row.Tag is FavoriteShortcutsRootTag or FolderSectionDividerTag)continue;
            yield return row;
            foreach(var child in FavoriteProjectionRows(row.Items.OfType<TreeViewItem>()))yield return child;
        }
    }

    private Func<FavoriteRepository.Folder,FavoriteShortcutTag> BindFavoriteProjection(
        TreeView tree,IEnumerable<TreeViewItem> roots)
    {
        if(!_favoriteFolders.Values.Any(f=>f.Mode=="Physical"&&f.Created||
            f.Mode=="Virtual"&&_appearance.VirtualFoldersEnabled))
            return definition=>new FavoriteShortcutTag(definition.SourceId,tree,null);
        var targetPaths=_favoriteFolders.Values.Where(f=>f.Mode=="Physical"&&f.Created)
            .Select(f=>f.ResolvedTargetPath).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var rows=FavoriteProjectionRows(roots).Where(r=>r.Tag is VirtualFavoriteTag||
            r.Tag is FolderTreeTag physicalTag&&targetPaths.Contains(physicalTag.FullPath)).ToArray();
        var physical=rows.Where(r=>r.Tag is FolderTreeTag)
            .ToLookup(r=>((FolderTreeTag)r.Tag).FullPath,StringComparer.OrdinalIgnoreCase);
        var virtualRows=rows.Where(r=>r.Tag is VirtualFavoriteTag)
            .ToLookup(r=>((VirtualFavoriteTag)r.Tag).SourceId);
        var fallback=ReferenceEquals(tree,FlatFoldersTree)
            ?FoldersTree.Items.OfType<TreeViewItem>().Where(r=>r.Tag is FavoriteShortcutsRootTag)
                .SelectMany(r=>r.Items.OfType<TreeViewItem>()).Select(r=>(FavoriteShortcutTag)r.Tag)
                .ToDictionary(t=>t.SourceId)
            :new Dictionary<long,FavoriteShortcutTag>();
        return definition=>
        {
            var matches=definition.Mode=="Virtual"?virtualRows[definition.SourceId]:
                definition.ResolvedTargetPath is string path?physical[path]:Enumerable.Empty<TreeViewItem>();
            // An ambiguous projection must never navigate to an arbitrary row.
            var candidates=matches.Take(2).ToArray();
            var target=candidates.Length==1?candidates[0]:null;
            return target is not null?new FavoriteShortcutTag(definition.SourceId,tree,target):
                fallback.GetValueOrDefault(definition.SourceId)??new FavoriteShortcutTag(definition.SourceId,tree,null);
        };
    }

    private void PlaceFavoriteShortcuts(TreeView tree)
    {
        // Materialize just the branches owning favorite definitions before
        // binding aliases. This is projection work, not click-time navigation.
        if(ReferenceEquals(tree,FoldersTree))
            foreach(var definition in _favoriteFolders.Values)
            {
                if(definition.Mode=="Virtual"&&_appearance.VirtualFoldersEnabled&&definition.Placement!="Custom"&&
                    !_appearance.VirtualAlbumPlacements.ContainsKey("favorite:"+definition.SourceId))
                    GetCatalogTreeFolder(definition.SourceId);
                else if(definition.Mode=="Physical"&&definition.Created&&definition.ResolvedTargetPath is string path)
                    FindFolderTreeItemByPath(tree,path);
            }
        var old=tree.Items.OfType<TreeViewItem>().FirstOrDefault(row=>row.Tag is FavoriteShortcutsRootTag);
        var root=BuildFavoriteShortcutRoot(old,BindFavoriteProjection(tree,tree.Items.OfType<TreeViewItem>()));
        var rows=tree.Items.OfType<TreeViewItem>().Where(r=>r.Tag is not (FavoriteShortcutsRootTag or FolderSectionDividerTag)).ToList();
        foreach(var divider in tree.Items.OfType<TreeViewItem>().Where(r=>r.Tag is FolderSectionDividerTag).ToArray())tree.Items.Remove(divider);
        int index=FavoriteShortcutIndex(rows);
        if(old is not null&&(root is null||tree.Items.IndexOf(old)!=index))tree.Items.Remove(old);
        if(root is not null&&!tree.Items.Contains(root))tree.Items.Insert(index,root);
    }

    private int FavoriteShortcutIndex(List<TreeViewItem> rows)
    {
        if(_appearance.VirtualFolderDisplayMode=="Bottom")
        {
            int root=rows.FindIndex(r=>r.Tag is VirtualFolderTag {Id:""});
            return root>=0?root:rows.Count;
        }
        return rows.FirstOrDefault()?.Tag is FolderTreeTag tag&&IsConvertedVirtualFolderRoot(tag.FullPath)?1:0;
    }

    private static bool IsOverviewRoot(TreeViewItem row)
        => row.Tag is FavoriteShortcutsRootTag or VirtualFolderTag {Id:""};

    private static bool IsSpecialTopFolder(TreeViewItem row)
        => IsOverviewRoot(row)||row.Tag is FolderTreeTag tag&&IsConvertedVirtualFolderRoot(tag.FullPath);

    private TreeViewItem CreateFolderSectionDivider()
    {
        var line=new FrameworkElementFactory(typeof(Border));
        line.SetValue(Border.HeightProperty,1d);
        line.SetValue(Border.VerticalAlignmentProperty,VerticalAlignment.Center);
        line.SetValue(Border.MarginProperty,new Thickness(4,0,4,0));
        line.SetResourceReference(Border.BackgroundProperty,"PcasaDividerBrush");
        return new TreeViewItem{Tag=new FolderSectionDividerTag(),IsEnabled=false,
            Focusable=false,IsHitTestVisible=false,Height=13,
            Template=new ControlTemplate(typeof(TreeViewItem)){VisualTree=line}};
    }

    private void InsertFolderSectionDivider(List<TreeViewItem> rows,IEnumerable<TreeViewItem> existing)
    {
        rows.RemoveAll(r=>r.Tag is FolderSectionDividerTag);
        var reusable=new Queue<TreeViewItem>(existing);
        TreeViewItem Divider()=>reusable.Count>0?reusable.Dequeue():CreateFolderSectionDivider();
        int top=rows.TakeWhile(IsSpecialTopFolder).Count();
        int bottom=rows.Count-rows.AsEnumerable().Reverse().TakeWhile(IsOverviewRoot).Count();
        if(top>=bottom)return;
        if(top>0&&rows.Skip(top).Take(bottom-top).Any(r=>r.Tag is FolderTreeTag))
        {rows.Insert(top,Divider());bottom++;}
        if(bottom<rows.Count&&rows.Take(bottom).Any(r=>r.Tag is FolderTreeTag))
            rows.Insert(bottom,Divider());
    }

    private void UpdateFolderSectionDivider(TreeView tree)
    {
        var old=tree.Items.OfType<TreeViewItem>().Where(r=>r.Tag is FolderSectionDividerTag).ToArray();
        foreach(var divider in old)tree.Items.Remove(divider);
        var rows=tree.Items.OfType<TreeViewItem>().ToList();
        InsertFolderSectionDivider(rows,old);
        foreach(var divider in rows.Where(r=>r.Tag is FolderSectionDividerTag))
            tree.Items.Insert(rows.IndexOf(divider),divider);
    }

    private async Task NavigateFavoriteShortcutAsync(FavoriteShortcutTag shortcut,TreeView tree,TreeViewItem alias)
    {
        // WPF raises SelectedItemChanged during the selection transaction.
        // Never select another row inside that transaction.
        await Dispatcher.InvokeAsync(()=>
        {
            if(_shutdownStarted||_rebuildingFolderTree||!ReferenceEquals(tree.SelectedItem,alias))return;
            if(shortcut.Target is not { } actual||
                FolderTreeNavigation.VisibleAncestor(shortcut.Owner,actual) is null)
            {PublishPassiveStatus(UiLanguage.T("Ordner nicht verfügbar."));return;}
            var owner=shortcut.Owner;
            if(ReferenceEquals(owner,FoldersTree)&&ReferenceEquals(tree,FlatFoldersTree))
                FolderTreeViewRadio.IsChecked=true;
            var priorSync=_syncingFolderSelection;
            _syncingFolderSelection=true;
            try
            {
                FolderTreeNavigation.ExpandAncestors(owner,actual);
                actual.IsSelected=true;
            }
            finally{_syncingFolderSelection=priorSync;}
            UpdateGalleryFolderVisibility(preserveGalleryAnchor:false);
            SaveFolderTreeState();
            BrowseFoldersTree_SelectedItemChanged(owner,new RoutedPropertyChangedEventArgs<object>(alias,actual));
            if(FindTreeScrollViewer(owner) is { } scroll)FolderTreeNavigation.RevealHeader(owner,actual,scroll);
            else actual.BringIntoView();
        },System.Windows.Threading.DispatcherPriority.Background);
    }
    // A projection-only ancestor is not a monitored or filesystem folder.
    // In particular, it can exist on a read-only or disconnected share.
    private sealed record VirtualFavoriteContainerTag(string FullPath);
    private readonly HashSet<string> _collapsedVirtualFavoritePaths=new(StringComparer.OrdinalIgnoreCase);
    private long? _virtualFavoriteFolder;
    private const string FavoriteSyncRecipeType="favorite-folder-sync-v1";
    private sealed record FavoriteSyncRecipe(long SourceId,string Source,string Target,bool ConvertVirtual=false);
    private bool _favoriteFolderCommandActive;

    private async void VirtualFolderOptions_Click(object sender,RoutedEventArgs e)
    {
        var dialog=new Window{Owner=this,Title=UiLanguage.T("Virtuelle Ordner"),Width=740,
            SizeToContent=SizeToContent.Height,ResizeMode=ResizeMode.NoResize,
            WindowStartupLocation=WindowStartupLocation.CenterOwner,ShowInTaskbar=false};
        dialog.SetResourceReference(Window.BackgroundProperty,"PcasaPanelBrush");
        dialog.SetResourceReference(Window.ForegroundProperty,"PcasaTextBrush");
        var panel=new StackPanel{Margin=new Thickness(16)};
        var enabled=new CheckBox{Content=UiLanguage.T("Virtuelle Ordner aktivieren"),IsChecked=_appearance.VirtualFoldersEnabled,Margin=new Thickness(0,0,0,8)};
        panel.Children.Add(enabled);panel.Children.Add(new Separator());
        var grid=new Grid{Margin=new Thickness(0,8,0,10)};
        grid.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
        grid.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1)});
        grid.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
        for(int i=0;i<6;i++)grid.RowDefinitions.Add(new RowDefinition{Height=GridLength.Auto});
        panel.Children.Add(grid);
        void Cell(UIElement child,int row,int column)
        {Grid.SetRow(child,row);Grid.SetColumn(child,column);if(child is FrameworkElement element)element.Margin=new Thickness(8,3,8,3);grid.Children.Add(child);}
        var line=new Border{BorderThickness=new Thickness(1,0,0,0)};
        line.SetResourceReference(Border.BorderBrushProperty,"PcasaDividerBrush");
        Grid.SetColumn(line,1);Grid.SetRowSpan(line,6);grid.Children.Add(line);
        Cell(new TextBlock{Text=UiLanguage.T("Favoritenordner"),FontWeight=FontWeights.SemiBold},0,0);
        Cell(new TextBlock{Text=UiLanguage.T("Virtuelle Ordner"),FontWeight=FontWeights.SemiBold},0,2);
        RadioButton[] Choices(Panel target,string group,string selected,(string Value,string Label)[] items)
        {
            var radioButtons=items.Select(item=>new RadioButton{GroupName=group,Tag=item.Value,
                Content=UiLanguage.T(item.Label),IsChecked=item.Value==selected,Margin=new Thickness(0,3,0,3)}).ToArray();
            foreach(var button in radioButtons)target.Children.Add(button);
            if(!radioButtons.Any(button=>button.IsChecked==true))radioButtons[0].IsChecked=true;
            return radioButtons;
        }
        var modePanel=new StackPanel();Cell(modePanel,1,0);
        var modes=Choices(modePanel,"FavoriteMode",_appearance.FavoriteFolderMode,
            new[]{("Physical","Physisch"),("Virtual","Virtuell"),("Ask","Nachfragen")});
        TextBox Suffix(int column,string text)
        {
            var group=new StackPanel();group.Children.Add(new TextBlock{Text=UiLanguage.T("Namenssuffix")});
            var field=new TextBox{Text=text};group.Children.Add(field);Cell(group,2,column);return field;
        }
        var suffix=Suffix(0,_appearance.FavoriteFolderSuffix);
        var virtualSuffix=Suffix(2,_appearance.VirtualFolderSuffix);
        (RadioButton[] Choices,TextBox Path) Placement(int column,string group,string selected,string path)
        {
            var stack=new StackPanel();stack.Children.Add(new TextBlock{Text=UiLanguage.T("Platzierung"),Margin=new Thickness(0,0,0,3)});
            var choices=Choices(stack,group,selected,new[]{("Parallel","Parallelverzeichnis"),("Subdirectory","Unterverzeichnis"),("Custom","Freier Zielpfad")});
            Cell(stack,3,column);
            var pathPanel=new Grid();pathPanel.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
            pathPanel.ColumnDefinitions.Add(new ColumnDefinition{Width=GridLength.Auto});
            var box=new TextBox{Text=path,Margin=new Thickness(0,0,4,0)};
            var browse=new Button{Content=UiLanguage.T("Durchsuchen")};
            Grid.SetColumn(browse,1);pathPanel.Children.Add(box);pathPanel.Children.Add(browse);Cell(pathPanel,4,column);
            pathPanel.IsEnabled=choices[2].IsChecked==true;
            foreach(var choice in choices)choice.Checked+=(_,_)=>pathPanel.IsEnabled=choices[2].IsChecked==true;
            browse.Click+=(_,_)=>{var picker=new Microsoft.Win32.OpenFolderDialog();if(Directory.Exists(box.Text))picker.InitialDirectory=box.Text;
                if(picker.ShowDialog(dialog)==true)box.Text=picker.FolderName;};
            return (choices,box);
        }
        var (placements,pathBox)=Placement(0,"FavoritePlacement",_appearance.FavoriteFolderPlacement,_appearance.FavoriteFolderCustomRoot);
        var (virtualPlacements,virtualPathBox)=Placement(2,"VirtualPlacement",_appearance.VirtualFolderPlacement,_appearance.VirtualFolderCustomRoot);
        var removal=new StackPanel();
        removal.Children.Add(new TextBlock{Text=UiLanguage.T("Bilder löschen"),Margin=new Thickness(0,0,0,3)});
        var removalChoices=Choices(removal,"VirtualImageDeletion",_appearance.ConfirmVirtualImageDeletion?"Confirm":"Direct",
            new[]{("Confirm","Mit Rückfrage"),("Direct","Ohne Rückfrage")});
        Cell(removal,5,2);
        var buttons=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right};
        var ok=new Button{Content=UiLanguage.T("Speichern"),IsDefault=true,MinWidth=90,Margin=new Thickness(0,0,6,0)};
        var cancel=new Button{Content=UiLanguage.T("Abbrechen"),IsCancel=true,MinWidth=90};
        buttons.Children.Add(ok);buttons.Children.Add(cancel);
        var portablePanel=new StackPanel{Margin=new Thickness(0,0,0,14)};
        portablePanel.Children.Add(new Separator{Margin=new Thickness(0,0,0,8)});
        var portableActions=new Grid();
        portableActions.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
        portableActions.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
        var export=new Button{Content=UiLanguage.T("Exportieren …"),Margin=new Thickness(0,0,3,0)};
        var import=new Button{Content=UiLanguage.T("Importieren …"),Margin=new Thickness(3,0,0,0)};
        Grid.SetColumn(import,1);portableActions.Children.Add(export);portableActions.Children.Add(import);
        portablePanel.Children.Add(portableActions);
        var pending=new TextBlock{Margin=new Thickness(0,7,0,4)};
        var retry=new Button{Content=UiLanguage.T("Offene Zuordnungen erneut prüfen")};
        portablePanel.Children.Add(pending);portablePanel.Children.Add(retry);
        panel.Children.Add(portablePanel);panel.Children.Add(buttons);
        dialog.MaxHeight=SystemParameters.WorkArea.Height*.94;
        dialog.Content=new ScrollViewer{Content=panel,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};

        var portableBusy=false;
        void SetPending(int value)
        {
            pending.Text=UiLanguage.Format("Offene Zuordnungen: {0:N0}",value);
            pending.Visibility=value>0?Visibility.Visible:Visibility.Collapsed;
            retry.Visibility=value>0?Visibility.Visible:Visibility.Collapsed;
        }
        SetPending(new VirtualFolderRepository(_database).PendingCount());
        async Task RunPortable(Func<Task> action)
        {
            if(portableBusy)return;
            portableBusy=true;
            foreach(var button in new[]{export,import,retry,ok,cancel})button.IsEnabled=false;
            try
            {
                await action();
                SetPending(await Task.Run(()=>new VirtualFolderRepository(_database).PendingCount()));
            }
            catch(Exception ex){if(!_shutdownStarted)PcasaDialog.Show(dialog,ex.Message,"PCasa",MessageBoxButton.OK,MessageBoxImage.Warning);}
            finally
            {
                portableBusy=false;
                foreach(var button in new[]{export,import,retry,ok,cancel})button.IsEnabled=true;
            }
        }
        dialog.Closing+=(_,args)=>{if(portableBusy)args.Cancel=true;};
        export.Click+=async (_,_)=>await RunPortable(()=>ExportVirtualAlbumAsync(dialog));
        import.Click+=async (_,_)=>await RunPortable(()=>ImportVirtualAlbumAsync(dialog));
        retry.Click+=async (_,_)=>await RunPortable(async ()=>
        {
            await Task.Run(()=>new VirtualFolderRepository(_database).ResolvePending());
            await RefreshVirtualCountsAsync();
            if(_appearance.VirtualFoldersEnabled)await ApplyTagFilterAsync();
        });
        ok.Click+=(_,_) =>
        {
            if(!FavoriteRepository.ValidSuffix(suffix.Text)||virtualSuffix.Text.Length>0&&!FavoriteRepository.ValidSuffix(virtualSuffix.Text))
            {
                PcasaDialog.Show(dialog,UiLanguage.T("Ungültiger Ordnername."),"PCasa",MessageBoxButton.OK,MessageBoxImage.Warning);
                return;
            }
            try
            {
                if(placements[2].IsChecked==true)pathBox.Text=FavoriteRepository.NormalizeCustomRoot(pathBox.Text);
                if(virtualPlacements[2].IsChecked==true)virtualPathBox.Text=FavoriteRepository.NormalizeCustomRoot(virtualPathBox.Text);
            }
            catch(Exception ex) when(ex is ArgumentException or IOException or NotSupportedException)
            {PcasaDialog.Show(dialog,UiLanguage.T("Ungültiger Zielpfad."),"PCasa",MessageBoxButton.OK,MessageBoxImage.Warning);return;}
            dialog.DialogResult=true;
        };
        if(dialog.ShowDialog()!=true)return;
        var enable=enabled.IsChecked==true;
        bool treeChanged=enable!=_appearance.VirtualFoldersEnabled;
        bool leftVirtual=!enable&&VirtualCollectionActive;
        _appearance.VirtualFoldersEnabled=enable;
        _appearance.ConfirmVirtualImageDeletion=removalChoices[0].IsChecked==true;
        _appearance.VirtualFolderPlacement=(string)virtualPlacements.Single(button=>button.IsChecked==true).Tag;
        _appearance.VirtualFolderSuffix=virtualSuffix.Text;
        _appearance.VirtualFolderCustomRoot=virtualPathBox.Text;
        if(leftVirtual)ClearVirtualFavoriteScope();
        _appearance.FavoriteFolderMode=(string)modes.Single(button=>button.IsChecked==true).Tag;
        _appearance.FavoriteFolderPlacement=(string)placements.Single(button=>button.IsChecked==true).Tag;
        _appearance.FavoriteFolderSuffix=suffix.Text;
        _appearance.FavoriteFolderCustomRoot=pathBox.Text;
        SaveAppearance();
        if(treeChanged)
        {
            RefreshFolderTree(preserveGalleryAnchor:!leftVirtual);
            await RefreshVirtualCountsAsync();
            if(treeChanged||leftVirtual)await ApplyTagFilterAsync(scrollToTop:false);
        }
    }

    private long _favoriteFolderMenuRevision;

    private async void ConfigureFavoriteFolderMenuItem(ContextMenu menu,MenuItem item,long? id)
    {
        var revision=++_favoriteFolderMenuRevision;
        item.Tag=id;
        var detach=menu.Items.OfType<MenuItem>().FirstOrDefault(m=>m.Name=="ContextDetachPhysicalFavoriteMenuItem");
        if(detach is null)
        {
            detach=new MenuItem{Name="ContextDetachPhysicalFavoriteMenuItem",Header=UiLanguage.T("Favoritenordner-Verknüpfung entfernen")};
            detach.Click+=DetachPhysicalFavorite_Click;
            menu.Items.Insert(menu.Items.IndexOf(item)+1,detach);
        }
        bool physical=id is long physicalId&&_favoriteFolders.GetValueOrDefault(physicalId)?.Mode=="Physical";
        detach.Tag=id;
        detach.Visibility=physical?Visibility.Visible:Visibility.Collapsed;
        detach.IsEnabled=physical&&!_favoriteFolderCommandActive&&!FaceFileOperationsBlocked;
        // Existing physical exports must remain updatable when their last
        // favorite is removed. New exports require at least one favorite.
        bool exists=id is long folder&&_favoriteFolders.ContainsKey(folder);
        if(!_appearance.VirtualFoldersEnabled&&((id is long existingId&&_favoriteFolders.GetValueOrDefault(existingId)?.Mode=="Virtual")||(!exists&&_appearance.FavoriteFolderMode=="Virtual")))
        {item.Visibility=Visibility.Collapsed;item.IsEnabled=false;return;}
        item.Visibility=exists?Visibility.Visible:Visibility.Collapsed;
        item.IsEnabled=exists&&!_favoriteFolderCommandActive&&!FaceFileOperationsBlocked;
        item.Header=UiLanguage.T(exists?"Favoritenverzeichnis aktualisieren":"Favoritenverzeichnis erstellen");
        if(exists||id is not long sourceId||_favoriteIds.Count==0)return;
        try
        {
            bool hasFavorites=await Task.Run(()=>new FavoriteRepository(_database).HasFavoritesInFolder(sourceId));
            // An earlier read must never alter another folder's open menu.
            if(revision!=_favoriteFolderMenuRevision||_shutdownStarted||
               item.Tag is not long currentId||currentId!=sourceId||
               !menu.IsOpen||!menu.Items.Contains(item))return;
            item.Visibility=hasFavorites?Visibility.Visible:Visibility.Collapsed;
            item.IsEnabled=hasFavorites&&!_favoriteFolderCommandActive&&!FaceFileOperationsBlocked;
        }
        catch(Exception ex){if(!_shutdownStarted)PCasaDiagnostics.Write("Favorite.FolderMenu",ex);}
    }

    private ContextMenu CreateFlatFavoriteMenu(FolderTreeTag tag)
    {
        var menu=new ContextMenu();
        var info=new MenuItem{Header=UiLanguage.T("Ordnerinformationen")};
        info.Click+=(_,_)=>ShowFolderContextInfo(tag);
        menu.Items.Add(info);
        var item=new MenuItem{Visibility=Visibility.Collapsed};
        item.Click+=FavoriteFolderContext_Click;
        menu.Items.Add(item);
        if(_appearance.VirtualFoldersEnabled)
        {var create=new MenuItem{Header=UiLanguage.T("Virtuellen Ordner erstellen"),IsEnabled=!FaceFileOperationsBlocked};create.Click+=async (_,_)=>await CreateVirtualFolderAsync("",tag);menu.Items.Add(create);}
        if(IsRawFolder(tag))
        {
            var link=new MenuItem{Header=UiLanguage.T(DevelopmentLinkCaption)};
            link.Click+=(_,_)=>OpenDevelopmentLinkDialog(tag.FullPath);
            menu.Items.Add(link);
        }
        menu.Items.Add(new Separator());
        var cut=new MenuItem{Header=UiLanguage.T("Ausschneiden")};
        var copy=new MenuItem{Header=UiLanguage.T("Kopieren")};
        var paste=new MenuItem{Header=UiLanguage.T("Einfügen")};
        cut.Click+=(_,_)=>CopyFolderToClipboard(true,tag);
        copy.Click+=(_,_)=>CopyFolderToClipboard(false,tag);
        paste.Click+=async (_,_)=>await PasteFolderAsync(tag);
        menu.Items.Add(cut);menu.Items.Add(copy);menu.Items.Add(paste);
        menu.Items.Add(new Separator());menu.Items.Add(WorkspaceFolderMenuItem(tag));
        menu.Opened+=(_,_)=>{
            ConfigureFavoriteFolderMenuItem(menu,item,tag.PhotoFolderId);
            var state=FolderTransferMenuState(tag);
            cut.IsEnabled=state.Cut;copy.IsEnabled=state.Copy;paste.IsEnabled=state.Paste;
        };
        return menu;
    }

    private async void DetachPhysicalFavorite_Click(object sender,RoutedEventArgs e)
    {
        if(sender is not MenuItem {Tag:long id}||_favoriteFolderCommandActive||FaceFileOperationsBlocked||
            _favoriteFolders.GetValueOrDefault(id) is not {Mode:"Physical"} definition)return;
        if(PcasaDialog.Show(this,UiLanguage.T("Nur die Favoritenordner-Verknüpfung entfernen? Dateien und Favoritenmarkierungen bleiben erhalten.")+"\n\n"+definition.ResolvedTargetPath,
            UiLanguage.T("Favoritenordner-Verknüpfung entfernen"),MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes)return;
        _favoriteFolderCommandActive=true;
        try
        {
            bool pending=await Task.Run(()=>DurablePackageJournal.OpenExisting(_database).Pending().Any(row=>
                row.Type==FavoriteSyncRecipeType&&JsonSerializer.Deserialize<FavoriteSyncRecipe>(row.Payload)?.SourceId==id));
            if(pending)throw new IOException(UiLanguage.T("Bitte zuerst den offenen Favoritenordner-Auftrag im Taskmanager beenden oder löschen."));
            if(!await Task.Run(()=>new FavoriteRepository(_database).ForgetPhysicalFolder(definition)))
                throw new IOException(UiLanguage.T("Die Favoritenordner-Verknüpfung wurde zwischenzeitlich geändert."));
            await ReloadWorkspaceFavoriteFoldersAsync();
            RefreshFolderTree(preserveGalleryAnchor:true);
        }
        catch(Exception ex){if(!_shutdownStarted)ShowFileActionError(ex);}
        finally{_favoriteFolderCommandActive=false;}
    }

    private async void FavoriteFolderContext_Click(object sender,RoutedEventArgs e)
    {
        if(sender is not MenuItem {Tag:long id,Visibility:Visibility.Visible}||_favoriteFolderCommandActive||FaceFileOperationsBlocked)return;
        _favoriteFolderCommandActive=true;
        try
        {
            var definition=_favoriteFolders.GetValueOrDefault(id);
            if(definition is null)
            {
                if(!await Task.Run(()=>new FavoriteRepository(_database).HasFavoritesInFolder(id)))return;
                var mode=_appearance.FavoriteFolderMode;
                if(!_appearance.VirtualFoldersEnabled&&mode!="Physical")
                {
                    if(mode=="Virtual")return; // Never create a hidden album or silently write physical copies.
                    if(PcasaDialog.Show(this,UiLanguage.T("Physisches Favoritenverzeichnis erstellen?"),UiLanguage.T("Favoritenordner"),MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes)return;
                    mode="Physical";
                }
                if(mode is not ("Physical" or "Virtual"))
                {
                    var answer=PcasaDialog.Show(this,UiLanguage.T("Wie soll das Favoritenverzeichnis erstellt werden?"),
                        UiLanguage.T("Favoritenordner"),MessageBoxButton.YesNoCancel,MessageBoxImage.Question,
                        MessageBoxResult.Cancel,new Dictionary<MessageBoxResult,string>
                        {
                            [MessageBoxResult.Yes]=UiLanguage.T("Physisch"),
                            [MessageBoxResult.No]=UiLanguage.T("Virtuell")
                        });
                    if(answer==MessageBoxResult.Cancel)return;
                    mode=answer==MessageBoxResult.Yes?"Physical":"Virtual";
                }
                var suffix=_appearance.FavoriteFolderSuffix;
                var placement=_appearance.FavoriteFolderPlacement;
                var customRoot=_appearance.FavoriteFolderCustomRoot;
                definition=await Task.Run(()=>new FavoriteRepository(_database).CreateFolder(id,mode,suffix,placement,customRoot));
                await ReloadWorkspaceFavoriteFoldersAsync();
            }
            if(definition.Mode=="Virtual")
            {
                RefreshFolderTree(preserveGalleryAnchor:true);
                _=RefreshVirtualCountsAsync();
                if(definition.Placement=="Custom")
                {
                    var tree=_appearance.FlatFolderView?FlatFoldersTree:FoldersTree;
                    if(FindVirtualFavoriteNode(tree,id) is { } row&&FindTreeScrollViewer(tree) is { } scroll)
                        FolderTreeNavigation.RevealHeader(tree,row,scroll);
                }
                if(_appearance.VirtualFoldersEnabled)await ApplyTagFilterAsync();
                StatusText.Text=UiLanguage.T("Favoritenverzeichnis aktualisiert");
                return;
            }
            await AdmitFavoriteFolderSyncAsync(definition);
        }
        catch(OperationCanceledException){}
        catch(Exception ex){if(!_shutdownStarted)ShowFileActionError(ex);}
        finally{_favoriteFolderCommandActive=false;}
    }

    private async Task AdmitFavoriteFolderSyncAsync(FavoriteRepository.Folder definition)
    {
        var source=await Task.Run(()=>new FavoriteRepository(_database).ReadSource(definition.SourceId).SourcePath);
        var target=definition.TargetPath??throw new IOException("Favorites destination missing.");
        var request=new FavoriteSyncRecipe(definition.SourceId,source,target);
        // Retry the same accepted operation rather than queue duplicates.
        var existing=await Task.Run(()=>DurablePackageJournal.OpenExisting(_database).Pending()
            .Where(row=>row.Type==FavoriteSyncRecipeType)
            .FirstOrDefault(row=>JsonSerializer.Deserialize<FavoriteSyncRecipe>(row.Payload)?.SourceId==definition.SourceId));
        if(existing is not null)
        {
            if(existing.State=="deferred")await Task.Run(()=>_scheduler.RetryDurableTask(existing.Key));
            else if(existing.State=="paused")await Task.Run(()=>_scheduler.ResumeDurableTask(existing.Key));
            _taskManagerWindow?.RequestRefresh();
            return;
        }
        var key="favorite:sync:"+Guid.NewGuid().ToString("N");
        BeginVisibleManualOperationForDirectory(key,UiLanguage.T("Favoritenverzeichnis aktualisieren"),0,target);
        try
        {
            var completion=await _scheduler.AdmitDurableRecipeAsync(key,FavoriteSyncRecipeType,
                JsonSerializer.Serialize(request),SchedulerPriority.ManualAction);
            await completion;
            if(!_shutdownStarted&&await Task.Run(()=>DurablePackageJournal.OpenExisting(_database).CompletedPayload(key)) is not null)
                PublishTransferCompletionStatus(UiLanguage.T("Favoritenverzeichnis aktualisiert"));
        }
        finally{EndVisibleManualOperation(key);}
    }

    private SchedulerTaskPackage BuildFavoriteSyncPackage(string key,string payload)
    {
        var request=JsonSerializer.Deserialize<FavoriteSyncRecipe>(payload)??throw new InvalidDataException("Invalid favorites recipe.");
        var package=new SchedulerTaskPackage(key);
        package.AddStep(token=>
        {
            token.ThrowIfCancellationRequested();
            var store=new FavoriteRepository(_database);
            var definition=store.ReadFolders().GetValueOrDefault(request.SourceId);
            if(definition is null||(definition.TargetPath??(request.ConvertVirtual?FavoriteRepository.TargetPath(request.Source,definition.Suffix,definition.Placement,definition.CustomRoot):null))!=request.Target)throw new IOException("Favorites definition changed.");
            using var own=OriginalFileMutationReceipts.Begin(request.Target);
            store.SynchronizePhysical(request.SourceId,token,(done,total,path)=>
                _scheduler.ReportProgress(key,"Favoritenverzeichnis aktualisieren",done,total,path),request.ConvertVirtual);
            if(FavoriteTargetOwner(request.Target) is null&&!IsRemovableFolderTarget(request.Target))
                new FolderManagerSelectionService(_database).EnsureMonitoredFolder(request.Target,token);
            var owner=FavoriteTargetOwner(request.Target);
            if(owner is not null&&!string.Equals(FolderExclusionRules.Normalize(owner.LocalPath),
                FolderExclusionRules.Normalize(request.Target),StringComparison.OrdinalIgnoreCase))
                _folderRepository.RegisterCreatedDirectory(owner.Id,request.Target);
            var info=new DirectoryInfo(request.Target);
            own.ConfirmDirectory(info.CreationTimeUtc.Ticks,info.LastWriteTimeUtc.Ticks);
            return Task.CompletedTask;
        });
        package.AddStep(async token=>
        {
            var owner=FavoriteTargetOwner(request.Target);
            if(owner is not null)
            {
                using var scan=new CompleteFolderScanStep(this,request.Target,null,expectedMonitoredFolderId:owner.Id,
                    acknowledgeTargetedPending:string.Equals(FolderExclusionRules.Normalize(owner.LocalPath),
                        FolderExclusionRules.Normalize(request.Target),StringComparison.OrdinalIgnoreCase),durableScanKey:key);
                await scan.ExecuteAsync(token);
                if(scan.Result is {Failed:>0})throw new IOException("Favorites catalog reconciliation failed.");
            }
            if(!Dispatcher.HasShutdownStarted)
                _=Dispatcher.BeginInvoke(new Action(async ()=>
                {
                    if(_shutdownStarted)return;
                    try
                    {
                        await ReloadWorkspaceFavoriteFoldersAsync();
                        if(request.ConvertVirtual&&_virtualFavoriteFolder==request.SourceId)ClearVirtualFavoriteScope();
                        await RefreshFolderMutationProjectionAsync(copiedTarget:request.Target);
                    }
                    catch(Exception ex){PCasaDiagnostics.Write("Favorite.FolderProjection",ex);}
                }));
        });
        return package;
    }

    private MonitoredFolder? FavoriteTargetOwner(string target)
    {
        var owner=FolderExclusionRules.FindOwner(target,_folderRepository.GetAll());
        return owner is not null&&!FolderExclusionRules.IsExcluded(target,
            _folderRepository.GetExcludedPaths(owner.Id),_folderRepository.GetIncludedPaths(owner.Id))?owner:null;
    }

    // Virtual rows deliberately do not carry FolderTreeTag. Every filesystem
    // action, rename, path resolution and scanner remains restricted to real folders.
    private void AddFolderWithFavorite(ItemsControl parent,TreeViewItem physical)
    {
        parent.Items.Add(physical);
        if(!_appearance.VirtualFoldersEnabled)return;
        if(physical.Tag is not FolderTreeTag {PhotoFolderId:long id} tag||
            !_favoriteFolders.TryGetValue(id,out var definition)||definition.Mode!="Virtual")return;
        if(definition.Placement=="Custom"||_appearance.VirtualAlbumPlacements.ContainsKey("favorite:"+id))return; // appended once at its chosen virtual destination
        var row=CreateVirtualFavoriteRow(id,definition.DisplayName);
        if(definition.Placement=="Subdirectory"&&!ReferenceEquals(parent,FlatFoldersTree))physical.Items.Add(row);
        else parent.Items.Add(row);
    }

    // Resolve the existing placement, not the current global preference.
    // Before/After share the anchor's physical parent; Child uses the anchor.
    private string FavoriteConversionParent(FavoriteRepository.Folder definition)
    {
        if(_appearance.VirtualAlbumPlacements.TryGetValue("favorite:"+definition.SourceId,out var placement)&&placement.Kind!="Legacy")
        {
            var anchor=placement.ResolvePath(_photoFolders.ToDictionary(f=>f.Id,f=>f.LocalPath));
            if(string.IsNullOrWhiteSpace(anchor))throw new IOException(UiLanguage.T("Ordner nicht verfügbar."));
            return placement.Kind=="Child"?anchor:Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(anchor))??
                throw new IOException(UiLanguage.T("Ordner nicht verfügbar."));
        }
        return Path.GetDirectoryName(definition.ResolvedTargetPath??throw new IOException(UiLanguage.T("Ordner nicht verfügbar.")))??
            throw new IOException(UiLanguage.T("Ordner nicht verfügbar."));
    }

    private TreeViewItem CreateVirtualFavoriteRow(long id,string name)
    {
        var virtualTag=new VirtualFavoriteTag(id,name);
        var row=new TreeViewItem{Header=VirtualFolderHeader(name,_virtualFavoriteCounts.GetValueOrDefault(id)),Tag=virtualTag,AllowDrop=false,
            HeaderTemplate=(DataTemplate)FindResource("VirtualFavoriteHeaderTemplate")};
        var menu=new ContextMenu();
        var remove=new MenuItem{Header=UiLanguage.T("Favoritenverzeichnis entfernen")};
        remove.Click+=async (_,_)=>await RemoveVirtualFavoriteAsync(id);
        menu.Items.Add(remove);
        var convert=new MenuItem{Header=UiLanguage.T("In physischen Ordner umwandeln")};
        convert.Click+=async (_,_)=>{try{if(_favoriteFolders.TryGetValue(id,out var definition)&&definition.Mode=="Virtual")
            await AdmitVirtualExportAsync("favorite:"+id,FavoriteConversionParent(definition),true);}catch(Exception ex){ShowFileActionError(ex);}};
        menu.Items.Add(WorkspaceFolderMenuItem(virtualTag));
        menu.Items.Add(convert);row.ContextMenu=menu;
        // A virtual folder is only a leaf in the existing navigation tree.
        // Capture the original press, not a recycled/changed selection.
        Point start=default;bool pressed=false;
        row.PreviewMouseLeftButtonDown+=(_,args)=>
        {
            if(FindInlineRenameAncestor<TreeViewItem>(args.OriginalSource as DependencyObject)!=row)return;
            start=args.GetPosition(row);pressed=true;
        };
        row.PreviewMouseLeftButtonUp+=(_,_)=>pressed=false;
        row.PreviewMouseMove+=async (_,args)=>
        {
            if(!pressed||args.LeftButton!=MouseButtonState.Pressed||FaceFileOperationsBlocked)return;
            var point=args.GetPosition(row);
            if(Math.Abs(point.X-start.X)<SystemParameters.MinimumHorizontalDragDistance&&
               Math.Abs(point.Y-start.Y)<SystemParameters.MinimumVerticalDragDistance)return;
            pressed=false;args.Handled=true;
            await DragVirtualFolderAsync(row,"favorite:"+id);
        };
        return row;
    }

    // Catalog foreign keys own source identity. The transient photo-folder
    // projection is not a second admission test for saved virtual albums.
    private void AppendCustomVirtualFavorites(ItemsControl tree,bool flat)
    {
        if(!_appearance.VirtualFoldersEnabled)return;
        var groups=_favoriteFolders.Values
            .Where(f=>f.Mode=="Virtual"&&!_appearance.VirtualAlbumPlacements.ContainsKey("favorite:"+f.SourceId)&&f.Placement=="Custom"&&f.CustomRoot is not null&&f.TargetPath is not null)
            .GroupBy(f=>f.CustomRoot!,StringComparer.OrdinalIgnoreCase)
            .OrderBy(g=>g.Key,StringComparer.CurrentCultureIgnoreCase);
        var containers=new Dictionary<string,TreeViewItem>(StringComparer.OrdinalIgnoreCase);
        foreach(var group in groups)
        {
            ItemsControl parent=tree;
            if(!flat)
            {
                var hierarchy=GetFolderPathHierarchy(group.Key);
                // Catalog layout may compress ancestors, or not monitor the
                // destination at all. Reuse the deepest actual rendered
                // ancestor, materializing only its own deferred branch.
                int firstMissing=0;
                for(int index=hierarchy.Count-1;index>=0;index--)
                {
                    var path=hierarchy[index].FullPath;
                    var existing=FindFolderTreeItemByPath(tree,path)??containers.GetValueOrDefault(path);
                    if(existing is null)continue;
                    parent=existing;
                    firstMissing=index+1;
                    break;
                }
                for(int index=firstMissing;index<hierarchy.Count;index++)
                {
                    var (name,path)=hierarchy[index];
                    if(!containers.TryGetValue(path,out var container))
                    {
                        container=new TreeViewItem{Header=name,Tag=new VirtualFavoriteContainerTag(path),
                            IsExpanded=!_collapsedVirtualFavoritePaths.Contains(path),AllowDrop=false};
                        ToolTipService.SetIsEnabled(container,false);
                        parent.Items.Add(container);
                        containers.Add(path,container);
                    }
                    parent=container;
                }
            }
            foreach(var definition in group.OrderBy(f=>f.TargetPath,StringComparer.CurrentCultureIgnoreCase))
            {
                var name=Path.GetFileName(definition.TargetPath!)!;
                var row=CreateVirtualFavoriteRow(definition.SourceId,name);
                if(flat)row.Header=VirtualFolderHeader(name+" — "+group.Key,_virtualFavoriteCounts.GetValueOrDefault(definition.SourceId));
                parent.Items.Add(row);
            }
        }
    }

    private void RememberVirtualFavoriteExpansion(ItemsControl parent)
    {
        foreach(var row in parent.Items.OfType<TreeViewItem>())
        {
            RememberVirtualFavoriteContainer(row);
            RememberVirtualFavoriteExpansion(row);
        }
    }

    private void RememberVirtualFavoriteContainer(TreeViewItem row)
    {
        if(row.Tag is not VirtualFavoriteContainerTag container)return;
        if(row.IsExpanded)_collapsedVirtualFavoritePaths.Remove(container.FullPath);
        else _collapsedVirtualFavoritePaths.Add(container.FullPath);
    }

    // Explorer mode temporarily adds real directories to this same tree.
    // If one is already represented by a virtual ancestor, retain its
    // album children and use the real row for as long as it is visible.
    private bool AdoptVirtualFavoriteContainer(ItemsControl parent,TreeViewItem physical,string path)
    {
        var projected=parent.Items.OfType<TreeViewItem>().FirstOrDefault(row=>
            row.Tag is VirtualFavoriteContainerTag container&&
            string.Equals(container.FullPath,path,StringComparison.OrdinalIgnoreCase));
        if(projected is null)return false;
        RememberVirtualFavoriteContainer(projected);
        RememberVirtualFavoriteExpansion(projected);
        var syncing=_syncingFolderSelection;_syncingFolderSelection=true;
        try
        {
            foreach(var child in projected.Items.OfType<TreeViewItem>().ToArray())
            {
                projected.Items.Remove(child);
                physical.Items.Add(child);
            }
            var expanded=projected.IsExpanded;
            parent.Items.Remove(projected);
            return expanded;
        }
        finally{_syncingFolderSelection=syncing;}
    }

    private void RemoveCustomVirtualFavoriteProjection(ItemsControl parent)
    {
        foreach(var row in parent.Items.OfType<TreeViewItem>().ToArray())
        {
            if(row.Tag is VirtualFavoriteContainerTag||
                row.Tag is VirtualFavoriteTag album&&_favoriteFolders.TryGetValue(album.SourceId,out var definition)&&
                definition.Placement=="Custom"&&!_appearance.VirtualAlbumPlacements.ContainsKey("favorite:"+album.SourceId))
                parent.Items.Remove(row);
            else RemoveCustomVirtualFavoriteProjection(row);
        }
    }

    private static TreeViewItem? FindVirtualFavoriteNode(ItemsControl parent,long id)
    {
        foreach(var row in parent.Items.OfType<TreeViewItem>())
        {
            if(row.Tag is VirtualFavoriteTag tag&&tag.SourceId==id)return row;
            if(FindVirtualFavoriteNode(row,id) is { } child)return child;
        }
        return null;
    }

    private async Task OpenVirtualFavoriteAsync(VirtualFavoriteTag tag)
    {
        if(!_appearance.VirtualFoldersEnabled||_peopleWorkspace||_manualFaceReviewImages is not null||_viewerOpen)return;
        _virtualFolderId=null;
        _virtualFavoriteFolder=tag.SourceId;
        if(_searchWithinTree){_searchVirtualFolderId=null;_searchVirtualFavoriteId=tag.SourceId;}
        MarkExplicitGalleryNavigation();
        _activePhotoFolderId=tag.SourceId;
        _selectedImageIds.Clear();_gallerySelection.Reset();ApplyGallerySelection();
        _searchRootPath=_favoriteFolders.GetValueOrDefault(tag.SourceId)?.SourcePath??
            _photoFolders.FirstOrDefault(folder=>folder.Id==tag.SourceId)?.LocalPath;
        var version=_explicitGalleryNavigationVersion;
        try
        {
            if(IntegratedVirtualGallery)
            {
                await ApplyTagFilterAsync(scrollToTop:false);
                if(version==_explicitGalleryNavigationVersion)ScrollToVirtualGallerySection("favorite:"+tag.SourceId);
                return;
            }
            await ApplyTagFilterAsync(scrollToTop:true);
            if(version==_explicitGalleryNavigationVersion&&_virtualFavoriteFolder==tag.SourceId)
            {
                BrowseScrollViewer.ScrollToTop();
                BrowseSurface.SetViewport(BrowseScrollViewer.VerticalOffset,Math.Max(1,BrowseScrollViewer.ViewportHeight));
            }
        }
        catch(OperationCanceledException){}
        catch(Exception ex){ShowFileActionError(ex);}
    }

    private async Task NavigateFromVirtualFavoriteAsync(TreeViewItem item,long folderId)
    {
        try
        {
            await ApplyTagFilterAsync(scrollToTop:true);
            await NavigateToPhotoFolderAsync(item,folderId);
        }
        catch(OperationCanceledException){}
        catch(Exception ex){ShowFileActionError(ex);}
    }

    private bool ClearVirtualFavoriteScope()
    {
        if(!VirtualCollectionActive)return false;
        _virtualFolderId=null;
        _virtualFavoriteFolder=null;
        return true;
    }

    private async Task ReloadWorkspaceFavoriteFoldersAsync()
    {
        var folders=await Task.Run(()=>new FavoriteRepository(_database).ReadFolders());
        foreach(var window in WorkspaceWindows.ToArray())
        {
            window._favoriteFolders=folders;
            if(window==this||!window._browseInitialized||window._shutdownStarted)continue;
            if(window._virtualFavoriteFolder is long id&&folders.GetValueOrDefault(id)?.Mode!="Virtual")
                window.ClearVirtualFavoriteScope();
            window.RefreshFolderTree(preserveGalleryAnchor:true);
            _=window.RefreshVirtualCountsAsync();
            if(window._appearance.VirtualFoldersEnabled)
                await window.ApplyTagFilterAsync(scrollToTop:false);
        }
    }

    private async Task RemoveVirtualFavoriteAsync(long id)
    {
        try
        {
            await Task.Run(()=>new FavoriteRepository(_database).RemoveVirtualFolder(id));
            _appearance.VirtualAlbumPlacements.Remove("favorite:"+id);SaveAppearance();
            await ReloadWorkspaceFavoriteFoldersAsync();
            if(_virtualFavoriteFolder==id)
            {
                ClearVirtualFavoriteScope();
                MarkExplicitGalleryNavigation();
                await ApplyTagFilterAsync();
            }
            else if(_appearance.VirtualFoldersEnabled)await ApplyTagFilterAsync(scrollToTop:false);
            RefreshFolderTree(preserveGalleryAnchor:true);
        }
        catch(Exception ex){ShowFileActionError(ex);}
    }

    private static string FavoriteExportRoot=>Path.Combine(Path.GetTempPath(),"PCasa-FavoriteExports");
    private static void ExpireFavoriteExports()
    {
        if(!Directory.Exists(FavoriteExportRoot))return;
        foreach(var directory in Directory.EnumerateDirectories(FavoriteExportRoot))
        {
            if(!Guid.TryParseExact(Path.GetFileName(directory),"N",out _))continue;
            try
            {
                var info=new DirectoryInfo(directory);
                if((info.Attributes&FileAttributes.ReparsePoint)==0&&info.LastWriteTimeUtc<DateTime.UtcNow.AddDays(-1))
                    info.Delete(true);
            }
            catch(IOException){}
            catch(UnauthorizedAccessException){}
        }
    }

}
