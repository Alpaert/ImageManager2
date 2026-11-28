using System.Diagnostics;
using ImageManager.Common.Helpers;
using ImageManager.Core.Services;

using ImageManager.Infrastructure.Imaging;
using ImageManager.Infrastructure.Services.Inference;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SkiaSharp;

namespace ImageManager.Infrastructure.Services;

/// <summary>
/// ONNX 打标模型抽象基类。
/// 参数化预处理、类别过滤、模型下载，子类只需提供模型特定常量。
/// 预处理：RGB → NCHW → 归一化（与旧 WD 模型的 BGR/NHWC/0-255 不同）。
/// </summary>
public abstract class OnnxTagServiceBase : IDisposable
{
    // ==================== 子类必须提供 ====================
    protected abstract string ModelRepo { get; }
    protected abstract string ModelFileName { get; }
    protected abstract string TagsFileName { get; }
    protected abstract string ModelSubDir { get; }
    protected abstract int InputSize { get; }
    protected abstract float[] Mean { get; }
    protected abstract float[] Std { get; }
    protected abstract bool PreserveAspectRatio { get; }

    /// <summary>null=全类别输出；HashSet 如 [0,4]=只输出 general+character</summary>
    protected virtual HashSet<int>? EnabledCategories => null;

    /// <summary>默认最低置信度（可在 Postprocess 中覆盖）</summary>
    protected virtual double DefaultThreshold => 0.15;

    /// <summary>CSV 中 tag_id 列索引（WD 为 0，pixai 为 1）</summary>
    protected virtual int CsvTagIdIndex => 0;

    /// <summary>CSV 中 category 列索引（WD 为 2，pixai 为 3）</summary>
    protected virtual int CsvCategoryIndex => 2;

    /// <summary>模型输出是否需要手动 sigmoid（WD 内置 sigmoid→false，pixai→false）</summary>
    protected virtual bool NeedsSigmoid => false;

    /// <summary>期望的输出名称（子类可覆盖），null=自动查找</summary>
    protected virtual string? PreferredOutputName => null;

    /// <summary>每张图最多返回标签数，0=不限制（子类可覆盖）</summary>
    protected virtual int MaxResults => 0;

    // ==================== 内部状态 ====================
    protected readonly OnnxWorkerClient? _workerClient;
    private readonly bool _enableInternalIdleUnload;
    protected long _workerLoadedGeneration;
    protected InferenceSession? _session;
    protected string _inputName = string.Empty;
    protected string _outputName = string.Empty;
    protected string[] _tagNames = [];
    protected int[] _tagCategories = [];
    protected int _totalTagCount;

    private static readonly HttpClient _http = new();
    private readonly SemaphoreSlim _initLock = new(1, 1);
    protected readonly SemaphoreSlim _inferenceLock = new(1, 1);
    private string _modelDir = string.Empty;
    private DenseTensor<float>? _cachedTensor;
    protected virtual TimeSpan ModelIdleTimeout => TimeSpan.FromMinutes(1);
    private static readonly TimeSpan IdleCheckInterval = TimeSpan.FromSeconds(15);
    private CancellationTokenSource? _idleTimerCts;
    private long _lastUsedTimestamp = Stopwatch.GetTimestamp();
    private readonly object _idleLock = new();
    private SKBitmap? _scratchBitmap;
    private bool _disposed;

    protected OnnxTagServiceBase(OnnxWorkerClient? workerClient = null, bool enableInternalIdleUnload = true)
    {
        _workerClient = workerClient;
        _enableInternalIdleUnload = enableInternalIdleUnload;
    }

    protected string ModelDir => _modelDir;

    // === 内存诊断采样计数器 ===
    private int _preprocessCount;
    private int _inferenceCount;
    private const int MemSampleInterval = 100;

    public event Action<AutoTagProgress>? ProgressChanged;
    public virtual bool IsModelLoaded => _workerClient != null
        ? _workerClient.IsRunningGeneration(Volatile.Read(ref _workerLoadedGeneration)) && _tagNames.Length > 0
        : _session != null && _tagNames.Length > 0;
    public string[] TagNames => _tagNames;
    public int[] TagCategories => _tagCategories;

    protected virtual Task<long> LoadModelInWorkerAsync(string modelDir, CancellationToken ct)
        => throw new NotSupportedException($"{ModelSubDir} does not implement out-of-process worker loading.");

    // ==================== 模型加载 ====================

