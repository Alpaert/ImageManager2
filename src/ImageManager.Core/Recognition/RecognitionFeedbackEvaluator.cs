using System.Numerics;

namespace ImageManager.Core.Recognition;

/// <summary>
/// Pure-math stateless engine for per-entry leave-one-out threshold calibration and
/// Three-Lock Guarded Negative Cache evaluation (Gray-Zone Gating, Positive Leak Guard,
/// and Relative-Margin Rejection).
/// </summary>
public static class RecognitionFeedbackEvaluator
{
    public const double MinCustomThreshold = 0.10;
    public const double MaxCustomThreshold = 0.95;
    public const double DefaultLeakGuardFallback = 0.82;

    /// <summary>
    /// Computes SIMD-accelerated dot product between two equal-length vectors.
    /// </summary>
    public static float Dot(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        if (a.Length != b.Length)
            throw new ArgumentException($"Vector length mismatch: a={a.Length}, b={b.Length}");

        int length = a.Length;
        int width = Vector<float>.Count;
        int step = width * 2;
        int limit2 = length - step;
        int limit = length - width;

        var acc0 = Vector<float>.Zero;
        var acc1 = Vector<float>.Zero;
        int i = 0;

        while (i <= limit2)
        {
            acc0 += new Vector<float>(a.Slice(i, width)) * new Vector<float>(b.Slice(i, width));
            acc1 += new Vector<float>(a.Slice(i + width, width)) * new Vector<float>(b.Slice(i + width, width));
            i += step;
        }

        var acc = acc0 + acc1;
        while (i <= limit)
        {
            acc += new Vector<float>(a.Slice(i, width)) * new Vector<float>(b.Slice(i, width));
            i += width;
        }

        float sum = Vector.Dot(acc, Vector<float>.One);
        while (i < length)
        {
            sum += a[i] * b[i];
            i++;
        }

        return sum;
    }

    /// <summary>
    /// Returns an L2-normalized copy of <paramref name="source"/>, or null if zero-norm.
    /// </summary>
    public static float[]? NormalizeCopy(ReadOnlySpan<float> source)
    {
        if (source.IsEmpty)
            return null;

        float normSq = Dot(source, source);
        float norm = MathF.Sqrt(normSq);
        if (norm <= 1e-10f || float.IsNaN(norm) || float.IsInfinity(norm))
            return null;

        var result = new float[source.Length];
        float invNorm = 1.0f / norm;
        int width = Vector<float>.Count;
        int limit = source.Length - width;
        var invVec = new Vector<float>(invNorm);
        int i = 0;

        while (i <= limit)
        {
            (new Vector<float>(source.Slice(i, width)) * invVec).CopyTo(result.AsSpan(i, width));
            i += width;
        }

        while (i < source.Length)
        {
            result[i] = source[i] * invNorm;
            i++;
        }

        return result;
    }

    /// <summary>
    /// Computes normalized centroid of a set of already-normalized vectors.
    /// </summary>
    public static float[]? ComputeNormalizedCentroid(IReadOnlyList<float[]> normalizedVectors)
    {
        if (normalizedVectors == null || normalizedVectors.Count == 0)
            return null;

        int dim = normalizedVectors[0].Length;
        if (dim <= 0)
            return null;

        var sum = new double[dim];
        int valid = 0;
        for (int i = 0; i < normalizedVectors.Count; i++)
        {
            var v = normalizedVectors[i];
            if (v == null || v.Length != dim)
                continue;
            for (int d = 0; d < dim; d++)
                sum[d] += v[d];
            valid++;
        }

        if (valid == 0)
            return null;

        double normSq = 0;
        for (int d = 0; d < dim; d++)
            normSq += sum[d] * sum[d];
        double norm = Math.Sqrt(normSq);
        if (norm <= 1e-12)
            return null;

        var centroid = new float[dim];
        for (int d = 0; d < dim; d++)
            centroid[d] = (float)(sum[d] / norm);
        return centroid;
    }

