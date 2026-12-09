using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ImageManager.Core.Models;
using ImageManager.Core.Services;

namespace ImageManager.App.ViewModels;

public partial class ArtistDbBuilderViewModel : ViewModelBase
{
    private readonly ILibraryBuilderService? _libraryBuilderService;
    private readonly IArtistEmbeddingStore? _artistStore;
    private readonly IKaloscopeArtistService? _kaloscopeArtistService;
    private readonly Func<int>? _getKaloscopeBatchSize;
    private readonly Func<int>? _getKaloscopeGpuMemLimitMb;
    private readonly Func<bool>? _getKaloscopeAutoRelease;
    private CancellationTokenSource? _buildCts;
    private Task? _activeBuildTask;
    private readonly object _statusGate = new();

    [ObservableProperty] private LibraryBuildTarget _target = LibraryBuildTarget.Artist;
    [ObservableProperty] private string _referenceDir = string.Empty;
    [ObservableProperty] private string _statusText = "就绪";
    [ObservableProperty] private string _referenceTitle = "参考图目录";
    [ObservableProperty] private string _referenceDescription = "每个子文件夹 = 一位画师，文件夹名 = 画师名，文件夹内为该画师的参考图";
    [ObservableProperty] private string _libraryTitle = "当前画师库";
    [ObservableProperty] private string _meanEmbeddingHint = "每位画师取所有参考图的嵌入均值";
    [ObservableProperty] private string _recommendedCountHint = "建议每位画师 5-20 张代表作";
    [ObservableProperty] private string _incrementalHint = "新画师可随时添加，自动与已有库合并";
    [ObservableProperty] private string _embeddingDimensionHint = "嵌入维度: 256 (Kaloscope 3.0 画风向量)";
    [ObservableProperty] private bool _hasLegacyDimensionWarning;
    [ObservableProperty] private string _legacyDimensionWarning = string.Empty;
    [ObservableProperty] private int _progress;
    [ObservableProperty] private int _total;
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private bool _isCancelling;

    public Action<string>? OnSelectFolder { get; set; }
    public Func<string, Task>? OnBuildAsync { get; set; }
    public Task WaitForBuildCompletionAsync() => _activeBuildTask ?? Task.CompletedTask;

    public ArtistDbBuilderViewModel(
        ILibraryBuilderService? libraryBuilderService = null,
        IArtistEmbeddingStore? artistStore = null,
        IKaloscopeArtistService? kaloscopeArtistService = null,
        Func<int>? getKaloscopeBatchSize = null,
        Func<int>? getKaloscopeGpuMemLimitMb = null,
        Func<bool>? getKaloscopeAutoRelease = null)
    {
        _libraryBuilderService = libraryBuilderService;
        _artistStore = artistStore;
        _kaloscopeArtistService = kaloscopeArtistService;
        _getKaloscopeBatchSize = getKaloscopeBatchSize;
        _getKaloscopeGpuMemLimitMb = getKaloscopeGpuMemLimitMb;
        _getKaloscopeAutoRelease = getKaloscopeAutoRelease;
        RefreshStoreMetadata();
    }

    partial void OnTargetChanged(LibraryBuildTarget value)
    {
        if (value == LibraryBuildTarget.Character)
        {
            ReferenceTitle = "参考图目录";
            ReferenceDescription = "每个子文件夹 = 一个角色，文件夹名 = 角色名，文件夹内为该角色的参考图";
            LibraryTitle = "当前角色库";
            MeanEmbeddingHint = "每个角色取所有参考图的嵌入均值";
            RecommendedCountHint = "建议每个角色 20-50 张代表图";
            IncrementalHint = "新角色可随时添加，自动与已有库合并";
        }
        else
        {
            ReferenceTitle = "参考图目录";
            ReferenceDescription = "每个子文件夹 = 一位画师，文件夹名 = 画师名，文件夹内为该画师的参考图";
            LibraryTitle = "当前画师库";
            MeanEmbeddingHint = "每位画师取所有参考图的嵌入均值";
            RecommendedCountHint = "建议每位画师 5-20 张代表作";
            IncrementalHint = "新画师可随时添加，自动与已有库合并";
        }

        RefreshStoreMetadata();
    }

    private void RefreshStoreMetadata()
    {
        EmbeddingDimensionHint = Target == LibraryBuildTarget.Character
            ? "嵌入维度: 1024 (PixAI embedding)"
            : "嵌入维度: 256 (Kaloscope 3.0 画风向量)";

        var mismatch = Target == LibraryBuildTarget.Artist && _artistStore?.IsLegacyDimensionMismatch == true;
        HasLegacyDimensionWarning = mismatch;
        LegacyDimensionWarning = mismatch
            ? $"检测到旧版 {_artistStore!.LoadedEmbeddingDim} 维 (PixAI) 画师库，当前已停用以防误判。请选择原画师参考图目录点击「开始建库」一键升级为 Kaloscope 3.0 (256 维)。"
            : string.Empty;
    }

    [RelayCommand]
    private void SelectFolder()
    {
        if (IsRunning) return;
        OnSelectFolder?.Invoke(ReferenceDir);
    }

    [RelayCommand]
    public void Cancel()
    {
        if (IsRunning && !IsCancelling)
        lock (_statusGate)
        {
            IsCancelling = true;
            StatusText = "正在停止并保存已完成进度…";
        }

        try
        {
            _buildCts?.Cancel();
        }
        catch { }
    }

