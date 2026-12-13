using ImageManager.Core.Services;

namespace ImageManager.App.Recognition;

/// <summary>
/// Manages artist/character store resolution, artist name sync on tag rename, and tag suppression persistence.
/// </summary>
public sealed class RecognitionTagSyncService
{
    private readonly ICharacterTagSuppressionRepository? _characterTagSuppressionRepo;
    private readonly IArtistTagSuppressionRepository? _artistTagSuppressionRepo;
    private readonly IArtistEmbeddingStore? _artistStore;
    private readonly IChineseTagLibrary? _chineseLib;
    private readonly ICharacterEmbeddingStore? _characterStore;
    private readonly IThumbnailCacheService _thumbCache;
    private bool _characterStoreLoadAttempted;

    public RecognitionTagSyncService(
        ICharacterTagSuppressionRepository? characterTagSuppressionRepo,
        IArtistTagSuppressionRepository? artistTagSuppressionRepo,
        IArtistEmbeddingStore? artistStore,
        IChineseTagLibrary? chineseLib,
        ICharacterEmbeddingStore? characterStore,
        IThumbnailCacheService thumbCache)
    {
        _characterTagSuppressionRepo = characterTagSuppressionRepo;
        _artistTagSuppressionRepo = artistTagSuppressionRepo;
        _artistStore = artistStore;
        _chineseLib = chineseLib;
        _characterStore = characterStore;
        _thumbCache = thumbCache;
    }

    public void EnsureCharacterStoreLoaded()
    {
        if (_characterStore == null || _characterStore.Count > 0 || _characterStoreLoadAttempted)
            return;

        _characterStoreLoadAttempted = true;
        var modelsDir = Path.Combine(_thumbCache.CacheDirectory, "models");
        var storeDir = Path.Combine(modelsDir, "character_store");
        if (Directory.Exists(storeDir))
            _characterStore.LoadVersioned(storeDir);
        if (_characterStore.Count == 0)
        {
            var dbPath = Path.Combine(modelsDir, "character_embeddings.bin");
            _characterStore.Load(dbPath);
        }
    }

    public bool IsCharacterTag(string tag)
    {
        EnsureCharacterStoreLoaded();
        return _characterStore != null &&
               !string.IsNullOrWhiteSpace(tag) &&
               _characterStore.Characters.ContainsKey(tag.Trim());
    }

    public bool IsArtistTag(string tag) =>
        _artistStore != null &&
        !string.IsNullOrWhiteSpace(tag) &&
        _artistStore.Artists.ContainsKey(tag.Trim());

    public async Task RenameArtistSuppressionAsync(string oldName, string newName)
    {
        if (_artistTagSuppressionRepo != null)
            await _artistTagSuppressionRepo.RenameTagAsync(oldName, newName);
    }

    public async Task RenameCharacterSuppressionAsync(string oldName, string newName)
    {
        if (_characterTagSuppressionRepo != null)
            await _characterTagSuppressionRepo.RenameTagAsync(oldName, newName);
    }

    public void SyncArtistName(string oldName, string newName)
    {
        if (_artistStore == null || _chineseLib == null)
            return;

        var modelsDir = Path.Combine(_thumbCache.CacheDirectory, "models");
        var embPath = Path.Combine(modelsDir, "artist_embeddings.bin");
        var namesPath = Path.Combine(modelsDir, "artist_names.txt");

        var emb = _artistStore.Artists.GetValueOrDefault(oldName);
        if (emb != null)
        {
            _artistStore.Add(newName, emb, _artistStore.GetImageCount(oldName));
            if (!string.Equals(oldName, newName, StringComparison.OrdinalIgnoreCase))
                _artistStore.Remove(oldName);
            _artistStore.Save(embPath);
        }

        _chineseLib.Register(newName, newName);
        if (!string.Equals(oldName, newName, StringComparison.OrdinalIgnoreCase))
            _chineseLib.RemoveArtistName(oldName);
        _chineseLib.SaveArtistNames(namesPath);
    }

    public async Task UpdateSingleImageSuppressionsAsync(
        long imageId,
        IReadOnlyCollection<string> oldTags,
        IReadOnlyCollection<string> newTags)
    {
        var oldSet = oldTags.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var newSet = newTags.ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (_characterTagSuppressionRepo != null)
        {
            var removedCharacters = oldSet.Where(t => !newSet.Contains(t) && IsCharacterTag(t)).ToList();
            if (removedCharacters.Count > 0)
                await _characterTagSuppressionRepo.SuppressAsync(imageId, removedCharacters);

            var addedCharacters = newSet.Where(IsCharacterTag).ToList();
            if (addedCharacters.Count > 0)
                await _characterTagSuppressionRepo.UnsuppressAsync(imageId, addedCharacters);
        }

        if (_artistTagSuppressionRepo == null)
            return;

        var removedCandidates = oldSet.Where(t => !newSet.Contains(t)).ToList();
        if (removedCandidates.Count > 0)
        {
            var kaloscopeSourced = (await _artistTagSuppressionRepo.GetKaloscopeSourcedTagsAsync([imageId]))
                .GetValueOrDefault(imageId);
            var removedArtists = removedCandidates
                .Where(t => IsArtistTag(t) || (kaloscopeSourced?.Contains(t) == true))
                .ToList();
            if (removedArtists.Count > 0)
                await _artistTagSuppressionRepo.SuppressAsync(imageId, removedArtists);
        }

        var addedTags = newSet.Where(t => !oldSet.Contains(t)).ToList();
        if (addedTags.Count > 0)
            await _artistTagSuppressionRepo.UnsuppressAsync(imageId, addedTags);
    }

    public async Task UnsuppressBatchForAddedTagAsync(IReadOnlyCollection<long> imageIds, string tag)
    {
        if (imageIds.Count == 0)
            return;

        if (_characterTagSuppressionRepo != null && IsCharacterTag(tag))
            await _characterTagSuppressionRepo.UnsuppressBatchAsync(imageIds.Select(id => (id, tag)).ToList());

        if (_artistTagSuppressionRepo != null)
            await _artistTagSuppressionRepo.UnsuppressBatchAsync(imageIds.Select(id => (id, tag)).ToList());
    }

    public async Task<List<(long Id, string Tag)>?> CaptureArtistSuppressionsBeforeBatchRemoveAsync(
        IReadOnlyCollection<long> imageIds,
        string tag)
    {
        if (_artistTagSuppressionRepo == null || imageIds.Count == 0)
            return null;

        if (IsArtistTag(tag))
            return imageIds.Select(id => (id, tag)).ToList();

        var kaloscopeSourced = await _artistTagSuppressionRepo.GetKaloscopeSourcedTagsAsync(imageIds);
        var trimmedTag = tag.Trim();
        return imageIds
            .Where(id => kaloscopeSourced.TryGetValue(id, out var set) && set.Contains(trimmedTag))
            .Select(id => (id, trimmedTag))
            .ToList();
    }

    public async Task SuppressBatchAfterRemoveAsync(
        IReadOnlyCollection<long> imageIds,
        string tag,
        List<(long Id, string Tag)>? artistSuppressions)
    {
        if (_characterTagSuppressionRepo != null && IsCharacterTag(tag))
            await _characterTagSuppressionRepo.SuppressBatchAsync(imageIds.Select(id => (id, tag)).ToList());

        if (artistSuppressions is { Count: > 0 } && _artistTagSuppressionRepo != null)
            await _artistTagSuppressionRepo.SuppressBatchAsync(artistSuppressions);
    }
}
