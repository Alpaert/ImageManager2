using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ImageManager.Core.Services;

namespace ImageManager.App.ViewModels;

public sealed partial class RatingEditorViewModel : ObservableObject, IDisposable
{
    private readonly IDispatcher _dispatcher;
    private readonly Func<int?, Task> _save;
    private readonly Action<RatingEditorViewModel> _detach;
    private readonly CancellationTokenSource _loadCancellation = new();
    private bool _disposed;
    private readonly Dictionary<string, int?> _ratings = new(StringComparer.OrdinalIgnoreCase);
    private bool _batchCompleted;
    private bool _loading = true;
    private bool _canInitializeBatch;
    private int? _rating;

    internal RatingEditorViewModel(
        HashSet<string> paths,
        bool isBatch,
        IDispatcher dispatcher,
        Func<int?, Task> save,
        Action<RatingEditorViewModel> detach)
    {
        Paths = paths;
        IsBatch = isBatch;
        _dispatcher = dispatcher;
        _save = save;
        _detach = detach;
        Stars = Enumerable.Range(1, 5).Select(score => new RatingStar(score, SetRatingCommand)).ToArray();
    }

    internal IReadOnlySet<string> Paths { get; }
    public bool IsBatch { get; }
    public IReadOnlyList<RatingStar> Stars { get; }
    public bool CanSetRating => !_loading && _ratings.Count == Paths.Count &&
        !IsSaving && (!IsBatch || _canInitializeBatch);
    public bool CanClearRating => CanSetRating && !IsBatch && _rating.HasValue;
    public string? StatusText { get; private set; } = "正在读取评分…";

    [ObservableProperty] private bool _isSaving;
    [ObservableProperty] private string? _errorText;

    internal async Task LoadAsync(Func<IReadOnlyCollection<string>, CancellationToken, Task<Dictionary<string, int?>>> read)
    {
        var cancellationToken = _loadCancellation.Token;
        try
        {
            var ratings = await read(Paths, cancellationToken);
            await _dispatcher.InvokeAsync(() =>
            {
                if (_disposed) return;
                foreach (var path in Paths)
                    _ratings.TryAdd(path, ratings.GetValueOrDefault(path));
                _loading = false;
                UpdateRating();
                UpdateStatus();
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            await _dispatcher.InvokeAsync(() =>
            {
                if (_disposed || _ratings.Count == Paths.Count) return;
                _loading = false;
                ErrorText = $"读取评分失败：{ex.Message}";
                UpdateStatus();
            });
        }
    }

    internal void ApplySavedRating(IReadOnlySet<string> paths, int? rating)
    {
        if (!Paths.Overlaps(paths)) return;
        foreach (var path in Paths.Where(paths.Contains))
            _ratings[path] = rating;
        if (_ratings.Count == Paths.Count) _loading = false;
        if (IsBatch && Paths.SetEquals(paths) && rating.HasValue)
        {
            _batchCompleted = true;
            SetRating(rating);
        }
        ErrorText = null;
        UpdateRating();
        UpdateStatus();
    }

    private void UpdateRating()
    {
        if (!IsBatch)
            SetRating(_ratings.GetValueOrDefault(Paths.Single()));
        _canInitializeBatch = IsBatch && !_batchCompleted &&
            _ratings.Count == Paths.Count && _ratings.Values.All(rating => !rating.HasValue);
    }

    partial void OnIsSavingChanged(bool value) => UpdateStatus();

    private void UpdateStatus()
    {
        StatusText = IsSaving ? "正在保存评分…" :
            _loading ? "正在读取评分…" :
            IsBatch && !_canInitializeBatch && ErrorText == null ? "选区包含已评分文件，无法批量评分。" :
            !IsBatch && !_rating.HasValue && ErrorText == null ? "未评分" : null;
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(CanSetRating));
        OnPropertyChanged(nameof(CanClearRating));
        SetRatingCommand.NotifyCanExecuteChanged();
        ClearRatingCommand.NotifyCanExecuteChanged();
    }

    private void SetRating(int? rating)
    {
        _rating = rating;
        foreach (var star in Stars)
            star.IsFilled = star.Score <= rating.GetValueOrDefault();
    }

    private bool CanSetScore(int score) => CanSetRating && score is >= 1 and <= 5;

    [RelayCommand(CanExecute = nameof(CanSetScore))]
    private Task SetRatingAsync(int score) => SaveAsync(score);

    [RelayCommand(CanExecute = nameof(CanClearRating))]
    private Task ClearRatingAsync() => SaveAsync(null);

    private async Task SaveAsync(int? rating)
    {
        ErrorText = null;
        IsSaving = true;
        try
        {
            await _save(rating);
        }
        catch (Exception ex)
        {
            await _dispatcher.InvokeAsync(() =>
            {
                if (!_disposed) ErrorText = $"保存评分失败：{ex.Message}";
            });
        }
        finally
        {
            await _dispatcher.InvokeAsync(() =>
            {
                if (!_disposed) IsSaving = false;
            });
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _loadCancellation.Cancel();
        _loadCancellation.Dispose();
        _detach(this);
    }
}

public sealed partial class RatingStar(int score, IAsyncRelayCommand<int> command) : ObservableObject
{
    public int Score { get; } = score;
    public IAsyncRelayCommand<int> Command { get; } = command;
    public string Label => $"{Score} 星";
    public string Symbol => IsFilled ? "★" : "☆";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Symbol))]
    private bool _isFilled;
}
