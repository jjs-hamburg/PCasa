using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Path = System.IO.Path;
using System.Windows.Threading;
using PCasa.App.Data;
using PCasa.App.Services;

namespace PCasa.App;

public partial class MainWindow
{
    private sealed record EditWriteRecipe(
        long ImageId, long FolderId, string Path, PhotoEditStep[] Steps,
        string? CopyPath = null, WriteFingerprint? Fingerprint = null, string? ExistingCopyHash = null,
        FaceGeometryCatalog.Transition? FaceGeometry=null);

    private PhotoEditSession? _photoEditSession;
    private PhotoEditStep? _pendingAutomaticEdit;
    // The durable P0 recipe owns the pixels after enqueue. UI navigation may
    // continue; only a second write of the SAME image stays disabled.
    private readonly HashSet<long> _pendingEditImageIds = [];
    private bool _straightenActive;
    private bool _straightenHasDraft;
    private double _straightenAngle;
    private int _straightenQuarterTurns;
    private BitmapSource? _straightenPreviewBase;
    private int _straightenPreviewQuarterTurns = int.MinValue;

    private string? EffectiveViewerEditPath(long id, string? fallback)
        => PendingPanoramaFile(id) ??
           (_photoEditSession?.ImageId == id ? _photoEditSession.LatestExternalPath : null) ??
           (_externalEditReview is { PreviewReady: true, ResultPath: { } path } review &&
            review.ImageId == id && !review.Combined ? path : null) ?? fallback;

    private bool EnsureEditSession()
    {
        if (!_viewerOpen || !_viewerHasOriginal || _cropSavePending || _externalEditLaunchPending || _viewerImageInfo is not { } info ||
            PhotoViewerImage.Source is not BitmapSource bitmap ||
            (HasInteractiveExternalBatch && !CanEditPendingPanorama(info.Id)) ||
            (_externalEditReview is not null &&
             !CanEditPendingExternalResult(info.Id)) ||
            _pendingEditImageIds.Contains(info.Id))
            return false;
        var effectivePath = EffectiveViewerEditPath(info.Id, info.LocalPath);
        if (effectivePath is null || !EditableImageFormats.Supports(effectivePath))
        {
            PcasaDialog.Show(this, UiLanguage.T(
                "Dieses Format kann nicht bearbeitet werden. RAW und Videos bleiben unverändert."),
                UiLanguage.T("Bearbeiten"),
                MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }
        if (_photoEditSession?.ImageId != info.Id)
        {
            _viewerZoomCancellation?.Cancel();
            _photoEditSession = new PhotoEditSession(info.Id, bitmap);
        }
        return true;
    }

    private void InitializeStraightenTools()
    {
        AddEditorTool(new TextBlock
        {
            Text = "⟲", FontSize = 25,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center
        }, "Begradigen", "Begradigen / Drehen",
            () => BeginStraighten());

        StraightenBackButton.Click += (_, _) => LeaveStraighten();
        StraightenLeftButton.Click += (_, _) =>
        {
            _straightenQuarterTurns = NormalizeStraightenTurns(_straightenQuarterTurns - 1);
            QueueStraightenPreview();
        };
        StraightenRightButton.Click += (_, _) =>
        {
            _straightenQuarterTurns = NormalizeStraightenTurns(_straightenQuarterTurns + 1);
            QueueStraightenPreview();
        };
        StraightenAngleSlider.ValueChanged += (_, _) =>
        {
            if (!_straightenActive || _straightenRangeChanging) return;
            // Match Picasa's correction direction. Preview and saved steps
            // consume the same signed angle; quarter-turn buttons are unchanged.
            _straightenAngle = -StraightenAngleFromSlider(StraightenAngleSlider.Value, StraightenWideRangeCheckBox.IsChecked==true);
            QueueStraightenPreview();
        };
        StraightenAngleSlider.PreviewKeyDown += (_, e) =>
        {
            if(StraightenWideRangeCheckBox.IsChecked!=true)return;
            double direction=e.Key switch
            {
                System.Windows.Input.Key.Left or System.Windows.Input.Key.Down => -1,
                System.Windows.Input.Key.Right or System.Windows.Input.Key.Up => 1,
                _=>0
            };
            if(direction==0)return;
            var angle=StraightenAngleFromSlider(StraightenAngleSlider.Value,true);
            StraightenAngleSlider.Value=StraightenSliderFromAngle(Math.Clamp(angle+direction*.05,-45,45),true);
            e.Handled=true;
        };
        StraightenWideRangeCheckBox.Checked += (_, _) => ChangeStraightenRange(true);
        StraightenWideRangeCheckBox.Unchecked += (_, _) => ChangeStraightenRange(false);
        ChangeStraightenRange(StraightenWideRangeCheckBox.IsChecked==true);
        UpdateEditControls();
    }

    private bool _straightenRangeChanging;
    // 70% of the slider covers the usual +/-10 degrees; the outer 30%
    // remains available for corrections up to +/-45 degrees.
    internal static double StraightenAngleFromSlider(double value,bool wide)
    {
        if(!wide)return value;
        var magnitude=Math.Abs(value);
        return Math.Sign(value)*(magnitude<=31.5?magnitude*10/31.5:10+(magnitude-31.5)*35/13.5);
    }
    internal static double StraightenSliderFromAngle(double angle,bool wide)
    {
        if(!wide)return Math.Clamp(angle,-10,10);
        var magnitude=Math.Abs(angle);
        return Math.Sign(angle)*(magnitude<=10?magnitude*31.5/10:31.5+(magnitude-10)*13.5/35);
    }
    private void ChangeStraightenRange(bool wide)
    {
        _straightenRangeChanging=true;
        try
        {
            StraightenAngleSlider.Minimum=wide?-45:-10;
            StraightenAngleSlider.Maximum=wide?45:10;
            var clamped=Math.Clamp(_straightenAngle,wide?-45:-10,wide?45:10);
            StraightenAngleSlider.Value=StraightenSliderFromAngle(-clamped,wide);
            _straightenAngle=clamped;
        }
        finally{_straightenRangeChanging=false;}
        QueueStraightenPreview();
    }

    private void BeginStraighten()
    {
        if (!EnsureEditSession()) return;
        if (_straightenActive) return;
        DiscardLiveEditTool();
        _straightenPreviewBase = _photoEditSession!.Render();
        _straightenPreviewQuarterTurns = int.MinValue;
        _straightenActive = true;
        _straightenHasDraft = false;
        _straightenAngle = 0;
        _straightenQuarterTurns = 0;
        StraightenAngleSlider.Value = 0;
        StraightenAngleValue.Text = "0,0°";
        ViewerToolsOverview.Visibility = Visibility.Collapsed;
        ViewerCropOptions.Visibility = Visibility.Collapsed;
        ViewerStraightenOptions.Visibility = Visibility.Visible;
        StraightenAngleSlider.Visibility = Visibility.Visible;
        ViewerStraightenGrid.Visibility = Visibility.Visible;
        RenderStraightenPreview();
        UpdateEditControls();
    }

    private static int NormalizeStraightenTurns(int quarterTurns)
        => ((quarterTurns % 4 + 6) % 4) - 2;

    private void QueueStraightenPreview()
    {
        if (!_straightenActive) return;
        StraightenAngleValue.Text =
            (_straightenAngle + 90 * _straightenQuarterTurns)
                .ToString("+0.00;-0.00;0.00",
                    System.Globalization.CultureInfo.CurrentCulture) + "°";
        // No debounce. Slider motion changes only a GPU-side WPF transform,
        // not a multi-megapixel bitmap or the viewport geometry.
        RenderStraightenPreview();
        // The draft is independent from the GPU preview. Refresh the shared
        // decision buttons (and comparison eligibility) on the zero/nonzero
        // transition, not on every slider tick. The current angle is still
        // read directly by Apply/Save; no stale recipe or full bitmap per tick.
        var hasDraft = GetPendingLiveEditStep() is not null;
        if (_straightenHasDraft != hasDraft)
        {
            _straightenHasDraft = hasDraft;
            UpdateEditControls();
        }
    }

    private void ResetStraightenPreviewTransform()
    {
        PhotoViewerImage.RenderTransform = Transform.Identity;
        PhotoViewerImage.RenderTransformOrigin = new Point(0, 0);
        PhotoViewerCanvas.Clip = null;
    }

    private void RenderStraightenPreview()
    {
        if (!_straightenActive || _straightenPreviewBase is null) return;
        try
        {
            // A quarter turn is a cheap, discrete WPF bitmap rotation.
            // It is only regenerated when an actual 90° button is clicked.
            if (_straightenPreviewQuarterTurns != _straightenQuarterTurns)
            {
                var source = _straightenQuarterTurns == 0
                    ? _straightenPreviewBase
                    : PhotoEditSession.Render(_straightenPreviewBase,
                        [new PhotoEditStep("rotate",
                            Degrees: _straightenQuarterTurns * 90)]);
                ResetStraightenPreviewTransform();
                SetViewerBitmap(source);
                ApplyViewerImageLayout();
                _straightenPreviewQuarterTurns = _straightenQuarterTurns;
            }

            // The same centered, auto-inscribed rectangle as the durable
            // image-space renderer: keep the visible frame fixed while the
            // angle changes continuously. This is a *visual* preview only;
            // ApplyEditTool commits the precise full-res pixels once.
            var width = PhotoViewerImage.Width;
            var height = PhotoViewerImage.Height;
            if (!(width > 0) || !(height > 0)) return;
            var radians = _straightenAngle * Math.PI / 180.0;
            var cosine = Math.Abs(Math.Cos(radians));
            var sine = Math.Abs(Math.Sin(radians));
            var scale = Math.Max(cosine + sine * height / width,
                                 cosine + sine * width / height);
            PhotoViewerImage.RenderTransformOrigin = new Point(.5, .5);
            var transform = new TransformGroup();
            transform.Children.Add(new ScaleTransform(scale, scale));
            transform.Children.Add(new RotateTransform(_straightenAngle));
            PhotoViewerImage.RenderTransform = transform;
            var canvasWidth = PhotoViewerCanvas.Width;
            var canvasHeight = PhotoViewerCanvas.Height;
            PhotoViewerCanvas.Clip = new RectangleGeometry(new Rect(
                (canvasWidth - width) / 2, (canvasHeight - height) / 2,
                width, height));
        }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("Image.StraightenPreview", ex);
        }
    }

