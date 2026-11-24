namespace ImageManager.Core.Models;

/// <summary>A completed inference carries the source revision captured before inference began.</summary>
public sealed record AutoTagPublication(
    long ImageMetaId,
    long SourceRevision,
    IReadOnlyList<string> TagNames,
    int? SystemRating = null,
    int? AutoTagStatus = null,
    IReadOnlyList<AutoTagTranslation>? ConfirmedTranslations = null);

public sealed record AutoTagTranslation(string EnglishName, string TagName);
