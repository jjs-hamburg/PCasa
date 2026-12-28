using System.Windows;
using System.Windows.Controls;
using PCasa.App;
using PCasa.App.Services;

internal static class BackupRestoreOptionsFlow
{
    internal static void Run()
    {
        IEnumerable<CheckBox> Checkboxes(object? element)
        {
            if(element is CheckBox choice)yield return choice;
            if(element is Panel panel)
                foreach(var child in panel.Children)
                    foreach(var nested in Checkboxes(child))yield return nested;
            else if(element is ContentControl content)
                foreach(var nested in Checkboxes(content.Content))yield return nested;
        }
        var expected=new[]{"Darstellung","Namensvorlagen","CardDAV (Synchronisation)","GEDCOM","Gesichtserkennung",
            "Externe Programme","Virtuelle Ordner","RAW / Panorama","Teilen","GPS / GPX","Diashow","Undo-Einstellungen"};
        if(!DatabaseMaintenance.SettingCategories.SequenceEqual(expected))
            throw new Exception("Backup category order or scope changed.");
        var backupType=typeof(DatabaseManagementWindow).Assembly.GetType("PCasa.App.DatabaseBackupOptionsWindow",true)!;
        var backup=(Window)Activator.CreateInstance(backupType)!;
        CheckBox Find(Window window,string label)=>Checkboxes(window).Single(c=>Equals(c.Content,UiLanguage.T(label)));
        try
        {
            var required=Find(backup,"Katalogdatenbank");
            var preview=Find(backup,"Vorschaubilder der Galerie");
            if(required.IsEnabled||required.IsChecked!=true||!preview.IsEnabled||preview.IsChecked!=true)
                throw new Exception("Backup catalog/preview defaults are incorrect.");
            preview.IsChecked=false;
            if((bool)backupType.GetProperty("IncludeGalleryPreviews")!.GetValue(backup)!)
                throw new Exception("Backup ignored independent preview selection.");
            if(!Find(backup,"Darstellung und Einzelbildanzeige").IsEnabled)
                throw new Exception("Display and viewer preferences were not combined.");
        }
        finally { backup.Close(); }
        var restore=new DatabaseRestoreFoldersWindow(Array.Empty<DatabaseMaintenance.FolderInfo>(),
            availableCategories:new[]{"Darstellung"},hasGalleryPreviews:false);
        try
        {
            if(Find(restore,"Vorschaubilder der Galerie").IsEnabled||restore.IncludeGalleryPreviews||
                !restore.RestoreCatalog||!restore.Settings.Includes("Darstellung")||
                Find(restore,"Gesichtserkennung").IsEnabled)
                throw new Exception("Restore did not reflect the archive's available data and settings.");
            Find(restore,"Katalogdatenbank").IsChecked=false;
            if(restore.RestoreCatalog||restore.IncludeGalleryPreviews||!restore.Settings.Includes("Darstellung"))
                throw new Exception("Settings-only restore is not independent of catalog data.");
        }
        finally { restore.Close(); }
        var full=new DatabaseRestoreFoldersWindow(Array.Empty<DatabaseMaintenance.FolderInfo>(),hasGalleryPreviews:true);
        try
        {
            var preview=Find(full,"Vorschaubilder der Galerie");
            if(!full.IncludeGalleryPreviews)throw new Exception("Available previews must be selected by default.");
            preview.IsChecked=false;
            if(full.IncludeGalleryPreviews||!full.RestoreCatalog)
                throw new Exception("Unchecking previews disabled the catalog.");
        }
        finally { full.Close(); }
        Console.WriteLine("PASS: Backup and restore use independent data and shared preference selections.");
    }
}