    private void LeaveStraighten()
    {
        ResetStraightenPreviewTransform();
        _straightenPreviewBase = null;
        _straightenPreviewQuarterTurns = int.MinValue;
        _straightenActive = false;
        _straightenHasDraft = false;
        ViewerStraightenGrid.Visibility = Visibility.Collapsed;
        ViewerStraightenOptions.Visibility = Visibility.Collapsed;
        StraightenAngleSlider.Visibility = Visibility.Collapsed;
        ViewerOnImageToolsBar.Visibility = Visibility.Collapsed;
        ViewerToolsOverview.Visibility = Visibility.Visible;
        if (_photoEditSession is not null)
        {
            SetViewerBitmap(_photoEditSession.Render());
            ApplyViewerImageLayout();
        }
        UpdateEditControls();
    }

    private void UpdateEditHistoryTooltips()
    {
        static string ActionName(PhotoEditStep step) => step.Kind switch
        {
            "crop" => UiLanguage.T("Zuschneiden"),
            "rotate" => UiLanguage.T("Begradigen") + " " +
                step.Degrees.ToString("+0.##;-0.##;0",
                    System.Globalization.CultureInfo.CurrentCulture) + "°",
            "auto-fix" => UiLanguage.T("Auf gut Glück!"),
            "auto-contrast" => UiLanguage.T("Kontrast (automatisch)"),
            "auto-color" => UiLanguage.T("Farbe (automatisch)"),
            "brightness" => UiLanguage.T("Aufhellen / Abdunkeln") + " " +
                step.Amount.ToString("+0.##;-0.##;0",
                    System.Globalization.CultureInfo.CurrentCulture) + " EV",
            "denoise-luma" => UiLanguage.T("Rauschen (Helligkeit)"),
            "denoise-chroma" => UiLanguage.T("Rauschen (Farbe)"),
            "sharpen" => UiLanguage.T("Schärfen"),
            "auto-sharpen" => UiLanguage.T("Schärfen (automatisch)"),
            "highlights" => UiLanguage.T("Lichter"),
            "shadows" => UiLanguage.T("Tiefen"),
            "contrast" => UiLanguage.T("Kontrast (manuell)"),
            "temperature" => UiLanguage.T("Farbtemperatur"),
            "tint" => UiLanguage.T("Farbstich (Grün/Magenta)"),
            "saturation" => UiLanguage.T("Sättigung"),
            "external" => step.ExternalName ?? UiLanguage.T("Externe Bearbeitung"),
            _ => UiLanguage.T("Bildbearbeitung")
        };
        var undo = _photoEditSession?.NextUndoStep;
        var redo = _photoEditSession?.NextRedoStep;
        CropUndoButton.ToolTip = undo is null
            ? UiLanguage.T("Rückgängig machen")
            : UiLanguage.Format("Rückgängig: {0}", ActionName(undo));
        CropRedoButton.ToolTip = redo is null
            ? UiLanguage.T("Wiederholen")
            : UiLanguage.Format("Wiederholen: {0}", ActionName(redo));
    }

