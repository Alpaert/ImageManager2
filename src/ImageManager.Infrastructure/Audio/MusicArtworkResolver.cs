namespace ImageManager.Infrastructure.Audio;

internal static class MusicArtworkResolver
{
    internal static ImageManager.Core.Models.ArtworkOrigin ClassifySidecar(string audioPath, string artworkPath)
    {
        var stem = Path.GetFileNameWithoutExtension(artworkPath);
        var named = stem.Equals(Path.GetFileNameWithoutExtension(audioPath), StringComparison.OrdinalIgnoreCase)
            || FileNames.Contains(stem, StringComparer.OrdinalIgnoreCase)
            || string.Equals(Path.GetFileName(Path.GetDirectoryName(artworkPath)), "Scans", StringComparison.OrdinalIgnoreCase);
        return named ? ImageManager.Core.Models.ArtworkOrigin.Sidecar : ImageManager.Core.Models.ArtworkOrigin.FolderImage;
    }

    private static readonly string[] FileNames =
    [
        "Cover", "Folder", "Front", "AlbumArt", "Album", "Artwork"
    ];

    private static readonly string[] Extensions =
    [
        ".jpg", ".jpeg", ".png", ".webp", ".bmp"
    ];

    private static readonly HashSet<string> AcceptedExtensions = new(Extensions, StringComparer.OrdinalIgnoreCase);

    private static readonly string[] SharedArtworkKeywords =
    [
        "cover", "front", "folder", "album", "art", "artwork", "jacket", "booklet"
    ];

    public static string? FindSidecarArtwork(string audioFilePath)
    {
        var directory = Path.GetDirectoryName(audioFilePath);
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            return null;

        // Single directory enumeration replaces up to 35 File.Exists + 8 directory scans per audio file.
        var directoryImages = ListDirectoryImages(directory);

        var audioStem = Path.GetFileNameWithoutExtension(audioFilePath);
        if (directoryImages.Count > 0 && !string.IsNullOrWhiteSpace(audioStem))
        {
            var sameStemArtwork = FindNamedArtwork(directoryImages, audioStem);
            if (sameStemArtwork is not null)
                return sameStemArtwork;
        }

        if (directoryImages.Count > 0)
        {
            var standardArtwork = FindStandardArtwork(directoryImages);
            if (standardArtwork is not null)
                return standardArtwork;
        }

        var scansArtwork = FindScansArtwork(directory);
        if (scansArtwork is not null)
            return scansArtwork;

        return directoryImages.Count > 0 ? FindSharedArtwork(directoryImages) : null;
    }

    private static List<string> ListDirectoryImages(string directory)
    {
        var images = new List<string>();
        try
        {
            foreach (var path in Directory.EnumerateFiles(directory))
            {
                if (AcceptedExtensions.Contains(Path.GetExtension(path)))
                    images.Add(path);
            }
        }
        catch
        {
        }
        return images;
    }

    private static string? FindNamedArtwork(List<string> directoryImages, string fileName)
    {
        string? best = null;
        var bestExtRank = int.MaxValue;
        string? bestName = null;

        for (var i = 0; i < directoryImages.Count; i++)
        {
            var path = directoryImages[i];
            if (!fileName.Equals(Path.GetFileNameWithoutExtension(path), StringComparison.OrdinalIgnoreCase))
                continue;

            var extRank = GetExtensionRank(path);
            var name = Path.GetFileName(path);
            if (best is null || IsBetterCandidate(extRank, name, bestExtRank, bestName!))
            {
                best = path;
                bestExtRank = extRank;
                bestName = name;
            }
        }

        return best;
    }

    private static string? FindStandardArtwork(List<string> directoryImages)
    {
        foreach (var fileName in FileNames)
        {
            var artwork = FindNamedArtwork(directoryImages, fileName);
            if (artwork is not null)
                return artwork;
        }

        return null;
    }

    private static string? FindScansArtwork(string directory)
    {
        var scansDirectory = Path.Combine(directory, "Scans");
        if (!Directory.Exists(scansDirectory))
            return null;

        var scansImages = ListDirectoryImages(scansDirectory);
        if (scansImages.Count == 0)
            return null;

        string? best = null;
        var bestExtRank = int.MaxValue;
        string? bestName = null;

        for (var i = 0; i < scansImages.Count; i++)
        {
            var path = scansImages[i];
            var extRank = GetExtensionRank(path);
            var name = Path.GetFileName(path);
            if (best is null || IsBetterCandidate(extRank, name, bestExtRank, bestName!))
            {
                best = path;
                bestExtRank = extRank;
                bestName = name;
            }
        }

        return best;
    }

    private static string? FindSharedArtwork(List<string> directoryImages)
    {
        string? best = null;
        var bestKeywordRank = int.MaxValue;
        var bestExtRank = int.MaxValue;
        string? bestName = null;

        for (var i = 0; i < directoryImages.Count; i++)
        {
            var path = directoryImages[i];
            var keywordRank = HasSharedArtworkKeyword(Path.GetFileNameWithoutExtension(path)) ? 0 : 1;
            var extRank = GetExtensionRank(path);
            var name = Path.GetFileName(path);
            if (best is null ||
                keywordRank < bestKeywordRank ||
                (keywordRank == bestKeywordRank && IsBetterCandidate(extRank, name, bestExtRank, bestName!)))
            {
                best = path;
                bestKeywordRank = keywordRank;
                bestExtRank = extRank;
                bestName = name;
            }
        }

        return best;
    }

    private static int GetExtensionRank(string path)
        => Array.FindIndex(Extensions, extension => extension.Equals(Path.GetExtension(path), StringComparison.OrdinalIgnoreCase));

    private static bool IsBetterCandidate(int extRank, string name, int bestExtRank, string bestName)
    {
        if (extRank != bestExtRank)
            return extRank < bestExtRank;
        var ci = StringComparer.OrdinalIgnoreCase.Compare(name, bestName);
        return ci != 0 ? ci < 0 : StringComparer.Ordinal.Compare(name, bestName) < 0;
    }

    private static bool HasSharedArtworkKeyword(string fileName)
    {
        return SharedArtworkKeywords.Any(keyword =>
            fileName.Contains(keyword, StringComparison.OrdinalIgnoreCase));
    }
}
