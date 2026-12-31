using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using PCasa.App.Services.Ai;
using static PCasa.AvaloniaPrototype.Ui;

namespace PCasa.AvaloniaPrototype;

internal sealed class PromptWindow : Window
{
    public PromptWindow()
    {
        Title = "PCasa – KI-Bildbearbeitung (Prototyp)";
        Width = 660; Height = 680; MinWidth = 540; MinHeight = 440;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var provider = Row(Text("Anbieter", 12, true),
            new RadioButton { Content = "ChatGPT", GroupName = "provider", IsChecked = true },
            new RadioButton { Content = "Gemini", GroupName = "provider" });
        var task = Row(Text("Aufgabe", 12, true),
            new RadioButton { Content = "Bild bearbeiten", GroupName = "task", IsChecked = true },
            new RadioButton { Content = "Bild generieren", GroupName = "task" });
        var prompts = new StackPanel { Spacing = 4 };
        var editor = new TextBox { AcceptsReturn = true, TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            MinHeight = 85, Watermark = "Prompt-Editor" };
        Button? selected = null;
        foreach (var group in AiStandardPrompts.Create().Groups)
        {
            var buttons = new WrapPanel { Margin = new Thickness(7,3) };
            foreach (var prompt in group.Prompts)
            {
                var b = new Button { Content = prompt.Title, Margin = new Thickness(2) };
                b.Classes.Add("capsule");
                ToolTip.SetTip(b, prompt.Description);
                b.Click += (_, _) =>
                {
                    selected?.Classes.Remove("active"); selected = b; b.Classes.Add("active");
                    editor.Text = prompt.Text;
                };
                buttons.Children.Add(b);
            }
            prompts.Children.Add(new Expander { Header = group.Title, Content = buttons,
                IsExpanded = group.Title is "Restaurierung" or "Portraits" or "Optimierung",
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch });
        }
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto"), Margin = new Thickness(10) };
        Put(grid, Column(task, provider, Text("Modellauswahl und API-Ausführung im Prototyp deaktiviert.", 11, color:B("MutedText"))), 0);
        Put(grid, Scroll(prompts), 1);
        Put(grid, Column(Row(Text("Prompt-Editor",12,true), Button("Neu", () =>
        { selected?.Classes.Remove("active"); selected = null; editor.Text = ""; })), editor), 2);
        var footer = Row(Text("Nur UI-Test · keine API-Anfrage",11,color:B("MutedText")), Button("Schließen", Close), Button("Ausführen"));
        footer.HorizontalAlignment = HorizontalAlignment.Right;
        Put(grid, footer, 3);
        Content = grid;
    }
}
