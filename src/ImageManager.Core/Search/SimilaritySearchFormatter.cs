using ImageManager.Core.Models;

namespace ImageManager.Core.Search;

/// <summary>
/// Pure UI-free formatters for similarity search status and active result indicator text.
/// </summary>
public static class SimilaritySearchFormatter
{
    public static string FormatResultInfo(
        IReadOnlyList<string> files,
        int currentIndex,
        IReadOnlyDictionary<string, float> scores,
        IReadOnlyDictionary<string, SimilarityMatchKind> matchKinds)
    {
        if (files.Count == 0)
            return "当前筛选下没有相似结果";

        var scoreText = currentIndex >= 0 && currentIndex < files.Count &&
                        scores.TryGetValue(files[currentIndex], out var score)
            ? $"  相似度 {score:0.000}"
            : string.Empty;
        var matchKindText = currentIndex >= 0 && currentIndex < files.Count &&
                            matchKinds.TryGetValue(files[currentIndex], out var matchKind)
            ? matchKind switch
            {
                SimilarityMatchKind.PerceptualStrict => "  严格近重复",
                SimilarityMatchKind.PerceptualFallback => "  宽松候选",
                _ => string.Empty
            }
            : string.Empty;
        return $"找到 {files.Count} 张相似图片  第 {currentIndex + 1}/{files.Count}{matchKindText}{scoreText}";
    }

    public static string FormatResultStatus(
        IReadOnlyCollection<SimilaritySearchResult> results,
        SimilaritySearchMode searchMode,
        bool useRankedResults)
    {
        if (results.Count == 0)
        {
            return searchMode switch
            {
                SimilaritySearchMode.Perceptual when !useRankedResults => "除原图外未找到严格相似图片",
                SimilaritySearchMode.Perceptual => "未找到达到基础相似度的图片",
                _ => "未找到结果；请先在设置中建立对应向量索引"
            };
        }

        if (searchMode != SimilaritySearchMode.Perceptual)
            return $"找到 {results.Count} 张相似图片";

        var strictCount = results.Count(result => result.MatchKind == SimilarityMatchKind.PerceptualStrict);
        var fallbackCount = results.Count - strictCount;
        return fallbackCount > 0
            ? $"找到 {results.Count} 张图片（严格 {strictCount}，宽松候选 {fallbackCount}）"
            : $"找到 {strictCount} 张严格相似图片";
    }
}
