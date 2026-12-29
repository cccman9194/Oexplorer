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

    public string Name { get; }
    public string DisplayName { get; }
    public string FullPath { get; }
    public string DirectoryPath { get; }
    public string Extension { get; }
    public bool IsDirectory { get; }
    public long Size { get; }
    public long MTimeTicks { get; }
    public bool IsHidden { get; }
    public string TypeName { get; }
    public string SizeDisplay { get; }
    public string DateModifiedDisplay { get; }
    public string? ContentSnippet { get; }
    public double Score { get; }

    public double ItemOpacity => IsCut || IsHidden ? 0.55 : 1.0;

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
