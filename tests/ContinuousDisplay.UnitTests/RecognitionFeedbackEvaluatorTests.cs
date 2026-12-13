using System;
using System.Collections.Generic;
using System.Linq;
using ImageManager.Core.Recognition;
using Xunit;

namespace ContinuousDisplay.UnitTests;

public sealed class RecognitionFeedbackEvaluatorTests
{
    [Fact]
    public void ComputePositiveLooStats_MatchesBruteForceOracle()
    {
        var rng = new Random(42);
        var positives = new List<float[]>();
        for (int i = 0; i < 12; i++)
        {
            var raw = new float[64];
            raw[0] = 3.0f; // shared cluster axis
            for (int d = 1; d < raw.Length; d++)
                raw[d] = (float)(rng.NextDouble() * 0.6 - 0.3);
            positives.Add(RecognitionFeedbackEvaluator.NormalizeCopy(raw)!);
        }

        // Brute-force O(N^2) LOO oracle
        var oracleSims = new double[positives.Count];
        for (int i = 0; i < positives.Count; i++)
        {
            var others = positives.Where((_, idx) => idx != i).ToList();
            var centroid = RecognitionFeedbackEvaluator.ComputeNormalizedCentroid(others)!;
            oracleSims[i] = RecognitionFeedbackEvaluator.Dot(positives[i], centroid);
        }
        Array.Sort(oracleSims);

        var stats = RecognitionFeedbackEvaluator.ComputePositiveLooStats(positives);

        Assert.True(stats.HasEnoughSamples);
        Assert.Equal(positives.Count, stats.SampleCount);
        Assert.Equal(RecognitionFeedbackEvaluator.ComputePercentile(oracleSims, 0.05), stats.P05, precision: 5);
        Assert.Equal(RecognitionFeedbackEvaluator.ComputePercentile(oracleSims, 0.10), stats.P10, precision: 5);
        Assert.Equal(RecognitionFeedbackEvaluator.ComputePercentile(oracleSims, 0.50), stats.Median, precision: 5);
        Assert.Equal(RecognitionFeedbackEvaluator.ComputePercentile(oracleSims, 0.80), stats.P80, precision: 5);
    }

    [Fact]
    public void EvaluateCandidate_Lock1_HighConfidencePositiveIsImmuneToNegativeCache()
    {
        var query = Normalize([1f, 0f, 0f, 0f]);
        // Negative vector is literally identical to query (s- = 1.0), yet Lock 1 MUST exempt high-confidence positive.
        var profile = new RecognitionEntryRuntimeProfile(
            EntryName: "anon",
            CustomThreshold: 0.65,
            NegativeCacheEnabled: true,
            GrayZoneUpperBound: 0.78,
            NegativeMarginDelta: 0.03,
            NegativeVectors: [query]);

        var result = RecognitionFeedbackEvaluator.EvaluateCandidate(query, positiveSimilarity: 0.80, globalThreshold: 0.62, profile);

        Assert.True(result.IsAccepted);
        Assert.Equal(CandidateRejectionReason.Accepted, result.Reason);
    }

    [Fact]
    public void EvaluateCandidate_Lock3_RejectsGrayZoneOnlyWhenNegativeExceedsPositivePlusDelta()
    {
        var query = Normalize([0.70f, 0.7141428f, 0f, 0f]);
        // Build two negative vectors: one with s- = 0.74 (exceeds 0.70 + 0.03), one with s- = 0.72 (within margin).
        var closeNeg = Normalize([0.70f, 0.7141428f, 0f, 0f]); // s- = 1.00
        var mildNeg = Normalize([1f, 0f, 0f, 0f]); // dot with query = 0.70

        var blockingProfile = new RecognitionEntryRuntimeProfile(
            "charA", CustomThreshold: 0.60, NegativeCacheEnabled: true, GrayZoneUpperBound: 0.80, NegativeMarginDelta: 0.03,
            NegativeVectors: [closeNeg]);
        var blocked = RecognitionFeedbackEvaluator.EvaluateCandidate(query, positiveSimilarity: 0.70, globalThreshold: 0.45, blockingProfile);

        Assert.False(blocked.IsAccepted);
        Assert.Equal(CandidateRejectionReason.BlockedByNegativeCache, blocked.Reason);
        Assert.True(blocked.MaxNegativeSimilarity > 0.99);

        var allowingProfile = blockingProfile with { NegativeVectors = [mildNeg] };
        var allowed = RecognitionFeedbackEvaluator.EvaluateCandidate(query, positiveSimilarity: 0.70, globalThreshold: 0.45, allowingProfile);

        Assert.True(allowed.IsAccepted);
        Assert.Equal(CandidateRejectionReason.Accepted, allowed.Reason);
    }