    /// <summary>
    /// Computes exact O(N*D) leave-one-out cosine similarity distribution across positive samples.
    /// Uses double-precision cumulative sums to avoid cancellation drift on large sample counts.
    /// </summary>
    public static PositiveLooStats ComputePositiveLooStats(IReadOnlyList<float[]> normalizedPositives)
    {
        if (normalizedPositives == null || normalizedPositives.Count == 0)
            return PositiveLooStats.Empty;

        int dim = normalizedPositives[0].Length;
        if (dim <= 0)
            return PositiveLooStats.Empty;

        var valid = new List<float[]>(normalizedPositives.Count);
        var totalSum = new double[dim];
        for (int i = 0; i < normalizedPositives.Count; i++)
        {
            var v = normalizedPositives[i];
            if (v == null || v.Length != dim)
                continue;
            valid.Add(v);
            for (int d = 0; d < dim; d++)
                totalSum[d] += v[d];
        }

        int n = valid.Count;
        if (n < 2)
            return new PositiveLooStats(n, false, 0, 0, 0, 0, 0, 0);

        var looSims = new double[n];
        for (int i = 0; i < n; i++)
        {
            var p = valid[i];
            double dotWithLooSum = 0;
            double looNormSq = 0;
            for (int d = 0; d < dim; d++)
            {
                double looComponent = totalSum[d] - p[d];
                dotWithLooSum += p[d] * looComponent;
                looNormSq += looComponent * looComponent;
            }

            double looNorm = Math.Sqrt(looNormSq);
            looSims[i] = looNorm > 1e-12
                ? Math.Clamp(dotWithLooSum / looNorm, -1.0, 1.0)
                : 0.0;
        }

        Array.Sort(looSims);

        return new PositiveLooStats(
            SampleCount: n,
            HasEnoughSamples: n >= 3,
            P05: ComputePercentile(looSims, 0.05),
            P10: ComputePercentile(looSims, 0.10),
            Median: ComputePercentile(looSims, 0.50),
            P80: ComputePercentile(looSims, 0.80),
            Min: looSims[0],
            Max: looSims[n - 1]);
    }

    /// <summary>
    /// Computes linear-interpolated percentile (matching NumPy's default linear method) on a sorted array.
    /// </summary>
    public static double ComputePercentile(IReadOnlyList<double> sortedValues, double quantile)
    {
        if (sortedValues.Count == 0)
            return 0.0;
        if (sortedValues.Count == 1)
            return sortedValues[0];

        double q = Math.Clamp(quantile, 0.0, 1.0);
        double pos = q * (sortedValues.Count - 1);
        int lower = (int)Math.Floor(pos);
        int upper = (int)Math.Ceiling(pos);
        if (lower == upper)
            return sortedValues[lower];

        double fraction = pos - lower;
        return sortedValues[lower] + (sortedValues[upper] - sortedValues[lower]) * fraction;
    }

    /// <summary>
    /// Lock 1 calibration: computes the high-confidence ceiling above which positive matches are
    /// 100% immune to negative-cache rejection.
    /// </summary>
    public static double ComputeGrayZoneUpperBound(PositiveLooStats stats, double effectiveThreshold)
    {
        if (!stats.HasEnoughSamples)
            return Math.Clamp(effectiveThreshold + 0.10, 0.50, 0.95);

        double lowerFloor = Math.Min(0.96, effectiveThreshold + 0.04);
        return Math.Clamp(Math.Max(stats.Median, lowerFloor), 0.20, 0.98);
    }

    /// <summary>
    /// Lock 2 calibration: computes the positive-leak guard threshold. Suppressed samples whose
    /// maximum cosine similarity to any positive sample reaches this value are excluded from negative cache.
    /// </summary>
    public static double ComputeLeakGuardThreshold(PositiveLooStats stats)
    {
        if (!stats.HasEnoughSamples)
            return DefaultLeakGuardFallback;

        if (stats.SampleCount < 5)
            return Math.Clamp(Math.Min(stats.P80, 0.85), 0.45, 0.95);

        return Math.Clamp(stats.P80, 0.45, 0.97);
    }

