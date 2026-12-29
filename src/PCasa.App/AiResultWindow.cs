using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using PCasa.App.Services;
using PCasa.App.Services.Ai;

namespace PCasa.App;

internal sealed class AiResultWindow : Window
{
    internal string? Target { get; private set; }
    internal ExternalEditDecision Decision {get;private set;}=ExternalEditDecision.SaveCopy;
    public AiResultWindow(string result,string original,string proposed,bool generated,string prompt,
        string? promptTitle,AiProvider provider,AiPromptLibrary library)
    {
        Title="KI-Ergebnis";Width=800;Height=690;WindowStartupLocation=WindowStartupLocation.CenterOwner;ShowInTaskbar=false;
        SetResourceReference(BackgroundProperty,"PcasaPanelBrush");SetResourceReference(ForegroundProperty,"PcasaTextBrush");
        var root=new DockPanel{Margin=new Thickness(10)};Content=root;
        var footer=new StackPanel();DockPanel.SetDock(footer,Dock.Bottom);root.Children.Add(footer);
        var name=new TextBox{Text=proposed,Margin=new Thickness(0,4,0,4)};
        footer.Children.Add(new TextBlock{Text="Dateiname"});footer.Children.Add(name);
        var buttons=new WrapPanel{HorizontalAlignment=HorizontalAlignment.Right};footer.Children.Add(buttons);
        void Add(string label,Action action){var b=new Button{Content=label,Margin=new Thickness(3),Padding=new Thickness(8,3,8,3)};b.Click+=(_,_)=>action();buttons.Children.Add(b);}
        void SaveCopy()
        {
            var value=name.Text.Trim();
            if(value.Length==0||value!=Path.GetFileName(value)||value.IndexOfAny(Path.GetInvalidFileNameChars())>=0||
                !Path.GetExtension(value).Equals(Path.GetExtension(result),StringComparison.OrdinalIgnoreCase))
            {PcasaDialog.Show(this,"Bitte einen gültigen Dateinamen mit "+Path.GetExtension(result)+" wählen.",Title,MessageBoxButton.OK,MessageBoxImage.Warning);return;}
            var path=Path.Combine(Path.GetDirectoryName(original)!,value);
            if(File.Exists(path)||Directory.Exists(path))
            {name.Text=Path.GetFileName(ExternalCopyNames.NextAvailable(path));PcasaDialog.Show(this,"Dieser Name existiert bereits. Bitte den neuen Vorschlag prüfen.",Title,MessageBoxButton.OK,MessageBoxImage.Warning);return;}
            Target=path;Decision=ExternalEditDecision.SaveCopy;DialogResult=true;
        }
        Add("Prompt speichern",()=>
        {
            try
            {
                if(AiPromptWindow.ChoosePromptTarget(this,library,promptTitle??"") is { } target)
                {library.AddPrompt(target.Group,target.Title,prompt,provider);library.Save(AiSettings.LibraryPath);}
            }
            catch(Exception ex){PcasaDialog.Show(this,ex.Message,Title,MessageBoxButton.OK,MessageBoxImage.Error);}
        });
        Add("Verwerfen",()=>Close());
        Add(generated?"Speichern":"Als Kopie speichern",SaveCopy);
        if(!generated&&EditableImageFormats.Supports(original)&&
            Path.GetExtension(original).Equals(Path.GetExtension(result),StringComparison.OrdinalIgnoreCase))
            Add("Speichern",()=>{if(PcasaDialog.Show(this,"Original mit dem KI-Ergebnis ersetzen?",Title,MessageBoxButton.YesNo,MessageBoxImage.Question)==MessageBoxResult.Yes)
                {Target=original;Decision=ExternalEditDecision.Save;DialogResult=true;}});
        var bitmap=EditableImageFormats.DecodeForEdit(result);
        root.Children.Add(new Image{Source=bitmap,Stretch=System.Windows.Media.Stretch.Uniform});
    }
}
