using SkiaSharp;
using ImageManager.Infrastructure.Imaging;
using System.Collections.Concurrent;
using ImageManager.Common.Helpers;
using ImageManager.Core.Models;
using ImageManager.Core.Services;


namespace ImageManager.Infrastructure.Services;

/// <summary>
/// 模式 B：双模型打标服务。
/// WD → Rating 分级；PixAI → general/character 标签和 embedding。
/// 画师识别使用 PixAI embedding 与本地画师库匹配。
/// </summary>
public class EnsembleTagService : IEnsembleTagService, IDisposable
{
    private readonly WdRatingService _wd;
    private readonly PixaiTagService _pixai;
    private readonly TagResultMerger _merger;
    private readonly ChineseTagLibrary _chineseLib;
    private readonly ArtistEmbeddingStore _artistStore;
    private readonly CharacterEmbeddingStore _characterStore;
    private readonly WorkspaceStoragePaths? _storagePaths;
    private MergeConfig _mergeConfig = new();
    public TagMode Mode => TagMode.Ensemble;
    public bool IsModelLoaded => _wd.IsLoaded && _pixai.IsModelLoaded;

    // === 内存诊断采样计数器 ===
    private int _predictCount;
    private const int MemSampleInterval = 50;
    private const double ParallelPrivLimitMB = 6500;

    public event Action<AutoTagProgress>? ProgressChanged;

    public EnsembleTagService(
        WdRatingService wd,
        PixaiTagService pixai,
        TagResultMerger merger,
        ChineseTagLibrary chineseLib,
        ArtistEmbeddingStore artistStore,
        CharacterEmbeddingStore characterStore,
        WorkspaceStoragePaths? storagePaths = null)
    {
        _wd = wd;
        _pixai = pixai;
        _merger = merger;
        _chineseLib = chineseLib;
        _artistStore = artistStore;
        _characterStore = characterStore;
        _storagePaths = storagePaths;

        _pixai.ProgressChanged += p => ProgressChanged?.Invoke(p);
    }

    public void Configure(MergeConfig config)
    {
        _mergeConfig = config;
        AppLogger.Info($"Ensemble 配置: maxTags={config.MaxTags} thresholds={string.Join(",", config.TagThresholds.Select(kv => $"{kv.Key}={kv.Value}"))}");
    }

    public async Task LoadModelAsync(string modelsRootDir, CancellationToken ct = default)
    {
        AppLogger.Info("=== 模式 B: 双模型打标 加载开始 ===");

        _pixai.SetEnsembleMode();

        // 双模型并行加载
        var wdTask = _wd.LoadAsync(Path.Combine(modelsRootDir, "wd14"), ct);
        var pixaiTask = _pixai.LoadModelAsync(Path.Combine(modelsRootDir, "pixai"), ct);

        await Task.WhenAll(wdTask, pixaiTask);

        // 加载中文标签库
        _chineseLib.LoadFromModelCsv("pixai", Path.Combine(modelsRootDir, "pixai", "selected_tags.csv"));

        // 加载自定义画师/角色嵌入库（沙盒模式下严格指向沙盒自有 CustomStoresDirectory，不读取共享预训练模型目录中的主库文件）
        var customStoresRoot = ResolveCustomStoresRoot(modelsRootDir);
        LoadCustomRecognitionStores(customStoresRoot);

        AppLogger.Info($"=== 模式 B 加载完成 wd={_wd.IsLoaded} pixai={_pixai.IsModelLoaded} zhTags={_chineseLib.Count} artists={_artistStore.Count} characters={_characterStore.Count} ===");
    }

    internal string ResolveCustomStoresRoot(string modelsRootDir) =>
        _storagePaths?.CustomStoresDirectory ?? modelsRootDir;

    internal void LoadCustomRecognitionStores(string customStoresRoot)
    {
        var artistStoreDir = Path.Combine(customStoresRoot, "artist_store");
        var artistDbPath = Path.Combine(customStoresRoot, "artist_embeddings.bin");
        try
        {
            if (Directory.Exists(artistStoreDir))
                _artistStore.LoadVersioned(artistStoreDir);
            if (_artistStore.Count == 0 && File.Exists(artistDbPath))
                _artistStore.Load(artistDbPath);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"加载画师嵌入库异常（不影响常规打标）: {ex.Message}");
        }

        _chineseLib.LoadArtistNames(Path.Combine(customStoresRoot, "artist_names.txt"));

