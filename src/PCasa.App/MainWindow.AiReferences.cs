using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using PCasa.App.Services;
using PCasa.App.Services.Ai;

namespace PCasa.App;

public partial class MainWindow
{
    // Modeless by design: the catalog stays available for choosing context
    // images. Only the original target snapshot is used for the paid request.
    private async Task<AiSelection?> SelectAiReferencesAsync(AiSelection selection,string[] targets)
    {
        if(selection.Mode!=AiProcessingMode.References)return selection;
        var targetPaths=targets.Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var paths=new List<string>();
        var completion=new TaskCompletionSource<AiSelection?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var window=new Window{Title=UiLanguage.T("Referenzbilder"),Owner=this,
            Width=420,Height=330,MinWidth=320,MinHeight=240,ShowInTaskbar=false,
            WindowStartupLocation=WindowStartupLocation.CenterOwner,AllowDrop=true};
        window.SetResourceReference(BackgroundProperty,"PcasaPanelBrush");
        window.SetResourceReference(ForegroundProperty,"PcasaTextBrush");
        var layout=new DockPanel{Margin=new Thickness(12)};
        var instructions=new TextBlock{Text=UiLanguage.T("Referenzbilder aus der Galerie hierher ziehen. Sie werden nicht bearbeitet."),TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,0,0,6)};
        DockPanel.SetDock(instructions,Dock.Top);layout.Children.Add(instructions);
        var bottom=new StackPanel();
        DockPanel.SetDock(bottom,Dock.Bottom);layout.Children.Add(bottom);
        var status=new TextBlock{TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,5,0,5)};
        bottom.Children.Add(status);
        var buttons=new WrapPanel{HorizontalAlignment=HorizontalAlignment.Right};
        bottom.Children.Add(buttons);
        var list=new ListBox{SelectionMode=SelectionMode.Extended};
        layout.Children.Add(list);window.Content=layout;
        Button AddButton(string label,Action action)
        {
            var button=new Button{Content=UiLanguage.T(label),Margin=new Thickness(3),Padding=new Thickness(7,3,7,3)};
            button.Click+=(_,_)=>action();buttons.Children.Add(button);return button;
        }
        var execute=new Button{Content=UiLanguage.T("Ausführen"),Margin=new Thickness(3),Padding=new Thickness(7,3,7,3),IsEnabled=false};
        void Refresh(string? message=null)
        {
            list.ItemsSource=paths.ToArray();
            try
            {
                AiSeriesPlan.ValidateSelection(selection.Mode,selection.Request.Provider,selection.Request.Model,targets.Length,paths.Count,enforceLimit:targets.Length==1);
                execute.IsEnabled=true;status.Text=message??UiLanguage.Format("{0} Referenzbild(er)",paths.Count);
            }
            catch(ArgumentException ex){execute.IsEnabled=false;status.Text=message??ex.Message;}
        }
        void AddPaths(IEnumerable<string> files)
        {
            string? warning=null;
            foreach(var file in files)
            {
                var path=Path.GetFullPath(file);
                if(targetPaths.Contains(path)){warning=UiLanguage.T("Zielbilder dürfen nicht gleichzeitig Referenzbilder sein.");continue;}
                if(!File.Exists(path)||VideoFormats.IsVideo(path)){warning=UiLanguage.T("Bitte vorhandene Fotodateien auswählen.");continue;}
                if(!paths.Contains(path,StringComparer.OrdinalIgnoreCase))paths.Add(path);
            }
            Refresh(warning);
        }
        AddButton("Dateien auswählen …",()=>
        {
            var picker=new OpenFileDialog{Multiselect=true,Filter="Bilder|*.jpg;*.jpeg;*.png;*.webp;*.tif;*.tiff;*.bmp;*.arw;*.dng|Alle Dateien|*.*"};
            if(picker.ShowDialog(window)==true)AddPaths(picker.FileNames);
        });
        AddButton("Entfernen",()=>{foreach(var item in list.SelectedItems.Cast<string>().ToArray())paths.Remove(item);Refresh();});
        AddButton("Abbrechen",()=>window.Close());
        buttons.Children.Add(execute);
        execute.Click+=(_,_)=>{completion.TrySetResult(selection with {ReferencePaths=paths.ToArray()});window.Close();};
        window.PreviewDragOver+=(_,e)=>{e.Effects=e.Data.GetDataPresent(DataFormats.FileDrop)?DragDropEffects.Copy:DragDropEffects.None;e.Handled=true;};
        window.PreviewDrop+=(_,e)=>
        {
            if(e.Data.GetData(DataFormats.FileDrop) is string[] files)AddPaths(files);
            e.Handled=true;
        };
        window.Closed+=(_,_)=>completion.TrySetResult(null);
        Refresh();window.Show();
        return await completion.Task;
    }
}
