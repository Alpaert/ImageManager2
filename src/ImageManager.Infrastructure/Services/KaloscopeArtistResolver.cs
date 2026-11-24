using System;
using ImageManager.Core.Models;
using ImageManager.Core.Services;

namespace ImageManager.Infrastructure.Services;

/// <summary>
/// Dual-track Kaloscope 3.0 artist tag resolver:
/// Priority 1 matches against the self-trained 256d artist embedding store (Top-1 + Margin),
/// Priority 2 optionally falls back to the built-in 44k artist classifier prediction.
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
        double builtInProbThreshold)
    {
        if (style256.Length == KaloscopeArtistConstants.EmbeddingDim &&
            artistStore is { IsDimensionCompatible: true, Count: > 0 })
        {
            var match = artistStore.SearchWithMargin(style256, similarityThreshold, marginThreshold);
            if (match != null)
            {
                var localized = chineseLib?.Lookup(match.ArtistName) ?? match.ArtistName;
                if (!string.IsNullOrWhiteSpace(localized))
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
                if (!string.IsNullOrWhiteSpace(localized))
                    return (localized, KaloscopeArtistConstants.BuiltInTagSource);
            }
        }

        return (null, null);
    }
}
