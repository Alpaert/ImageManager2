using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ImageManager.Core.Models;
using ImageManager.Core.Search;
using ImageManager.Core.Services;

namespace ImageManager.App.ViewModels;

public partial class VectorIndexViewModel : ViewModelBase
{
    private readonly IVectorIndexService _indexService;
    private long _statusRefreshVersion;

    [ObservableProperty] private string _sscdStatus = "正在读取...";
    [ObservableProperty] private string _semanticStatus = "正在读取...";
    [ObservableProperty] private string _atmosphereStatus = "正在读取...";
    [ObservableProperty] private string _colorStatus = "正在读取...";
    [ObservableProperty] private string _progressText = "空闲";
    [ObservableProperty] private double _progressValue;
    [ObservableProperty] private double _progressMaximum = 1;
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private bool _isPaused;
    [ObservableProperty] private string? _selectedFolderPath;
    [ObservableProperty] private bool _includeSubfolders = true;

    public VectorIndexViewModel(IVectorIndexService indexService, ISemanticEmbeddingService semanticEmbedding)
    {
        _indexService = indexService;
        ModelDirectory = semanticEmbedding.ModelDirectory;
        RuntimeDirectory = semanticEmbedding.RuntimeDirectory;
    }

    public string ModelDirectory { get; }
    public string RuntimeDirectory { get; }
    public string SelectedFolderDisplay => string.IsNullOrWhiteSpace(SelectedFolderPath)
        ? "全部图库"
        : SelectedFolderPath;
    public string ScopeDescription => string.IsNullOrWhiteSpace(SelectedFolderPath)
        ? "当前范围：全部图库"
        : $"当前范围：{SelectedFolderPath}{(IncludeSubfolders ? "（包含子文件夹）" : "（仅直属图片）")}";
    public Func<Task<string?>>? FolderPicker { get; set; }

    public async Task InitializeAsync() => await RefreshAsync();

    [RelayCommand]
    private async Task RefreshAsync()
    {
        var scope = CurrentScope;
        var version = Interlocked.Increment(ref _statusRefreshVersion);
        SscdStatus = SemanticStatus = AtmosphereStatus = ColorStatus = "正在读取...";
        try
        {
            // SQLite reads and candidate File.Exists checks may complete synchronously.
            // Start the whole read on a worker, then resume here on the caller's UI context.
            var statuses = await Task.Run(() => _indexService.GetStatusesAsync(scope));
            if (version != Volatile.Read(ref _statusRefreshVersion) || scope != CurrentScope)
                return;

            var semantic = statuses.First(status => status.Kind == VectorIndexKind.Semantic);
            var atmosphere = statuses.First(status => status.Kind == VectorIndexKind.Atmosphere);
            var color = statuses.First(status => status.Kind == VectorIndexKind.Color);
            SemanticStatus = FormatStatus(semantic);
            SscdStatus = statuses.FirstOrDefault(status => status.Kind == VectorIndexKind.Sscd) is { } sscd
                ? FormatStatus(sscd)
                : "不可用";
            AtmosphereStatus = FormatStatus(atmosphere);
            ColorStatus = FormatStatus(color);
        }
        catch (Exception ex)
        {
            if (version != Volatile.Read(ref _statusRefreshVersion) || scope != CurrentScope)
                return;
            SscdStatus = SemanticStatus = AtmosphereStatus = ColorStatus = $"读取失败: {ex.Message}";
        }
    }

    [RelayCommand] private Task BuildSscdAsync() => RunAsync(VectorIndexKind.Sscd, false);
    [RelayCommand] private Task BuildSemanticAsync() => RunAsync(VectorIndexKind.Semantic, false);
    [RelayCommand] private Task RebuildSemanticAsync() => RunAsync(VectorIndexKind.Semantic, true);
    [RelayCommand] private Task BuildAtmosphereAsync() => RunAsync(VectorIndexKind.Atmosphere, false);
    [RelayCommand] private Task RebuildAtmosphereAsync() => RunAsync(VectorIndexKind.Atmosphere, true);
    [RelayCommand] private Task BuildColorAsync() => RunAsync(VectorIndexKind.Color, false);
    [RelayCommand] private Task RebuildColorAsync() => RunAsync(VectorIndexKind.Color, true);

    [RelayCommand]
    private Task RepairHashesAsync() => RunHashRepairAsync();

    [RelayCommand]
    private async Task SelectFolderAsync()
    {
        if (IsRunning || FolderPicker == null)
            return;
        var path = await FolderPicker();
        if (string.IsNullOrWhiteSpace(path))
            return;
        SelectedFolderPath = Path.GetFullPath(path)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        await RefreshAsync();
    }

    [RelayCommand]
    private async Task UseAllImagesAsync()
    {
        if (IsRunning)
            return;
        SelectedFolderPath = null;
        await RefreshAsync();
    }

    [RelayCommand]
    private void Pause()
    {
        _indexService.Pause();
        IsPaused = true;
        ProgressText = "已暂停";
    }

    [RelayCommand]
    private void Resume()
    {
        _indexService.Resume();
        IsPaused = false;
        ProgressText = "继续处理中...";
    }

    [RelayCommand]
    private void Cancel() => _indexService.Cancel();

    private async Task RunAsync(VectorIndexKind kind, bool rebuild)
    {
        if (IsRunning)
            return;
        IsRunning = true;
        IsPaused = false;
        ProgressValue = 0;
        ProgressMaximum = 1;
        ProgressText = rebuild ? $"正在重建 {KindName(kind)} 索引..." : $"正在增量生成 {KindName(kind)} 索引...";
        var progress = new CoalescingProgress<VectorIndexProgress>(UpdateProgress);
        try
        {
            await _indexService.BuildAsync(kind, rebuild, CurrentScope, progress);
            progress.FlushAndStop();
            ProgressText = $"{KindName(kind)} 索引处理完成";
        }
        catch (OperationCanceledException)
        {
            progress.Stop();
            ProgressText = "索引任务已取消，已完成部分会保留";
        }
        catch (Exception ex)
        {
            progress.Stop();
            ProgressText = $"索引任务失败: {ex.Message}";
        }
        finally
        {
            progress.Stop();
            IsRunning = false;
            IsPaused = false;
            await RefreshAsync();
        }
    }

