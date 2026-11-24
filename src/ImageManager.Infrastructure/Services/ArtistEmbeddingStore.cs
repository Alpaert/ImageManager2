using System;
using System.Collections.Generic;
using System.IO;
using ImageManager.Common.Helpers;
using ImageManager.Core.Models;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Services.Inference;

namespace ImageManager.Infrastructure.Services;

/// <summary>
/// 画师嵌入向量存储。每个画师存储一个 256 维 Kaloscope 风格嵌入（多张参考图 L2 归一化后取均值）。
/// 搜索时用余弦相似度（支持 Top-1 + Margin）找最近的画师。
/// 持久化到二进制文件，支持版本化快照发布与原子替换。
/// </summary>
public class ArtistEmbeddingStore : IArtistEmbeddingStore
{
    private volatile ArtistStoreSnapshot _snapshot;
    private readonly object _writeLock = new();
    private readonly int _embeddingDim;

    public ArtistStoreSnapshot CurrentSnapshot => _snapshot;
    public int Count => _snapshot.Artists.Count;
    public int ExpectedEmbeddingDim => _embeddingDim;
    public int LoadedEmbeddingDim => _snapshot.EmbeddingDim;
    public bool IsDimensionCompatible
    {
        get
        {
            var snap = _snapshot;
            return snap.Artists.Count == 0 || snap.EmbeddingDim == _embeddingDim;
        }
    }
    public bool IsLegacyDimensionMismatch
    {
        get
        {
            var snap = _snapshot;
            return snap.Artists.Count > 0 && snap.EmbeddingDim != _embeddingDim;
        }
    }
    public IReadOnlyDictionary<string, float[]> Artists => _snapshot.Artists;

