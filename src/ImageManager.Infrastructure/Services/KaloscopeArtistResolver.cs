using System;
using System.Collections.Generic;
using ImageManager.Core.Models;
using ImageManager.Core.Services;

namespace ImageManager.Infrastructure.Services;

/// <summary>
/// Dual-track Kaloscope 3.0 artist tag resolver:
/// Priority 1 matches against the self-trained 256d artist embedding store (Top-1 + Margin + per-entry
/// calibration + Three-Lock Guarded Negative Cache),
/// Priority 2 optionally falls back to the built-in 44k artist classifier prediction.
/// Suppression-aware: when a self-trained Top-1 candidate is suppressed or blocked by negative cache,
/// runner-up / built-in 44k fallback is naturally evaluated instead of unconditionally returning null.
/// </summary>
public static class KaloscopeArtistResolver
{
    /// <summary>
    /// Resolves the best artist tag name and source for an image's Kaloscope style vector and classifier prediction.
    /// </summary>
    public static (string? TagName, string? TagSource) Resolve(
        ReadOnlySpan<float> style256,
        int? top1ClassId,
        float? top1Prob,
        IArtistEmbeddingStore? artistStore,
        IKaloscopeArtistService? kaloscopeService,
        IChineseTagLibrary? chineseLib,
        double similarityThreshold,
        double marginThreshold,
        bool enableBuiltInFallback,
        double builtInProbThreshold,
        IReadOnlySet<string>? suppressedTagNames = null)
    {
        if (style256.Length == KaloscopeArtistConstants.EmbeddingDim &&
            artistStore is { IsDimensionCompatible: true, Count: > 0 })
        {
            IReadOnlySet<string>? suppressedStoreKeys = BuildSuppressedStoreKeys(
                artistStore,
                chineseLib,
                suppressedTagNames);

            var match = artistStore.SearchWithMargin(
                style256,
                similarityThreshold,
                marginThreshold,
                suppressedStoreKeys);
            if (match != null)
            {
                var localized = chineseLib?.Lookup(match.ArtistName) ?? match.ArtistName;
                if (!string.IsNullOrWhiteSpace(localized) && !IsSuppressed(suppressedTagNames, localized, match.ArtistName))
                    return (localized, KaloscopeArtistConstants.SelfTrainedTagSource);
            }
        }

        if (enableBuiltInFallback &&
            top1ClassId is >= 0 &&
            top1Prob.HasValue &&
            top1Prob.Value >= builtInProbThreshold)
        {
            var builtInName = kaloscopeService?.GetBuiltInClassName(top1ClassId.Value);
            if (!string.IsNullOrWhiteSpace(builtInName))
            {
                var localized = chineseLib?.Lookup(builtInName) ?? builtInName;
                if (!string.IsNullOrWhiteSpace(localized) && !IsSuppressed(suppressedTagNames, localized, builtInName))
                    return (localized, KaloscopeArtistConstants.BuiltInTagSource);
            }
        }

        return (null, null);
    }

    private static IReadOnlySet<string>? BuildSuppressedStoreKeys(
        IArtistEmbeddingStore artistStore,
        IChineseTagLibrary? chineseLib,
        IReadOnlySet<string>? suppressedTagNames)
    {
        if (suppressedTagNames == null || suppressedTagNames.Count == 0)
            return null;

        HashSet<string>? keys = null;
        foreach (var storeKey in artistStore.Artists.Keys)
        {
            var localized = chineseLib?.Lookup(storeKey);
            if (suppressedTagNames.Contains(storeKey) ||
                (!string.IsNullOrWhiteSpace(localized) && suppressedTagNames.Contains(localized.Trim())))
            {
                keys ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                keys.Add(storeKey);
            }
        }

        return keys;
    }

    private static bool IsSuppressed(
        IReadOnlySet<string>? suppressedTagNames,
        string localizedName,
        string rawName)
    {
        if (suppressedTagNames == null || suppressedTagNames.Count == 0)
            return false;

        return suppressedTagNames.Contains(localizedName.Trim()) ||
               suppressedTagNames.Contains(rawName.Trim());
    }
}
