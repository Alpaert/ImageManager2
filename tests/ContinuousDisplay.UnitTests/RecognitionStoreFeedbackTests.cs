using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ImageManager.Core.Models;
using ImageManager.Core.Recognition;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Recognition;
using ImageManager.Infrastructure.Services;
using Xunit;

namespace ContinuousDisplay.UnitTests;

public sealed class RecognitionStoreFeedbackTests
{
    [Fact]
    public void CharacterStore_AppliesPerEntryThresholdAndGuardedNegativeCache_AndRoundTripsCompanionFile()
    {
        const int dim = 16;
        var store = new CharacterEmbeddingStore(dim);
        var charA = Basis(dim, 0);
        var charB = Basis(dim, 1);
        store.Add("CharA", charA, 10);
        store.Add("CharB", charB, 10);

        // Hard negative near gray-zone query for CharA
        var hardNeg = Normalize(Combine(Basis(dim, 0), 0.60f, Basis(dim, 2), 0.80f));
        var profiles = new Dictionary<string, RecognitionEntryRuntimeProfile>(StringComparer.OrdinalIgnoreCase)
        {
            ["CharA"] = new("CharA", CustomThreshold: 0.55, NegativeCacheEnabled: true, GrayZoneUpperBound: 0.85, NegativeMarginDelta: 0.03, NegativeVectors: [hardNeg])
        };
        store.UpdateEntryProfiles(profiles);

        // Query 1: gray-zone (s+ = 0.60 >= 0.55), matches hardNeg (s- = 1.00 > 0.60 + 0.03) -> blocked!
        var grayBadQuery = Normalize(Combine(Basis(dim, 0), 0.60f, Basis(dim, 2), 0.80f));
        Assert.Empty(store.SearchTop(grayBadQuery, minSimilarity: 0.35, maxResults: 2));

        // Query 2: high-confidence positive (s+ = 0.95 >= GrayZoneUpperBound 0.85) -> Lock 1 exempts it!
        var highConfQuery = Normalize(Combine(Basis(dim, 0), 0.95f, Basis(dim, 2), 0.31225f));
        var highMatches = store.SearchTop(highConfQuery, minSimilarity: 0.35, maxResults: 2);
        Assert.Single(highMatches);
        Assert.Equal("CharA", highMatches[0].CharacterName);

        // Query 3: below CharA's custom 0.55 (s+ = 0.50), while CharB still uses global 0.35 (s+ = 0.50 -> accepted!)
        var midCharA = Normalize(Combine(Basis(dim, 0), 0.50f, Basis(dim, 3), 0.866f));
        Assert.Empty(store.SearchTop(midCharA, minSimilarity: 0.35, maxResults: 2));
        var midCharB = Normalize(Combine(Basis(dim, 1), 0.50f, Basis(dim, 3), 0.866f));
        var bMatches = store.SearchTop(midCharB, minSimilarity: 0.35, maxResults: 2);
        Assert.Single(bMatches);
        Assert.Equal("CharB", bMatches[0].CharacterName);

        // Save & reload via companion file
        var tempDir = Path.Combine(Path.GetTempPath(), $"recog_fb_char_{Guid.NewGuid():N}");
        try
        {
            var binPath = Path.Combine(tempDir, "character_embeddings.bin");
            store.Save(binPath);
            Assert.True(File.Exists(Path.Combine(tempDir, RecognitionFeedbackSnapshotSerializer.CharacterFeedbackFileName)));

            var reloaded = new CharacterEmbeddingStore(dim);
            reloaded.Load(binPath);
            Assert.Single(reloaded.CurrentSnapshot.EntryProfiles);
            Assert.Empty(reloaded.SearchTop(grayBadQuery, minSimilarity: 0.35, maxResults: 2));
            Assert.Single(reloaded.SearchTop(highConfQuery, minSimilarity: 0.35, maxResults: 2));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ArtistResolver_FallsBackToRunnerUpOrBuiltIn44k_WhenTop1SuppressedOrNegativeBlocked()
    {
        const int dim = KaloscopeArtistConstants.EmbeddingDim;
        var store = new ArtistEmbeddingStore(dim);
        var artistA = Basis(dim, 0);
        var artistB = Basis(dim, 1);
        store.Add("ArtistA", artistA, 20);
        store.Add("ArtistB", artistB, 20);

        var builtIn = new StubKaloscopeService(new Dictionary<int, string> { [7] = "builtin_artist_7" });

        // Query leans toward ArtistA (sA = 0.78, sB = 0.62) -> normally wins ArtistA
        var query = Normalize(Combine(Basis(dim, 0), 0.78f, Basis(dim, 1), 0.62578f));
        var normal = KaloscopeArtistResolver.Resolve(
            query, top1ClassId: 7, top1Prob: 0.85f,
            store, builtIn, chineseLib: null,
            similarityThreshold: 0.60, marginThreshold: 0.05,
            enableBuiltInFallback: true, builtInProbThreshold: 0.50);
        Assert.Equal(("ArtistA", KaloscopeArtistConstants.SelfTrainedTagSource), normal);

        // Case 1: ArtistA is suppressed on this image -> falls through cleanly to ArtistB (sB = 0.626 >= 0.60)
        var suppressedA = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ArtistA" };
        var runnerUp = KaloscopeArtistResolver.Resolve(
            query, top1ClassId: 7, top1Prob: 0.85f,
            store, builtIn, chineseLib: null,
            similarityThreshold: 0.60, marginThreshold: 0.05,
            enableBuiltInFallback: true, builtInProbThreshold: 0.50,
            suppressedTagNames: suppressedA);
        Assert.Equal(("ArtistB", KaloscopeArtistConstants.SelfTrainedTagSource), runnerUp);

        // Case 2: Both ArtistA and ArtistB are suppressed -> naturally falls back to Kaloscope built-in 44k!
        var suppressedBoth = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ArtistA", "ArtistB" };
        var fallback = KaloscopeArtistResolver.Resolve(
            query, top1ClassId: 7, top1Prob: 0.85f,
            store, builtIn, chineseLib: null,
            similarityThreshold: 0.60, marginThreshold: 0.05,
            enableBuiltInFallback: true, builtInProbThreshold: 0.50,
            suppressedTagNames: suppressedBoth);
        Assert.Equal(("builtin_artist_7", KaloscopeArtistConstants.BuiltInTagSource), fallback);

        // Case 3: Built-in 44k is also suppressed -> returns (null, null)
        suppressedBoth.Add("builtin_artist_7");
        var none = KaloscopeArtistResolver.Resolve(
            query, top1ClassId: 7, top1Prob: 0.85f,
            store, builtIn, chineseLib: null,
            similarityThreshold: 0.60, marginThreshold: 0.05,
            enableBuiltInFallback: true, builtInProbThreshold: 0.50,
            suppressedTagNames: suppressedBoth);
        Assert.Equal((null, null), none);
    }

    [Fact]
    public void ArtistStore_RaisedCustomThresholdOnTop1_DoesNotPromoteWeakerCompetitor_AllowsBuiltInFallback()
    {
        const int dim = KaloscopeArtistConstants.EmbeddingDim;
        var store = new ArtistEmbeddingStore(dim);
        store.Add("ArtistA", Basis(dim, 0), 20);
        store.Add("ArtistB", Basis(dim, 1), 20);

        // ArtistA raises custom threshold to 0.85 (no negative cache).
        store.UpdateEntryProfiles(new Dictionary<string, RecognitionEntryRuntimeProfile>(StringComparer.OrdinalIgnoreCase)
        {
            ["ArtistA"] = new("ArtistA", CustomThreshold: 0.85, NegativeCacheEnabled: false, GrayZoneUpperBound: 0.90, NegativeMarginDelta: 0.03, NegativeVectors: [])
        });

        // Query has sA = 0.78 (< 0.85) and sB = 0.625 (>= global 0.60).
        // ArtistB MUST NOT falsely win because unblocked ArtistA is still closer (0.78 > 0.625)!
        var query = Normalize(Combine(Basis(dim, 0), 0.78f, Basis(dim, 1), 0.62578f));
        Assert.Null(store.SearchWithMargin(query, minSimilarity: 0.60, minMargin: 0.05));

        // Built-in 44k fallback still activates cleanly via KaloscopeArtistResolver.
        var builtIn = new StubKaloscopeService(new Dictionary<int, string> { [9] = "true_builtin_artist" });
        var resolved = KaloscopeArtistResolver.Resolve(
            query, top1ClassId: 9, top1Prob: 0.77f,
            store, builtIn, chineseLib: null,
            similarityThreshold: 0.60, marginThreshold: 0.05,
            enableBuiltInFallback: true, builtInProbThreshold: 0.50);
        Assert.Equal(("true_builtin_artist", KaloscopeArtistConstants.BuiltInTagSource), resolved);
    }

    private static float[] Basis(int dim, int axis)
    {
        var v = new float[dim];
        v[axis] = 1f;
        return v;
    }

    private static float[] Combine(float[] a, float wa, float[] b, float wb)
    {
        var r = new float[a.Length];
        for (int i = 0; i < a.Length; i++)
            r[i] = a[i] * wa + b[i] * wb;
        return r;
    }

    private static float[] Normalize(float[] raw) => RecognitionFeedbackEvaluator.NormalizeCopy(raw)!;

    private sealed class StubKaloscopeService(Dictionary<int, string> classes) : IKaloscopeArtistService
    {
        public bool IsAvailable => true;
        public bool IsModelLoaded => true;
        public int BuiltInClassCount => classes.Count;
        public void ConfigureGpuMemLimitMb(int gpuMemLimitMb) { }
        public Task EnsureLoadedAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<KaloscopeInferenceResult?> InferAsync(string imagePath, CancellationToken ct = default) => Task.FromResult<KaloscopeInferenceResult?>(null);
        public Task<IReadOnlyList<KaloscopeInferenceResult?>> InferBatchAsync(IReadOnlyList<string> imagePaths, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<KaloscopeInferenceResult?>>([]);
        public string? GetBuiltInClassName(int classId) => classes.GetValueOrDefault(classId);
        public void ReleaseSession() { }
    }
}
