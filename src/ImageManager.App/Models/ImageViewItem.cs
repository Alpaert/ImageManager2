using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using ImageManager.Common.Constants;

namespace ImageManager.App.ViewModels;

public enum MediaAvailability { Unknown, Available, Missing, Unreadable }

public partial class ImageViewItem : ObservableObject
{
    internal const int CardTagPreviewMaxCount = 5;
    internal const int CardTagPreviewMaxLength = 36;
    internal const int CardFileNameMaxLength = 64;

    public long? MediaId { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMissing))]
    [NotifyPropertyChangedFor(nameof(IsSourceAvailable))]
    [NotifyPropertyChangedFor(nameof(ShowMusicOverlay))]
    [NotifyPropertyChangedFor(nameof(ShowVideoPlayOverlay))]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    [NotifyPropertyChangedFor(nameof(CardStatusText))]
    private MediaAvailability _availability;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    [NotifyPropertyChangedFor(nameof(CardStatusText))]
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
    public bool ShowMusicOverlay => ShowMusicPlaceholder && IsSourceAvailable;
    public bool ShowVideoPlayOverlay => IsVideo && IsSourceAvailable;
    public bool ShowStandardContextMenuItems => !IsMusic;

    private string? _placeholderColor;
    private string? _placeholderColorFileName;

    // Deterministic placeholder color from filename — cached per item to avoid re-formatting on recycle.
    public string PlaceholderColor
    {
        get
        {
            if (_placeholderColor != null && string.Equals(_placeholderColorFileName, FileName, StringComparison.Ordinal))
                return _placeholderColor;

            unchecked
            {
                int hash = FileName.GetHashCode();
                // Soft pastel colors using high bits for hue, fixed saturation/lightness
                byte r = (byte)(180 + ((hash >> 16) & 0x3F));
                byte g = (byte)(180 + ((hash >> 8) & 0x3F));
                byte b = (byte)(180 + (hash & 0x3F));
                _placeholderColorFileName = FileName;
                _placeholderColor = $"#{r:X2}{g:X2}{b:X2}";
                return _placeholderColor;
            }
        }
    }

    private string? _tagSummaryCache;
    private List<string>? _tagSummarySource;
    private int _tagSummaryCount = -1;
    private string? _cardTagSummaryCache;
    private List<string>? _cardTagSummarySource;
    private int _cardTagSummaryCount = -1;
    private string? _cardFileNameCache;
    private string? _cardFileNameSource;

    public string CardFileName
    {
        get
        {
            var name = FileName;
            if (name.Length <= CardFileNameMaxLength)
                return name;
            if (_cardFileNameCache is not null && string.Equals(_cardFileNameSource, name, StringComparison.Ordinal))
                return _cardFileNameCache;
            _cardFileNameSource = name;
            _cardFileNameCache = string.Concat(name.AsSpan(0, CardFileNameMaxLength), "…");
            return _cardFileNameCache;
        }
    }

    public string TagSummary
    {
        get
        {
            var tags = Tags;
            if (tags is not { Count: > 0 })
                return "(无 Tag)";
            if (_tagSummaryCache is not null && ReferenceEquals(_tagSummarySource, tags) && _tagSummaryCount == tags.Count)
                return _tagSummaryCache;
            _tagSummarySource = tags;
            _tagSummaryCount = tags.Count;
            _tagSummaryCache = string.Join(", ", tags);
            return _tagSummaryCache;
        }
    }

    /// <summary>
    /// Compact tag preview for gallery cards so HarfBuzz/Skia never shapes 60+ tags
    /// (300–900+ chars) inside a narrow thumbnail overlay.
    /// </summary>
    public string CardTagSummary
    {
        get
        {
            var tags = Tags;
            if (tags is not { Count: > 0 })
                return "(无 Tag)";
            if (_cardTagSummaryCache is not null && ReferenceEquals(_cardTagSummarySource, tags) && _cardTagSummaryCount == tags.Count)
                return _cardTagSummaryCache;
            _cardTagSummarySource = tags;
            _cardTagSummaryCount = tags.Count;
            _cardTagSummaryCache = FormatCardTagPreview(tags);
            return _cardTagSummaryCache;
        }
    }

    internal static string FormatCardTagPreview(IReadOnlyList<string>? tags)
    {
        if (tags is not { Count: > 0 })
            return "(无 Tag)";

        var limit = Math.Min(tags.Count, CardTagPreviewMaxCount);
        var sb = new StringBuilder(CardTagPreviewMaxLength + 2);
        var truncated = tags.Count > limit;
        for (int i = 0; i < limit; i++)
        {
            var tag = tags[i];
            if (string.IsNullOrEmpty(tag))
                continue;

            if (sb.Length == 0)
            {
                if (tag.Length > CardTagPreviewMaxLength)
                {
                    sb.Append(tag.AsSpan(0, CardTagPreviewMaxLength));
                    truncated = true;
                    break;
                }
                sb.Append(tag);
                continue;
            }

            if (sb.Length + 2 + tag.Length > CardTagPreviewMaxLength)
            {
                truncated = true;
                break;
            }

            sb.Append(", ").Append(tag);
        }

        if (sb.Length == 0)
            return "(无 Tag)";
        if (truncated)
            sb.Append('…');
        return sb.ToString();
    }

    public string StatusText => Availability is MediaAvailability.Missing or MediaAvailability.Unreadable
        ? AvailabilityMessage : IsLoading ? "加载中..." : TagSummary;

    /// <summary>
    /// Card overlay status line: intentionally independent of IsLoading so thumbnail arrival
    /// never triggers a second HarfBuzz reshape + card relayout pass.
    /// </summary>
    public string CardStatusText => Availability is MediaAvailability.Missing or MediaAvailability.Unreadable
        ? AvailabilityMessage : CardTagSummary;

    /// <summary>
    /// Targeted notification for thumbnail load/reset transitions so scrolling does not
    /// re-evaluate invariant media-type properties (IsVideo, IsMusic, ShowStandardContextMenuItems, TagSummary).
    /// </summary>
    public void NotifyThumbnailStateChanged(bool dimensionsChanged = false, bool loadingChanged = false)
    {
        OnPropertyChanged(nameof(IsNotLoaded));
        if (dimensionsChanged)
        {
            OnPropertyChanged(nameof(IsLandscape));
            OnPropertyChanged(nameof(OrientationText));
        }
        if (loadingChanged)
        {
            OnPropertyChanged(nameof(StatusText));
        }
    }

    /// <summary>
    /// Targeted notification after asynchronous tag hydration so cards only re-evaluate
    /// tag/status bindings instead of broadcasting all 11 invariant properties.
    /// </summary>
    public void NotifyTagsChanged()
    {
        _tagSummaryCache = null;
        _cardTagSummaryCache = null;
        OnPropertyChanged(nameof(TagSummary));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(CardTagSummary));
        OnPropertyChanged(nameof(CardStatusText));
    }

    public void NotifyAll()
    {
        _tagSummaryCache = null;
        _cardTagSummaryCache = null;
        _cardFileNameCache = null;
        // [ObservableProperty] fields fire their own PropertyChanged automatically.
        // Only manually notify computed properties that lack a source-generated setter.
        OnPropertyChanged(nameof(IsNotLoaded));
        OnPropertyChanged(nameof(IsLandscape));
        OnPropertyChanged(nameof(OrientationText));
        OnPropertyChanged(nameof(IsVideo));
        OnPropertyChanged(nameof(IsMusic));
        OnPropertyChanged(nameof(ShowMusicPlaceholder));
        OnPropertyChanged(nameof(ShowMusicOverlay));
        OnPropertyChanged(nameof(ShowVideoPlayOverlay));
        OnPropertyChanged(nameof(ShowStandardContextMenuItems));
        OnPropertyChanged(nameof(CardFileName));
        OnPropertyChanged(nameof(TagSummary));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(CardTagSummary));
        OnPropertyChanged(nameof(CardStatusText));
    }

    partial void OnHasNoPreviewChanged(bool value)
    {
        OnPropertyChanged(nameof(IsNotLoaded));
        OnPropertyChanged(nameof(ShowMusicPlaceholder));
        OnPropertyChanged(nameof(ShowMusicOverlay));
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