    /// <summary>
    /// Recommends a per-entry threshold from leave-one-out positive scores and observed negative scores.
    /// </summary>
    public static (double? SuggestedThreshold, string Reason) ComputeSuggestedThreshold(
        PositiveLooStats stats,
        IReadOnlyList<double> negativeToCentroidSims,
        double globalThreshold)
    {
        if (!stats.HasEnoughSamples)
        {
            return (null, $"可用正样本向量不足 3 张（当前 {stats.SampleCount} 张），建议暂沿用全局阈值 {globalThreshold:0.00}");
        }

        double p05Safe = Math.Round(
            Math.Clamp(stats.P05 - 0.01, MinCustomThreshold, 0.92),
            2,
            MidpointRounding.AwayFromZero);

        if (negativeToCentroidSims.Count == 0)
        {
            if (p05Safe >= globalThreshold + 0.02)
            {
                return (p05Safe,
                    $"正样本留一自测紧凑（P05={stats.P05:0.00}，中位={stats.Median:0.00}），建议上调至 {p05Safe:0.00} 以减少误判并保留约 95% 正样本召回");
            }

            if (stats.P05 <= globalThreshold - 0.03)
            {
                return (p05Safe,
                    $"正样本分布偏宽（P05={stats.P05:0.00} 低于全局 {globalThreshold:0.00}），如需提升召回可尝试微调至 {p05Safe:0.00}（建议先预览影响）");
            }

            return (Math.Round(globalThreshold, 2, MidpointRounding.AwayFromZero),
                $"当前全局阈值 {globalThreshold:0.00} 已贴合正样本下界（P05={stats.P05:0.00}），无需额外调整");
        }

        var sortedNeg = negativeToCentroidSims.OrderBy(v => v).ToArray();
        double negMax = sortedNeg[^1];
        double negP90 = ComputePercentile(sortedNeg, 0.90);

        if (p05Safe > globalThreshold)
        {
            if (negMax < stats.P05 - 0.01)
            {
                double midpoint = Math.Max(globalThreshold + 0.01, (negMax + stats.P05) * 0.5);
                double candidate = Math.Round(
                    Math.Clamp(Math.Min(p05Safe, midpoint), globalThreshold + 0.01, 0.92),
                    2,
                    MidpointRounding.AwayFromZero);
                return (candidate,
                    $"建议调至 {candidate:0.00}：可将全部 {sortedNeg.Length} 张历史误判图（最高 {negMax:0.00}）与正样本下界（P05={stats.P05:0.00}）干净分开");
            }

            int blockedAtP05 = sortedNeg.Count(v => v < p05Safe);
            return (p05Safe,
                $"建议先调至 {p05Safe:0.00}（可拦下 {blockedAtP05}/{sortedNeg.Length} 张历史误判，P90 误判={negP90:0.00}）；剩余顽固撞脸可再预览并开启「护栏负缓存」");
        }

        return (Math.Round(globalThreshold, 2, MidpointRounding.AwayFromZero),
            $"历史误判与正样本下界存在交叠（P05={stats.P05:0.00}，最高误判={negMax:0.00}），不建议单纯拉高阈值，建议优先开启「护栏负缓存」或将高频错图转建为新条目");
    }

    /// <summary>
    /// Lock 2 execution: inspects each suppressed sample against positive samples, filters out
    /// manually excluded samples and potential positive-leak conflicts, and returns the cleaned negative cache.
    /// </summary>
    public static NegativeCacheBuildResult BuildGuardedNegativeCache(
        IReadOnlyList<float[]> normalizedPositives,
        float[]? normalizedCentroid,
        PositiveLooStats stats,
        IReadOnlyList<(SuppressedSampleRecord Record, float[]? NormalizedVector)> suppressedCandidates)
    {
        double leakGuard = ComputeLeakGuardThreshold(stats);
        var cleaned = new List<float[]>();
        var diagnostics = new List<SuppressedSampleItem>(suppressedCandidates.Count);

        int autoExcluded = 0;
        int manuallyExcluded = 0;
        int missingVectors = 0;

        foreach (var (record, vec) in suppressedCandidates)
        {
            if (vec == null || vec.Length == 0 || (normalizedCentroid != null && vec.Length != normalizedCentroid.Length))
            {
                missingVectors++;
                diagnostics.Add(new SuppressedSampleItem(
                    record.ImageMetaId,
                    record.FilePath,
                    record.TagName,
                    record.CreatedAtUtc,
                    record.ExcludeFromNegativeCache,
                    HasCachedVector: false,
                    SimilarityToCentroid: null,
                    MaxSimilarityToPositive: null,
                    CacheStatus: SuppressedSampleCacheStatus.MissingEmbedding));
                continue;
            }

            double? simCentroid = normalizedCentroid != null
                ? Dot(vec, normalizedCentroid)
                : null;

            double? maxPosSim = null;
            if (normalizedPositives.Count > 0)
            {
                double maxSim = double.NegativeInfinity;
                for (int i = 0; i < normalizedPositives.Count; i++)
                {
                    var pos = normalizedPositives[i];
                    if (pos.Length != vec.Length)
                        continue;
                    double s = Dot(vec, pos);
                    if (s > maxSim)
                        maxSim = s;
                }
                if (!double.IsNegativeInfinity(maxSim))
                    maxPosSim = maxSim;
            }

            if (record.ExcludeFromNegativeCache)
            {
                manuallyExcluded++;
                diagnostics.Add(new SuppressedSampleItem(
                    record.ImageMetaId,
                    record.FilePath,
                    record.TagName,
                    record.CreatedAtUtc,
                    record.ExcludeFromNegativeCache,
                    HasCachedVector: true,
                    SimilarityToCentroid: simCentroid,
                    MaxSimilarityToPositive: maxPosSim,
                    CacheStatus: SuppressedSampleCacheStatus.ManuallyExcluded));
                continue;
            }

            if (maxPosSim.HasValue && maxPosSim.Value >= leakGuard)
            {
                autoExcluded++;
                diagnostics.Add(new SuppressedSampleItem(
                    record.ImageMetaId,
                    record.FilePath,
                    record.TagName,
                    record.CreatedAtUtc,
                    record.ExcludeFromNegativeCache,
                    HasCachedVector: true,
                    SimilarityToCentroid: simCentroid,
                    MaxSimilarityToPositive: maxPosSim,
                    CacheStatus: SuppressedSampleCacheStatus.AutoExcludedPositiveLeak));
                continue;
            }

            cleaned.Add(vec);
            diagnostics.Add(new SuppressedSampleItem(
                record.ImageMetaId,
                record.FilePath,
                record.TagName,
                record.CreatedAtUtc,
                record.ExcludeFromNegativeCache,
                HasCachedVector: true,
                SimilarityToCentroid: simCentroid,
                MaxSimilarityToPositive: maxPosSim,
                CacheStatus: SuppressedSampleCacheStatus.ActiveInNegativeCache));
        }

        // Order diagnostics: highest similarity to centroid first so the hardest/riskiest negatives appear on top.
        diagnostics.Sort((a, b) =>
            Nullable.Compare(b.SimilarityToCentroid, a.SimilarityToCentroid));

        return new NegativeCacheBuildResult(
            CleanedNegativeVectors: cleaned,
            AutoExcludedLeakCount: autoExcluded,
            ManuallyExcludedCount: manuallyExcluded,
            MissingVectorCount: missingVectors,
            Diagnostics: diagnostics);
    }