    public async Task LoadModelAsync(string modelDir, CancellationToken ct = default)
    {
        await _initLock.WaitAsync(ct);
        try
        {
            // 取消旧空闲定时器，防止它在加载期间或之后误释放新 session
            StopIdleTimer();

            if (_workerClient != null)
            {
                if (IsModelLoaded && string.Equals(_modelDir, modelDir, StringComparison.OrdinalIgnoreCase))
                    return;

                _modelDir = modelDir;
                Directory.CreateDirectory(_modelDir);

                var workerOnnxPath = Path.Combine(_modelDir, ModelFileName);
                var workerTagsPath = Path.Combine(_modelDir, TagsFileName);

                if (!File.Exists(workerOnnxPath))
                {
                    AppLogger.Info($"下载模型 {ModelRepo}/{ModelFileName} → {workerOnnxPath}");
                    await DownloadFileAsync($"{ModelRepo}/resolve/main/{ModelFileName}", workerOnnxPath, $"{ModelSubDir} 模型", ct);
                }
                if (!File.Exists(workerTagsPath))
                {
                    AppLogger.Info($"下载标签 {ModelRepo}/{TagsFileName} → {workerTagsPath}");
                    await DownloadFileAsync($"{ModelRepo}/resolve/main/{TagsFileName}", workerTagsPath, $"{ModelSubDir} 标签", ct);
                }

                ct.ThrowIfCancellationRequested();
                var (wTagNames, wTagCategories) = await Task.Run(() => ParseTagsCsv(workerTagsPath), ct);
                long gen = await LoadModelInWorkerAsync(_modelDir, ct).ConfigureAwait(false);
                _tagNames = wTagNames;
                _tagCategories = wTagCategories;
                _totalTagCount = wTagNames.Length;
                Volatile.Write(ref _workerLoadedGeneration, gen);

                int wEnabled = EnabledCategories == null
                    ? _totalTagCount
                    : _tagCategories.Count(c => EnabledCategories.Contains(c));
                AppLogger.Info($"模型 {ModelSubDir} (独立进程) 加载完成 tags={_totalTagCount} enabled={wEnabled}");
                ProgressChanged?.Invoke(new AutoTagProgress(0, 0,
                    $"[{ModelSubDir}] 已加载 (独立进程) 标签:{_totalTagCount} 启用:{wEnabled}"));
                return;
            }

            if (_session != null)
            {
                Volatile.Write(ref _lastUsedTimestamp, Stopwatch.GetTimestamp());
                EnsureIdleTimerStarted();
                return;
            }

            _modelDir = modelDir;
            Directory.CreateDirectory(_modelDir);

            var onnxPath = Path.Combine(_modelDir, ModelFileName);
            var tagsPath = Path.Combine(_modelDir, TagsFileName);

            if (!File.Exists(onnxPath))
            {
                AppLogger.Info($"下载模型 {ModelRepo}/{ModelFileName} → {onnxPath}");
                await DownloadFileAsync($"{ModelRepo}/resolve/main/{ModelFileName}", onnxPath, $"{ModelSubDir} 模型", ct);
            }
            if (!File.Exists(tagsPath))
            {
                var tagsRepoPath = ModelFileName.Contains('/')
                    ? $"{ModelRepo}/resolve/main/{TagsFileName}"
                    : $"{ModelRepo}/resolve/main/{TagsFileName}";
                AppLogger.Info($"下载标签 {ModelRepo}/{TagsFileName} → {tagsPath}");
                await DownloadFileAsync(tagsRepoPath, tagsPath, $"{ModelSubDir} 标签", ct);
            }

            AppLogger.Info($"创建 InferenceSession (CUDA): {onnxPath}");
            ct.ThrowIfCancellationRequested();
            // Finish reading the tag metadata before publishing a usable session.
            // A canceled cold search must not leave an initialized model with no tags.
            var (tagNames, tagCategories) = await Task.Run(() => ParseTagsCsv(tagsPath), ct);
            var session = await Task.Run(() => OnnxSessionFactory.Create(onnxPath, ModelSubDir), ct);
            string shape;
            try
            {
                ct.ThrowIfCancellationRequested();
                _inputName = session.InputNames[0];
                shape = $"[{string.Join(",", session.InputMetadata[_inputName].Dimensions)}]";

                var allOuts = session.OutputNames;
                _outputName = new[] { PreferredOutputName, "output", "prediction", "logits" }
                    .FirstOrDefault(name => name != null && allOuts.Contains(name)) ?? allOuts[0];
                AppLogger.Info($"模型 {ModelSubDir} 输出选择: '{_outputName}' (可用: [{string.Join(", ", allOuts)}])");

                _tagNames = tagNames;
                _tagCategories = tagCategories;
                _totalTagCount = tagNames.Length;
                Volatile.Write(ref _lastUsedTimestamp, Stopwatch.GetTimestamp());
                _session = session;
            }
            catch
            {
                session.Dispose();
                throw;
            }

            int enabledCount = EnabledCategories == null
                ? _totalTagCount
                : _tagCategories.Count(c => EnabledCategories.Contains(c));

            AppLogger.Info($"模型 {ModelSubDir} 加载完成 input={_inputName} shape={shape} tags={_totalTagCount} enabled={enabledCount}");
            Volatile.Write(ref _lastUsedTimestamp, Stopwatch.GetTimestamp());
            EnsureIdleTimerStarted();

            ProgressChanged?.Invoke(new AutoTagProgress(0, 0,
                $"[{ModelSubDir}] 已加载 输入:{_inputName} 形状:{shape} 标签:{_totalTagCount} 启用:{enabledCount}"));
        }
        finally { _initLock.Release(); }
    }

