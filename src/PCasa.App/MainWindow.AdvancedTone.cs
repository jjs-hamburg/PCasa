using System.Windows.Controls;
using System.Windows.Media.Imaging;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private bool _advancedToneToolsReady;
    private bool _advancedToneActive;
    private BitmapSource? _advancedTonePreviewBase;
    private CancellationTokenSource? _advancedTonePreviewCancellation;
    private int _advancedTonePreviewRevision;
    private bool _ignoreAdvancedSliderChanges;
    private readonly List<(string Kind, Slider Slider)> _advancedToneSliders = [];

    private void InitializeAdvancedToneTools()
    {
        if (_advancedToneToolsReady) return;
        _advancedToneToolsReady = true;
        // Fixed recipe order, independent of the order of mouse gestures.
        var controls = new (string Kind, Slider Slider, Button Reset)[]
        {
            ("brightness", BrightnessSlider, BrightnessResetButton),
            ("highlights", HighlightsSlider, HighlightsResetButton),
            ("shadows", ShadowsSlider, ShadowsResetButton),
            ("contrast", ContrastSlider, ContrastResetButton),
            ("temperature", TemperatureSlider, TemperatureResetButton),
            ("tint", TintSlider, TintResetButton),
            ("saturation", SaturationSlider, SaturationResetButton),
            ("denoise-luma", DenoiseLumaSlider, DenoiseLumaResetButton),
            ("denoise-chroma", DenoiseChromaSlider, DenoiseChromaResetButton),
            ("sharpen", SharpenSlider, SharpenResetButton)
        };
        foreach (var (kind, slider, reset) in controls)
        {
            _advancedToneSliders.Add((kind, slider));
            slider.ValueChanged += (_, _) => ChangeAdvancedTone(slider);
            reset.Click += (_, _) => slider.Value = 0;
        }
        SharpenAutoButton.Click += (_, _) => ApplyAutomaticImageEdit("auto-sharpen");
        SharpenRadiusSlider.ValueChanged += (_, _) =>
        {
            if (_advancedToneActive && Math.Abs(SharpenSlider.Value) > .00001)
                QueueAdvancedTonePreview();
        };
        SharpenDetailSlider.ValueChanged += (_, _) =>
        {
            if (_advancedToneActive && Math.Abs(SharpenSlider.Value) > .00001)
                QueueAdvancedTonePreview();
        };
    }

    private void ChangeAdvancedTone(Slider slider)
    {
        if (_ignoreAdvancedSliderChanges) return;
        if (_cropSavePending || _viewerImageInfo is not { } viewer ||
            _pendingEditImageIds.Contains(viewer.Id))
        {
            ResetAdvancedSlider(slider);
            return;
        }
        if (!_advancedToneActive)
        {
            if (Math.Abs(slider.Value) < .00001) return;
            if (!EnsureEditSession())
            {
                ResetAdvancedSlider(slider);
                return;
            }
            if (_cropActive || _straightenActive || _pendingAutomaticEdit is not null)
                DiscardLiveEditTool();
            _advancedTonePreviewBase = _photoEditSession!.Render();
            _advancedToneActive = true;
        }
        UpdateBrightnessValue();
        QueueAdvancedTonePreview();
        UpdateEditControls();
    }

    private void UpdateBrightnessValue()
        => BrightnessValueText.Text = BrightnessSlider.Value.ToString("+0.00;-0.00;0.00",
            System.Globalization.CultureInfo.CurrentCulture) + " EV";

    private void ResetAdvancedSlider(Slider slider)
    {
        _ignoreAdvancedSliderChanges = true;
        try { slider.Value = 0; UpdateBrightnessValue(); }
        finally { _ignoreAdvancedSliderChanges = false; }
    }

    private PhotoEditStep? BuildToneDraft()
    {
        if (!_advancedToneActive) return null;
        var steps = _advancedToneSliders
            .Where(item => Math.Abs(item.Slider.Value) > .00001)
            .Select(item => new PhotoEditStep(item.Kind, Amount: item.Slider.Value,
                Radius: item.Kind == "sharpen" ? SharpenRadiusSlider.Value : 1,
                Detail: item.Kind == "sharpen" ? SharpenDetailSlider.Value : .5))
            .ToArray();
        return steps.Length switch
        {
            0 => null,
            1 => steps[0],
            _ => new PhotoEditStep("tone-group", ToneSteps: steps)
        };
    }

    private void LeaveAdvancedTone()
    {
        _advancedToneActive = false;
        _advancedTonePreviewBase = null;
        ++_advancedTonePreviewRevision;
        _advancedTonePreviewCancellation?.Cancel();
        _advancedTonePreviewCancellation?.Dispose();
        _advancedTonePreviewCancellation = null;
        _ignoreAdvancedSliderChanges = true;
        try
        {
            foreach (var (_, slider) in _advancedToneSliders) slider.Value = 0;
            UpdateBrightnessValue();
        }
        finally { _ignoreAdvancedSliderChanges = false; }
    }

    private void QueueAdvancedTonePreview()
    {
        if (!_advancedToneActive || _advancedTonePreviewBase is null) return;
        _advancedTonePreviewCancellation?.Cancel();
        _advancedTonePreviewCancellation?.Dispose();
        var cancellation = new CancellationTokenSource();
        _advancedTonePreviewCancellation = cancellation;
        var revision = ++_advancedTonePreviewRevision;
        _ = RenderAdvancedTonePreviewAsync(_advancedTonePreviewBase, BuildToneDraft(),
            revision, cancellation.Token);
    }

    private async Task RenderAdvancedTonePreviewAsync(
        BitmapSource source, PhotoEditStep? draft, int revision, CancellationToken token)
    {
        try
        {
            await Task.Delay(40, token);
            token.ThrowIfCancellationRequested();
            var bitmap = draft is null ? source : await Task.Run(
                () => PhotoEditSession.Render(source, [draft], token), token);
            if (token.IsCancellationRequested || !_advancedToneActive ||
                revision != _advancedTonePreviewRevision ||
                Dispatcher.HasShutdownStarted) return;
            SetViewerBitmap(bitmap);
            ApplyViewerImageLayout();
            UpdateEditComparisonAvailability();
            UpdateEditComparisonFromSession();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { PCasaDiagnostics.Write("Image.AdvancedPreview", ex); }
    }
}
