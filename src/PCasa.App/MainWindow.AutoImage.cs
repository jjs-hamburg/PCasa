using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    // One registration path for every edit tool: identical icon-button
    // geometry, captions OUTSIDE the button and live language switching.
    private readonly List<(TextBlock Caption, Button Button,
        string Key, string TooltipKey)> _editorToolLabels = [];

    private StackPanel AddEditorTool(UIElement icon, string label, string tooltip,
        Action action, bool automatic = false)
    {
        var button = new Button
        {
            Width = 64, Height = 43, Padding = new Thickness(2),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Content = icon
        };
        button.Click += (_, _) => action();
        var caption = new TextBlock
        {
            Width = 76, Height = 26, FontSize = 10,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 3, 0, 0)
        };
        // Explicitly bind to the PCasa palette: the inherited foreground
        // can be black on the dark editor background in Light mode.
        caption.SetResourceReference(TextBlock.ForegroundProperty, "PcasaTextBrush");
        var item = new StackPanel
        {
            Width = 80, Margin = new Thickness(1, 1, 1, 2)
        };
        item.Children.Add(button);
        item.Children.Add(caption);
        (automatic ? ViewerAutoToolsList.Children : ViewerToolsList.Children)
            .Add(item);
        _editorToolLabels.Add((caption, button, label, tooltip));
        RefreshEditorToolLabels();
        return item;
    }

    private void RefreshEditorToolLabels()
    {
        foreach (var (caption, button, label, tooltip) in _editorToolLabels)
        {
            caption.Text = UiLanguage.T(label);
            button.ToolTip = UiLanguage.T(tooltip);
        }
        UpdateEditHistoryTooltips();
    }

    private void InitializeAutoImageTools()
    {
        AddAutoImageButton("✦", "Auf gut Glück!", "auto-fix",
            "Helligkeit, Kontrast und Farbstich automatisch korrigieren");
        AddAutoImageButton("◐", "Kontrast (automatisch)", "auto-contrast",
            "Kontrast automatisch optimieren");
        AddAutoImageButton("◉", "Farbe (automatisch)", "auto-color",
            "Farbstich automatisch korrigieren");
        InitializeAiTool();
    }

    private void AddAutoImageButton(string symbol, string label,
        string kind, string tooltip)
        => AddEditorTool(
            new TextBlock
            {
                Text = symbol, FontSize = 24,
                HorizontalAlignment = HorizontalAlignment.Center,
                TextAlignment = TextAlignment.Center
            }, label, tooltip, () => ApplyAutomaticImageEdit(kind),
            automatic: true);

    private void ApplyAutomaticImageEdit(string kind)
    {
        if (!EnsureEditSession() || _cropSavePending) return;
        DiscardLiveEditTool();
        if (_photoEditSession is null) return;
        var draft = new PhotoEditStep(kind);
        if (!_photoEditSession.CanApply(draft)) return;
        _pendingAutomaticEdit = draft;
        SetViewerBitmap(_photoEditSession.RenderDraft(draft));
        ApplyViewerImageLayout();
        UpdateEditControls();
    }
}