    // ==================== 推理 ====================

    public virtual async Task<List<TagPrediction>> PredictAsync(string imagePath, CancellationToken ct = default)
    {
        using var original = InferenceImageLoader.DecodeForInference(imagePath, InputSize * 2);
        if (original == null)
            return new List<TagPrediction>();
        return await PredictAsync(original, ct);
    }

    public virtual async Task<List<TagPrediction>> PredictAsync(SKBitmap original, CancellationToken ct = default)
    {
        if (_session == null)
            throw new InvalidOperationException($"{ModelSubDir}: Model not loaded");

        await _inferenceLock.WaitAsync(ct);
        try
        {
            var result = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                var tensor = Preprocess(original);
                if (tensor == null)
                {
                    return new List<TagPrediction>();
                }

                var inputs = new List<NamedOnnxValue>
                {
                    NamedOnnxValue.CreateFromTensor(_inputName, tensor)
                };

                // === 内存诊断：session.Run 前后（采样） ===
                int inferId = Interlocked.Increment(ref _inferenceCount);
                if (inferId % MemSampleInterval == 0)
                    AppLogger.Memory($"Inference.Run #{inferId} bitmap");

                using var results = _session.Run(inputs);
                var output = results.First(r => r.Name == _outputName);
                var probs = output.AsTensor<float>().ToArray();

                return Postprocess(probs, DefaultThreshold);
            }, ct);