    private void UpdateEditControls()
    {
        UpdateViewerRotationButtons();
        UpdateEditHistoryTooltips();
        ViewerOnImageToolsBar.Visibility = _cropActive || _straightenActive
            ? Visibility.Visible : Visibility.Collapsed;
        CropUndoButton.IsEnabled = !_cropSavePending &&
            _photoEditSession?.CanUndo == true;
        CropRedoButton.IsEnabled = !_cropSavePending &&
            _photoEditSession?.CanRedo == true;
        var editingTool = GetPendingLiveEditStep() is not null;
        // Keep all four buttons in a fixed footprint below the histogram.
        // A disabled action is still visible; the histogram never jumps.
        CropApplyButton.Visibility = Visibility.Visible;
        ViewerToolCancelButton.IsEnabled = !_cropSavePending && !_externalEditLaunchPending &&
            _viewerHasOriginal && editingTool;
        CropApplyButton.IsEnabled = !_cropSavePending && !_externalEditLaunchPending &&
            _viewerHasOriginal && editingTool;
        CropSaveButton.IsEnabled = !_cropSavePending &&
            (_viewerImageInfo is null || !_pendingEditImageIds.Contains(_viewerImageInfo.Id)) &&
            (editingTool || _photoEditSession?.HasChanges == true);
        CropSaveCopyButton.IsEnabled = CropSaveButton.IsEnabled;
        CropCancelButton.IsEnabled = !_cropSavePending && _viewerOpen;
        if (_externalEditReview is { } external)
        {
            // The SAME three Crop footer buttons now own an external edit.
            // Never permit another tool to start while the original is in
            // an unresolved external-editor transaction.
            var ready = external.Ready && !external.Busy && !_externalEditLaunchPending;
            CropSaveCopyButton.IsEnabled = ready && external.ResultPath is not null;
            CropSaveButton.IsEnabled = CropSaveCopyButton.IsEnabled &&
                !ExternalEditTransaction.RequiresNewFile(
                    external.Snapshot.OriginalPath, external.ResultPath!);
            CropCancelButton.IsEnabled = !external.Busy && !external.SaveAccepted && !_externalEditLaunchPending && !_discardingExternalSession;
            var canEditResult = CanEditPendingExternalResult(external.ImageId);
            CropApplyButton.IsEnabled = ready && canEditResult &&
                (editingTool);
            ViewerToolCancelButton.IsEnabled = CropApplyButton.IsEnabled;
            CropUndoButton.IsEnabled = canEditResult &&
                _photoEditSession?.CanUndo == true;
            CropRedoButton.IsEnabled = canEditResult &&
                _photoEditSession?.CanRedo == true;
            if (external.Combined)
            {
                var cursorReady = ready && external.PreviewReady && !external.AwaitingReturn;
                var resultPath = _photoEditSession?.LatestExternalPath ?? external.Snapshot.OriginalPath;
                CropSaveCopyButton.IsEnabled = cursorReady &&
                    (editingTool || _photoEditSession?.HasChanges == true);
                CropSaveButton.IsEnabled = CropSaveCopyButton.IsEnabled &&
                    !ExternalEditTransaction.RequiresNewFile(external.Snapshot.OriginalPath, resultPath);
                CropUndoButton.IsEnabled = cursorReady && _photoEditSession?.CanUndo == true;
                CropRedoButton.IsEnabled = cursorReady && _photoEditSession?.CanRedo == true;
            }
        }
        if (HasInteractiveExternalBatch && _externalBatchReview is { } batch)
        {
            // The exact SAME footer that decides a single external edit
            // decides a panorama or multi-image result. No auto-import.
            var ready = !batch.Busy && batch.Followup is null && batch.Outputs.Length > 0;
            CropSaveCopyButton.IsEnabled = ready;
            CropSaveButton.IsEnabled = ready &&
                PanoramaTransaction.CanSaveMultiple(batch.Session, batch.Outputs);
            CropCancelButton.IsEnabled = !batch.Busy;
            var canEditBatch = _viewerImageInfo is { } batchImage && CanEditPendingPanorama(batchImage.Id);
            var canUseHistory = _viewerImageInfo is { } historyImage && CanStartPanoramaFollowup(historyImage.Id);
            CropApplyButton.IsEnabled = canEditBatch && editingTool;
            ViewerToolCancelButton.IsEnabled = CropApplyButton.IsEnabled;
            CropUndoButton.IsEnabled = canUseHistory && _photoEditSession?.CanUndo == true;
            CropRedoButton.IsEnabled = canUseHistory && _photoEditSession?.CanRedo == true;
        }
        // The visible image's file extension is authoritative even before
        // the asynchronous database metadata arrives. Unsupported/RAW/video
        // tools are disabled upfront, not clickable prompts.
        var currentFile = _viewerSequence is { } seq &&
            _viewerCurrentIndex >= 0 && _viewerCurrentIndex < seq.Count
                ? seq.At(_viewerCurrentIndex).FileName
                : _viewerImageInfo?.LocalPath;
        if (_viewerImageInfo is { } pendingImage && _viewerSequence is { } activeSequence &&
            _viewerCurrentIndex >= 0 && _viewerCurrentIndex < activeSequence.Count &&
            activeSequence.At(_viewerCurrentIndex).ImageId == pendingImage.Id)
            currentFile = EffectiveViewerEditPath(pendingImage.Id, currentFile);
        var editable = currentFile is not null && EditableImageFormats.Supports(currentFile) && !ViewerGifAnimated;
        var noExternalEdit = _externalEditReview is null && !HasInteractiveExternalBatch;
        // The user must not have to decode low-contrast disabled icons.
        // Internal tools follow the same visibility rule as configured
        // external editors: if this format/session cannot use them, they
        // simply are not present. Keep the Quick panel itself: it contains
        // the independently filtered external-program cards.
        // Visibility follows the loaded image FORMAT, never a later
        // internal or external editing action. Topaz may temporarily own
        // editing rights, but it must not collapse tabs or select Quick.
        var internalToolsVisible = editable;
        var internalToolsEnabled = _viewerHasOriginal && editable && !_externalEditLaunchPending &&
            !_cropSavePending && (_viewerImageInfo is null || !_pendingEditImageIds.Contains(_viewerImageInfo.Id)) &&
            (noExternalEdit ||
             (_viewerImageInfo is { } readyImage &&
              (CanEditPendingExternalResult(readyImage.Id) || CanEditPendingPanorama(readyImage.Id))));
        ViewerToolDecisionRow.Visibility = internalToolsVisible
            ? Visibility.Visible : Visibility.Collapsed;
        EditorToolTabs.Visibility = internalToolsVisible
            ? Visibility.Visible : Visibility.Collapsed;
        EditorToolTabs.IsEnabled = internalToolsEnabled;
        ViewerPanelLight.IsEnabled = internalToolsEnabled;
        ViewerPanelColor.IsEnabled = internalToolsEnabled;
        ViewerPanelDetail.IsEnabled = internalToolsEnabled;
        ViewerToolsList.Visibility = internalToolsVisible
            ? Visibility.Visible : Visibility.Collapsed;
        ViewerAutoToolsList.Visibility = internalToolsVisible
            ? Visibility.Visible : Visibility.Collapsed;
        foreach (var tool in _editorToolLabels)
            tool.Button.IsEnabled = internalToolsEnabled;
        // A newly loaded PSD/RAW/video still switches to Quick so
        // independently compatible external editors remain accessible.
        if (!editable)
            SwitchEditorPanel("Quick");
        // An external session without a returned result remains owned by
        // the user until explicitly cancelled.
        var canChooseAnotherEditor = !ExternalOwnedByOtherWorkspace && _externalEditReview?.Ai is null && !_aiBusy && !_externalEditLaunchPending && !_panoramaLaunchPending &&
            !_stoppingExternalSession && !_discardingExternalSession && !editingTool &&
            (noExternalEdit ||
             (_viewerImageInfo is { } panoramaImage && CanStartPanoramaFollowup(panoramaImage.Id)) ||
             _externalEditReview is { Combined: true, Ready: true, Busy: false, PreviewReady: true, AwaitingReturn: false });
        if (_viewerImageInfo is { } viewer && currentFile is not null)
        {
            var editorFile = Path.GetFileName(currentFile);
            if (!string.Equals(editorFile, _externalEditorDisplayedFileName, StringComparison.OrdinalIgnoreCase))
                RefreshExternalEditorToolButtons(viewer.Id, editorFile);
        }
        foreach (var card in ExternalEditorToolsList.Children.OfType<StackPanel>())
            foreach (var button in card.Children.OfType<Button>())
                button.IsEnabled = _viewerHasOriginal && canChooseAnotherEditor && !_cropSavePending &&
                    (_viewerImageInfo is null||!_pendingEditImageIds.Contains(_viewerImageInfo.Id));
        UpdateAiTool(internalToolsVisible,canChooseAnotherEditor);
        // Undo/Redo are internal actions too: show each only when it can
        // actually operate. Low-contrast disabled arrow glyphs are not a
        // usable availability cue for everyone.
        CropUndoButton.Visibility = CropUndoButton.IsEnabled
            ? Visibility.Visible : Visibility.Collapsed;
        CropRedoButton.Visibility = CropRedoButton.IsEnabled
            ? Visibility.Visible : Visibility.Collapsed;
        // Footer Save/Cancel remains stable at the bottom of the panel;
        // hiding these would move the user's primary decision controls.
        ExternalSessionStopButton.Visibility = _externalEditReview is not null ||
            _externalBatchReview is not null ? Visibility.Visible : Visibility.Collapsed;
        ExternalSessionStopButton.IsEnabled = !_stoppingExternalSession &&
            !_externalEditLaunchPending && !_panoramaLaunchPending;
        if(_stoppingExternalSession && (_externalEditReview is not null || HasInteractiveExternalBatch))
        {
            CropSaveButton.IsEnabled=false;
            CropSaveCopyButton.IsEnabled=false;
            CropCancelButton.IsEnabled=false;
        }
        ViewerCropFooter.Visibility = Visibility.Visible;
        UpdateAiReviewControls();
        UpdateEditComparisonAvailability();
        UpdateEditComparisonFromSession();
    }