    private async Task RunHashRepairAsync()
    {
        if (IsRunning) return;
        IsRunning = true;
        IsPaused = false;
        ProgressValue = 0;
        ProgressMaximum = 1;
        ProgressText = "正在检测并补算图片指纹...";
        var progress = new CoalescingProgress<HashRepairProgress>(UpdateHashRepairProgress);
        try
        {
            await _indexService.RepairHashesAsync(CurrentScope, progress);
            progress.FlushAndStop();
            ProgressText = "图片指纹补算完成";
        }
        catch (OperationCanceledException)
        {
            progress.Stop();
            ProgressText = "图片指纹补算已取消";
        }
        catch (Exception ex)
        {
            progress.Stop();
            ProgressText = $"图片指纹补算失败: {ex.Message}";
        }
        finally
        {
            progress.Stop();
            IsRunning = false;
            IsPaused = false;
            await RefreshAsync();
        }
    }

    private void UpdateHashRepairProgress(HashRepairProgress p)
    {
        ProgressMaximum = Math.Max(1, p.Total);
        ProgressValue = p.Processed + p.Skipped;
        ProgressText = $"图片指纹: {p.Processed + p.Skipped}/{p.Total}  新增 {p.Generated}  跳过 {p.Skipped}  失败 {p.Failed}" +
                       (string.IsNullOrWhiteSpace(p.CurrentFile) ? string.Empty : $" | {Path.GetFileName(p.CurrentFile)}");
    }

    private void UpdateProgress(VectorIndexProgress progress)
    {
        ProgressMaximum = Math.Max(1, progress.Total);
        ProgressValue = progress.Processed + progress.Skipped;
        var file = string.IsNullOrWhiteSpace(progress.CurrentFile)
            ? string.Empty
            : $" | {Path.GetFileName(progress.CurrentFile)}";
        ProgressText = $"{KindName(progress.Kind)}: {progress.Processed + progress.Skipped}/{progress.Total} " +
                       $"新增 {progress.Generated}，跳过 {progress.Skipped}，失败 {progress.Failed}{file}";
    }

    private sealed class CoalescingProgress<T>(Action<T> handler) : IProgress<T>
        where T : class
    {
        private readonly SynchronizationContext? _syncContext = SynchronizationContext.Current;
        private readonly object _gate = new();
        private T? _latest;
        private int _scheduled;
        private volatile bool _stopped;

        public void Report(T value)
        {
            if (_stopped)
                return;

            Volatile.Write(ref _latest, value);
            if (Interlocked.CompareExchange(ref _scheduled, 1, 0) != 0)
                return;

            ScheduleDrain();
        }

        public void FlushAndStop()
        {
            lock (_gate)
            {
                if (_stopped)
                    return;

                _stopped = true;
                var value = Interlocked.Exchange(ref _latest, null);
                if (value is not null)
                    handler(value);
            }
        }

        public void Stop()
        {
            lock (_gate)
            {
                _stopped = true;
                Interlocked.Exchange(ref _latest, null);
            }
        }

        private void ScheduleDrain()
        {
            if (_syncContext is not null)
                _syncContext.Post(static state => ((CoalescingProgress<T>)state!).Drain(), this);
            else
                ThreadPool.QueueUserWorkItem(static state => ((CoalescingProgress<T>)state!).Drain(), this);
        }

        private void Drain()
        {
            lock (_gate)
            {
                if (_stopped)
                {
                    Interlocked.Exchange(ref _latest, null);
                    Volatile.Write(ref _scheduled, 0);
                    return;
                }

                var value = Interlocked.Exchange(ref _latest, null);
                if (value is not null)
                    handler(value);
            }

            Volatile.Write(ref _scheduled, 0);
            if (!_stopped &&
                Volatile.Read(ref _latest) is not null &&
                Interlocked.CompareExchange(ref _scheduled, 1, 0) == 0)
            {
                ScheduleDrain();
            }
        }
    }

    private static string FormatStatus(VectorIndexStatus status) => status.TotalImages == 0
        ? "当前范围没有已收录图片"
        : $"有效 {status.IndexedImages:N0} / 图片 {status.TotalImages:N0}，缺失或过期 {status.MissingOrStaleImages:N0}";

    private static string KindName(VectorIndexKind kind) => kind switch
    {
        VectorIndexKind.Semantic => "Qwen3-VL 语义",
        VectorIndexKind.Sscd => "SSCD 找原图",
        VectorIndexKind.Atmosphere => "氛围",
        VectorIndexKind.Color => "颜色",
        _ => kind.ToString()
    };

    partial void OnSelectedFolderPathChanged(string? value)
    {
        OnPropertyChanged(nameof(SelectedFolderDisplay));
        OnPropertyChanged(nameof(ScopeDescription));
    }

    partial void OnIncludeSubfoldersChanged(bool value)
    {
        OnPropertyChanged(nameof(ScopeDescription));
        if (!IsRunning && !string.IsNullOrWhiteSpace(SelectedFolderPath))
            _ = RefreshAsync();
    }

    private VectorIndexScope CurrentScope => string.IsNullOrWhiteSpace(SelectedFolderPath)
        ? VectorIndexScope.All
        : new VectorIndexScope(SelectedFolderPath, IncludeSubfolders);
}