    [RelayCommand]
    private async Task BuildAsync()
    {
        if (IsRunning || string.IsNullOrWhiteSpace(ReferenceDir)) return;

        var buildWork = BuildCoreAsync();
        _activeBuildTask = buildWork;
        await buildWork;
    }

    private async Task BuildCoreAsync()
    {
        var builderService = _libraryBuilderService;
        if (builderService == null)
        {
            if (OnBuildAsync != null)
            {
                IsRunning = true;
                IsCancelling = false;
                try
                {
                    await OnBuildAsync(ReferenceDir);
                }
                catch (Exception ex)
                {
                    StatusText = $"错误: {ex.Message}";
                }
                finally
                {
                    IsRunning = false;
                    IsCancelling = false;
                    _activeBuildTask = null;
                    RefreshStoreMetadata();
                }
                return;
            }

            StatusText = "错误: 建库服务不可用";
            return;
        }

        _buildCts?.Cancel();
        _buildCts?.Dispose();
        _buildCts = new CancellationTokenSource();
        var ct = _buildCts.Token;

        IsRunning = true;
        IsCancelling = false;
        Progress = 0;
        Total = 0;
        StatusText = "准备建库...";

        var progressClosed = false;
        LibraryBuildProgress? latestProgress = null;
        void ApplyProgress(LibraryBuildProgress p)
        {
            lock (_statusGate)
            {
                if (progressClosed || IsCancelling) return;
                Progress = p.CurrentIndex;
                Total = p.TotalCount;
                var itemDesc = string.IsNullOrEmpty(p.CurrentItemName) ? string.Empty : $": {p.CurrentItemName}";
                StatusText = $"{p.Stage} ({p.CurrentIndex}/{p.TotalCount}){itemDesc}";
            }
        }
        IProgress<LibraryBuildProgress> progress = new ContextAwareProgress<LibraryBuildProgress>(
            SynchronizationContext.Current,
            p =>
            {
                lock (_statusGate) { latestProgress = p; }
            },
            ApplyProgress);

        try
        {
            int batchSize;
            if (Target == LibraryBuildTarget.Artist)
            {
                batchSize = Math.Clamp(_getKaloscopeBatchSize?.Invoke() ?? 4, 1, 8);
                int gpuMemMb = _getKaloscopeGpuMemLimitMb?.Invoke() ?? 2048;
                _kaloscopeArtistService?.ConfigureGpuMemLimitMb(gpuMemMb > 0 ? gpuMemMb : 2048);
            }
            else
            {
                batchSize = 8;
            }

            var result = await builderService.BuildLibraryAsync(
                new LibraryBuildRequest(
                    ReferenceDir,
                    Target,
                    batchSize,
                    CheckpointInterval: 10,
                    CommitProgressOnCancel: true),
                progress,
                ct);

            lock (_statusGate)
            {
                progressClosed = true;
                if (latestProgress is { } last)
                {
                    Progress = last.CurrentIndex;
                    Total = last.TotalCount;
                }
                if (result.Cancelled)
                {
                    StatusText = result.BuiltCount > 0
                        ? $"已取消构建（已保存 {result.BuiltCount} 项，共 {result.TotalInStore} 项）"
                        : "已取消构建";
                }
                else if (!string.IsNullOrEmpty(result.ErrorMessage))
                {
                    StatusText = $"构建失败: {result.ErrorMessage}";
                }
                else
                {
                    StatusText = $"完成！跳过 {result.SkippedCount} / 新增+更新 {result.BuiltCount}，共 {result.TotalInStore} 项";
                }
            }
        }
        catch (OperationCanceledException)
        {
            lock (_statusGate)
            {
                progressClosed = true;
                StatusText = "已取消构建";
            }
        }
        catch (Exception ex)
        {
            lock (_statusGate)
            {
                progressClosed = true;
                StatusText = $"错误: {ex.Message}";
            }
        }
        finally
        {
            lock (_statusGate)
            {
                progressClosed = true;
            }
            if (Target == LibraryBuildTarget.Artist && (_getKaloscopeAutoRelease?.Invoke() ?? true))
            {
                try { _kaloscopeArtistService?.ReleaseSession(); } catch { }
            }
            IsCancelling = false;
            IsRunning = false;
            _activeBuildTask = null;
            _buildCts?.Dispose();
            _buildCts = null;
            RefreshStoreMetadata();
        }
    }

    public void ReportProgress(int done, int total, string artist)
    {
        lock (_statusGate)
        {
            Progress = done;
            Total = total;
            StatusText = $"处理中 ({done}/{total}): {artist}";
        }
    }

    /// <summary>
    /// 在存在 SynchronizationContext（如 UI 线程）时投递回该上下文，
    /// 在无上下文（如单元测试/无头后台线程）时同步执行，避免 <see cref="Progress{T}"/>
    /// 回落到线程池异步排队导致终态状态文本被迟到的进度回调覆盖。
    /// </summary>
    private sealed class ContextAwareProgress<T>(
        SynchronizationContext? context,
        Action<T> recordLatest,
        Action<T> handler) : IProgress<T>
    {
        public void Report(T value)
        {
            recordLatest(value);
            if (context is not null)
                context.Post(static state =>
                {
                    var (callback, payload) = ((Action<T>, T))state!;
                    callback(payload);
                }, (handler, value));
            else
                handler(value);
        }
    }
}