        var characterStoreDir = Path.Combine(customStoresRoot, "character_store");
        if (Directory.Exists(characterStoreDir))
            _characterStore.LoadVersioned(characterStoreDir);
        if (_characterStore.Count == 0)
            _characterStore.Load(Path.Combine(customStoresRoot, "character_embeddings.bin"));
    }

    public async Task<SystemRating> PredictRatingAsync(string imagePath, CancellationToken ct = default)
        => await _wd.PredictRatingAsync(imagePath, ct);

    public async Task<List<TagPrediction>> PredictAsync(string imagePath, CancellationToken ct = default)
    {
        var result = await PredictWithSourcesAsync(imagePath, ct);
        // artist 已在 PredictWithSourcesAsync 中插入 MergedTags 首位
        return result.MergedTags;
    }

    public async Task<EnsembleResult> PredictWithSourcesAsync(string imagePath, CancellationToken ct = default)
    {
        using var original = InferenceImageLoader.DecodeForInference(imagePath, 896);
        if (original == null)
        {
            return new EnsembleResult(SystemRating.Unknown, new List<TagPrediction>(), new Dictionary<string, List<TagPrediction>>());
        }
        return await PredictWithSourcesAsync(original, Path.GetFileName(imagePath), ct);
    }

    public async Task<EnsembleResult> PredictWithSourcesAsync(SKBitmap original, string fileName, CancellationToken ct = default)
    {
        int callId = Interlocked.Increment(ref _predictCount);
        bool sample = callId % MemSampleInterval == 0;

        bool useParallel = ShouldRunParallel();
        if (sample)
            AppLogger.Memory($"Ensemble#{callId}.Start mode={(useParallel ? "Parallel" : "Sequential")} {fileName}");

        SystemRating rating;
        List<TagPrediction> pixaiPreds;
        float[]? embedding;
        if (useParallel)
        {
            var ratingTask = _wd.PredictRatingAsync(original, ct);
            var pixaiTask = _pixai.PredictWithEmbeddingAsync(original, ct);
            await Task.WhenAll(ratingTask, pixaiTask);
            rating = ratingTask.Result;
            (pixaiPreds, embedding) = pixaiTask.Result;
            if (sample) AppLogger.Memory($"Ensemble#{callId}.AfterParallel {fileName}");
        }
        else
        {
            rating = await _wd.PredictRatingAsync(original, ct);
            if (sample) AppLogger.Memory($"Ensemble#{callId}.AfterRating {fileName}");

            (pixaiPreds, embedding) = await _pixai.PredictWithEmbeddingAsync(original, ct);
            if (sample) AppLogger.Memory($"Ensemble#{callId}.AfterPixai {fileName}");
        }

        // 画师识别已迁移至 Kaloscope 3.0（256d + 44k 独立流程），此处不再使用 PixAI 1024d 向量匹配画师。
        IReadOnlyList<(string CharacterName, double Similarity)> characterMatches =
            Array.Empty<(string CharacterName, double Similarity)>();
        if (embedding != null &&
            _mergeConfig.EnableCharacterRecognition &&
            _characterStore.Count > 0)
        {
            var maxMatches = Math.Clamp(_mergeConfig.CharacterMaxMatchesPerImage, 1, 5);
            characterMatches = _characterStore.SearchTop(
                embedding,
                _mergeConfig.CharacterMatchThreshold,
                maxMatches);
        }

        var sourceTags = new Dictionary<string, List<TagPrediction>>
        {
            ["pixai"] = pixaiPreds
        };

        var merged = _merger.Merge(sourceTags, _mergeConfig);

        // WD Rating 分级标签插入首位
        var ratingNames = new[] { "general", "sensitive", "questionable", "explicit" };
        var ratingCnNames = new[] { "全年龄", "敏感", "大尺度", "R18" };
        int rIdx = (int)rating;
        if (rIdx >= 0 && rIdx < 4)
        {
            merged.Insert(0, new TagPrediction(ratingNames[rIdx], 1.0)
            {
                ChineseName = ratingCnNames[rIdx],
                SourceModels = new List<string> { "wd" }
            });
        }

        // 角色匹配结果追加到标签列表
        int insertIndex = rIdx >= 0 && rIdx < 4 ? 1 : 0;

        foreach (var match in characterMatches)
        {
            if (ContainsTag(merged, match.CharacterName))
                continue;

            merged.Insert(insertIndex, new TagPrediction(match.CharacterName, match.Similarity)
            {
                ChineseName = match.CharacterName,
                SourceModels = new List<string> { "character_embedding" }
            });
            insertIndex++;
        }

        return new EnsembleResult(rating, merged, sourceTags)
        {
            Embedding = embedding
        };
    }

    private static bool ContainsTag(IEnumerable<TagPrediction> tags, string name)
    {
        return tags.Any(t =>
            string.Equals(t.TagName, name, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(t.ChineseName, name, StringComparison.OrdinalIgnoreCase));
    }

    private static bool ShouldRunParallel()
    {
        var level = MemoryPressureMonitor.Current;
        if (level >= MemoryPressureMonitor.PressureLevel.High)
            return false;

        return MemoryPressureMonitor.CommitChargeMB < ParallelPrivLimitMB;
    }

    public IReadOnlyList<ModelStatus> GetModelStatuses()
    {
        return new List<ModelStatus>
        {
            new("wd", _wd.IsLoaded, "swinv2-v3", 4),
            new("pixai", _pixai.IsModelLoaded, "v0.9", _pixai.TagNames.Length)
        };
    }

    public void Dispose()
    {
        _pixai?.Dispose();
        _wd?.Dispose();
        _chineseLib?.Clear();
        _artistStore?.Clear();
        AppLogger.Info("EnsembleTagService Disposed");
    }
}