            ResetIdleTimer();
            return result;
        }
        finally
        {
            _inferenceLock.Release();
        }
    }

    protected void ResetIdleTimer()
    {
        Volatile.Write(ref _lastUsedTimestamp, Stopwatch.GetTimestamp());
        EnsureIdleTimerStarted();
    }

    private void EnsureIdleTimerStarted()
    {
        if (!_enableInternalIdleUnload)
            return;

        var cts = Volatile.Read(ref _idleTimerCts);
        if (cts != null && !cts.IsCancellationRequested)
            return;

        lock (_idleLock)
        {
            if (_disposed || _session == null) return;
            if (_idleTimerCts == null || _idleTimerCts.IsCancellationRequested)
            {
                _idleTimerCts?.Dispose();
                _idleTimerCts = new CancellationTokenSource();
                var ct = _idleTimerCts.Token;
                _ = Task.Run(() => IdleCheckLoopAsync(ct), ct);
            }
        }
    }

    private void StopIdleTimer()
    {
        lock (_idleLock)
        {
            if (_idleTimerCts != null)
            {
                try
                {
                    _idleTimerCts.Cancel();
                    _idleTimerCts.Dispose();
                }
                catch { }
                _idleTimerCts = null;
            }
        }
    }

    private async Task IdleCheckLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(IdleCheckInterval);
        try
        {
            while (!ct.IsCancellationRequested && await timer.WaitForNextTickAsync(ct))
            {
                if (_session == null)
                    break;

                long lastUsed = Volatile.Read(ref _lastUsedTimestamp);
                if (Stopwatch.GetElapsedTime(lastUsed) >= ModelIdleTimeout)
                {
                    DisposeSession();
                    if (_session == null)
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[{ModelSubDir}] 空闲检查循环异常: {ex.Message}");
        }
    }

    public virtual void ReleaseSession()
    {
        StopIdleTimer();
        DisposeSession(force: true);
    }

    private void DisposeSession(bool force = false)
    {
        // 先获取推理锁，确保没有正在进行的推理使用 _session
        _inferenceLock.Wait();
        try
        {
            lock (_idleLock)
            {
                if (_disposed || _session == null) return;
                if (!force && Stopwatch.GetElapsedTime(Volatile.Read(ref _lastUsedTimestamp)) < ModelIdleTimeout)
                {
                    return;
                }

                AppLogger.Info($"[{ModelSubDir}] 释放 GPU 显存 force={force} idleLimitSeconds={ModelIdleTimeout.TotalSeconds:0}");
                _session.Dispose();
                _session = null;
                // 显式清空 Tensor 缓存，释放托管内存
                _cachedTensor = null;
                _scratchBitmap?.Dispose();
                _scratchBitmap = null;
                // 触发 GC 回收大对象
                GC.Collect(2, GCCollectionMode.Optimized, false);
                AppLogger.Memory($"[{ModelSubDir}] AfterIdleDispose");
            }
        }
        finally { _inferenceLock.Release(); }
    }

    // ==================== 预处理（NCHW + RGB + 归一化） ====================

    // ==================== 预处理（NCHW + RGB + 归一化） ====================

    protected virtual DenseTensor<float>? Preprocess(string imagePath)
    {
        using var original = InferenceImageLoader.DecodeForInference(imagePath, InputSize * 2);
        if (original == null) return null;
        return Preprocess(original, Path.GetFileName(imagePath));
    }

    public virtual DenseTensor<float>? Preprocess(SKBitmap original, string? logLabel = null)
    {
        int callId = Interlocked.Increment(ref _preprocessCount);
        bool sample = callId % MemSampleInterval == 0;
        if (sample) AppLogger.Memory($"Preprocess.Enter #{callId} {logLabel ?? "bitmap"}");

        try
        {
            var resized = DrawToModelBitmap(original, InputSize, PreserveAspectRatio);

            // NCHW tensor: [1, 3, InputSize, InputSize] — reused across inferences
            if (_cachedTensor == null)
                _cachedTensor = new DenseTensor<float>(new[] { 1, 3, InputSize, InputSize });
            var tensor = _cachedTensor;

            Inference.TensorWriters.WriteNchwRgbNormalized(resized, tensor, InputSize, Mean, Std);

            // 记录大对象分配，用于内存压力监控
            MemoryPressureMonitor.RecordAllocation();

            if (sample) AppLogger.Memory($"Preprocess.Exit #{callId}");
            return tensor;
        }
        catch (Exception ex)
        {
            AppLogger.Error($"Preprocess exception: {ex.Message}");
            return null;
        }
    }

    // ==================== 后处理 ====================

    protected virtual List<TagPrediction> Postprocess(float[] probs, double threshold)
    {
        var results = new List<TagPrediction>();
        int catSkipped = 0, thresSkipped = 0;
        for (int i = 0; i < probs.Length && i < _tagNames.Length; i++)
        {
            if (EnabledCategories != null && !EnabledCategories.Contains(_tagCategories[i]))
            {
                catSkipped++;
                continue;
            }

            float prob = probs[i];
            if (NeedsSigmoid)
                prob = 1.0f / (1.0f + MathF.Exp(-prob));  // logit → probability

            if (prob >= threshold)
                results.Add(new TagPrediction(_tagNames[i], prob));
            else
                thresSkipped++;
        }
        results.Sort((a, b) => b.Confidence.CompareTo(a.Confidence));

        if (MaxResults > 0 && results.Count > MaxResults)
            results = results.Take(MaxResults).ToList();

        if (results.Count == 0)
        {
        }
        return results;
    }

    // ==================== 标签 CSV 解析 ====================

    protected virtual (string[] names, int[] categories) ParseTagsCsv(string csvPath)
    {
        try
        {
            var names = new List<string>();
            var categories = new List<int>();
            int tagIdIdx = CsvTagIdIndex;
            int catIdx = CsvCategoryIndex;
            int nameIdx = tagIdIdx + 1;  // name 紧跟在 tag_id 后面

            using var reader = new StreamReader(csvPath, System.Text.Encoding.GetEncoding(936));
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                var parts = line.Split(',');
                if (parts.Length <= Math.Max(tagIdIdx, catIdx)) continue;
                if (!int.TryParse(parts[tagIdIdx], out _)) continue;  // header or invalid

                var name = parts[nameIdx].Trim('"');

                if (!int.TryParse(parts[catIdx], out var cat))
                    cat = -1;

                names.Add(name);
                categories.Add(cat);
            }

            var distinctCats = categories.Distinct().OrderBy(c => c).ToArray();
            AppLogger.Info($"解析标签 CSV: {csvPath} tagIdIdx={tagIdIdx} catIdx={catIdx} tags={names.Count} categories=[{string.Join(",", distinctCats)}]");
            return (names.ToArray(), categories.ToArray());
        }
        catch (Exception ex)
        {
            AppLogger.Error($"解析标签 CSV 失败: {csvPath} err={ex.Message} stack={ex.StackTrace}");
            throw;
        }
    }

    // ==================== 图像预处理辅助 ====================

    private SKBitmap DrawToModelBitmap(SKBitmap src, int targetSize, bool preserveAspectRatio)
    {
        var target = GetScratchBitmap(targetSize);
        target.Erase(preserveAspectRatio ? SKColors.Black : SKColors.White);

        var dest = GetDestinationRect(src.Width, src.Height, targetSize);
        using var canvas = new SKCanvas(target);
        using var paint = new SKPaint { IsAntialias = false };
        canvas.DrawBitmap(src, dest, paint);
        return target;
    }

    private SKBitmap GetScratchBitmap(int targetSize)
    {
        if (_scratchBitmap == null ||
            _scratchBitmap.Width != targetSize ||
            _scratchBitmap.Height != targetSize ||
            _scratchBitmap.ColorType != SKColorType.Rgba8888)
        {
            _scratchBitmap?.Dispose();
            _scratchBitmap = new SKBitmap(targetSize, targetSize, SKColorType.Rgba8888, SKAlphaType.Opaque);
        }

        return _scratchBitmap;
    }

    private static SKRect GetDestinationRect(int width, int height, int targetSize)
    {
        int maxDim = Math.Max(width, height);
        float scale = (float)targetSize / maxDim;
        float drawW = width * scale;
        float drawH = height * scale;
        return new SKRect((targetSize - drawW) / 2f, (targetSize - drawH) / 2f,
            (targetSize + drawW) / 2f, (targetSize + drawH) / 2f);
    }

    // ==================== 下载 ====================

    private async Task DownloadFileAsync(string repoFile, string destPath, string label, CancellationToken ct)
    {
        var url = $"https://huggingface.co/{repoFile}";
        AppLogger.Info($"开始下载: {url}");
        try
        {
            using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            var totalBytes = response.Content.Headers.ContentLength ?? -1;

            using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var fs = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None);

            var buffer = new byte[8192];
            long totalRead = 0;
            int read;
            int reportStep = 0;

            while ((read = await stream.ReadAsync(buffer, ct)) > 0)
            {
                await fs.WriteAsync(buffer.AsMemory(0, read), ct);
                totalRead += read;
                if (++reportStep % 100 == 0 && totalBytes > 0)
                {
                    ProgressChanged?.Invoke(new AutoTagProgress(
                        (int)(totalRead / 1024 / 1024), (int)(totalBytes / 1024 / 1024),
                        $"下载{label}... {totalRead / 1024 / 1024}/{totalBytes / 1024 / 1024} MB"));
                }
            }
            AppLogger.Info($"下载完成: {destPath} size={totalRead} bytes");
        }
        catch (Exception ex)
        {
            AppLogger.Error($"下载失败: {url} err={ex.Message}");
            throw;
        }
    }

    // ==================== Dispose ====================

    public virtual void Dispose()
    {
        lock (_idleLock)
        {
            if (_disposed) return;
            _disposed = true;

            _idleTimerCts?.Cancel();
            _idleTimerCts?.Dispose();
            _idleTimerCts = null;
        }

        AppLogger.Info($"Dispose {ModelSubDir}");

        // 2. Wait for any in-flight inference to finish before touching _session
        _inferenceLock.Wait();
        try
        {
            lock (_idleLock)
            {
                _session?.Dispose();
                _session = null;
                // 显式清空 Tensor 缓存，释放托管内存
                _cachedTensor = null;
                _scratchBitmap?.Dispose();
                _scratchBitmap = null;
            }
        }
        finally
        {
            _inferenceLock.Release();
        }

        _inferenceLock.Dispose();
        _initLock.Dispose();

        // 触发 GC 回收释放的资源
        GC.Collect(2, GCCollectionMode.Optimized, false);
    }
}
