using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media.Imaging;
using PCasa.App.Services;

namespace PCasa.App.Models;

internal sealed class FolderTreeNode
{
    public FolderTreeNode(string displayName, string fullPath)
    {
        DisplayName = displayName;
        FullPath = fullPath;
    }

    public string DisplayName { get; }
    public string FullPath { get; }
    public string? CanonicalPath { get; set; }
    public long? PhotoFolderId { get; set; }
    public int DirectImageCount { get; set; }
    public int TotalImageCount { get; set; }
    public List<FolderTreeNode> Children { get; } = new();
}

internal sealed class FolderTreeTag : INotifyPropertyChanged
{
    private BitmapSource? _thumbnailSource;
    private bool _thumbnailRequested;

    public FolderTreeTag(string fullPath, long? photoFolderId)
    {
        FullPath = fullPath;
        PhotoFolderId = photoFolderId;
    }

    public string FullPath { get; }
    public long? PhotoFolderId { get; }

    private int _facePolicyState=-1;
    public int FacePolicyState
    {
        get=>_facePolicyState;
        set {if(_facePolicyState==value)return;_facePolicyState=value;OnPropertyChanged();}
    }
    public System.Windows.Input.ICommand? FacePolicyCommand {get;set;}
    internal sealed class FaceCommand(Action action) : System.Windows.Input.ICommand
    {
        public event EventHandler? CanExecuteChanged {add{} remove{}}
        public bool CanExecute(object? parameter)=>true;
        public void Execute(object? parameter)=>action();
    }

    private bool _hasPendingTagWrites;
    public bool HasPendingTagWrites
    {
        get => _hasPendingTagWrites;
        set
        {
            if (_hasPendingTagWrites == value) return;
            _hasPendingTagWrites = value;
            OnPropertyChanged();
        }
    }

    private bool _hasPendingChildTagWrites;
    public bool HasPendingChildTagWrites
    {
        get => _hasPendingChildTagWrites;
        set
        {
            if (_hasPendingChildTagWrites == value) return;
            _hasPendingChildTagWrites = value;
            OnPropertyChanged();
        }
    }

    private string _statusCode = "None";
    private string _statusDescription = "";

    public string StatusCode
    {
        get => _statusCode;
        set
        {
            if (_statusCode == value) return;
            _statusCode = value;
            OnPropertyChanged();
        }
    }

    public string StatusDescription
    {
        get => _statusDescription;
        set
        {
            if (_statusDescription == value) return;
            _statusDescription = value;
            OnPropertyChanged();
        }
    }

    public BitmapSource? ThumbnailSource
    {
        get => _thumbnailSource;
        private set
        {
            if (ReferenceEquals(_thumbnailSource, value))
            {
                return;
            }

            _thumbnailSource = value;
            OnPropertyChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    // Construction of the logical folder tree must not start database reads.
    // Only a visible row's thumbnail presenter may request its preview.
    internal void RequestThumbnail()
    {
        if (_thumbnailRequested || PhotoFolderId is not long id) return;
        _thumbnailRequested = true;
        _ = LoadThumbnailAsync(id);
    }

    private async Task LoadThumbnailAsync(long photoFolderId)
    {
        var thumbnail = await FolderTreeThumbnailService.GetAsync(photoFolderId);
        ThumbnailSource = thumbnail;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
