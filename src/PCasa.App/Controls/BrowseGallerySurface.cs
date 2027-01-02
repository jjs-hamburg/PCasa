using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using PCasa.App.Models;
using PCasa.App.Data;
using PCasa.App.Services;

namespace PCasa.App.Controls;

public sealed class BrowseImageClickedEventArgs : EventArgs
{
    public BrowseImageClickedEventArgs(long imageId, ModifierKeys modifiers,
        MouseButton dragButton = MouseButton.Left, long? sectionId = null)
    {
        ImageId = imageId;
        Modifiers = modifiers;
        DragButton = dragButton;
        SectionId = sectionId;
    }

    public long ImageId { get; }
    public ModifierKeys Modifiers { get; }
    public MouseButton DragButton { get; }
    public long? SectionId { get; }
}

public sealed partial class BrowseGallerySurface : FrameworkElement
{
    private const double HorizontalMargin = 10;
    private const double HeaderHeight = 42;
    private const double HeaderTopMargin = 8;
    private double _cellGap = 10;
    private double _rowGap = 8;
    private const double ShadowDepth = 2;
    private bool DuplicateMode=>_index.Count>0&&_index[0].DuplicateGroupId!=0;
    private IReadOnlySet<long> _duplicateKept = new HashSet<long>();
    private IReadOnlySet<long> _duplicateDelete = new HashSet<long>();
    internal Action<long>? DuplicateKeepClicked { get; set; }
    internal Action<long>? DuplicateDeleteAllClicked { get; set; }
    private bool CaptureTransferMode=>DuplicateMode&&_index[0].CaptureTransferCaption is not null;
    internal Action<long,bool>? CaptureTransferClicked { get; set; }
    internal void SetDuplicateKeepMarks(IReadOnlySet<long> kept, IReadOnlySet<long> delete)
    {
        _duplicateKept = kept;
        _duplicateDelete = delete;
        InvalidateContent();
    }
    private bool ShowFileLabels=>_showFileNames||DuplicateMode;
    private double FileLabelHeight => _filenameFontSize + 8;
    private int _filenameFontSize = 10;
    private IReadOnlySet<long> _favoriteIds=new HashSet<long>();
    internal void SetFavoriteIds(IReadOnlySet<long> ids)
    {
        _favoriteIds=ids;InvalidateContent();
    }
    private static readonly Geometry FavoriteStar=Geometry.Parse("M6,0 L7.7,4 L12,4.6 L8.8,7.6 L9.5,12 L6,9.8 L2.5,12 L3.2,7.6 L0,4.6 L4.3,4 Z");
    private static readonly Pen FavoriteStarOutline=new(Brushes.DarkGoldenrod,.55);
    private string? _virtualFavoriteSectionName;
    internal Action<long>? GallerySectionActivated {get;set;}
    private bool VirtualFavoriteNames=>_virtualFavoriteSectionName is not null&&_virtualFavoriteSectionIsFavorite;
    private bool _virtualFavoriteSectionIsFavorite=true;
    private string? EffectiveSingleSectionName=>_singleSectionName??_virtualFavoriteSectionName;
    internal void SetVirtualFavoritePresentation(string? name,bool favorite=true)
    {
        if(_virtualFavoriteSectionName==name&&_virtualFavoriteSectionIsFavorite==favorite)return;
        _virtualFavoriteSectionName=name;_virtualFavoriteSectionIsFavorite=favorite;
        _filenameCaptions.Clear();InvalidateLayout();InvalidateContent();
    }
    private static readonly Brush VirtualTextBrush=new SolidColorBrush(Color.FromRgb(89,171,250));
    private static readonly Brush FavoriteTextBrush=new SolidColorBrush(Color.FromRgb(217,181,65));
    private static readonly Brush ConvertedTextBrush=new SolidColorBrush(Color.FromRgb(181,139,221));
    private HashSet<long> _convertedFolderIds=new();
    private Brush FilenameBrush(BrowseThumbnailIndexEntry entry)=>IsFavoriteReference(entry)?FavoriteTextBrush:IsVirtual(entry)?VirtualTextBrush:
        _convertedFolderIds.Contains(entry.PhotoFolderId)?ConvertedTextBrush:_mutedBrush;
    private bool IsVirtual(BrowseThumbnailIndexEntry entry)=>entry.VirtualSectionId.HasValue||EffectiveSingleSectionName is not null&&_virtualFavoriteSectionName is not null;
    private bool IsFavoriteReference(BrowseThumbnailIndexEntry entry)=>entry.VirtualFavorite||VirtualFavoriteNames;
    private string DisplayFilename(BrowseThumbnailIndexEntry entry)=>(IsFavoriteReference(entry)?"★ ":"")+entry.FileName;
    private bool _showFileNames = true;
    private bool _boldFileNames;
    private bool _showStatusIcons = true;
    private bool _showDevelopedRaw = true, _showPanoramaSources = true;
    internal void SetDerivationIconOptions(bool raw, bool panorama)
    {
        if (_showDevelopedRaw == raw && _showPanoramaSources == panorama) return;
        _showDevelopedRaw = raw;
        _showPanoramaSources = panorama;
        InvalidateContent();
    }
    private static readonly Typeface RegularFilenameTypeface = PcasaTypography.Regular;
    private static readonly Typeface BoldFilenameTypeface = PcasaTypography.Bold;

    private Brush _headerBrush =
        new SolidColorBrush(Color.FromRgb(231, 231, 231));
    private Brush _mutedBrush =
        new SolidColorBrush(Color.FromRgb(169, 170, 172));
    private static readonly Brush ShadowBrush =
        new SolidColorBrush(Color.FromArgb(82, 0, 0, 0));
    private static readonly Pen SelectionPen =
        new(new SolidColorBrush(Color.FromRgb(37, 164, 244)), 2);

    private readonly List<SectionLayout> _sections = new();
    private readonly Dictionary<int,System.Windows.Media.Imaging.BitmapSource?> _duplicateRenderedPixels=new();
    private IReadOnlyList<BrowseThumbnailIndexEntry> _index =
        Array.Empty<BrowseThumbnailIndexEntry>();
    private IReadOnlyList<PhotoFolderSummary> _folders =
        Array.Empty<PhotoFolderSummary>();
    private IReadOnlyDictionary<long, int> _previewRotations = new Dictionary<long, int>();
    private IReadOnlySet<long> _analyzedFaceImages=new HashSet<long>();
    private IReadOnlyDictionary<long,FacePersonFilter.Bounds[]> _faceReviewBounds=new Dictionary<long,FacePersonFilter.Bounds[]>();
    private IReadOnlySet<long> _selectedReviewFaces=new HashSet<long>();
    internal void SetSelectedReviewFaces(IReadOnlySet<long> ids)
    {
        if (_selectedReviewFaces.SetEquals(ids)) return;
        _selectedReviewFaces=ids;InvalidateContent();
    }
    internal IReadOnlySet<long> CaptureSelectedReviewFaces()=>_selectedReviewFaces;
    private static readonly Pen SelectedFaceOutlineDark=new(Brushes.Black,4);
    private static readonly Pen SelectedFaceOutlineLight=new(Brushes.White,2);
    private static readonly Pen FaceOutlineDark=new(Brushes.Black,1.5);
    private static readonly Pen FaceOutlineLight=new(Brushes.White,.7);
    private bool _showFaceReviewBounds=true;
    internal void SetFaceReviewBoundsVisible(bool visible)
    {
        if(_showFaceReviewBounds==visible)return;
        _showFaceReviewBounds=visible;InvalidateContent();
    }

    internal void SetFaceAnalysisIds(IReadOnlySet<long> ids)
    {
        if (_analyzedFaceImages.SetEquals(ids)) return;
        _analyzedFaceImages=ids;InvalidateContent();
    }

    internal void SetFaceReviewBounds(IReadOnlyDictionary<long,FacePersonFilter.Bounds[]> bounds)
    {
        if(ReferenceEquals(_faceReviewBounds,bounds)||(_faceReviewBounds.Count==0&&bounds.Count==0))return;
        _faceReviewBounds=bounds;InvalidateContent();
    }

    internal IReadOnlyDictionary<long,FacePersonFilter.Bounds[]> CaptureReviewBounds()=>_faceReviewBounds;

    internal Func<long,long,ModifierKeys,bool>? FaceReviewClick {get;set;}

    // Drawing and pointer hit-testing use the same rotated, padded rectangle.
    internal static Rect FaceReviewRectangle(FacePersonFilter.Bounds face,Rect imageRect,int turns)
    {
        double x=face.X,y=face.Y,w=face.Width,h=face.Height;
        (x,y,w,h)=(((turns%4)+4)%4) switch
        {
            1=>(1-y-h,x,h,w),
            2=>(1-x-w,1-y-h,w,h),
            3=>(y,1-x-w,h,w),
            _=>(x,y,w,h)
        };
        var rect=new Rect(imageRect.X+(x-.15*w)*imageRect.Width,imageRect.Y+(y-.15*h)*imageRect.Height,
            1.3*w*imageRect.Width,1.3*h*imageRect.Height);
        rect.Intersect(imageRect);
        return rect;
    }

    internal IEnumerable<FacePersonFilter.Bounds> VisibleReviewFaces(long imageId)
    {
        if(!_showFaceReviewBounds||!_faceReviewBounds.TryGetValue(imageId,out var faces))
            return Array.Empty<FacePersonFilter.Bounds>();
        return faces.Where(f=>f.ShowInGallery&&
            (_selectedReviewFaces.Count==0||_selectedReviewFaces.Contains(f.FaceId)));
    }

    private void DrawFaceReviewBounds(DrawingContext dc,long imageId,Rect imageRect)
    {
        int turns=_previewRotations.GetValueOrDefault(imageId);
        foreach(var face in VisibleReviewFaces(imageId))
        {
            var rect=FaceReviewRectangle(face,imageRect,turns);
            if(rect.IsEmpty)continue;
            bool selected=_selectedReviewFaces.Contains(face.FaceId);
            dc.DrawRectangle(null,selected?SelectedFaceOutlineDark:FaceOutlineDark,rect);
            dc.DrawRectangle(null,selected?SelectedFaceOutlineLight:FaceOutlineLight,rect);
        }
    }

    private bool TryClickFace(int imageIndex,Point point,ModifierKeys modifiers)
    {
        if(DuplicateMode||!_showFaceReviewBounds||FaceReviewClick is null)return false;
        long imageId=_index[imageIndex].ImageId;
        var faces=VisibleReviewFaces(imageId).Where(f=>f.FaceId!=0).ToArray();
        if(faces.Length==0)return false;
        var section=FindSectionAt(point.Y);
        if(section is null)return false;
        int relative=imageIndex-section.StartImageIndex;
        if(relative<0||relative>=section.ImageCount)return false;
        int row=relative/section.ColumnCount,column=relative%section.ColumnCount;
        var box=new Rect(ImageColumnLeft(section,column),section.ImagesTop+section.RowOffsets[row],
            _thumbnailWidth,section.RowImageHeights[row]);
        // A frame is drawn only when the decoded thumbnail is visible.
        if(_pageCache is null||!_pageCache.TryGet(imageIndex,out var bitmap)||bitmap is null)return false;
        int turns=_previewRotations.GetValueOrDefault(imageId);
        bool rotated=(turns&1)!=0;
        var imageRect=FitInto(box,rotated?bitmap.PixelHeight:bitmap.PixelWidth,rotated?bitmap.PixelWidth:bitmap.PixelHeight);
        var hit=faces.Where(f=>f.ShowInGallery&&f.FaceId!=0)
            .Select(f=>(Face:f,Rect:FaceReviewRectangle(f,imageRect,turns)))
            .Where(item=>!item.Rect.IsEmpty&&item.Rect.Contains(point))
            .OrderBy(item=>item.Rect.Width*item.Rect.Height).FirstOrDefault();
        return hit.Face is not null&&FaceReviewClick(imageId,hit.Face.FaceId,modifiers);
    }

    public void SetPreviewRotations(IReadOnlyDictionary<long, int> rotations)
    {
        _previewRotations = new Dictionary<long, int>(rotations);
        InvalidateContent();
    }

    private IReadOnlySet<long> _selectedImageIds = new HashSet<long>();
    private IReadOnlySet<long> _hiddenFolderIds = new HashSet<long>();
    // Exactly one folder with zero filter matches can have a real gallery
    // header so selecting it never silently fails. This is only geometry:
    // it does not add images to the filtered thumbnail index or page cache.
    private long? _emptyNavigationFolderId;
    private int _emptyNavigationBeforeIndex;
    private BrowseThumbnailPageCache? _pageCache;
    private double _thumbnailWidth = 180;
    private double _thumbnailHeight;
    private double _layoutWidth;
    private double _totalHeight;
    private double _viewportTop;
    private double _viewportHeight;
    private Point? _dragStartingPoint;
    private long? _dragStartingImageId;
    private Point? _rightDragStartingPoint;
    private long? _rightDragStartingImageId;
    private long? _rightDragStartingSectionId;
    private long? _pendingSimpleClickImageId;
    private ModifierKeys _pendingSimpleClickModifiers;
    private int? _hoveredImageIndex;
    private bool _lightTheme;
    private double _lastViewportTop;
    private int _scrollDirection = 1;
    private bool _showShadows;
    private string _shadowStrength = "Aus";
    private Brush _galleryBackground = new SolidColorBrush(Color.FromRgb(32,33,34));