    private async void ExternalSessionStop_Click(object sender,RoutedEventArgs e)
    {
        if(_stoppingExternalSession)return;
        if(_externalBatchReview is { } raw && RawDevelopment.IsSession(raw.Session))
        {
            _rawStopSessionId=raw.Session.Id;
            await TryStopRawSessionAsync(raw.Session.Id);
            return;
        }
        _stoppingExternalSession=true;
        UpdateEditControls();
        try
        {
            if (_externalEditReview is { SaveAccepted: true } accepted)
            {
                // Detach only the presentation. The accepted recipe retains
                // its workspace and owns completion, including after restart.
                DetachAcceptedExternalReview(accepted);
                if(_viewerOpen&&_viewerImageInfo?.Id==accepted.ImageId)ShowViewerImage(keepCurrentAsPlaceholder:true);
                StatusText.Text=UiLanguage.T("Für dieses Bild ist ein Speicherauftrag noch nicht abgeschlossen. Bitte im Taskmanager prüfen.");
                return;
            }
            if (_externalEditReview is { Busy:true } || _externalBatchReview is { Busy:true } || _panoramaImportRunning)
            {
                StatusText.Text=UiLanguage.T("Für dieses Bild wird noch ein Speicherauftrag ausgeführt.");
                return;
            }
            if (_externalEditReview is { } single)
            {
                var pending=await FindExternalSaveAsync(single.Snapshot.Id,batch:false);
                if (!ReferenceEquals(_externalEditReview,single)) return;
                if (pending is not null)
                {
                    RetryExternalSave(pending);
                    return;
                }
            }
            else if (_externalBatchReview is { } batch)
            {
                var pending=await FindExternalSaveAsync(batch.Session.Id,batch:true);
                if(!ReferenceEquals(_externalBatchReview,batch))return;
                if(pending is not null)
                {
                    RetryExternalSave(pending);
                    return;
                }
            }
            else return;
            // Do not discard an unsaved result without the user's decision.
            if(PcasaDialog.Show(this,UiLanguage.T("Ungespeicherte Bildbearbeitungen verwerfen?"),
                UiLanguage.T("Externe Bearbeitung abschließen"),MessageBoxButton.YesNo,
                MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes)return;
            bool stopped=_externalEditReview is not null
                ?await CompleteExternalReviewAsync(ExternalEditDecision.Cancel)
                :await CompleteExternalBatchReviewAsync(ExternalEditDecision.Cancel);
            if(!stopped)StatusText.Text=UiLanguage.T("Für dieses Bild wird noch ein Speicherauftrag ausgeführt.");
        }
        catch(Exception ex){PCasaDiagnostics.Write("ExternalEdit.Stop",ex);ShowFileActionError(ex);}
        finally
        {
            _stoppingExternalSession=false;
            if(!Dispatcher.HasShutdownStarted)UpdateEditControls();
        }
    }

    // One edit-step identity is shared by the live comparison and the
    // existing Save/Undo transaction. All image pixels still use PhotoEditSession.Render.
    private PhotoEditStep? GetActiveEditStep()
    {
        if (_pendingAutomaticEdit is not null) return _pendingAutomaticEdit;
        if (_cropActive)
        {
            // _cropRect is already constrained by the editing gesture.
            // Re-fitting at commit time against display pixels changes it.
            var area = _cropRect;
            return area.Width > .01 && area.Height > .01
                ? new PhotoEditStep("crop", area.X, area.Y, area.Width, area.Height)
                : null;
        }
        if (_straightenActive)
        {
            var degrees = _straightenAngle + 90 * _straightenQuarterTurns;
            return Math.Abs(degrees) > .00001
                ? new PhotoEditStep("rotate", Degrees: degrees) : null;
        }
        if (_advancedToneActive) return BuildToneDraft();
        return null;
    }

    private PhotoEditStep? GetPendingLiveEditStep()
    {
        var step = GetActiveEditStep();
        if (step is null || _photoEditSession?.CanApply(step) == false) return null;
        if (!_cropActive) return step;
        // Simply entering Crop does not make a before/after change.
        return _cropHistory.Count > 0 &&
               (_cropRect != _cropHistory[0].Bounds ||
                _cropRatio != _cropHistory[0].AspectRatio ||
                _cropRatioMode != _cropHistory[0].Mode)
            ? step : null;
    }

    private void DiscardLiveEditTool()
        => FinishLiveEditTool(null);

    private void FinishLiveEditTool(BitmapSource? committed)
    {
        // Invalidate any asynchronous comparison started against the draft.
        ++_editCompareRequest;
        _pendingAutomaticEdit = null;
        if (_cropActive) EndCrop();
        if (_straightenActive) LeaveStraighten();
        if (_advancedToneActive) LeaveAdvancedTone();
        if (_photoEditSession is not null)
        {
            SetViewerBitmap(committed ?? _photoEditSession.Render());
            ApplyViewerImageLayout();
        }
        UpdateEditControls();
    }

    private bool ApplyEditTool()
    {
        if (_photoEditSession is null) return false;
        var step = GetPendingLiveEditStep();
        try
        {
            var committed = _photoEditSession.CommitDraft(step);
            FinishLiveEditTool(committed);
            return true;
        }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("Image.ApplyEditTool", ex);
            ShowFileActionError(ex);
            return false;
        }
    }

