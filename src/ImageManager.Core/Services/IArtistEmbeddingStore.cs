using System;
using System.Collections.Generic;
using ImageManager.Core.Models;

namespace ImageManager.Core.Services;

public interface IArtistEmbeddingStore
{
    int Count { get; }
    int ExpectedEmbeddingDim { get; }
    int LoadedEmbeddingDim { get; }
    bool IsDimensionCompatible { get; }
    bool IsLegacyDimensionMismatch { get; }
    IReadOnlyDictionary<string, float[]> Artists { get; }
    ArtistStoreSnapshot CurrentSnapshot { get; }
    void SwapSnapshot(ArtistStoreSnapshot newSnapshot);
    int GetImageCount(string artistName);
    void Clear();
    void Remove(string artistName);
    void Add(string artistName, float[] embedding, int imageCount = 1);
    (string artistName, double similarity)? Search(float[] queryEmbedding, double minSimilarity = 0.6);
    ArtistStoreSearchMatch? SearchWithMargin(ReadOnlySpan<float> queryEmbedding, double minSimilarity, double minMargin);
    void Save(string path);
    void Load(string path);
    void LoadVersioned(string storeDir);
}