    public ArtistEmbeddingStore(int embeddingDim = KaloscopeArtistConstants.EmbeddingDim)
    {
        _embeddingDim = embeddingDim;
        _snapshot = new ArtistStoreSnapshot(
            "empty",
            new Dictionary<string, float[]>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase),
            embeddingDim);
    }

    /// <summary>原子切换内存快照</summary>
    public void SwapSnapshot(ArtistStoreSnapshot newSnapshot)
    {
        _snapshot = newSnapshot ?? throw new ArgumentNullException(nameof(newSnapshot));
        AppLogger.Info($"画师嵌入库快照已原子替换: version={newSnapshot.VersionId} count={newSnapshot.Artists.Count}");
    }

    /// <summary>获取画师的参考图数量，-1 表示未知（旧格式）</summary>
    public int GetImageCount(string artistName)
        => _snapshot.ImageCounts.TryGetValue(artistName, out var c) ? c : -1;

    public void Clear()
    {
        lock (_writeLock)
        {
            _snapshot = new ArtistStoreSnapshot(
                Guid.NewGuid().ToString("N"),
                new Dictionary<string, float[]>(StringComparer.OrdinalIgnoreCase),
                new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase),
                _embeddingDim);
        }
    }

    /// <summary>移除画师</summary>
    public void Remove(string artistName)
    {
        lock (_writeLock)
        {
            var snap = _snapshot;
            var newArtists = new Dictionary<string, float[]>(snap.Artists, StringComparer.OrdinalIgnoreCase);
            var newCounts = new Dictionary<string, int>(snap.ImageCounts, StringComparer.OrdinalIgnoreCase);
            newArtists.Remove(artistName);
            newCounts.Remove(artistName);
            _snapshot = new ArtistStoreSnapshot(
                Guid.NewGuid().ToString("N"),
                newArtists,
                newCounts,
                newArtists.Count > 0 ? snap.EmbeddingDim : _embeddingDim);
        }
    }

    /// <summary>添加或更新画师嵌入（多张图调用此方法后自动取均值）</summary>
    public void Add(string artistName, float[] embedding, int imageCount = 1)
    {
        if (embedding == null || embedding.Length != _embeddingDim)
        {
            AppLogger.Warn($"嵌入维度不匹配: expected={_embeddingDim} got={embedding?.Length ?? 0}");
            return;
        }

        lock (_writeLock)
        {
            var snap = _snapshot;
            var canInherit = snap.EmbeddingDim == _embeddingDim;
            var newArtists = canInherit
                ? new Dictionary<string, float[]>(snap.Artists, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, float[]>(StringComparer.OrdinalIgnoreCase);
            var newCounts = canInherit
                ? new Dictionary<string, int>(snap.ImageCounts, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            if (newArtists.TryGetValue(artistName, out var existing) && existing.Length == _embeddingDim)
            {
                var updated = new float[_embeddingDim];
                Array.Copy(existing, updated, _embeddingDim);
                float factor = (float)imageCount / (imageCount + 1);
                for (int i = 0; i < _embeddingDim; i++)
                    updated[i] = updated[i] * factor + embedding[i] / (imageCount + 1);
                EmbeddingMath.Normalize(updated);
                newArtists[artistName] = updated;
            }
            else
            {
                var copy = new float[_embeddingDim];
                Array.Copy(embedding, copy, _embeddingDim);
                EmbeddingMath.Normalize(copy);
                newArtists[artistName] = copy;
            }
            newCounts[artistName] = imageCount;

            _snapshot = new ArtistStoreSnapshot(
                Guid.NewGuid().ToString("N"),
                newArtists,
                newCounts,
                _embeddingDim);
        }
    }

    /// <summary>余弦相似度搜索，返回最匹配的画师及相似度。查询全程持有独立快照引用，不受并发替换影响。</summary>
    public (string artistName, double similarity)? Search(float[] queryEmbedding, double minSimilarity = 0.6)
    {
        if (queryEmbedding == null)
            return null;

        var snap = _snapshot;
        var artists = snap.Artists;
        if (artists.Count == 0 || snap.EmbeddingDim != _embeddingDim || queryEmbedding.Length != snap.EmbeddingDim)
            return null;

        var normalized = new float[queryEmbedding.Length];
        Array.Copy(queryEmbedding, normalized, queryEmbedding.Length);
        EmbeddingMath.Normalize(normalized);

        string? bestArtist = null;
        double bestSim = double.NegativeInfinity;

        foreach (var (artistName, emb) in artists)
        {
            if (emb == null || emb.Length != snap.EmbeddingDim)
                continue;

            double sim = EmbeddingMath.Dot(normalized, emb);
            if (sim > bestSim)
            {
                bestSim = sim;
                bestArtist = artistName;
            }
        }

        if (bestArtist == null || bestSim < minSimilarity)
            return null;

        return (bestArtist, bestSim);
    }

    /// <summary>
    /// Top-1 + Margin 余弦相似度搜索。仅当快照与期望维度兼容、Top-1 相似度不低于 <paramref name="minSimilarity"/>
    /// 且 Top-1 与 Top-2 的差值不低于 <paramref name="minMargin"/>（单画师库时默认通过 Margin 校验）时返回匹配结果。
    /// </summary>
    public ArtistStoreSearchMatch? SearchWithMargin(
        ReadOnlySpan<float> queryEmbedding,
        double minSimilarity,
        double minMargin)
    {
        var snap = _snapshot;
        var artists = snap.Artists;
        if (artists.Count == 0 || snap.EmbeddingDim != _embeddingDim || queryEmbedding.Length != snap.EmbeddingDim)
            return null;

        Span<float> normalized = queryEmbedding.Length <= 1024
            ? stackalloc float[queryEmbedding.Length]
            : new float[queryEmbedding.Length];
        queryEmbedding.CopyTo(normalized);
        EmbeddingMath.Normalize(normalized);

        string? bestArtist = null;
        double bestSim = double.NegativeInfinity;
        double secondSim = double.NegativeInfinity;
        int validCount = 0;

        foreach (var (artistName, emb) in artists)
        {
            if (emb == null || emb.Length != snap.EmbeddingDim)
                continue;

            validCount++;
            double sim = EmbeddingMath.Dot(normalized, emb);
            if (sim > bestSim)
            {
                secondSim = bestSim;
                bestSim = sim;
                bestArtist = artistName;
            }
            else if (sim > secondSim)
            {
                secondSim = sim;
            }
        }

        if (bestArtist == null || validCount == 0)
            return null;

        bool isSingleArtist = validCount == 1;
        double margin = isSingleArtist ? double.PositiveInfinity : bestSim - secondSim;
        if (bestSim < minSimilarity || margin < minMargin)
            return null;

        return new ArtistStoreSearchMatch(
            bestArtist,
            bestSim,
            isSingleArtist ? 0.0 : secondSim,
            isSingleArtist ? bestSim : bestSim - secondSim);
    }

    /// <summary>保存当前快照到二进制文件（含 imageCount，格式 v2）</summary>
    public void Save(string path)
    {
        var snap = _snapshot;
        SaveSnapshotToFile(snap, path);
    }

    public static void SaveSnapshotToFile(ArtistStoreSnapshot snapshot, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var bw = new BinaryWriter(fs);

        bw.Write(2);                    // format version
        bw.Write(snapshot.Artists.Count);
        bw.Write(snapshot.EmbeddingDim);

        var copy = new float[snapshot.EmbeddingDim];
        foreach (var (name, emb) in snapshot.Artists)
        {
            bw.Write(name);
            bw.Write(snapshot.ImageCounts.GetValueOrDefault(name, 1));
            Array.Copy(emb, copy, snapshot.EmbeddingDim);
            EmbeddingMath.Normalize(copy);
            for (int i = 0; i < snapshot.EmbeddingDim; i++)
                bw.Write(copy[i]);
        }

        AppLogger.Info($"画师嵌入库快照已保存: {path} version={snapshot.VersionId} artists={snapshot.Artists.Count}");
    }

    /// <summary>从二进制文件加载快照并原子替换当前内存对象（兼容 v1 旧格式）</summary>
    public void Load(string path)
    {
        if (!File.Exists(path))
        {
            AppLogger.Warn($"画师嵌入库文件不存在: {path}，将使用空库");
            return;
        }

        try
        {
            var snap = LoadSnapshotFromFile(path);
            SwapSnapshot(snap);
            LogLegacyMismatchIfNeeded(snap);
            AppLogger.Info($"画师嵌入库已加载: {path} artists={snap.Artists.Count} dim={snap.EmbeddingDim}");
        }
        catch (Exception ex)
        {
            AppLogger.Error($"加载画师嵌入库失败: {path} error={ex.Message}");
            throw;
        }
    }

    public static ArtistStoreSnapshot LoadSnapshotFromFile(string path, string? versionId = null)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"画师库文件未找到: {path}", path);

        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var br = new BinaryReader(fs);

        int first = br.ReadInt32();
        int count, dim, version;
        if (first == 2)
        {
            version = 2;
            count = br.ReadInt32();
            dim = br.ReadInt32();
        }
        else
        {
            version = 1;
            count = first;
            dim = br.ReadInt32();
        }

        var artists = new Dictionary<string, float[]>(count, StringComparer.OrdinalIgnoreCase);
        var counts = new Dictionary<string, int>(count, StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < count; i++)
        {
            var name = br.ReadString();
            int imgCount = -1;
            if (version >= 2)
                imgCount = br.ReadInt32();

            var emb = new float[dim];
            for (int j = 0; j < dim; j++)
                emb[j] = br.ReadSingle();
            EmbeddingMath.Normalize(emb);
            artists[name] = emb;
            counts[name] = imgCount;
        }

        return new ArtistStoreSnapshot(versionId ?? Path.GetFileName(path), artists, counts, dim);
    }

    /// <summary>
    /// 支持从版本化目录加载：先检查 current.version 指针文件，再加载对应版本；若指针不存在或损坏则优雅回退。
    /// </summary>
    public void LoadVersioned(string storeDir)
    {
        if (!Directory.Exists(storeDir))
        {
            AppLogger.Warn($"画师版本库目录不存在: {storeDir}");
            return;
        }

        var pointerFile = Path.Combine(storeDir, "current.version");
        if (File.Exists(pointerFile))
        {
            try
            {
                var activeVersion = File.ReadAllText(pointerFile).Trim();
                if (!string.IsNullOrEmpty(activeVersion))
                {
                    var versionBin = Path.Combine(storeDir, activeVersion, "artist_embeddings.bin");
                    if (File.Exists(versionBin))
                    {
                        var snap = LoadSnapshotFromFile(versionBin, activeVersion);
                        SwapSnapshot(snap);
                        LogLegacyMismatchIfNeeded(snap);
                        AppLogger.Info($"画师嵌入库版本指针加载成功: version={activeVersion} artists={snap.Artists.Count}");
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"读取画师当前版本指针失败: {ex.Message}，尝试回退历史版本或旧格式");
            }
        }

        // 回退检查：检查最新的 v_* 目录
        try
        {
            var versionDirs = Directory.GetDirectories(storeDir, "v_*")
                .OrderByDescending(d => Directory.GetCreationTimeUtc(d))
                .ToList();

            foreach (var vDir in versionDirs)
            {
                var bin = Path.Combine(vDir, "artist_embeddings.bin");
                if (File.Exists(bin))
                {
                    try
                    {
                        var vName = Path.GetFileName(vDir);
                        var snap = LoadSnapshotFromFile(bin, vName);
                        SwapSnapshot(snap);
                        LogLegacyMismatchIfNeeded(snap);
                        AppLogger.Info($"回退并成功加载有效历史版本: {vName}");
                        return;
                    }
                    catch { }
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"回退扫描历史版本异常: {ex.Message}");
        }

        // 最终回退：检查 storeDir/artist_embeddings.bin 或父级
        var rootBin = Path.Combine(storeDir, "artist_embeddings.bin");
        if (File.Exists(rootBin))
        {
            Load(rootBin);
        }
    }

    private void LogLegacyMismatchIfNeeded(ArtistStoreSnapshot snap)
    {
        if (snap.Artists.Count > 0 && snap.EmbeddingDim != _embeddingDim)
        {
            AppLogger.Warn($"检测到旧版 {snap.EmbeddingDim} 维画师库（当前期望 {_embeddingDim} 维），已暂停匹配，请在画师嵌入库工具中一键重建");
        }
    }

    private static double CosineSimilarity(float[] a, float[] b) => EmbeddingMath.CosineSimilarity(a, b);

    private static void Normalize(float[] v) => EmbeddingMath.Normalize(v);
}