    // The tool decision is distinct from exiting the editor or saving a file.
    private void DecideLiveEditTool(bool apply)
    {
        var crop = _cropActive;
        var straighten = _straightenActive;
        if (apply)
        {
            // Publish the accepted result, not a second default crop frame.
            ApplyEditTool();
            return;
        }
        DiscardLiveEditTool();
        if (crop) BeginCrop();
        else if (straighten) BeginStraighten();
        // Slider panels are independent of draft state and remain selected.
    }

    private void MoveEditHistory(int direction)
    {
        if (_cropSavePending || _externalEditLaunchPending || _externalEditReview is { Busy: true } ||
            (HasInteractiveExternalBatch &&
             _externalBatchReview is { Busy: true } or { Followup: not null }) || _photoEditSession is null) return;
        DiscardLiveEditTool();
        if (direction < 0) _photoEditSession.Undo();
        else _photoEditSession.Redo();
        SetViewerBitmap(_photoEditSession.Render());
        ApplyViewerImageLayout();
        UpdateEditControls();
    }

    private void CancelEditSession()
    {
        if (HasInteractiveExternalBatch)
        {
            _ = CompleteExternalBatchReviewAsync(ExternalEditDecision.Cancel);
            return;
        }
        if (_externalEditReview is not null)
        {
            // Explicit Cancel is a complete user action: discard the isolated
            // workspace and return to the gallery. An unchanged click or a
            // switch to another editor uses a different continuation instead.
            _ = CompleteExternalReviewAsync(ExternalEditDecision.Cancel,
                returnToGalleryAfterCancel: true);
            return;
        }
        // An already submitted immutable P0 recipe is independent of the
        // viewer. Leaving the editor never cancels that durable write.
        if (_cropActive) EndCrop();
        if (_straightenActive) LeaveStraighten();
        if (_advancedToneActive) LeaveAdvancedTone();
        _pendingAutomaticEdit = null;
        var original = _photoEditSession?.Original;
        _photoEditSession = null;
        if (original is not null)
        {
            SetViewerBitmap(original);
            ApplyViewerImageLayout();
        }
        UpdateEditControls();
    }


