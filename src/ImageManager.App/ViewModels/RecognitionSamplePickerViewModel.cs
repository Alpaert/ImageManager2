using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ImageManager.Core.Models;
using ImageManager.Core.Services;

namespace ImageManager.App.ViewModels;

public sealed record RecognitionSamplePickerEntryItem(
    long Id,
    string Name,
    string CompositionText,
    bool IsBuilt);

public sealed partial class RecognitionSamplePickerViewModel : ViewModelBase
{
    private readonly IRecognitionLibraryRepository _repository;
    private readonly LibraryBuildTarget _target;
    private readonly IReadOnlyCollection<MediaReference> _mediaReferences;
    private List<RecognitionSamplePickerEntryItem> _allEntries = [];

    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanConfirmSelected))]
    private RecognitionSamplePickerEntryItem? _selectedEntry;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanConfirmSelected), nameof(CanCreateAndLink))]
    private bool _isSubmitting;
    [ObservableProperty] private bool _isLoading = true;
    [ObservableProperty] private string _errorText = string.Empty;

    public ObservableCollection<RecognitionSamplePickerEntryItem> FilteredEntries { get; } = new();
    public RecognitionLinkAddResult? Result { get; private set; }

    public string WindowTitle => _target == LibraryBuildTarget.Artist
        ? "链接到画师建库样本"
        : "链接到角色建库样本";

    public string SelectionSummary => _target == LibraryBuildTarget.Artist
        ? $"将选中的 {_mediaReferences.Count} 张图片链接到画师库 (Kaloscope 256d)"
        : $"将选中的 {_mediaReferences.Count} 张图片链接到角色库 (PixAI 1024d)";

    public string NoticeText => "零额外磁盘占用，仅记录图片引用；且不会自动开始建库，稍后前往「自定义识别库管理」点击「开始建库」生效。";

    public bool CanConfirmSelected => SelectedEntry != null && !IsSubmitting;

    public bool CanCreateAndLink
    {
        get
        {
            if (IsSubmitting)
                return false;
            var trimmed = SearchText.Trim();
            if (string.IsNullOrWhiteSpace(trimmed))
                return false;
            return !_allEntries.Any(e => string.Equals(e.Name, trimmed, StringComparison.OrdinalIgnoreCase));
        }
    }

    public string CreateAndLinkText => CanCreateAndLink
        ? $"+ 新建「{SearchText.Trim()}」并链接这 {_mediaReferences.Count} 张图片"
        : string.Empty;

    public RecognitionSamplePickerViewModel(
        IRecognitionLibraryRepository repository,
        LibraryBuildTarget target,
        IReadOnlyCollection<MediaReference> mediaReferences)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _target = target;
        _mediaReferences = mediaReferences ?? throw new ArgumentNullException(nameof(mediaReferences));
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        IsLoading = true;
        ErrorText = string.Empty;
        try
        {
            var summaries = await _repository.GetEntrySummariesAsync(_target, ct);
            _allEntries = summaries
                .Select(s => new RecognitionSamplePickerEntryItem(
                    s.Id,
                    s.Name,
                    $"文件夹 {s.FolderImageCount} · 直链 {s.DirectLinkCount} · 合集 {s.CollectionImageCount}",
                    s.IsBuilt))
                .ToList();
            ApplyFilter();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ErrorText = $"加载条目列表失败: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    partial void OnSearchTextChanged(string value)
    {
        ApplyFilter();
        OnPropertyChanged(nameof(CanCreateAndLink));
        OnPropertyChanged(nameof(CreateAndLinkText));
    }

    private void ApplyFilter()
    {
        var kw = SearchText.Trim();
        var matches = string.IsNullOrWhiteSpace(kw)
            ? _allEntries
            : _allEntries.Where(e => e.Name.Contains(kw, StringComparison.OrdinalIgnoreCase)).ToList();

        FilteredEntries.Clear();
        foreach (var item in matches)
            FilteredEntries.Add(item);

        if (SelectedEntry != null && !FilteredEntries.Contains(SelectedEntry))
            SelectedEntry = null;
        if (SelectedEntry == null && FilteredEntries.Count == 1)
            SelectedEntry = FilteredEntries[0];
    }

    public async Task<bool> ConfirmLinkToSelectedAsync()
    {
        if (SelectedEntry == null || IsSubmitting)
            return false;

        return await LinkToEntryAsync(SelectedEntry.Id);
    }

    public async Task<bool> CreateAndLinkAsync()
    {
        if (!CanCreateAndLink)
            return false;

        var name = SearchText.Trim();
        IsSubmitting = true;
        ErrorText = string.Empty;
        try
        {
            var created = await _repository.CreateEntryAsync(_target, name);
            Result = await _repository.AddDirectImageLinksAsync(created.Id, _mediaReferences);
            return true;
        }
        catch (Exception ex)
        {
            ErrorText = ex.Message;
            return false;
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    private async Task<bool> LinkToEntryAsync(long entryId)
    {
        IsSubmitting = true;
        ErrorText = string.Empty;
        try
        {
            Result = await _repository.AddDirectImageLinksAsync(entryId, _mediaReferences);
            return true;
        }
        catch (Exception ex)
        {
            ErrorText = ex.Message;
            return false;
        }
        finally
        {
            IsSubmitting = false;
        }
    }
}