    /// <summary>
    /// Runtime hot-path evaluation applying per-entry threshold + Lock 1 (Gray-Zone Gating)
    /// + Lock 3 (Relative-Margin Rejection against Lock 2 cleaned negative cache).
    /// </summary>
    public static CandidateEvaluationResult EvaluateCandidate(
        ReadOnlySpan<float> normalizedQuery,
        double positiveSimilarity,
        double globalThreshold,
        RecognitionEntryRuntimeProfile? profile)
    {
        double effectiveThreshold = profile?.CustomThreshold ?? globalThreshold;
        if (positiveSimilarity < effectiveThreshold)
        {
            return new CandidateEvaluationResult(
                IsAccepted: false,
                Reason: CandidateRejectionReason.ThresholdNotMet,
                EffectiveThreshold: effectiveThreshold,
                MaxNegativeSimilarity: null);
        }

        if (profile == null ||
            !profile.NegativeCacheEnabled ||
            profile.NegativeVectors.Count == 0)
        {
            return new CandidateEvaluationResult(
                IsAccepted: true,
                Reason: CandidateRejectionReason.Accepted,
                EffectiveThreshold: effectiveThreshold,
                MaxNegativeSimilarity: null);
        }

        // Lock 1: Gray-Zone Gating — high-confidence positives are 100% immune to negative rejection.
        if (positiveSimilarity >= profile.GrayZoneUpperBound)
        {
            return new CandidateEvaluationResult(
                IsAccepted: true,
                Reason: CandidateRejectionReason.Accepted,
                EffectiveThreshold: effectiveThreshold,
                MaxNegativeSimilarity: null);
        }

        // Lock 3: Relative-Margin Rejection — reject only if strictly closer to a cleaned negative by > delta.
        double maxNeg = double.NegativeInfinity;
        var negatives = profile.NegativeVectors;
        for (int i = 0; i < negatives.Count; i++)
        {
            var neg = negatives[i];
            if (neg.Length != normalizedQuery.Length)
                continue;
            double sim = Dot(normalizedQuery, neg);
            if (sim > maxNeg)
                maxNeg = sim;
        }

        if (double.IsNegativeInfinity(maxNeg))
        {
            return new CandidateEvaluationResult(
                IsAccepted: true,
                Reason: CandidateRejectionReason.Accepted,
                EffectiveThreshold: effectiveThreshold,
                MaxNegativeSimilarity: null);
        }

        double delta = Math.Clamp(
            profile.NegativeMarginDelta,
            RecognitionEntryFeedbackConfig.MinNegativeMarginDelta,
            RecognitionEntryFeedbackConfig.MaxNegativeMarginDelta);

        if (maxNeg > positiveSimilarity + delta)
        {
            return new CandidateEvaluationResult(
                IsAccepted: false,
                Reason: CandidateRejectionReason.BlockedByNegativeCache,
                EffectiveThreshold: effectiveThreshold,
                MaxNegativeSimilarity: maxNeg);
        }

        return new CandidateEvaluationResult(
            IsAccepted: true,
            Reason: CandidateRejectionReason.Accepted,
            EffectiveThreshold: effectiveThreshold,
            MaxNegativeSimilarity: maxNeg);
    }
}