    // Include queued, parked and restored durable writes, not merely the
    // current viewer's in-memory pending IDs. Two edits of the same original
    // must never compete in File.Replace while either receipt is unresolved.
    internal static bool ExternalSaveBlocksImage(ExternalEditDecision decision,long originalId,long imageId)
        => decision==ExternalEditDecision.Save&&originalId==imageId;

    private Task<bool> HasUnfinishedImageEditAsync(long imageId)
        => Task.Run(() => DurablePackageJournal.OpenExisting(_database).Pending()
            .Any(item => item.Type switch
            {
                "image-edit-v1" or "image-edit-v2" => JsonSerializer.Deserialize<EditWriteRecipe>(item.Payload)?.ImageId==imageId,
                ExternalCommitType => JsonSerializer.Deserialize<ExternalCommitRecipe>(item.Payload) is { } single && ExternalSaveBlocksImage(single.Decision,single.ImageId,imageId),
                ExternalBatchCommitType => JsonSerializer.Deserialize<ExternalBatchCommitRecipe>(item.Payload) is {Decision:ExternalEditDecision.Save} batch &&
                    batch.Session.ImageIds.Contains(imageId),
                _=>false
            }));

    private bool _closeAfterEditAdmission;
    private bool _returnToGalleryAfterEditAdmission;

    private void ReplayCloseAfterEditAdmission()
    {
        if (!_closeAfterEditAdmission || _cropSavePending || _rawPublicationAdmissionPending) return;
        _closeAfterEditAdmission = false;
        Dispatcher.BeginInvoke(new Action(Close));
    }

    // Internal and external writes cross exactly the same navigation boundary:
    // only a durably accepted recipe can release its editable draft.
    private void ReplayGalleryReturnAfterEditAdmission()
    {
        if(!_returnToGalleryAfterEditAdmission)return;
        _returnToGalleryAfterEditAdmission=false;
        ClosePhotoViewer();
    }

