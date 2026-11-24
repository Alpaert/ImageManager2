using CommunityToolkit.Mvvm.ComponentModel;
using ImageManager.Common.Constants;

namespace ImageManager.App.ViewModels;

public enum MediaAvailability { Unknown, Available, Missing, Unreadable }

public partial class ImageViewItem : ObservableObject
{
    public long? MediaId { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMissing))]
    [NotifyPropertyChangedFor(nameof(IsSourceAvailable))]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    private MediaAvailability _availability;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    private string _availabilityMessage = string.Empty;
    public bool IsMissing => Availability == MediaAvailability.Missing;
    public bool IsSourceAvailable => Availability is MediaAvailability.Unknown or MediaAvailability.Available;
    public string FilePath { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;

    // Thumbnail as raw bytes; converted to Avalonia Bitmap via converter or code
    [ObservableProperty] private byte[]? _thumbnailData;
    // Published before bytes, so consumers can reject a stale source after invalidation.
    public string? ThumbnailVersion { get; set; }

    [ObservableProperty] private int _width = 1;
    [ObservableProperty] private int _height = 1;

    public string? FileHash { get; set; }
    public string? PerceptualHash { get; set; }
    public List<string> Tags { get; set; } = new();
    private int? _personalRating;
    private bool _hasSavedPersonalRating;

    public int? PersonalRating
    {
        get => _personalRating;
        private set
        {
            if (!SetProperty(ref _personalRating, value)) return;
            OnPropertyChanged(nameof(HasPersonalRating));
            OnPropertyChanged(nameof(PersonalRatingBadge));
        }
    }

    public bool HasPersonalRating => PersonalRating.HasValue;
    public string PersonalRatingBadge => PersonalRating is { } rating ? $"★ {rating}" : string.Empty;
    internal bool HasLoadedPersonalRating { get; private set; }

    internal void ApplyLoadedPersonalRating(int? rating)
    {
        HasLoadedPersonalRating = true;
        if (!_hasSavedPersonalRating) PersonalRating = rating;
    }

    internal void ApplySavedPersonalRating(int? rating)
    {
        HasLoadedPersonalRating = true;
        _hasSavedPersonalRating = true;
        PersonalRating = rating;
    }

    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _isLoaded;
    [ObservableProperty] private bool _isRefreshingThumbnail;
    [ObservableProperty] private bool _hasNoPreview;

    public bool IsNotLoaded => !IsLoaded && !HasNoPreview;
    public bool IsLandscape => Width >= Height;
    public string OrientationText => IsMusic ? string.Empty : IsLandscape ? "横图" : "竖图";
    public bool IsVideo => FileTypeConstants.IsVideoFile(FilePath);
    public bool IsMusic => FileTypeConstants.IsMusicFile(FilePath);
    public bool ShowMusicPlaceholder => IsMusic && HasNoPreview;
    public bool ShowStandardContextMenuItems => !IsMusic;

    // Deterministic placeholder color from filename — avoids empty white space during loading
    public string PlaceholderColor
    {
        get
        {
            unchecked
            {
                int hash = FileName.GetHashCode();
                // Soft pastel colors using high bits for hue, fixed saturation/lightness
                byte r = (byte)(180 + ((hash >> 16) & 0x3F));
                byte g = (byte)(180 + ((hash >> 8) & 0x3F));
                byte b = (byte)(180 + (hash & 0x3F));
                return $"#{r:X2}{g:X2}{b:X2}";
            }
        }
    }

    public string TagSummary =>
        Tags is { Count: > 0 } ? string.Join(", ", Tags) : "(无 Tag)";

    public string StatusText => Availability is MediaAvailability.Missing or MediaAvailability.Unreadable
        ? AvailabilityMessage : IsLoading ? "加载中..." : TagSummary;

    public void NotifyAll()
    {
        // [ObservableProperty] fields fire their own PropertyChanged automatically.
        // Only manually notify computed properties that lack a source-generated setter.
        OnPropertyChanged(nameof(IsNotLoaded));
        OnPropertyChanged(nameof(IsLandscape));
        OnPropertyChanged(nameof(OrientationText));
        OnPropertyChanged(nameof(IsVideo));
        OnPropertyChanged(nameof(IsMusic));
        OnPropertyChanged(nameof(ShowMusicPlaceholder));
        OnPropertyChanged(nameof(ShowStandardContextMenuItems));
        OnPropertyChanged(nameof(TagSummary));
        OnPropertyChanged(nameof(StatusText));
    }

    partial void OnHasNoPreviewChanged(bool value)
    {
        OnPropertyChanged(nameof(IsNotLoaded));
        OnPropertyChanged(nameof(ShowMusicPlaceholder));
    }

    /// <summary>
    /// Called by SmartWaterfallPanel when an item re-enters the viewport
    /// after its bitmap was freed. Triggers thumbnail reload via PageManager.
    /// </summary>
    public void NotifyThumbnailNeeded()
    {
        if (ThumbnailData == null && !HasNoPreview)
        {
            IsLoaded = false;
            OnPropertyChanged(nameof(IsNotLoaded));
            IsLoading = true;
        }
    }
}
