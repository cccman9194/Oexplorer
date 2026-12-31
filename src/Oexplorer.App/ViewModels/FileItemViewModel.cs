using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using Oexplorer.App.Services;
using Oexplorer.Core.Models;

namespace Oexplorer.App.ViewModels;

public sealed class FileItemViewModel : INotifyPropertyChanged
{
    private ImageSource? _icon;
    private ImageSource? _thumbnail;
    private bool _isCut;
    private bool _isRenaming;
    private string _editName = string.Empty;
    private bool _thumbRequested;
    private readonly IconAndThumbCache _iconCache;
    private readonly CancellationToken _viewCt;

    public FileItemViewModel(FileEntryRecord rec, IconAndThumbCache iconCache, bool showExtensions, CancellationToken viewCt = default)
    {
        _iconCache = iconCache;
        _viewCt = viewCt;
        Name = rec.Name;
        DisplayName = (!rec.IsDirectory && !showExtensions)
            ? Path.GetFileNameWithoutExtension(rec.Name)
            : rec.Name;
        if (string.IsNullOrEmpty(DisplayName)) DisplayName = rec.Name;

        FullPath = rec.FullPath;
        DirectoryPath = rec.DirectoryPath;
        Extension = rec.Extension;
        IsDirectory = rec.IsDirectory;
        Size = rec.Size;
        MTimeTicks = rec.MTimeTicks;
        IsHidden = rec.IsHidden;
        ContentSnippet = rec.ContentSnippet;
        Score = rec.Score;

        var (ic, typeName) = iconCache.GetSmallIconFast(rec.FullPath, rec.IsDirectory);
        _icon = ic;
        TypeName = string.IsNullOrWhiteSpace(typeName)
            ? (rec.IsDirectory ? "파일 폴더" : (string.IsNullOrEmpty(rec.Extension) ? "파일" : $"{rec.Extension.TrimStart('.').ToUpperInvariant()} 파일"))
            : typeName;

        SizeDisplay = rec.IsDirectory ? string.Empty : PreviewService.FormatSize(rec.Size);
        DateModifiedDisplay = rec.MTimeTicks > 0
            ? new DateTime(rec.MTimeTicks, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm")
            : string.Empty;
    }

    public string Name { get; private set; }
    public string DisplayName { get; private set; }
    public string FullPath { get; private set; }
    public string DirectoryPath { get; }
    public string Extension { get; private set; }
    public bool IsDirectory { get; }
    public long Size { get; }
    public long MTimeTicks { get; }
    public bool IsHidden { get; }
    public string TypeName { get; private set; }
    public string SizeDisplay { get; }
    public string DateModifiedDisplay { get; }
    public string? ContentSnippet { get; }
    public double Score { get; }

    public double ItemOpacity => IsCut || IsHidden ? 0.55 : 1.0;

    public bool IsRenaming
    {
        get => _isRenaming;
        set
        {
            if (_isRenaming != value)
            {
                _isRenaming = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsNotRenaming));
            }
        }
    }

    public bool IsNotRenaming => !_isRenaming;

    public string EditName
    {
        get => _editName;
        set
        {
            if (_editName != value)
            {
                _editName = value;
                OnPropertyChanged();
            }
        }
    }

    public void BeginRename(bool showExtensions)
    {
        EditName = (!IsDirectory && !showExtensions)
            ? DisplayName
            : Name;
        IsRenaming = true;
    }

    public void CancelRename()
    {
        IsRenaming = false;
        EditName = string.Empty;
    }

    public void ApplyRenamed(string newName, string newFullPath, bool showExtensions)
    {
        Name = newName;
        FullPath = newFullPath;
        Extension = IsDirectory ? string.Empty : Path.GetExtension(newName);
        DisplayName = (!IsDirectory && !showExtensions)
            ? Path.GetFileNameWithoutExtension(newName)
            : newName;
        if (string.IsNullOrEmpty(DisplayName)) DisplayName = newName;

        var (ic, typeName) = _iconCache.GetSmallIconFast(newFullPath, IsDirectory);
        if (ic is not null) Icon = ic;
        TypeName = string.IsNullOrWhiteSpace(typeName)
            ? (IsDirectory ? "파일 폴더" : (string.IsNullOrEmpty(Extension) ? "파일" : $"{Extension.TrimStart('.').ToUpperInvariant()} 파일"))
            : typeName;

        IsRenaming = false;
        EditName = string.Empty;
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(FullPath));
        OnPropertyChanged(nameof(Extension));
        OnPropertyChanged(nameof(TypeName));
    }

    public bool IsCut
    {
        get => _isCut;
        set
        {
            if (_isCut != value)
            {
                _isCut = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ItemOpacity));
            }
        }
    }

    public ImageSource? Icon
    {
        get => _icon;
        private set { _icon = value; OnPropertyChanged(); }
    }

    public ImageSource? Thumbnail
    {
        get
        {
            if (!_thumbRequested)
            {
                _thumbRequested = true;
                _thumbnail = _iconCache.GetLargeIconFast(FullPath, IsDirectory) ?? _icon;
                if (_iconCache.SupportsThumbnail(FullPath, IsDirectory))
                {
                    _ = LoadThumbnailAsync();
                }
            }
            return _thumbnail;
        }
        private set { _thumbnail = value; OnPropertyChanged(); }
    }

    private async Task LoadThumbnailAsync()
    {
        if (_viewCt.IsCancellationRequested) return;
        var bmp = await _iconCache.GetThumbnailAsync(FullPath, 160, _viewCt);
        if (bmp is not null && !_viewCt.IsCancellationRequested)
        {
            var app = System.Windows.Application.Current;
            if (app is not null)
            {
                _ = app.Dispatcher.BeginInvoke(() =>
                {
                    if (!_viewCt.IsCancellationRequested)
                        Thumbnail = bmp;
                });
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? prop = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
}