    [Fact]
    public void BuildGuardedNegativeCache_Lock2_ExcludesPositiveLeakAndManualExclusions()
    {
        var positives = new List<float[]>
        {
            Normalize([1.0f, 0.05f, 0f, 0f]),
            Normalize([1.0f, -0.05f, 0f, 0f]),
            Normalize([1.0f, 0.02f, 0.03f, 0f]),
            Normalize([1.0f, -0.02f, -0.03f, 0f]),
            Normalize([1.0f, 0.04f, -0.02f, 0f])
        };
        var centroid = RecognitionFeedbackEvaluator.ComputeNormalizedCentroid(positives)!;
        var stats = RecognitionFeedbackEvaluator.ComputePositiveLooStats(positives);

        var leakNeg = Normalize([1.0f, 0.04f, 0.01f, 0f]); // nearly identical to positives -> Lock 2 must reject
        var cleanHardNeg = Normalize([0.70f, 0.714f, 0f, 0f]); // distinct hard negative -> active
        var manuallyExcludedNeg = Normalize([0.65f, 0f, 0.76f, 0f]);

        var candidates = new List<(SuppressedSampleRecord, float[]?)>
        {
            (new SuppressedSampleRecord(1, "leak.png", "anon", DateTime.UtcNow, false), leakNeg),
            (new SuppressedSampleRecord(2, "hard.png", "anon", DateTime.UtcNow, false), cleanHardNeg),
            (new SuppressedSampleRecord(3, "manual.png", "anon", DateTime.UtcNow, true), manuallyExcludedNeg),
            (new SuppressedSampleRecord(4, "missing.png", "anon", DateTime.UtcNow, false), null)
        };

        var built = RecognitionFeedbackEvaluator.BuildGuardedNegativeCache(positives, centroid, stats, candidates);

        Assert.Single(built.CleanedNegativeVectors);
        Assert.Equal(1, built.AutoExcludedLeakCount);
        Assert.Equal(1, built.ManuallyExcludedCount);
        Assert.Equal(1, built.MissingVectorCount);
        Assert.Contains(built.Diagnostics, d => d.ImageMetaId == 1 && d.CacheStatus == SuppressedSampleCacheStatus.AutoExcludedPositiveLeak);
        Assert.Contains(built.Diagnostics, d => d.ImageMetaId == 2 && d.CacheStatus == SuppressedSampleCacheStatus.ActiveInNegativeCache);
        Assert.Contains(built.Diagnostics, d => d.ImageMetaId == 3 && d.CacheStatus == SuppressedSampleCacheStatus.ManuallyExcluded);
        Assert.Contains(built.Diagnostics, d => d.ImageMetaId == 4 && d.CacheStatus == SuppressedSampleCacheStatus.MissingEmbedding);
    }

    [Fact]
    public void ComputeSuggestedThreshold_RecommendsTighterThresholdForCompactPositives_AndDegradesOnFewSamples()
    {
        var fewStats = RecognitionFeedbackEvaluator.ComputePositiveLooStats([Normalize([1, 0, 0, 0]), Normalize([0.9f, 0.43f, 0, 0])]);
        var (fewSuggested, _) = RecognitionFeedbackEvaluator.ComputeSuggestedThreshold(fewStats, [], 0.62);
        Assert.Null(fewSuggested);

        var tightStats = new PositiveLooStats(SampleCount: 25, HasEnoughSamples: true, P05: 0.72, P10: 0.75, Median: 0.82, P80: 0.87, Min: 0.69, Max: 0.93);
        var (suggested, reason) = RecognitionFeedbackEvaluator.ComputeSuggestedThreshold(tightStats, [0.63, 0.66, 0.68], globalThreshold: 0.62);

        Assert.NotNull(suggested);
        Assert.True(suggested!.Value > 0.62 && suggested.Value <= 0.72);
        Assert.False(string.IsNullOrWhiteSpace(reason));
    }

    private static float[] Normalize(float[] raw) => RecognitionFeedbackEvaluator.NormalizeCopy(raw)!;
}