    public BrowseGallerySurface()
    {
        Focusable = true;
        SnapsToDevicePixels = true;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.LowQuality);
        IsVisibleChanged+=(_,_)=>{if(!IsVisible)ClearVisibleGifs();else base.InvalidateVisual();};
        Unloaded+=(_,_)=>ClearVisibleGifs();
    }

    public event EventHandler<BrowseImageClickedEventArgs>? ImageClicked;
    public event EventHandler? EmptyAreaClicked;
    public event EventHandler<BrowseImageClickedEventArgs>? ImageOpened;
    public event Action<long,string,Rect>? ImageRenameRequested;
    private (long Id,long Time)? _captionClick;
    private (long Id,long Time,Point Press,bool Rename)? _captionPress;
    public event EventHandler<BrowseImageClickedEventArgs>? ImageContextRequested;
    public event EventHandler<BrowseImageClickedEventArgs>? ImagesDragRequested;

    public Func<bool>? FileDragAllowed { get; set; }
    public void ResetFileGesture()
    {
        CancelRectangleSelection();
        _dragStartingPoint=null;_dragStartingImageId=null;
        _rightDragStartingPoint=null;_rightDragStartingImageId=null;
        _pendingSimpleClickImageId=null;
        _captionPress=null;
    }
    public event Action<object?, (long ImageId, double RelativeY, long SectionId)>? LayoutReflowed;

    public double ThumbnailWidth => _thumbnailWidth;

    public int VisibleColumnCount
    {
        get { EnsureLayout(); return _sections.FirstOrDefault()?.ColumnCount ?? 1; }
    }

    public double ThumbnailRowHeight => _thumbnailHeight +
        (ShowFileLabels ? FileLabelHeight : 0) + _rowGap;

    public void SetThumbnailAnnotations(bool fileNames, bool statusIcons)
    {
        if (_showFileNames != fileNames)
        {
            _showFileNames = fileNames;
            _showStatusIcons = statusIcons;
            InvalidateLayout();
        }
        else if (_showStatusIcons != statusIcons)
        {
            _showStatusIcons = statusIcons;
            InvalidateContent();
        }
    }

    public void SetFilenameFontSize(int value)
    {
        if (value is not (10 or 12 or 14))
            value = 10;
        if (_filenameFontSize == value) return;
        _filenameFontSize = value;
        InvalidateLayout();
    }

    public void SetFilenameBold(bool bold)
    {
        if (_boldFileNames == bold) return;
        _boldFileNames = bold;
        InvalidateContent();
    }

    public void SetGalleryBackground(Brush background)
    {
        _galleryBackground = background;
        InvalidateContent();
    }

    public void SetLightTheme(bool light)
    {
        _lightTheme = light;
        _headerBrush = new SolidColorBrush(light ? Color.FromRgb(38, 38, 38) : Color.FromRgb(231, 231, 231));
        _mutedBrush = new SolidColorBrush(light ? Color.FromRgb(93, 93, 93) : Color.FromRgb(169, 170, 172));
        InvalidateContent();
    }

    private string? _singleSectionName;
    public void SetSingleSection(string? name)
    {
        if(_singleSectionName==name)return;
        _singleSectionName=name;InvalidateLayout();
    }

    private bool _filteredCounts;
    public void SetFilteredCounts(bool filtered)
    {
        if(_filteredCounts==filtered)return;
        _filteredCounts=filtered;InvalidateContent();
    }

    // The startup preview uses the same renderer and geometry, but never
    // becomes the authoritative gallery. It owns no input handlers or disk cache.
    internal BrowseGallerySurface CreateStartupPreview() => new()
    {
        Focusable = false, IsHitTestVisible = false,
        HorizontalAlignment = HorizontalAlignment.Stretch,
        VerticalAlignment = VerticalAlignment.Top,
        _thumbnailWidth = this._thumbnailWidth, _cellGap = this._cellGap, _rowGap = this._rowGap,
        _showFileNames = this._showFileNames, _boldFileNames = this._boldFileNames,
        _filenameFontSize = this._filenameFontSize, _showStatusIcons = this._showStatusIcons,
        _lightTheme = this._lightTheme, _headerBrush = this._headerBrush, _mutedBrush = this._mutedBrush,
        _showShadows = this._showShadows, _shadowStrength = this._shadowStrength,
        _galleryBackground = this._galleryBackground,
        _showDevelopedRaw = this._showDevelopedRaw, _showPanoramaSources = this._showPanoramaSources
    };

    // Save references to whole visible rows, plus one viewport below them.
    // No bitmap, thumbnail location, or complete catalog is persisted here.
    internal IReadOnlyList<BrowseThumbnailIndexEntry> CaptureStartupViewport(int limit)
    {
        if (DuplicateMode || EffectiveSingleSectionName is not null ||
            _filteredCounts || _emptyNavigationFolderId is not null) return [];
        var ranges = GetIndexRangesForViewport(_viewportTop, 2 * _viewportHeight);
        var count = ranges.Sum(range => range.Last - range.First + 1);
        if (count > limit) return [];
        return ranges.SelectMany(range => Enumerable.Range(range.First,
            range.Last - range.First + 1).Select(i => _index[i])).Where(e=>e.VirtualSectionId is null).ToArray();
    }

    public void SetData(IReadOnlyList<BrowseThumbnailIndexEntry> index,
        IReadOnlyList<PhotoFolderSummary> folders,BrowseThumbnailPageCache pageCache)
        =>SetData(index,folders,pageCache,null);

    public void SetData(
        IReadOnlyList<BrowseThumbnailIndexEntry> index,
        IReadOnlyList<PhotoFolderSummary> folders,
        BrowseThumbnailPageCache pageCache,
        IReadOnlyList<BrowseThumbnailIndexEntry>? geometryEquivalentTo)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(folders);
        ArgumentNullException.ThrowIfNull(pageCache);

        // A catalogue refresh is not necessarily a new gallery layout.
        // Preserve visible sections and decoded images when the index and
        // folder layout have not changed.
        var sameIndex = ReferenceEquals(_index, index);
        var sameGeometry=geometryEquivalentTo is not null&&ReferenceEquals(_index,geometryEquivalentTo);
        var sameFolderIds = ReferenceEquals(_folders,folders) ||
            (_folders.Count==folders.Count&&_folders.Zip(folders).All(pair=>pair.First.Id==pair.Second.Id));
        var sameFolders = ReferenceEquals(_folders,folders)||_folders.SequenceEqual(folders);
        var sameCache=ReferenceEquals(_pageCache,pageCache);
        if (!sameCache)
        {
            if (_pageCache is not null)
                _pageCache.PageReady -= PageCache_PageReady;
            _pageCache = pageCache;
            _pageCache.PageReady += PageCache_PageReady;
        }

        if (!sameIndex) { CancelRectangleSelection(); _hoveredImageIndex = null; }
        if (_emptyNavigationFolderId is long emptyId &&
            index.Any(image => image.GallerySectionId == emptyId))
        {
            // A filter change has made this folder visible normally.
            _emptyNavigationFolderId = null;
            _emptyNavigationBeforeIndex = 0;
        }
        _index = index;
        _folders = folders;
        if(!sameFolders)_convertedFolderIds=folders.Where(f=>!string.IsNullOrEmpty(f.LocalPath)&&MainWindow.IsConvertedVirtualFolder(f.LocalPath)).Select(f=>f.Id).ToHashSet();
        if ((!sameIndex&&(!sameGeometry||DuplicateMode)) || !sameFolderIds)
            InvalidateLayout();
        else
        {
            // A folder count/name update changes the header only. Keep the
            // row geometry of hundreds of thousands of unchanged images.
            if(!sameFolders&&!DuplicateMode&&EffectiveSingleSectionName is null&&_sections.Count>0)
            {
                var summaries=folders.ToDictionary(folder=>folder.Id);
                for(int i=0;i<_sections.Count;i++)
                    if(summaries.TryGetValue(_sections[i].Folder.Id,out var folder))
                        _sections[i]=_sections[i] with {Folder=folder};
            }
            if(!sameIndex||!sameCache)InvalidateContent();
            else if(!sameFolders)base.InvalidateVisual();
        }
    }

    // Patch only decoded thumbnail locations, without resetting folder layout
    // or changing the scroll offset. A rotated/reframed thumbnail may require
    // a section-height update, but the caller preserves the current anchor.
    public void ReplaceThumbnailEntries(
        IReadOnlyDictionary<long, BrowseThumbnailIndexEntry> replacements)
    {
        if (replacements.Count == 0) return;
        var changedGeometry = ThumbnailRefreshProjection.ChangesLayout(
            _index, replacements);
        _index = ThumbnailRefreshProjection.Replace(_index, replacements);
        if (changedGeometry) InvalidateLayout();
        else InvalidateContent();
    }

    // Only the status glyphs changed. Preserve the current layout, viewport,
    // selection, and all decoded thumbnails even in duplicate mode.
    public void ApplyDerivationProjection(
        IReadOnlyList<BrowseThumbnailIndexEntry> before,IReadOnlyList<BrowseThumbnailIndexEntry> after,
        IReadOnlyDictionary<long,BrowseThumbnailIndexEntry> replacements)
    {
        var next=ThumbnailRefreshProjection.RebaseDerivations(_index,before,after,replacements);
        if(ReferenceEquals(next,_index))return;
        _index=next;
        InvalidateContent();
    }

    public void SetSelection(IReadOnlySet<long> selectedImageIds)
    {
        if (selectedImageIds is not null && _selectedImageIds.SetEquals(selectedImageIds)) return;
        _selectedImageIds = selectedImageIds is null ? new HashSet<long>() : new HashSet<long>(selectedImageIds);
        InvalidateContent();
    }

    public void SetThumbnailWidth(double width)
    {
        var normalized = Math.Clamp(width, 72, 600);
        if (Math.Abs(_thumbnailWidth - normalized) < 0.1)
        {
            return;
        }

        _thumbnailWidth = normalized;
        InvalidateLayout();
    }

    public IReadOnlySet<long> HiddenFolderIds => _hiddenFolderIds;
    public long? EmptyNavigationFolderId => _emptyNavigationFolderId;

    /// <summary>
    /// A selected photo folder may have NO images in the active GPS/tag/RAW
    /// filter. Insert one empty section at its exact filtered-gallery
    /// position. The existing filter, index, cache and other folder sections
    /// remain unchanged. Null removes the transient navigation section.
    /// </summary>
    public void SetEmptyNavigationFolder(long? photoFolderId,
        int beforeImageIndex = 0)
    {
        beforeImageIndex = Math.Clamp(beforeImageIndex, 0, _index.Count);
        if (_emptyNavigationFolderId == photoFolderId &&
            (photoFolderId is null ||
                _emptyNavigationBeforeIndex == beforeImageIndex)) return;

        _emptyNavigationFolderId = photoFolderId;
        _emptyNavigationBeforeIndex = beforeImageIndex;
        InvalidateLayout();
    }

    public bool SetHiddenFolders(IReadOnlySet<long> hidden)
    {
        ArgumentNullException.ThrowIfNull(hidden);
        if (_hiddenFolderIds.Count == hidden.Count &&
            hidden.All(_hiddenFolderIds.Contains))
            return false;

        _hiddenFolderIds = hidden;
        InvalidateLayout();
        return true;
    }

    // Compatibility entry points: preview and final geometry are identical.
    public void BeginSpacingPreview() { }
    public void BeginSizePreview() { }
    public void EndSpacingPreview() { }
    public void EndSizePreview() { }

    public void SetThumbnailSpacing(double spacing)
    {
        spacing = Math.Clamp(spacing, 0, 160);
        if (Math.Abs(_cellGap - spacing) < 0.1 &&
            Math.Abs(_rowGap - spacing) < 0.1) return;
        _cellGap = spacing;
        _rowGap = spacing;
        InvalidateLayout();
    }

    private bool _pngPattern;
    public void SetPngPattern(bool enabled)
    {
        if(_pngPattern==enabled)return;
        _pngPattern=enabled;
        InvalidateContent();
    }

    private void DrawPreview(DrawingContext dc,System.Windows.Media.Imaging.BitmapSource bitmap,Rect rect,string fileName)
    {
        if(_pngPattern&&PngTransparency.IsPng(fileName)&&PngTransparency.HasTransparency(bitmap))
            dc.DrawRectangle(PngTransparency.Pattern,null,rect);
        dc.DrawImage(bitmap,rect);
    }

    public void SetShadowEnabled(bool enabled)
        => SetShadowStrength(enabled ? "Dezent" : "Aus");

    public void SetShadowStrength(string strength)
    {
        strength = strength is "Aus" or "Dezent" or "Normal" or "Stark"
            ? strength : "Dezent";
        if (_shadowStrength == strength) return;
        _shadowStrength = strength;
        _showShadows = strength != "Aus";
        InvalidateContent();
    }

    // Startup is allowed to lay out the virtual gallery, but must not issue
    // thumbnail reads for the temporary first-folder viewport before the
    // persisted image anchor has been restored.
    private bool _viewportPageRequestsDeferred;
    public bool ViewportPageRequestsDeferred => _viewportPageRequestsDeferred;

    public void DeferViewportPageRequests(bool defer)
    {
        if (_viewportPageRequestsDeferred == defer) return;
        _viewportPageRequestsDeferred = defer;
        if (!defer) RequestViewportPages();
    }

    public void SetViewport(double verticalOffset, double viewportHeight)
    {
        var top = Math.Max(0, verticalOffset);
        var height = Math.Max(1, viewportHeight);
        if (top == _viewportTop && height == _viewportHeight)
        {
            // Extent-only notifications can still require newly indexed pages.
            QueueViewportPages();
            return;
        }
        _lastViewportTop = _viewportTop;
        _viewportTop = top;
        // Only the empty-filter navigation section depends on viewport height.
        // Normal photo geometry is independent of scroll/viewport changes.
        if (_emptyNavigationFolderId.HasValue && Math.Abs(height - _viewportHeight) >= 0.5)
            InvalidateLayout();
        _viewportHeight = height;

        if (_viewportTop > _lastViewportTop + 0.5)
        {
            _scrollDirection = 1;
        }
        else if (_viewportTop < _lastViewportTop - 0.5)
        {
            _scrollDirection = -1;
        }

        QueueViewportPages();
        SyncVisibleGifs();
        base.InvalidateVisual();
    }

    private void QueueViewportPages()
    {
        // Coalesce cache requests within a dispatcher turn.
        if(!_viewportRequestPending)
        {
            _viewportRequestPending=true;
            _=Dispatcher.BeginInvoke(new Action(()=>{
                _viewportRequestPending=false;
                RequestViewportPages();
            }),System.Windows.Threading.DispatcherPriority.Background);
        }
    }

    private bool _viewportRequestPending;

    // One scrollbar "line" is one actual photo row, not a fixed pixel
    // distance. Use the same per-folder row offsets that draw the gallery:
    // portrait/landscape mixtures, caption settings and thumbnail sizes
    // therefore cannot desynchronize navigation from the visible rows.
    public double GetAdjacentImageRowOffset(double verticalOffset, int direction)
    {
        EnsureLayout();
        if (_sections.Count == 0 || direction == 0)
            return Math.Max(0, verticalOffset);

        var current = Math.Max(0, verticalOffset);
        var section = FindSectionAt(current);
        if (section is null) return current;
        var sectionIndex = _sections.IndexOf(section);
        var firstTop = section.ImagesTop + section.RowOffsets[0];
        if (current < firstTop)
        {
            if (direction > 0)
            {
                // The first click from the gallery beginning must travel
                // a complete displayed image row, not merely its header.
                if (section.RowCount > 1)
                    return current + section.RowOffsets[1] - section.RowOffsets[0];
                if (sectionIndex + 1 < _sections.Count)
                    return _sections[sectionIndex + 1].ImagesTop;
                return current + ThumbnailRowHeight;
            }
            if (sectionIndex == 0) return 0;
            var previous = _sections[sectionIndex - 1];
            return previous.ImagesTop + previous.RowOffsets[previous.RowCount - 1];
        }

        var row = RowAt(section, current - section.ImagesTop);
        var rowStart = section.ImagesTop + section.RowOffsets[row];
        var offsetInside = Math.Max(0, current - rowStart);
        if (direction > 0)
        {
            if (row + 1 < section.RowCount)
                return section.ImagesTop + section.RowOffsets[row + 1] + offsetInside;
            if (sectionIndex + 1 < _sections.Count)
                return _sections[sectionIndex + 1].ImagesTop;
            return current;
        }
        if (row > 0)
            return section.ImagesTop + section.RowOffsets[row - 1] + offsetInside;
        if (sectionIndex == 0) return 0;
        var preceding = _sections[sectionIndex - 1];
        return preceding.ImagesTop +
            preceding.RowOffsets[preceding.RowCount - 1] + offsetInside;
    }

    // The down arrow advances the visible bottom edge to the caption of
    // the next photo row. It must never leave the filename clipped at the
    // lower viewport boundary. Row geometry is the same layout used by
    // DrawSectionImages, including variable photo heights and caption font.
    public double GetNextImageRowCaptionOffset(
        double verticalOffset, double viewportHeight)
    {
        EnsureLayout();
        var current = Math.Max(0, verticalOffset);
        if (_sections.Count == 0 || viewportHeight <= 0)
            return current;

        // A small inset keeps glyph descenders off the viewport's last pixel.
        const double captionInset = 3;
        var visibleBottom = current + viewportHeight;
        const double epsilon = 0.5;
        foreach (var section in _sections)
        {
            if (section.ImageCount == 0 || section.Bottom < visibleBottom - epsilon)
                continue;
            for (var row = 0; row < section.RowCount; row++)
            {
                var captionBottom = section.ImagesTop +
                    section.RowOffsets[row] + section.RowImageHeights[row] +
                    (ShowFileLabels ? FileLabelHeight : 0) + captionInset;
                if (captionBottom <= visibleBottom + epsilon)
                    continue;
                // A partially visible bottom row becomes entirely visible;
                // subsequent clicks advance one row at a time.
                return Math.Max(current, captionBottom - viewportHeight);
            }
        }
        return current;
    }

    public long? GetFolderIdAtOffset(double verticalOffset)
    {
        EnsureLayout();
        if (_sections.Count == 0)
        {
            return null;
        }

        var y = Math.Clamp(verticalOffset, 0, Math.Max(0, _totalHeight - 1));
        var section = FindSectionAt(y);
        return section?.Folder.Id;
    }

    public double? GetImageOffset(int imageIndex)
    {
        EnsureLayout();
        if (imageIndex < 0 || imageIndex >= _index.Count)
        {
            return null;
        }

        foreach (var section in _sections)
        {
            if (imageIndex >= section.StartImageIndex &&
                imageIndex < section.StartImageIndex + section.ImageCount)
            {
                if(section.Cards is not null)
                {
                    var card=section.Cards.First(c=>imageIndex>=c.Start&&imageIndex<c.Start+c.Count);
                    return Math.Max(0,(card.Versions is { } versions?versions[imageIndex-card.Start].Top:card.Preview.Top+card.Offsets[imageIndex-card.Start])-Math.Max(0,_viewportHeight-40)/2);
                }
                var withinFolder = imageIndex - section.StartImageIndex;
                var row = withinFolder / section.ColumnCount;
                return Math.Max(0, section.ImagesTop + section.RowOffsets[row]
                    - Math.Max(0, _viewportHeight - _thumbnailHeight) / 2);
            }
        }

        return null;
    }

    public long? GetDropFolderId(Point point)
    {
        EnsureLayout();
        if (point.Y < 0 || point.Y >= _totalHeight) return null;
        if(DuplicateMode)
            return HitTestImageIndex(point,includeCaption:true) is int index?_index[index].PhotoFolderId:null;
        return FindSectionAt(point.Y)?.Folder.Id;
    }

    public double? GetFolderOffset(long photoFolderId)
    {
        EnsureLayout();
        var section = _sections.FirstOrDefault(candidate => candidate.Folder.Id == photoFolderId||
            DuplicateMode&&SectionContainsFolder(candidate,photoFolderId));
        return section?.Top;
    }

    // A drive or photo-less parent can contain thousands of indexed folders.
    // Find its first already-drawn child in ONE pass over local gallery
    // sections; never repeatedly scan the layout or read SQLite/NAS.
    private bool SectionContainsFolder(SectionLayout section,long id)
    {
        for(int i=section.StartImageIndex;i<section.StartImageIndex+section.ImageCount;i++)
            if(_index[i].PhotoFolderId==id)return true;
        return false;
    }

    internal double? DuplicateNavigation(string action,double offset,double viewport)
    {
        if(!DuplicateMode)return null;
        EnsureLayout();
        var section=FindSectionAt(Math.Clamp(offset+4,0,Math.Max(0,_totalHeight-1)));
        if(section is null)return null;
        var index=_sections.IndexOf(section);
        return action switch
        {
            "FolderStart"=>section.Top,
            "FolderEnd"=>Math.Max(section.Top,section.Bottom-viewport),
            "PreviousFolder" when index>0=>_sections[index-1].Top,
            "NextFolder" when index+1<_sections.Count=>_sections[index+1].Top,
            _=>null
        };
    }

    public long? GetFirstVisibleFolderId(IReadOnlySet<long> folderIds)
    {
        ArgumentNullException.ThrowIfNull(folderIds);
        EnsureLayout();
        if(DuplicateMode)
            foreach(var entry in _index)
                if(folderIds.Contains(entry.PhotoFolderId))return entry.PhotoFolderId;
        foreach (var section in _sections)
            if (folderIds.Contains(section.Folder.Id))
                return section.Folder.Id;
        return null;
    }

    // Null means no FIRST/LAST row is visible; it does NOT mean the
    // gallery is empty. Both sides of a folder boundary may share a viewport.
    public bool HasVisiblePhotoSections
    {
        get { EnsureLayout(); return _sections.Count > 0; }
    }

    public (long FolderId, bool AtStart, bool AtEnd,
        double StartScreenY, double EndScreenY)? GetLiveFolderEdge(
        double verticalOffset, double viewportHeight, long? photoFolderId = null)
        =>FindLiveFolderEdge(verticalOffset,viewportHeight,photoFolderId,null);

    public (long FolderId,bool AtStart,bool AtEnd,double StartScreenY,double EndScreenY)? GetLiveFolderEdgeForFolders(
        double verticalOffset,double viewportHeight,IReadOnlySet<long> changedFolders)
        =>FindLiveFolderEdge(verticalOffset,viewportHeight,null,changedFolders);

    private (long FolderId,bool AtStart,bool AtEnd,double StartScreenY,double EndScreenY)? FindLiveFolderEdge(
        double verticalOffset,double viewportHeight,long? photoFolderId,IReadOnlySet<long>? changedFolders)
    {
        EnsureLayout();
        var top = Math.Max(0, verticalOffset);
        var bottom = top + Math.Max(1, viewportHeight);
        const double tolerance = 2;

        foreach (var section in SectionsIntersecting(top, bottom))
        {
            if (photoFolderId is long target && section.Folder.Id != target||
                changedFolders is not null&&!changedFolders.Contains(section.Folder.Id))
                continue;
            // Only first and last IMAGE rows count, not arbitrary interior
            // images or the absolute start/end of the ScrollViewer.
            if (section.ImageCount == 0) continue;
            var firstTop = section.ImagesTop;
            var firstBottom = firstTop + section.RowImageHeights[0];
            var lastTop = section.ImagesTop +
                section.RowOffsets[section.RowCount - 1];
            var lastBottom = lastTop +
                section.RowImageHeights[section.RowCount - 1];
            var atStart = firstBottom >= top - tolerance &&
                firstTop <= bottom + tolerance;
            var atEnd = lastTop <= bottom + tolerance &&
                lastBottom >= top - tolerance;
            if (atStart || atEnd)
                return (section.Folder.Id, atStart, atEnd,
                    section.Top - top, section.Bottom - top);
        }
        return null;
    }

    // Actual painted viewport, not every uncollapsed section in the index.
    internal bool ViewportIntersectsFolder(string directory)
    {
        EnsureLayout();
        return SectionsIntersecting(Math.Max(0,_viewportTop),
                Math.Max(0,_viewportTop)+Math.Max(1,_viewportHeight))
            .Any(section=>FolderExclusionRules.IsAtOrBelow(section.Folder.LocalPath,directory));
    }

    public List<long> GetVisibleFolderIds()
    {
        EnsureLayout();
        return DuplicateMode?_index.Select(x=>x.PhotoFolderId).Distinct().ToList():
            _sections.Select(section => section.Folder.Id).ToList();
    }

    public double? GetFolderBottomOffset(long photoFolderId)
    {
        EnsureLayout();
        return _sections.FirstOrDefault(section =>
            section.Folder.Id == photoFolderId)?.Bottom;
    }

    // Folder visibility changes preserve the viewport's LOCAL coordinate
    // inside a surviving folder. Unlike an image anchor this also works in
    // headers, between thumbnail rows, and with no image selected.
    // Ignore folders about to be hidden BEFORE their layout disappears.
    public (long FolderId, double RelativeTop)? CaptureVisibilityPosition(
        double viewportTop, double viewportHeight,
        IReadOnlySet<long> newHiddenFolderIds, long? preferredFolderId = null)
    {
        EnsureLayout();
        var top = Math.Max(0, viewportTop);
        var bottom = top + Math.Max(1, viewportHeight);
        SectionLayout? intersecting = null;
        SectionLayout? atTop = null;
        SectionLayout? preferred = null;
        foreach (var section in SectionsIntersecting(top, bottom))
        {
            if (newHiddenFolderIds.Contains(section.Folder.Id))
                continue;
            intersecting ??= section;
            if (section.Top <= top && top < section.Bottom)
                atTop = section;
            if (preferredFolderId == section.Folder.Id)
                preferred = section;
        }
        // Prefer the folder actually under the viewport top. Use the
        // focused one only when the top folder is being hidden.
        var candidate = atTop ?? preferred ?? intersecting;
        return candidate is null ? null :
            (candidate.Folder.Id, top - candidate.Top);
    }

    public double? GetFolderTrailingOffset(long photoFolderId, double viewportHeight)
    {
        EnsureLayout();
        var section = _sections.FirstOrDefault(candidate => candidate.Folder.Id == photoFolderId);
        return section is null ? null : Math.Max(section.Top,
            section.Bottom - Math.Max(1, viewportHeight));
    }

    public (int First, int Last)? GetVisibleIndexRange()
    {
        EnsureLayout();
        return GetIndexRangeForViewport(_viewportTop, _viewportHeight);
    }

    // A collapsed folder may separate adjacent visible sections by hundreds
    // of thousands of index entries. Never treat that gap as visible cache work.
    public IReadOnlyList<(int First, int Last)> GetVisibleIndexRanges()
    {
        EnsureLayout();
        return GetIndexRangesForViewport(_viewportTop, _viewportHeight);
    }

    public Task WarmVisibleAsync(CancellationToken cancellationToken = default)
    {
        if (_pageCache is null) return Task.CompletedTask;
        return _pageCache.WarmRangesAsync(GetRenderIndexRanges(_viewportTop,_viewportHeight), cancellationToken);
    }

    public (long ImageId, double RelativeY, long SectionId)? CaptureImageAnchor(double viewportTop)
    {
        EnsureLayout();
        return CaptureImageAnchorInCurrentLayout(viewportTop);
    }

    private (long ImageId, double RelativeY, long SectionId)? CaptureImageAnchorInCurrentLayout(double viewportTop)
    {
        if (_sections.Count == 0) return null;
        var section = FindSectionAt(Math.Max(0, viewportTop + 1));
        if (section is null || section.ImageCount == 0) return null;
        if(section.Cards is {Count:>0} cards)
        {
            var card=cards[0];
            int i=0;
            if(card.Versions is { } cells)
                while(i+1<cells.Length&&cells[i].Bottom<viewportTop)i++;
            else
                while(i+1<card.Count&&card.Preview.Top+card.Offsets[i+1]<viewportTop)i++;
            var top=card.Versions is { } versions?versions[i].Top:card.Preview.Top+card.Offsets[i];
            return (_index[card.Start+i].ImageId,viewportTop-top,_index[card.Start+i].GallerySectionId);
        }
        var row = Math.Clamp(
            RowAt(section, viewportTop - section.ImagesTop),
            0, section.RowCount - 1);
        var index = section.StartImageIndex + row * section.ColumnCount;
        if (index >= _index.Count) return null;
        return (_index[index].ImageId,
            viewportTop - (section.ImagesTop + section.RowOffsets[row]), _index[index].GallerySectionId);
    }

    public double? GetImageAnchorOffset(long imageId, double relativeY, long? sectionId = null)
    {
        EnsureLayout();
        var i = GallerySelection.Find(_index, imageId, sectionId);
        if (i >= 0)
        {
            foreach (var section in _sections)
            {
                if (i < section.StartImageIndex ||
                    i >= section.StartImageIndex + section.ImageCount) continue;
                if(section.Cards is { } cards)
                {
                    var card=cards.First(c=>i>=c.Start&&i<c.Start+c.Count);
                    return (card.Versions is { } cells?cells[i-card.Start].Top:
                        card.Preview.Top+card.Offsets[i-card.Start])+relativeY;
                }
                var row = (i - section.StartImageIndex) / section.ColumnCount;
                return section.ImagesTop + section.RowOffsets[row] + relativeY;
            }
            return null;
        }
        return null;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsInfinity(availableSize.Width)
            ? Math.Max(1, ActualWidth)
            : Math.Max(1, availableSize.Width);

        // Capture against the OLD layout, before its rows are rearranged.
        // The owner restores this same image after the new layout is measured.
        (long ImageId, double RelativeY, long SectionId)? anchor = null;
        if (_sections.Count > 0 && Math.Abs(width - _layoutWidth) >= 0.5)
            anchor = CaptureImageAnchorInCurrentLayout(_viewportTop);
        // WPF may measure again for scroll extent, sidebar and selection
        // changes even when none of the row geometry inputs have changed.
        // Never rewalk the whole catalog on those repeated measures.
        if (_layoutWidth <= 0 || Math.Abs(width - _layoutWidth) >= 0.5)
            BuildLayout(width);
        if (anchor is { } imageAnchor)
            LayoutReflowed?.Invoke(this, imageAnchor);
        return new Size(width, Math.Max(1, _totalHeight));
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        var renderWatch=System.Diagnostics.Stopwatch.StartNew();
        EnsureLayout();
        SyncVisibleGifs();
        drawingContext.DrawRectangle(_galleryBackground, null,
            new Rect(0, Math.Max(0, _viewportTop), Math.Max(1, ActualWidth),
                Math.Max(1, _viewportHeight)));

        if (_sections.Count == 0)
        {
            return;
        }

        var viewportTop = Math.Max(0, _viewportTop - (_thumbnailHeight + _rowGap));
        var viewportBottom = _viewportTop + _viewportHeight + (_thumbnailHeight + _rowGap);
        var pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        var style = (pixelsPerDip, CultureInfo.CurrentUICulture.Name);
        if (_rowDrawingStyle != style)
        {
            _rowDrawings.Clear();
            _rowDrawingStyle = style;
        }
        _renderedRows.Clear();
        if(DuplicateMode)
        {
            _duplicateRenderedPixels.Clear();
            foreach(var section in SectionsIntersecting(viewportTop,viewportBottom))
                DrawDuplicateCards(drawingContext,section,viewportTop,viewportBottom,pixelsPerDip);
            return;
        }
        foreach (var section in SectionsIntersecting(viewportTop, viewportBottom))
        {
            DrawSectionHeader(drawingContext, section, pixelsPerDip);
            DrawSectionImages(drawingContext, section, viewportTop, viewportBottom);
        }
        foreach (var key in _rowDrawings.Keys.Where(key => !_renderedRows.Contains(key)).ToArray())
            _rowDrawings.Remove(key);
        // Expanded filename is rendered in the gallery itself, never as a
        // transient WPF tooltip. Draw it over adjacent cells.
        DrawHoveredFilenameOverlay(drawingContext, pixelsPerDip);
        DrawRectangleSelection(drawingContext);
        if(renderWatch.ElapsedMilliseconds>=32)
            PCasaDiagnostics.WriteMessage("Gallery.SlowRender",
                $"UiMs={renderWatch.ElapsedMilliseconds}; Index={_index.Count}; Offset={_viewportTop:F0}");
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        EnsureLayout();
        _pendingSimpleClickImageId = null;

        if(CaptureTransferMode)
        {
            ResetFileGesture();Focus();
            var point=e.GetPosition(this);
            var card=FindSectionAt(point.Y)?.Cards?.FirstOrDefault(c=>c.DeleteAll.Contains(point));
            if(card is not null&&e.ClickCount==1)
                CaptureTransferClicked?.Invoke(_index[card.Start].DuplicateGroupId,
                    point.X>=card.DeleteAll.X+card.DeleteAll.Width/2);
            e.Handled=true;return;
        }
        if(DuplicateMode&&TryDuplicateDeleteAllHit(e.GetPosition(this),out var groupId))
        {
            ResetFileGesture();Focus();
            if(e.ClickCount==1)DuplicateDeleteAllClicked?.Invoke(groupId);
            e.Handled=true;return;
        }
        var pointOnSurface=e.GetPosition(this);
        _captionPress=null;
        if(!DuplicateMode&&ShowFileLabels&&Keyboard.Modifiers==ModifierKeys.None&&
            TryFilenameCaption(pointOnSurface,out var captionIndex,out var captionBounds))
        {
            GallerySectionActivated?.Invoke(_index[captionIndex].GallerySectionId);
            var id=_index[captionIndex].ImageId;
            var now=System.Diagnostics.Stopwatch.GetTimestamp();
            var rename=_selectedImageIds.Count==1&&_selectedImageIds.Contains(id)&&
                _captionClick is { } previous&&previous.Id==id&&
                MainWindow.IsSlowRenameClick(System.Diagnostics.Stopwatch.GetElapsedTime(previous.Time,now).TotalMilliseconds,e.ClickCount);
            ResetFileGesture();Focus();
            if(e.ClickCount==1)
            {
                _captionPress=(id,now,pointOnSurface,rename);
                if(!rename)ImageClicked?.Invoke(this,new BrowseImageClickedEventArgs(id,ModifierKeys.None));
            }
            else
            {
                _captionClick=null;
                ImageOpened?.Invoke(this,new BrowseImageClickedEventArgs(id,ModifierKeys.None, sectionId:_index[captionIndex].GallerySectionId));
            }
            e.Handled=true;return;
        }
        _captionClick=null;
        var imageIndex = HitTestImageIndex(e.GetPosition(this));
        if (imageIndex is null || imageIndex.Value < 0 || imageIndex.Value >= _index.Count)
        {
            _dragStartingPoint = null;
            _dragStartingImageId = null;
            if(!DuplicateMode&&RectangleSelectionAllowed?.Invoke()==true&&e.ClickCount==1&&
                BeginRectangleSelection(pointOnSurface,Keyboard.Modifiers))
            {e.Handled=true;return;}
            if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) == 0)
            {
                Focus();
                EmptyAreaClicked?.Invoke(this, EventArgs.Empty);
                e.Handled = true;
            }
            return;
        }

        GallerySectionActivated?.Invoke(_index[imageIndex.Value].GallerySectionId);
        if(e.ClickCount==1&&TryClickFace(imageIndex.Value,e.GetPosition(this),Keyboard.Modifiers))
        {
            ResetFileGesture();e.Handled=true;return;
        }
        Focus();
        _dragStartingPoint = FileDragAllowed?.Invoke()!=false ? e.GetPosition(null) : null;
        _dragStartingImageId = _dragStartingPoint.HasValue ? _index[imageIndex.Value].ImageId : null;
        var args = new BrowseImageClickedEventArgs(
            _index[imageIndex.Value].ImageId,
            Keyboard.Modifiers, sectionId:_index[imageIndex.Value].GallerySectionId);
        if(DuplicateMode&&TryDuplicateHit(e.GetPosition(this),out _,out var checkbox))
        {
            ResetFileGesture();
            if(e.ClickCount==1)DuplicateKeepClicked?.Invoke(args.ImageId);
            else if(!checkbox)ImageOpened?.Invoke(this,args);
            e.Handled=true;return;
        }
        if (e.ClickCount >= 2 &&
            (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) == 0)
        {
            ResetFileGesture();
            ImageOpened?.Invoke(this, args);
        }
        else if (FileDragAllowed?.Invoke()!=false&&GallerySelection.PreserveGroupUntilDragDecision(
                     args.ImageId, Keyboard.Modifiers, _selectedImageIds))
        {
            // Clicking a selected photo (also CTRL+click) must not change
            // the selection before we know whether the gesture is a drag.
            // On mouse-up apply the original click modifiers only if no
            // drag took place.
            _pendingSimpleClickImageId = args.ImageId;
            _pendingSimpleClickModifiers = args.Modifiers;
        }
        else
        {
            _pendingSimpleClickImageId = null;
            ImageClicked?.Invoke(this, args);
        }

        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if(FinishRectangleSelection(e.GetPosition(this))){e.Handled=true;return;}
        _dragStartingPoint = null;
        _dragStartingImageId = null;
        if(_captionPress is { } press)
        {
            _captionPress=null;
            var point=e.GetPosition(this);
            if(!PassedDragThreshold(press.Press,point)&&TryFilenameCaption(point,out var index,out var bounds)&&_index[index].ImageId==press.Id)
            {
                if(press.Rename)
                {
                    _captionClick=null;
                    ImageRenameRequested?.Invoke(press.Id,_index[index].FileName??"",bounds);
                }
                else _captionClick=(press.Id,press.Time);
            }
            else _captionClick=null;
            e.Handled=true;
        }
        if (_pendingSimpleClickImageId is long clicked)
        {
            _pendingSimpleClickImageId = null;
            ImageClicked?.Invoke(this,
                new BrowseImageClickedEventArgs(clicked, _pendingSimpleClickModifiers));
            e.Handled = true;
        }
        base.OnMouseLeftButtonUp(e);
    }

    // A native Windows minimum (often just four DIP) is too small for a
    // gallery multi-select. Require an intentional 20-DIP displacement,
    // respecting larger system accessibility thresholds.
    private const double MinimumGalleryDragDistance=20;
    private static bool PassedDragThreshold(Point start, Point current)
        => Math.Abs(current.X - start.X) >= Math.Max(MinimumGalleryDragDistance,SystemParameters.MinimumHorizontalDragDistance) ||
           Math.Abs(current.Y - start.Y) >= Math.Max(MinimumGalleryDragDistance,SystemParameters.MinimumVerticalDragDistance);

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if(_rectangleOrigin is not null)
        {
            if(e.LeftButton==MouseButtonState.Pressed)UpdateRectangleSelection(e.GetPosition(this));
            else CancelRectangleSelection();
            e.Handled=true;return;
        }
        EnsureLayout();
        var hovered = ShowFileLabels
            ? HitTestImageIndex(e.GetPosition(this), includeCaption: true)
            : null;
        if (_hoveredImageIndex != hovered)
        {
            _hoveredImageIndex = hovered;
            base.InvalidateVisual();
        }
        var now = e.GetPosition(this);
        var restoreIndex = _showStatusIcons ? HitTestImageIndex(now) : null;
        ToolTip = restoreIndex is int badgeIndex &&
                  badgeIndex >= 0 && badgeIndex < _index.Count &&
                  _index[badgeIndex].HasRestore &&
                  IsRestoreGlyphHit(now, badgeIndex)
            ? UiLanguage.T("Wiederherstellbar") :
            DuplicateMode&&hovered is int duplicateIndex
                ? $"{_index[duplicateIndex].DuplicateDetail}\n{_index[duplicateIndex].FileSize:N0} Bytes" : null;
        // Scrolling can move content beneath a stationary pointer.
        // Measure the gesture in window coordinates, not content coordinates.
        var gesturePosition=e.GetPosition(null);
        if(e.LeftButton!=MouseButtonState.Pressed)
        {_dragStartingPoint=null;_dragStartingImageId=null;_pendingSimpleClickImageId=null;}
        if(e.RightButton!=MouseButtonState.Pressed)
        {_rightDragStartingPoint=null;_rightDragStartingImageId=null;}
        if (e.RightButton == MouseButtonState.Pressed &&
            _rightDragStartingPoint is Point rightOrigin &&
            _rightDragStartingImageId is long rightImage &&
            PassedDragThreshold(rightOrigin, gesturePosition))
        {
            // A right-drag is a native drag just like a left-drag. The
            // thumbnail context menu must NOT open on button-down, or WPF
            // will consume the drag before it can cross the gallery.
            _rightDragStartingPoint = null;
            _rightDragStartingImageId = null;
            if(FileDragAllowed?.Invoke()!=false)ImagesDragRequested?.Invoke(this,
                new BrowseImageClickedEventArgs(rightImage, Keyboard.Modifiers,
                    MouseButton.Right));
            return;
        }
        if (e.LeftButton != MouseButtonState.Pressed ||
            _dragStartingPoint is not Point origin ||
            _dragStartingImageId is not long imageId ||
            !PassedDragThreshold(origin, gesturePosition))
            return;
        _dragStartingPoint = null;
        _dragStartingImageId = null;
        _pendingSimpleClickImageId = null;
        if(FileDragAllowed?.Invoke()!=false)ImagesDragRequested?.Invoke(this,
            new BrowseImageClickedEventArgs(imageId, Keyboard.Modifiers,
                MouseButton.Left));
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if(_rectangleOrigin is null)ResetFileGesture();
        ToolTip = null;
        if (_hoveredImageIndex is not null)
        {
            _hoveredImageIndex = null;
            base.InvalidateVisual();
        }
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);
        EnsureLayout();
        _rightDragStartingPoint = null;
        _rightDragStartingImageId = null;
        _rightDragStartingSectionId = null;
        if(CaptureTransferMode){e.Handled=true;return;}
        var imageIndex = HitTestImageIndex(e.GetPosition(this));
        if (imageIndex is not int index || index < 0 || index >= _index.Count)
            return;

        var id = _index[index].ImageId;
        var section = _index[index].GallerySectionId;
        GallerySectionActivated?.Invoke(section);
        // Windows Explorer keeps the current multi-selection when the
        // mouse goes down on one of its selected items. An unselected item
        // becomes the selection BEFORE it is offered for right-dragging.
        if (!_selectedImageIds.Contains(id))
            ImageClicked?.Invoke(this,
                new BrowseImageClickedEventArgs(id, ModifierKeys.None,sectionId:section));
        _rightDragStartingPoint = e.GetPosition(null);
        _rightDragStartingImageId = id;
        _rightDragStartingSectionId = section;
        e.Handled = true;
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonUp(e);
        var imageId = _rightDragStartingImageId;
        var section = _rightDragStartingSectionId;
        var initial = _rightDragStartingPoint;
        _rightDragStartingImageId = null;
        _rightDragStartingSectionId = null;
        _rightDragStartingPoint = null;
        if (imageId is not long id || initial is not Point origin)
            return; // A completed drag must never open a thumbnail menu.

        if (!PassedDragThreshold(origin, e.GetPosition(null)))
            ImageContextRequested?.Invoke(this,
                new BrowseImageClickedEventArgs(id, Keyboard.Modifiers,sectionId:section));
        e.Handled = true;
    }

    private void DrawSectionHeader(
        DrawingContext drawingContext,
        SectionLayout section,
        double pixelsPerDip)
    {
        var y = section.Top + HeaderTopMargin;
        var physicalFavorite=section.Folder.Id>0&&!string.IsNullOrEmpty(section.Folder.LocalPath)&&
            Window.GetWindow(this) is MainWindow window&&window.IsPhysicalFavoritePath(section.Folder.LocalPath);
        var favorite = physicalFavorite || section.ImageCount>0&&IsFavoriteReference(_index[section.StartImageIndex]);
        var name = new FormattedText(
            (favorite?"★ ":"")+section.Folder.DisplayName,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            PcasaTypography.SemiBold,
            15,
            favorite?FavoriteTextBrush:section.Folder.Id<0||_virtualFavoriteSectionName is not null?VirtualTextBrush:
                _convertedFolderIds.Contains(section.Folder.Id)?ConvertedTextBrush:_headerBrush,
            pixelsPerDip);
        if(favorite)name.SetForegroundBrush(Brushes.Gold,0,1);
        drawingContext.DrawText(name, new Point(HorizontalMargin, y));

        var count = new FormattedText(
            UiLanguage.Format("{0:N0} Bilder",_filteredCounts?section.ImageCount:section.Folder.ImageCount),
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            PcasaTypography.Regular,
            11,
            _mutedBrush,
            pixelsPerDip);
        drawingContext.DrawText(
            count,
            new Point(HorizontalMargin + name.Width + 10, y + 3));
    }

    private void DrawSectionImages(
        DrawingContext drawingContext,
        SectionLayout section,
        double viewportTop,
        double viewportBottom)
    {
        if (section.ImageCount <= 0)
        {
            var message = new FormattedText(
                UiLanguage.T("Keine Bilder mit diesen Eigenschaften gefunden"),
                CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                PcasaTypography.Regular,
                12, _mutedBrush,
                VisualTreeHelper.GetDpi(this).PixelsPerDip);
            drawingContext.DrawText(message,
                new Point(HorizontalMargin, section.ImagesTop + 9));
            return;
        }

        var firstRow = RowAt(section, viewportTop - section.ImagesTop);
        var lastRow = RowAt(section, viewportBottom - section.ImagesTop);

        var pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        for (var row = firstRow; row <= lastRow; row++)
        {
            var firstIndex = section.StartImageIndex + row * section.ColumnCount;
            var count = Math.Min(section.ColumnCount, section.ImageCount - row * section.ColumnCount);
            if (count <= 0) continue;
            _renderedRows.Add(firstIndex);
            if (_rowDrawings.TryGetValue(firstIndex, out var cached) &&
                RowPixelsUnchanged(firstIndex, cached))
            {
                drawingContext.DrawDrawing(cached.Drawing);
                continue;
            }
            var pixels = new System.Windows.Media.Imaging.BitmapSource?[count];
            for (int i = 0; i < count; i++)
                pixels[i]=GalleryPixels(firstIndex+i);
            var drawing = new DrawingGroup();
            using (var rowContext = drawing.Open())
                DrawImageRow(rowContext, section, row, pixels, pixelsPerDip);
            _rowDrawings[firstIndex] = new RowDrawing(drawing, pixels);
            drawingContext.DrawDrawing(drawing);
        }
    }

    private void DrawImageRow(DrawingContext drawingContext, SectionLayout section, int row,
        System.Windows.Media.Imaging.BitmapSource?[] pixels, double pixelsPerDip)
    {
            for (var column = 0; column < pixels.Length; column++)
            {
                var relativeIndex = (row * section.ColumnCount) + column;
                if (relativeIndex >= section.ImageCount)
                {
                    break;
                }

                var imageIndex = section.StartImageIndex + relativeIndex;
                var entry = _index[imageIndex];
                // Thumbnails keep their selected size; surplus horizontal room
                // is shared by all slots, including balanced outer gutters.
                // This prevents the gallery collecting a large blank strip
                // at the right edge at certain zoom settings.
                var cellX = ImageColumnLeft(section, column);
                var cellY = section.ImagesTop + section.RowOffsets[row];
                var box = new Rect(cellX, cellY, _thumbnailWidth, section.RowImageHeights[row]);
                // The row determines the maximum thumbnail height, but each
                // individual caption follows its OWN photo lower edge.
                // Metadata supplies stable geometry before thumbnails load.
                var imageRect = FitInto(box, entry.PixelWidth, entry.PixelHeight);
                if (pixels[column] is { } bitmap)
                {
                    if (_previewRotations.TryGetValue(entry.ImageId, out var turns) && turns != 0)
                    {
                        var rotated = new System.Windows.Media.Imaging.TransformedBitmap(
                            bitmap, new RotateTransform(turns * 90));
                        rotated.Freeze();
                        bitmap = rotated;
                    }
                    imageRect = FitInto(box, bitmap.PixelWidth, bitmap.PixelHeight);

                    if (_showShadows&&!(PngTransparency.IsPng(entry.FileName)&&PngTransparency.HasTransparency(bitmap)))
                    {
                        DrawEdgeShadow(drawingContext, imageRect);
                    }

                    DrawPreview(drawingContext,bitmap,imageRect,entry.FileName);
                    DrawFaceReviewBounds(drawingContext,entry.ImageId,imageRect);
                    if (VideoFormats.IsVideo(entry.FileName))
                    {
                        // Always recognizable by shape, independent of color settings.
                        var buttonRect = new Rect(imageRect.X + 7, imageRect.Y + 7, 25, 23);
                        drawingContext.DrawRoundedRectangle(
                            new SolidColorBrush(Color.FromArgb(220, 0, 0, 0)), null,
                            buttonRect, 4, 4);
                        var triangle = new StreamGeometry();
                        using (var context = triangle.Open())
                        {
                            context.BeginFigure(new Point(buttonRect.X + 9, buttonRect.Y + 5),
                                true, true);
                            context.LineTo(new Point(buttonRect.X + 9, buttonRect.Y + 18), true, false);
                            context.LineTo(new Point(buttonRect.X + 19, buttonRect.Y + 11.5), true, false);
                        }
                        triangle.Freeze();
                        drawingContext.DrawGeometry(Brushes.White, null, triangle);
                    }
                    if (_showStatusIcons)
                        ThumbnailStatusIconRenderer.Draw(drawingContext, imageRect,
                            entry.HasGps, entry.HasTags, entry.IsRaw, pixelsPerDip,
                            entry.HasRestore,
                            entry.FileName.EndsWith(".psd", StringComparison.OrdinalIgnoreCase),
                            _analyzedFaceImages.Contains(entry.ImageId),
                            _showDevelopedRaw && entry.IsRawDeveloped,
                            _showPanoramaSources && entry.IsPanoramaSource, entry.IsPanoramaResult);

                }
                if(_favoriteIds.Contains(entry.ImageId)&&imageRect.Width>=16&&imageRect.Height>=16)
                {
                    drawingContext.PushTransform(new TranslateTransform(imageRect.Left+2,imageRect.Bottom-14));
                    drawingContext.DrawGeometry(Brushes.Gold,FavoriteStarOutline,FavoriteStar);
                    drawingContext.Pop();
                }
                // Selection is a UI state, independent of bitmap readiness.
                if(_selectedImageIds.Contains(entry.ImageId))
                {
                    var selection=new Rect(imageRect.X+1,imageRect.Y+1,
                        Math.Max(0,imageRect.Width-2),Math.Max(0,imageRect.Height-2));
                    drawingContext.DrawRectangle(null,SelectionPen,selection);
                }
                if (ShowFileLabels && !string.IsNullOrEmpty(entry.FileName))
                {
                    var caption=GetFilenameCaption(DisplayFilename(entry),pixelsPerDip,FilenameBrush(entry));
                    drawingContext.DrawText(caption,
                        new Point(cellX + (_thumbnailWidth - caption.Width) / 2,
                                  CaptionTop(imageRect)));

                }
            }
    }

    private sealed record RowDrawing(DrawingGroup Drawing,
        System.Windows.Media.Imaging.BitmapSource?[] Pixels);
    private readonly Dictionary<int, RowDrawing> _rowDrawings = new();
    private readonly HashSet<int> _renderedRows = new();
    private (double Dpi, string Culture)? _rowDrawingStyle;

    private bool RowPixelsUnchanged(int first, RowDrawing row)
    {
        if (_pageCache is null) return false;
        for (int i = 0; i < row.Pixels.Length; i++)
        {
            var current=GalleryPixels(first+i);
            if (!ReferenceEquals(current, row.Pixels[i])) return false;
        }
        return true;
    }

    // Public invalidation is also used by the owner after explicit model edits.
    public new void InvalidateVisual() => InvalidateContent();

    private void InvalidateContent()
    {
        _rowDrawings.Clear();
        base.InvalidateVisual();
    }

    private readonly Dictionary<string,FormattedText> _filenameCaptions=new(StringComparer.Ordinal);
    private (double Width,double Height,double Dpi,bool Bold,int Font,Brush Brush,string Culture)? _captionStyle;
    private FormattedText GetFilenameCaption(string filename,double dpi,Brush color)
    {
        var style=(_thumbnailWidth,FileLabelHeight,dpi,_boldFileNames,_filenameFontSize,
            _mutedBrush,CultureInfo.CurrentUICulture.Name);
        if(_captionStyle!=style)
        {
            _filenameCaptions.Clear();_captionStyle=style;
        }
        var cacheKey=(ReferenceEquals(color,FavoriteTextBrush)?"f:":ReferenceEquals(color,VirtualTextBrush)?"v:":ReferenceEquals(color,ConvertedTextBrush)?"c:":"p:")+filename;
        if(_filenameCaptions.TryGetValue(cacheKey,out var existing))return existing;
        var text=new FormattedText(filename,CultureInfo.CurrentUICulture,FlowDirection.LeftToRight,
            _boldFileNames?BoldFilenameTypeface:RegularFilenameTypeface,_filenameFontSize,color,dpi)
        {MaxTextWidth=Math.Max(1,_thumbnailWidth),MaxTextHeight=_filenameFontSize+8,Trimming=TextTrimming.CharacterEllipsis};
        if(filename.StartsWith("★ ",StringComparison.Ordinal))text.SetForegroundBrush(Brushes.Gold,0,1);
        if(_filenameCaptions.Count>=2048)_filenameCaptions.Clear();
        _filenameCaptions[cacheKey]=text;return text;
    }

    private void DrawHoveredFilenameOverlay(DrawingContext drawingContext,
        double pixelsPerDip)
    {
        if (!ShowFileLabels || _hoveredImageIndex is not int index ||
            index < 0 || index >= _index.Count)
            return;
        var entry = _index[index];
        if (string.IsNullOrEmpty(entry.FileName)) return;
        var section = _sections.FirstOrDefault(item =>
            index >= item.StartImageIndex &&
            index < item.StartImageIndex + item.ImageCount);
        if (section is null) return;
        var full = new FormattedText(DisplayFilename(entry),
            CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            _boldFileNames ? BoldFilenameTypeface : RegularFilenameTypeface, _filenameFontSize, IsFavoriteReference(entry)?FavoriteTextBrush:IsVirtual(entry)?VirtualTextBrush:_convertedFolderIds.Contains(entry.PhotoFolderId)?ConvertedTextBrush:_headerBrush, pixelsPerDip);
        if(IsFavoriteReference(entry))full.SetForegroundBrush(Brushes.Gold,0,1);
        if (full.WidthIncludingTrailingWhitespace <= _thumbnailWidth)
            return; // The caption is already fully visible.

        var relativeIndex = index - section.StartImageIndex;
        var row = relativeIndex / section.ColumnCount;
        var column = relativeIndex % section.ColumnCount;
        var available = Math.Max(60, ActualWidth - 24);
        var width = Math.Min(available,
            Math.Max(_thumbnailWidth + 12,
                Math.Min(full.WidthIncludingTrailingWhitespace + 12, 552)));
        full.MaxTextWidth = Math.Max(1, width - 12);
        var left = Math.Clamp(
            ImageColumnLeft(section, column) + (_thumbnailWidth - width) / 2,
            8, Math.Max(8, ActualWidth - width - 8));
        var imageBox = new Rect(
            ImageColumnLeft(section, column),
            section.ImagesTop + section.RowOffsets[row],
            _thumbnailWidth, section.RowImageHeights[row]);
        var imageRect = FitInto(imageBox, entry.PixelWidth, entry.PixelHeight);
        if (_pageCache is not null && _pageCache.TryGet(index, out var cached) &&
            cached is not null)
            imageRect = FitInto(imageBox, cached.PixelWidth, cached.PixelHeight);
        var captionY = CaptionTop(imageRect) - 1;
        var height = full.Height + 8;
        var viewportStart = Math.Max(0, _viewportTop + 2);
        var top = Math.Clamp(captionY, viewportStart,
            Math.Max(viewportStart, _viewportTop + _viewportHeight - height - 2));
        var background = _lightTheme
            ? new SolidColorBrush(Color.FromArgb(248, 250, 250, 250))
            : new SolidColorBrush(Color.FromArgb(248, 40, 41, 42));
        drawingContext.DrawRoundedRectangle(background,
            new Pen(_mutedBrush, 0.6),
            new Rect(left, top, width, height), 3, 3);
        drawingContext.DrawText(full, new Point(left + 6, top + 4));
    }

    private static readonly Dictionary<byte,SolidColorBrush> ShadowBrushes=new byte[]{12,20,24,31,41,62,76,112,150}
        .Distinct().ToDictionary(alpha=>alpha,alpha=>{
            var brush=new SolidColorBrush(Color.FromArgb(alpha,0,0,0));brush.Freeze();return brush;});
    private static readonly double[] ShadowFactors={1.8,1.4,1.0};

    private void DrawEdgeShadow(DrawingContext drawingContext, Rect imageRect)
        => DrawThumbnailShadow(drawingContext, imageRect, _shadowStrength);

    internal static void DrawThumbnailShadow(DrawingContext drawingContext, Rect imageRect, string strength,double radius=0)
    {
        if (strength == "Aus") return;
        // Same upper-left light direction for every strength. Each step
        // increases offset and falloff without changing the thumbnail size.
        var (depth, outerAlpha, coreAlpha) = strength switch
        {
            "Normal" => (5.0, (byte)41, (byte)112),
            "Stark" => (8.0, (byte)62, (byte)150),
            _ => (3.0, (byte)24, (byte)76)
        };
        foreach (var factor in ShadowFactors)
        {
            var offset = depth * factor;
            var rect = new Rect(imageRect.X + offset, imageRect.Y + offset,
                imageRect.Width, imageRect.Height);
            var alpha = factor > 1.4 ? (byte)(outerAlpha / 2)
                : factor > 1 ? outerAlpha : coreAlpha;
            if(radius>0)drawingContext.DrawRoundedRectangle(ShadowBrushes[alpha],null,rect,radius,radius);
            else drawingContext.DrawRectangle(ShadowBrushes[alpha],null,rect);
        }
    }

    private double ImageColumnLeft(SectionLayout section, int column)
    {
        var available = Math.Max(1, _layoutWidth - 2 * HorizontalMargin);
        // The requested spacing is a MINIMUM between actual thumbnails.
        // Distribute only the surplus width evenly into N+1 gaps, including
        // both outside margins; never silently reduce the requested minimum.
        var extra = Math.Max(0,
            available - section.ColumnCount * _thumbnailWidth
            - (section.ColumnCount - 1) * _cellGap);
        var surplus = extra / (section.ColumnCount + 1);
        return HorizontalMargin + (column + 1) * surplus
            + column * (_thumbnailWidth + _cellGap);
    }

    private bool IsRestoreGlyphHit(Point point, int imageIndex)
    {
        if(DuplicateMode)return false;
        var section = FindSectionAt(point.Y);
        if (section is null || imageIndex < section.StartImageIndex ||
            imageIndex >= section.StartImageIndex + section.ImageCount)
            return false;
        var relative = imageIndex - section.StartImageIndex;
        var row = relative / section.ColumnCount;
        var column = relative % section.ColumnCount;
        var box = new Rect(ImageColumnLeft(section, column),
            section.ImagesTop + section.RowOffsets[row], _thumbnailWidth,
            section.RowImageHeights[row]);
        var entry = _index[imageIndex];
        var bounds = FitInto(box, entry.PixelWidth, entry.PixelHeight);
        if (_pageCache is not null &&
            _pageCache.TryGet(imageIndex, out var bitmap) && bitmap is not null)
            bounds = FitInto(box, bitmap.PixelWidth, bitmap.PixelHeight);
        // The recycling glyph occupies the rightmost 12x12 status slot.
        return new Rect(bounds.Right - 15, bounds.Bottom - 16, 16, 16)
            .Contains(point);
    }

    private Rect FilenameCaptionBounds(SectionLayout section,int index)
    {
        if(section.Cards is { } cards)
        {
            var card=cards.First(c=>index>=c.Start&&index<c.Start+c.Count);
            int local=index-card.Start;
            const double checkboxSpace=20;
            var textWidth=card.Versions is { } versions
                ?Math.Max(1,versions[local].Width-checkboxSpace):Math.Max(1,card.ListWidth-checkboxSpace);
            var position=card.Versions is { } cells
                ?new Point(cells[local].X+checkboxSpace,cells[local].Y+_thumbnailHeight+4)
                :new Point(card.ListLeft+checkboxSpace,card.Preview.Top+card.Offsets[local]);
            var caption=DuplicateName(index,textWidth,VisualTreeHelper.GetDpi(this).PixelsPerDip);
            return new Rect(position,new Size(textWidth,Math.Max(1,caption.Height)));
        }
        var relative=index-section.StartImageIndex;
        int row=relative/section.ColumnCount,column=relative%section.ColumnCount;
        var x=ImageColumnLeft(section,column);
        var entry=_index[index];
        var box=new Rect(x,section.ImagesTop+section.RowOffsets[row],_thumbnailWidth,section.RowImageHeights[row]);
        var image=FitInto(box,entry.PixelWidth,entry.PixelHeight);
        if(_pageCache is not null&&_pageCache.TryGet(index,out var cached)&&cached is not null)
            image=FitInto(box,cached.PixelWidth,cached.PixelHeight);
        var label=GetFilenameCaption(DisplayFilename(entry),VisualTreeHelper.GetDpi(this).PixelsPerDip,FilenameBrush(entry));
        var y=ShowFileLabels?CaptionTop(image):Math.Max(image.Top,image.Bottom-label.Height);
        return new Rect(x+(_thumbnailWidth-label.Width)/2,y,Math.Max(1,label.Width),Math.Max(1,label.Height));
    }

    // Keyboard and context-menu rename use the same rendered caption geometry
    // as the slow click, including when labels are hidden or in a duplicate card.
    internal bool TryGetFilenameRenameBounds(long imageId,out string filename,out Rect bounds)
    {
        EnsureLayout();filename="";bounds=Rect.Empty;
        if(CaptureTransferMode)return false;
        for(int i=0;i<_index.Count;i++)
        {
            if(_index[i].ImageId!=imageId)continue;
            var section=_sections.FirstOrDefault(item=>i>=item.StartImageIndex&&i<item.StartImageIndex+item.ImageCount);
            if(section is null||string.IsNullOrWhiteSpace(_index[i].FileName))return false;
            filename=_index[i].FileName!;
            bounds=FilenameCaptionBounds(section,i);
            return true;
        }
        return false;
    }

    private bool TryFilenameCaption(Point point,out int index,out Rect bounds)
    {
        index=-1;bounds=Rect.Empty;
        var section=FindSectionAt(point.Y);
        if(section is null||point.Y<section.ImagesTop)return false;
        int row=RowAt(section,point.Y-section.ImagesTop);
        if(row<0||row>=section.RowCount)return false;
        for(int column=0;column<section.ColumnCount;column++)
        {
            var x=ImageColumnLeft(section,column);
            if(point.X<x||point.X>x+_thumbnailWidth)continue;
            int local=row*section.ColumnCount+column;
            if(local>=section.ImageCount)return false;
            index=section.StartImageIndex+local;
            if(string.IsNullOrEmpty(_index[index].FileName))return false;
            bounds=FilenameCaptionBounds(section,index);
            return bounds.Contains(point);
        }
        return false;
    }

    private int? HitTestImageIndex(Point point, bool includeCaption = false)
    {
        if(DuplicateMode)return TryDuplicateHit(point,out var index,out _)?index:null;
        var section = FindSectionAt(point.Y);
        if (section is null || point.Y < section.ImagesTop || point.Y >= section.Bottom)
        {
            return null;
        }

        var relativeY = point.Y - section.ImagesTop;
        var row = RowAt(section, relativeY);
        if (row < 0 || row >= section.RowCount)
        {
            return null;
        }

        // Use exactly the same spacing geometry as drawing.
        var column = -1;
        double xInsideCell = -1;
        for (var i = 0; i < section.ColumnCount; i++)
        {
            var relative = point.X - ImageColumnLeft(section, i);
            if (relative >= 0 && relative <= _thumbnailWidth)
            {
                column = i;
                xInsideCell = relative;
                break;
            }
        }
        if (column < 0) return null;
        var yInsideRow = relativeY - section.RowOffsets[row];
        if (xInsideCell < 0 || xInsideCell > _thumbnailWidth ||
            yInsideRow < 0 || yInsideRow > section.RowImageHeights[row] +
                (includeCaption && ShowFileLabels ? FileLabelHeight : 0))
        {
            return null;
        }

        var relativeIndex = (row * section.ColumnCount) + column;
        if (relativeIndex < 0 || relativeIndex >= section.ImageCount)
        {
            return null;
        }

        return section.StartImageIndex + relativeIndex;
    }

    private void RequestViewportPages()
    {
        if (_viewportPageRequestsDeferred || _pageCache is null)
            return;
        var ranges = GetRenderIndexRanges(_viewportTop, _viewportHeight);
        if (ranges.Count > 0)
            _pageCache.UpdateViewportRanges(ranges, _scrollDirection);
    }

    private List<(int First,int Last)> GetRenderIndexRanges(double top,double height)
    {
        if(!DuplicateMode)return GetIndexRangesForViewport(top,height);
        EnsureLayout();
        // Page cache needs only the representative of each visible card,
        // not every identical file in the list.
        return SectionsIntersecting(top,top+Math.Max(1,height))
            .SelectMany(section=>section.Cards??Array.Empty<DuplicateCard>())
            .Where(card=>card.Bounds.Bottom>=top)
            .SelectMany(card=>card.Versions is null
                ?new[]{(card.Start,card.Start)}
                :card.Versions.Select((cell,i)=>(cell,i)).Where(x=>x.cell.Bottom>=top&&x.cell.Top<=top+Math.Max(1,height))
                    .Select(x=>(card.Start+x.i,card.Start+x.i))).ToList();
    }

    private (int First, int Last)? GetIndexRangeForViewport(
        double viewportTop, double viewportHeight)
    {
        var ranges = GetIndexRangesForViewport(viewportTop, viewportHeight);
        return ranges.Count == 0 ? null : (ranges[0].First, ranges[^1].Last);
    }

    private List<(int First, int Last)> GetIndexRangesForViewport(
        double viewportTop, double viewportHeight)
    {
        EnsureLayout();
        var ranges = new List<(int First, int Last)>();
        if (_sections.Count == 0 || _index.Count == 0)
            return ranges;

        var top = Math.Max(0, viewportTop);
        var bottom = top + Math.Max(1, viewportHeight);

        foreach (var section in SectionsIntersecting(top, bottom))
        {
            if (section.ImageCount <= 0) continue;

            var firstRow = Math.Clamp(
                RowAt(section, top - section.ImagesTop),
                0, section.RowCount - 1);
            var lastRow = Math.Clamp(
                RowAt(section, bottom - section.ImagesTop),
                firstRow, section.RowCount - 1);
            var first = section.StartImageIndex + firstRow * section.ColumnCount;
            var last = Math.Min(
                section.StartImageIndex + section.ImageCount - 1,
                section.StartImageIndex + ((lastRow + 1) * section.ColumnCount) - 1);
            ranges.Add((first, last));
        }

        if (ranges.Count == 0)
        {
            var nearest = FindSectionAt(top) ?? _sections[0];
            if (nearest.ImageCount > 0)
                ranges.Add((nearest.StartImageIndex,
                    Math.Min(nearest.StartImageIndex + nearest.ImageCount - 1,
                        nearest.StartImageIndex + nearest.ColumnCount - 1)));
        }
        return ranges;
    }

    // All section bottoms are monotonically increasing. Jump straight to
    // the first intersecting section, then visit only the visible interval.
    // Preserve inclusive boundaries used by rendering and page warming.
    private IEnumerable<SectionLayout> SectionsIntersecting(double top, double bottom)
    {
        var low = 0;
        var high = _sections.Count;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (_sections[middle].Bottom < top) low = middle + 1;
            else high = middle;
        }
        for (var i = low; i < _sections.Count && _sections[i].Top <= bottom; i++)
            yield return _sections[i];
    }

    private static int RowAt(SectionLayout section, double offset)
    {
        if (section.RowCount <= 1) return 0;
        var index = Array.BinarySearch(section.RowOffsets, offset);
        return Math.Clamp(index >= 0 ? index : ~index - 1, 0, section.RowCount - 1);
    }

    private SectionLayout? FindSectionAt(double y)
    {
        if (_sections.Count == 0)
        {
            return null;
        }

        var low = 0;
        var high = _sections.Count - 1;
        while (low <= high)
        {
            var middle = low + ((high - low) / 2);
            var section = _sections[middle];
            if (y < section.Top)
            {
                high = middle - 1;
            }
            else if (y >= section.Bottom)
            {
                low = middle + 1;
            }
            else
            {
                return section;
            }
        }

        if (high >= 0 && high < _sections.Count)
        {
            return _sections[high];
        }

        return _sections[0];
    }

    private void EnsureLayout()
    {
        var width = Math.Max(1, ActualWidth);
        if (_layoutWidth <= 0 || Math.Abs(_layoutWidth - width) >= 0.5)
        {
            BuildLayout(width);
        }
    }

    private void BuildLayout(double width)
    {
        _rowDrawings.Clear();
        var layoutWatch=System.Diagnostics.Stopwatch.StartNew();
        _layoutWidth = Math.Max(1, width);
        _thumbnailHeight = Math.Max(72, _thumbnailWidth * 0.72);
        _sections.Clear();
        _duplicateRenderedPixels.Clear();
        if(DuplicateMode){BuildDuplicateLayout();return;}

        var folderById = _folders.ToDictionary(folder => folder.Id);
        var hasEmptyNavigation = _emptyNavigationFolderId is long emptyId &&
            folderById.ContainsKey(emptyId) &&
            !_hiddenFolderIds.Contains(emptyId) &&
            !_index.Any(image => image.GallerySectionId == emptyId);
        if (_index.Count == 0 && !hasEmptyNavigation)
        {
            _totalHeight = 1;
            return;
        }
        var availableWidth = Math.Max(1, _layoutWidth - (HorizontalMargin * 2));
        // Choose the number of columns using the desired minimum gap.
        // Distribute leftover width evenly instead of leaving it all
        // unused on the right. Actual image dimensions remain unchanged.
        var minimumCellWidth = _thumbnailWidth + _cellGap;
        var fittingColumns = Math.Max(1,
            (int)((availableWidth + _cellGap) / minimumCellWidth));
        var columnCount = fittingColumns;
        var cellWidth = Math.Max(_thumbnailWidth, availableWidth / columnCount);
        var y = 0d;
        var indexPosition = 0;
        var insertBefore = Math.Clamp(_emptyNavigationBeforeIndex, 0, _index.Count);

        while (indexPosition < _index.Count || hasEmptyNavigation)
        {
            if (hasEmptyNavigation &&
                (indexPosition >= insertBefore || indexPosition == _index.Count))
            {
                var emptyFolder = folderById[_emptyNavigationFolderId!.Value];
                var emptyTop = y;
                var emptyImagesTop = emptyTop + HeaderHeight;
                // Reserve enough height for the selected folder header to
                // reach the top even if it is the LAST gallery section.
                var emptyBottom = emptyTop + Math.Max(HeaderHeight + 70,
                    Math.Max(1, _viewportHeight) + HeaderHeight + 8);
                _sections.Add(new SectionLayout(
                    emptyFolder, indexPosition, 0, columnCount, 1, cellWidth,
                    emptyTop, emptyImagesTop, emptyBottom,
                    new[] { 0d, 0d }, new[] { 0d }));
                y = emptyBottom;
                hasEmptyNavigation = false;
                continue;
            }
            if (indexPosition >= _index.Count) break;
            var folderId = _index[indexPosition].GallerySectionId;
            var start = indexPosition;
            while (indexPosition < _index.Count &&
                (EffectiveSingleSectionName is not null || _index[indexPosition].GallerySectionId == folderId))
            {
                indexPosition++;
            }

            var imageCount = indexPosition - start;
            if (EffectiveSingleSectionName is null&&_hiddenFolderIds.Contains(folderId)) continue;
            if (!folderById.TryGetValue(folderId, out var folder))
            {
                folder = new PhotoFolderSummary(
                    folderId,
                    0,
                    string.Empty,
                    string.Empty,
                    _index[start].VirtualSectionTitle??$"Ordner {folderId}",
                    imageCount);
            }

            if(EffectiveSingleSectionName is string sectionName)
                folder=new PhotoFolderSummary(folderId,0,string.Empty,string.Empty,sectionName,imageCount);
            var rows = Math.Max(1, (imageCount + columnCount - 1) / columnCount);
            // A fixed-height box leaves large blank bands below wide photos.
            // Rows use the tallest *rendered* image; for uniform landscapes,
            // vertical and horizontal minimum gaps are consequently equal.
            var rowOffsets = new double[rows + 1];
            var rowImageHeights = new double[rows];
            for (var row = 0; row < rows; row++)
            {
                var visibleHeight = 1d;
                var last = Math.Min(indexPosition, start + (row + 1) * columnCount);
                for (var image = start + row * columnCount; image < last; image++)
                {
                    var entry = _index[image];
                    var ratio = entry.PixelWidth > 0 && entry.PixelHeight > 0
                        ? (double)entry.PixelHeight / entry.PixelWidth : 0.72;
                    visibleHeight = Math.Max(visibleHeight,
                        Math.Min(_thumbnailHeight, _thumbnailWidth * ratio));
                }
                rowImageHeights[row] = visibleHeight;
                rowOffsets[row + 1] = rowOffsets[row] + visibleHeight +
                    (ShowFileLabels ? FileLabelHeight : 0) + _rowGap;
            }
            var top = y;
            var imagesTop = top + HeaderHeight;
            var bottom = imagesTop + rowOffsets[^1] + HeaderTopMargin;

            _sections.Add(new SectionLayout(
                folder, start, imageCount, columnCount, rows, cellWidth,
                top, imagesTop, bottom, rowOffsets, rowImageHeights));

            y = bottom;
        }

        _totalHeight = Math.Max(1, y);
        if(layoutWatch.ElapsedMilliseconds>=32)
            PCasaDiagnostics.WriteMessage("Gallery.SlowLayout",
                $"UiMs={layoutWatch.ElapsedMilliseconds}; Index={_index.Count}; Folders={_sections.Count}");
    }


    // One virtualized layout section per horizontal row of duplicate cards.
    // The existing image index/selection remains authoritative for every copy.
    private sealed record DuplicateCard(int Start,int Count,Rect Bounds,Rect Preview,double ListLeft,double ListWidth,double[] Offsets, Rect DeleteAll, Rect[]? Versions=null);

    private FormattedText DuplicateText(string text,double width,double dpi,Brush brush,Typeface type)
        =>new(text,CultureInfo.CurrentUICulture,FlowDirection.LeftToRight,type,_filenameFontSize,brush,dpi)
        {MaxTextWidth=Math.Max(1,width),Trimming=TextTrimming.None};

    private FormattedText DuplicateName(int index,double width,double dpi)
    {
        var entry=_index[index];
        if(CaptureTransferMode)return DuplicateText(entry.CaptureTransferCaption!,width,dpi,_headerBrush,PcasaTypography.SemiBold);
        return DuplicateText($"{entry.FileName} · {entry.FileSize/1048576d:N2} MB",width,dpi,_headerBrush,PcasaTypography.SemiBold);
    }
    private FormattedText DuplicatePath(int index,double width,double dpi)
        =>DuplicateText(System.IO.Path.GetDirectoryName(_index[index].DuplicateDetail??"")??"",
            width,dpi,_mutedBrush,RegularFilenameTypeface);

    private void BuildDuplicateLayout()
    {
        const double padding=10,gap=12,checkboxSpace=20,header=30;
        var available=Math.Max(1,_layoutWidth-2*HorizontalMargin);
        var minimum=CaptureTransferMode?Math.Max(360,2*_thumbnailWidth+2*padding+gap):Math.Max(420,_thumbnailWidth+285);
        var columns=Math.Max(1,(int)((available+gap)/(minimum+gap)));
        var width=(available-gap*(columns-1))/columns;
        var dpi=VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var start=0;double y=HeaderTopMargin;
        while(start<_index.Count)
        {
            var rowStart=start;
            var cards=new List<DuplicateCard>();
            double rowHeight=0;
            for(int col=0;col<columns&&start<_index.Count;col++)
            {
                var end=start+1;
                while(end<_index.Count&&_index[end].DuplicateGroupId==_index[start].DuplicateGroupId)end++;
                var count=end-start;
                bool separate=_index[start].DuplicateShowVersions;
                if(separate&&!CaptureTransferMode&&col>0)break;
                var cardWidth=separate&&!CaptureTransferMode?available:width;
                var left=HorizontalMargin+col*(width+gap);
                var action=new Rect(left+padding,y+padding,Math.Max(1,cardWidth-2*padding),header-5);
                var contentTop=y+padding+header;
                var previewWidth=Math.Max(1,Math.Min(_thumbnailWidth,cardWidth*.36));
                var listLeft=left+padding+previewWidth+gap;
                var listWidth=Math.Max(1,left+cardWidth-padding-listLeft);
                var textWidth=Math.Max(1,listWidth-checkboxSpace);
                var offsets=new double[count+1];
                var preview=new Rect(left+padding,contentTop,previewWidth,_thumbnailHeight);
                Rect[]? versions=null;
                double contentHeight;
                if(separate)
                {
                    versions=new Rect[count];
                    var inside=Math.Max(1,cardWidth-2*padding);
                    var cellColumns=CaptureTransferMode?2:Math.Max(1,(int)((inside+gap)/(Math.Max(180,_thumbnailWidth)+gap)));
                    var cellWidth=Math.Max(1,(inside-gap*(cellColumns-1))/cellColumns);
                    double cellY=contentTop;
                    for(int i=0;i<count;)
                    {
                        var last=Math.Min(count,i+cellColumns);
                        double h=0;
                        for(var j=i;j<last;j++)
                            h=Math.Max(h,_thumbnailHeight+DuplicateName(start+j,Math.Max(1,cellWidth-checkboxSpace),dpi).Height+
                                DuplicatePath(start+j,Math.Max(1,cellWidth-checkboxSpace),dpi).Height+12);
                        for(var j=i;j<last;j++)
                            versions[j]=new Rect(left+padding+(j-i)*(cellWidth+gap),cellY,cellWidth,h);
                        i=last;cellY+=h+gap;
                    }
                    contentHeight=cellY-contentTop-gap;
                }
                else
                {
                    for(int i=0;i<count;i++)
                    {
                        var name=DuplicateName(start+i,textWidth,dpi);
                        var path=DuplicatePath(start+i,textWidth,dpi);
                        offsets[i+1]=offsets[i]+Math.Max(17,name.Height+path.Height+3)+6;
                    }
                    contentHeight=Math.Max(_thumbnailHeight,offsets[^1]);
                }
                var height=2*padding+header+contentHeight;
                cards.Add(new DuplicateCard(start,count,new Rect(left,y,cardWidth,height),
                    preview,listLeft,listWidth,offsets,action,versions));
                rowHeight=Math.Max(rowHeight,height);start=end;
                if(separate&&!CaptureTransferMode)break;
            }
            var folderId=_index[rowStart].PhotoFolderId;
            var folder=new PhotoFolderSummary(folderId,0,"","",UiLanguage.T(CaptureTransferMode?"Aufnahmedatum übertragen":"Duplikate"),start-rowStart);
            var bottom=y+rowHeight+gap;
            _sections.Add(new SectionLayout(folder,rowStart,start-rowStart,start-rowStart,1,width,y,y,bottom,
                new[]{0d,rowHeight},new[]{rowHeight},cards));
            y=bottom;
        }
        _totalHeight=Math.Max(1,y);
    }

    private void DrawDuplicatePreview(DrawingContext dc,int index,Rect bounds)
    {
        var entry=_index[index];
        System.Windows.Media.Imaging.BitmapSource? bitmap=null;
        if(_pageCache is not null)_pageCache.TryGet(index,out bitmap);
        _duplicateRenderedPixels[index]=bitmap;
        if(bitmap is not null)DrawPreview(dc,bitmap,FitInto(bounds,bitmap.PixelWidth,bitmap.PixelHeight),entry.FileName);
        if(_selectedImageIds.Contains(entry.ImageId))dc.DrawRectangle(null,SelectionPen,FitInto(bounds,entry.PixelWidth,entry.PixelHeight));
    }

    private void DrawDuplicateVersionText(DrawingContext dc,int index,double x,double y,double width,double dpi)
    {
        const double checkboxSpace=20;
        if(CaptureTransferMode)
        {
            var caption=DuplicateName(index,width,dpi);dc.DrawText(caption,new Point(x,y));
            dc.DrawText(DuplicatePath(index,width,dpi),new Point(x,y+caption.Height+2));
            return;
        }
        bool selected=_duplicateKept.Contains(_index[index].ImageId);
        bool deleting=_duplicateDelete.Contains(_index[index].ImageId);
        var box=new Rect(x,y+2,14,14);
        dc.DrawRectangle(selected?Brushes.SeaGreen:deleting?Brushes.IndianRed:null,new Pen(_mutedBrush,1),box);
        if(deleting)
        {
            var cross=new Pen(Brushes.White,1.5);
            dc.DrawLine(cross,new Point(box.X+4,box.Y+4),new Point(box.X+10,box.Y+10));
            dc.DrawLine(cross,new Point(box.X+10,box.Y+4),new Point(box.X+4,box.Y+10));
        }
        if(selected)
        {
            var tick=new Pen(Brushes.White,1.8);
            dc.DrawLine(tick,new Point(box.X+3,box.Y+7),new Point(box.X+6,box.Y+10));
            dc.DrawLine(tick,new Point(box.X+6,box.Y+10),new Point(box.X+12,box.Y+3));
        }
        var name=DuplicateName(index,Math.Max(1,width-checkboxSpace),dpi);
        var path=DuplicatePath(index,Math.Max(1,width-checkboxSpace),dpi);
        dc.DrawText(name,new Point(x+checkboxSpace,y));
        dc.DrawText(path,new Point(x+checkboxSpace,y+name.Height+2));
    }

    private void DrawDuplicateCards(DrawingContext dc,SectionLayout section,double top,double bottom,double dpi)
    {
        if(section.Cards is null)return;
        var bg=new SolidColorBrush(_lightTheme?Color.FromRgb(218,218,218):Color.FromRgb(67,69,72));
        foreach(var card in section.Cards)
        {
            if(card.Bounds.Bottom<top||card.Bounds.Top>bottom)continue;
            if(_showShadows)DrawThumbnailShadow(dc,card.Bounds,_shadowStrength,9);
            dc.DrawRoundedRectangle(bg,null,card.Bounds,9,9);
            if(CaptureTransferMode)
            {
                var half=card.DeleteAll.Width/2;
                for(int i=0;i<2;i++)
                {
                    var action=new Rect(card.DeleteAll.X+i*half,card.DeleteAll.Y,half,card.DeleteAll.Height);
                    dc.DrawRoundedRectangle(i==1?Brushes.SeaGreen:null,new Pen(_mutedBrush,1),action,3,3);
                    dc.DrawText(DuplicateText(i==0?UiLanguage.T("Verwerfen"):UiLanguage.T("Übernehmen"),
                        Math.Max(1,half-12),dpi,i==1?Brushes.White:_headerBrush,RegularFilenameTypeface),
                        new Point(action.X+6,action.Y+4));
                }
            }
            else
            {
            bool all=Enumerable.Range(card.Start,card.Count).All(i=>_duplicateDelete.Contains(_index[i].ImageId));
            dc.DrawRoundedRectangle(all?Brushes.IndianRed:null,new Pen(_mutedBrush,1),card.DeleteAll,3,3);
            dc.DrawText(DuplicateText(UiLanguage.T(all?"Alle Versionen abwählen":"Alle Versionen löschen"),
                Math.Max(1,card.DeleteAll.Width-12),dpi,all?Brushes.White:_headerBrush,RegularFilenameTypeface),
                new Point(card.DeleteAll.X+6,card.DeleteAll.Y+4));
            }
            if(card.Versions is { } versions)
            {
                for(int i=0;i<versions.Length;i++)
                {
                    var cell=versions[i];
                    if(cell.Bottom<top||cell.Top>bottom)continue;
                    DrawDuplicatePreview(dc,card.Start+i,new Rect(cell.X,cell.Y,cell.Width,_thumbnailHeight));
                    DrawDuplicateVersionText(dc,card.Start+i,cell.X,cell.Y+_thumbnailHeight+4,cell.Width,dpi);
                }
                continue;
            }
            DrawDuplicatePreview(dc,card.Start,card.Preview);
            var listTop=card.Preview.Top;
            var found=Array.BinarySearch(card.Offsets,top-listTop);
            var first=Math.Max(0,found>=0?found:~found-1);
            for(int i=first;i<card.Count&&listTop+card.Offsets[i]<=bottom;i++)
                DrawDuplicateVersionText(dc,card.Start+i,card.ListLeft,listTop+card.Offsets[i],card.ListWidth,dpi);
        }
    }

    private bool TryDuplicateDeleteAllHit(Point point,out long groupId)
    {
        groupId=0;
        var section=FindSectionAt(point.Y);
        var card=section?.Cards?.FirstOrDefault(c=>c.DeleteAll.Contains(point));
        if(card is null)return false;
        groupId=_index[card.Start].DuplicateGroupId;return true;
    }

    private bool TryDuplicateHit(Point point,out int index,out bool checkbox)
    {
        index=-1;checkbox=false;
        var section=FindSectionAt(point.Y);
        if(section?.Cards is null)return false;
        foreach(var card in section.Cards)
        {
            if(!card.Bounds.Contains(point))continue;
            if(card.Versions is { } versions)
            {
                for(int i=0;i<versions.Length;i++)
                    if(versions[i].Contains(point))
                    {
                        index=card.Start+i;
                        checkbox=point.Y>=versions[i].Y+_thumbnailHeight&&point.X<=versions[i].X+18;
                        return true;
                    }
                return false;
            }
            if(card.Preview.Contains(point)){index=card.Start;return true;}
            if(point.X<card.ListLeft||point.X>card.ListLeft+card.ListWidth)return false;
            var offset=point.Y-card.Preview.Top;
            if(offset<0||offset>=card.Offsets[^1])return false;
            var found=Array.BinarySearch(card.Offsets,offset);
            int row=found>=0?found:~found-1;
            if(row<0||row>=card.Count)return false;
            index=card.Start+row;
            checkbox=point.X<=card.ListLeft+18;
            return true;
        }
        return false;
    }

    private void InvalidateLayout()
    {
        _sections.Clear();
        _layoutWidth = 0;
        InvalidateMeasure();
        InvalidateContent();
    }

    internal void RefreshDecodedRows()
    {
        if(DuplicateMode)
        {
            if(_pageCache is not null&&_duplicateRenderedPixels.Any(pair=>
                _pageCache.TryGet(pair.Key,out var current)&&!ReferenceEquals(current,pair.Value)))base.InvalidateVisual();
            return;
        }
        if (_rowDrawings.Any(row => !RowPixelsUnchanged(row.Key, row.Value)))
            base.InvalidateVisual();
    }

    private int _pageRenderPending;
    private void PageCache_PageReady(object? sender, EventArgs e)
    {
        if(Dispatcher.HasShutdownStarted||Interlocked.Exchange(ref _pageRenderPending,1)!=0)return;
        // A group of decoded pages needs one render notification, not one
        // normal-priority Dispatcher callback per completed page.
        _=Dispatcher.BeginInvoke(new Action(()=>{
            Interlocked.Exchange(ref _pageRenderPending,0);
            // Prefetch completion does not redraw a fully painted viewport.
            // Compare actual pixel identities, not merely the page number.
            RefreshDecodedRows();
        }),System.Windows.Threading.DispatcherPriority.Render);
    }

    // Shared by the caption and its full-name hover overlay.
    // Position is relative to the photographed image, never the tallest
    // different photo in that row.
    private static double CaptionTop(Rect imageRect) => imageRect.Bottom + 4;

    private static Rect FitInto(Rect box, int pixelWidth, int pixelHeight)
    {
        if (pixelWidth <= 0 || pixelHeight <= 0)
        {
            return box;
        }

        var scale = Math.Min(box.Width / pixelWidth, box.Height / pixelHeight);
        var width = Math.Max(1, pixelWidth * scale);
        var height = Math.Max(1, pixelHeight * scale);
        return new Rect(
            box.X + ((box.Width - width) / 2),
            box.Y + ((box.Height - height) / 2),
            width,
            height);
    }

    private sealed record SectionLayout(
        PhotoFolderSummary Folder,
        int StartImageIndex,
        int ImageCount,
        int ColumnCount,
        int RowCount,
        double CellWidth,
        double Top,
        double ImagesTop,
        double Bottom,
        double[] RowOffsets,
        double[] RowImageHeights, IReadOnlyList<DuplicateCard>? Cards=null);
}