    private async void SaveEdits(bool asCopy = false)
    {
        if(RejectFaceFileOperation(asCopy ? "SaveCopy" : "SaveEdits"))return;
        if (HasInteractiveExternalBatch && _externalBatchReview is { } batch)
        {
            await CompleteExternalBatchReviewAsync(asCopy || batch.Session.IsPanorama
                ? ExternalEditDecision.SaveCopy : ExternalEditDecision.Save);
            return;
        }
        if (_externalEditReview is not null)
        {
            await CompleteExternalReviewAsync(asCopy
                ? ExternalEditDecision.SaveCopy : ExternalEditDecision.Save);
            return;
        }
        if (_cropSavePending || _viewerImageInfo is not { } info ||
            _pendingEditImageIds.Contains(info.Id)) return;
        if (GetPendingLiveEditStep() is not null && !ApplyEditTool()) return;
        if (_photoEditSession is not { HasChanges: true } session ||
            session.ImageId != info.Id) return;

        // Capture the immutable edit before yielding. Close an inactive
        // crop overlay too, so it cannot consume a post-save gallery click.
        var steps = session.AppliedSteps.ToArray();
        if (_cropActive) EndCrop();
        if (_straightenActive) LeaveStraighten();
        if (_advancedToneActive) LeaveAdvancedTone();
        var key = "image:edit:" + Guid.NewGuid().ToString("N");
        _cropSavePending = true;
        UpdateEditControls();
        BeginVisibleManualOperation(key, UiLanguage.T("Bildbearbeitung speichern"),
            asCopy ? 2 : 1);
        try
        {
            var folderId = await _galleryCatalogReader.ReadAsync(token =>
            {
                token.ThrowIfCancellationRequested();
                using var db = _database.OpenConnection();
                using var command = db.CreateCommand();
                command.CommandText = "SELECT folder_id FROM images WHERE id=$id";
                command.Parameters.AddWithValue("$id", info.Id);
                return Convert.ToInt64(command.ExecuteScalar() ??
                    throw new InvalidDataException("Foto nicht im Katalog."));
            });
            var request = new EditWriteRecipe(info.Id, folderId, info.LocalPath, steps);
            if (await HasUnfinishedImageEditAsync(info.Id))
                throw new InvalidOperationException(UiLanguage.T(
                    "Für dieses Bild ist bereits ein Speicherauftrag vorgemerkt. Bitte dessen Status im Taskmanager prüfen; keinen zweiten Auftrag starten."));
            if (asCopy)
            {
                // A NAS File.Exists must never block the WPF dispatcher.
                // Persist this exact destination in the durable recipe so a
                // resumed operation cannot silently make -Kopie-2 instead.
                var desired = ExternalCopyNames.Candidate(request.Path, 1);
                var plan = await ChooseSaveTargetsAsync([desired], [request.Path], internalCopy: true);
                if (plan is null)
                {
                    _cropSavePending = false;
                    EndVisibleManualOperation(key);
                    UpdateEditControls();
                    return;
                }
                request = request with { CopyPath = plan[0].Target, ExistingCopyHash = plan[0].ExistingHash };
            }
            if(RejectFaceFileOperation("SaveEditsAfterLookup",request.Path))
            {
                _cropSavePending=false;EndVisibleManualOperation(key);UpdateEditControls();return;
            }
            var task = await _scheduler.AdmitDurableRecipeAsync(key, "image-edit-v2",
                JsonSerializer.Serialize(request), SchedulerPriority.ManualAction);
            _pendingEditImageIds.Add(info.Id);
            _cropSavePending = false; // Navigation must not wait for a NAS write.
            UpdateEditControls();
            _taskManagerWindow?.RequestRefresh();
            // Replay the requested return while the accepted identity
            // still owns the draft, even if the execution task is already
            // completed and its observer would synchronously clear that ID.
            try
            {
                ReplayGalleryReturnAfterEditAdmission();
            }
            finally { _ = ObserveEditCommitAsync(task, key, request); }
        }
        catch (Exception ex)
        {
            // Includes an unreachable source folder while choosing the copy
            // name. The unsaved edit session stays available for a retry.
            _cropSavePending = false;
            EndVisibleManualOperation(key);
            UpdateEditControls();
            PCasaDiagnostics.Write("Image.Edit.Enqueue", ex);
            if (!Dispatcher.HasShutdownStarted)
                PcasaDialog.Show(this, ex.Message,
                    UiLanguage.T("Bildbearbeitung speichern"),
                    MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _returnToGalleryAfterEditAdmission = false;
            ReplayCloseAfterEditAdmission();
        }
    }

    private SchedulerTaskPackage BuildEditPackage(string key, string payload)
    {
        var request = JsonSerializer.Deserialize<EditWriteRecipe>(payload)
            ?? throw new InvalidDataException("Ungültige Bildbearbeitung.");
        var package = new SchedulerTaskPackage(key);
        package.AddStep(token =>
        {
            RequireEarlierImageFileOperations(key,request.Path,request.CopyPath??request.Path);
            if(FaceGeometryCatalog.EarlierRegionWrite(_database,key,request.ImageId) is string regionBlocker)
                throw new DurablePackageRetryException("Warte auf vorherigen XMP-Gesichtsauftrag: "+regionBlocker,fileDependency:true);
            _scheduler.ReportProgress(key, UiLanguage.T("Bildbearbeitung speichern"),
                0, request.CopyPath is null ? 1 : 2, request.Path);
            PublishDurableImage(request.Path, request.CopyPath ?? request.Path,
                request.Fingerprint,
                fingerprint =>
                {
                    request = request with { Fingerprint = fingerprint };
                    PersistWriteRecipe(key, request);
                },
                beforePublish =>
                {
                    // No geometry can be inferred for externally rendered pixels.
                    // For internal edits capture the catalog positions before
                    // publication, then use the exact full-resolution render.
                    FaceGeometryCatalog.Snapshot? faces=request.Steps.Any(s=>s.Kind=="external")?null:
                        FaceGeometryCatalog.Read(_database,request.ImageId);
                    // A stored detector observation is authoritative only
                    // for the exact current upright pixel fingerprint.
                    var verified=faces?.Fingerprint is { } sourceFingerprint&&
                        VipsFaceInference.MatchesPixelFingerprint(request.Path,request.Path,sourceFingerprint,token);
                    var confirmed=verified?faces!.Confirmed():null;
                    void GeometryReady(ImageGeometry geometry,string staged)
                    {
                        if(request.CopyPath is not null||!verified||faces is null||geometry.Unknown)return;
                        var receipt=FaceGeometryCatalog.Map(faces,geometry,VipsFaceInference.CurrentPixelFingerprint(staged,token));
                        request=request with{FaceGeometry=receipt};
                    }
                    if (request.CopyPath is { Length: > 0 } destination)
                        JpegCropWriter.SaveAsCopy(request.Path, destination,
                            request.Steps, token, beforePublish, request.ExistingCopyHash,confirmed,GeometryReady);
                    else
                        JpegCropWriter.Save(request.Path, request.Steps, token, beforePublish,confirmed,GeometryReady,faces);
                }, token, request.ExistingCopyHash);
            if (request.CopyPath is null)
            {
                // Publication already succeeded (or its hash was verified
                // on replay). Do not report a failed pixel save and allow a
                // second relative edit if only catalog reconciliation failed.
                try
                {
                    if(request.FaceGeometry is { } geometry)FaceGeometryCatalog.Apply(_database,geometry);
                    ReindexDurableImage(request.ImageId, request.FolderId, request.Path, token);
                }
                catch(Exception ex) when(ex is not OperationCanceledException)
                {
                    throw new DurablePackageRetryException("Bild gespeichert; Katalogisierung ausstehend: "+request.Path,ex);
                }
            }
            _scheduler.ReportProgress(key, request.CopyPath is null
                    ? UiLanguage.T("Bildbearbeitung speichern")
                    : UiLanguage.T("Kopie katalogisieren"),
                1, request.CopyPath is null ? 1 : 2, request.Path);
            return Task.CompletedTask;
        });
        if (request.CopyPath is { Length: > 0 } copy)
        {
            // The save AND catalog import are ONE durable P0 package.
            // Never rely on a low-priority background watcher to make a
            // newly saved copy available to the viewer minutes later.
            package.AddStep(token =>
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var root = _folderRepository.GetAll().FirstOrDefault(folder =>
                        folder.Id == request.FolderId)
                        ?? throw new InvalidOperationException(
                            "Der Überwachungsordner der Bildkopie fehlt.");
                    var result = _folderScanner.ScanFile(root, copy,
                        cancellationToken: token, publishCatalogChange: false,
                        forceExifRefresh: true, forceContentRefresh: true, imageEditPublication: true);
                    // ScanResult reports the number of files inspected, not
                    // an Added property. Zero means the saved copy was not
                    // available/eligible for catalog import.
                    if (result.Failed > 0 || result.ImageFilesSeen == 0)
                        throw new IOException(
                            "Die gespeicherte Bildkopie konnte nicht katalogisiert werden.");
                    // ScanFile already commits every configured tier. Verify
                    // the new catalog identity without decoding the image twice.
                    using (var db = _database.OpenConnection())
                    using (var command = db.CreateCommand())
                    {
                        command.CommandText =
                            "SELECT id FROM images WHERE local_path=$path COLLATE NOCASE LIMIT 1;";
                        command.Parameters.AddWithValue("$path", copy);
                        if (command.ExecuteScalar() is null)
                            throw new IOException(
                                "Die gespeicherte Bildkopie fehlt im Katalog.");
                    }
                }
                catch(Exception ex) when(ex is not OperationCanceledException)
                {
                    throw new DurablePackageRetryException("Bild gespeichert; Katalogisierung ausstehend: "+copy,ex);
                }
                _scheduler.ReportProgress(key, UiLanguage.T("Kopie katalogisieren"),
                    2, 2, copy);
                return Task.CompletedTask;
            });
        }
        return package;
    }

    private async Task ActivateSavedCopyAsync(EditWriteRecipe request,
        bool linkToSourceForComparison = true,Func<bool>? stillEligible=null,Action? beforeActivate=null)
    {
        var copy = request.CopyPath
            ?? throw new InvalidOperationException("Kein Kopiepfad vorhanden.");
        // The scanner has already committed the image and packed tiers in the
        // SAME manual package. Read the identity from SQLite off-dispatcher;
        // do not guess it from a filename or wait for automatic P3 scanning.
        var copyId = await _galleryCatalogReader.ReadAsync(token =>
        {
            token.ThrowIfCancellationRequested();
            using var db = _database.OpenConnection();
            using var command = db.CreateCommand();
            command.CommandText =
                "SELECT id FROM images WHERE local_path=$path COLLATE NOCASE LIMIT 1;";
            command.Parameters.AddWithValue("$path", copy);
            return command.ExecuteScalar() is { } value
                ? (long?)Convert.ToInt64(value) : null;
        });
        if (copyId is not long newId)
            throw new InvalidDataException("Die Bildkopie wurde nicht im Katalog gefunden.");
        if (linkToSourceForComparison && request.ImageId != newId)
        {
            if (_editCompareCopySources.Count >= 64)
                _editCompareCopySources.Remove(_editCompareCopySources.Keys.First());
            _editCompareCopySources[newId] = request.ImageId;
            // The externally produced pixels were captured before the editor
            // workspace was removed. Rebind only their VIEW identity, never
            // reconstruct a comparison using the current gallery original.
            if (_latestExternalComparison is { } external &&
                external.ImageId == request.ImageId)
                _latestExternalComparison = external with { ImageId = newId };
            if (_externalComparisonUnavailableImageId == request.ImageId)
                _externalComparisonUnavailableImageId = newId;
        }

        await RefreshCommittedGalleryImagesAsync(new[]{newId},
            linkToSourceForComparison?new Dictionary<long,long>{{newId,request.ImageId}}:null);
        if (stillEligible?.Invoke()==false||!_viewerOpen || _viewerSequence is null ||
            _viewerCurrentIndex < 0 ||
            _viewerSequence.At(_viewerCurrentIndex).ImageId != request.ImageId)
            return; // User already navigated away; never hijack that viewer.

        var sequence = PhotoSequence.Create(_displayedBrowseIndex,
            BrowseSurface.HiddenFolderIds, newId, _viewerSettings.SequenceScope);
        var next = sequence.IndexOfImage(newId);
        if (next < 0)
        {
            // An active search/property filter may hide the new copy. It is
            // still the just-saved CURRENT photo. Show a temporary one-image
            // sequence instead of jumping back to the original.
            var indexed = await _galleryCatalogReader.ReadAsync(token =>
            {
                token.ThrowIfCancellationRequested();
                return _browseCacheRepository?.GetPresentationEntries(
                    _activeBrowseTier ?? 192,new[]{newId},token).FirstOrDefault();
            });
            if (indexed is null)
                throw new InvalidDataException("Die Bildkopie besitzt keinen Galerieeintrag.");
            sequence = PhotoSequence.Create(new[] { indexed },
                new HashSet<long>(), newId, PhotoSequenceScope.Gallery);
            next = sequence.IndexOfImage(newId);
        }

        // The asynchronous fallback above may have yielded to navigation.
        if(stillEligible?.Invoke()==false||!_viewerOpen||_viewerSequence is null||_viewerCurrentIndex<0||
            _viewerSequence.At(_viewerCurrentIndex).ImageId!=request.ImageId)return;
        beforeActivate?.Invoke();
        // Clear the old undo/crop state without restoring the original photo
        // as the selected viewer identity.
        _photoEditSession = null;
        if (_cropActive) EndCrop();
        if (_straightenActive) LeaveStraighten();
        if (_advancedToneActive) LeaveAdvancedTone();
        _viewerSequence = sequence;
        _viewerCurrentIndex = next;
        SelectViewerImage(newId);
        ShowViewerImage(keepCurrentAsPlaceholder:true);
    }

    private async Task ObserveEditCommitAsync(
        Task task, string key, EditWriteRecipe request)
    {
        try
        {
            await task;
            if (_shutdownStarted || Dispatcher.HasShutdownStarted) return;
            if (request.CopyPath is { Length: > 0 } copy)
            {
                // A different image or gallery may now be active. Refresh the
                // catalog but never steal the viewer back after navigation.
                await ActivateSavedCopyAsync(request);
                StatusText.Text = UiLanguage.T("Kopie gespeichert: ") +
                    Path.GetFileName(copy);
            }
            else
            {
                // Do not clear a *different* photo's new edit session while a
                // previous P0 write completes asynchronously.
                if (_photoEditSession?.ImageId == request.ImageId)
                {
                    _browsePageCache?.ShowEditedImage(
                        request.ImageId, _photoEditSession.Render());
                    _photoEditSession = null;
                    if (_cropActive) EndCrop();
                    if (_straightenActive) LeaveStraighten();
                    if (_advancedToneActive) LeaveAdvancedTone();
                }
                _viewerOriginalCache.Invalidate(request.ImageId);
                _ = RefreshRestoreBadgesAsync();
                // The P0 transaction below owns the immediate re-index.
                // Do not also enqueue the same file as a redundant P3 scan.
                if (IsCurrentViewerImage(request.ImageId))
                    ShowViewerImage(keepCurrentAsPlaceholder: true, forceOriginalReload: true);
                // The direct write already reconciled the source and
                // its packed thumbnails before releasing the catalogue lease.
                await RefreshCommittedGalleryImagesAsync(new[]{request.ImageId});
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            PCasaDiagnostics.Write("Image.Edit", ex);
            if (ex is DurablePackageRetryException)return; // active wait/recovery, not a failed save
            if (!Dispatcher.HasShutdownStarted)
                PcasaDialog.Show(this, ex.Message,
                    UiLanguage.T("Bildbearbeitung speichern"),
                    MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _pendingEditImageIds.Remove(request.ImageId);
            if (!Dispatcher.HasShutdownStarted)
            {
                EndVisibleManualOperation(key);
                UpdateEditControls();
            }
        }
    }

}


