using System.Text;
using ImageManager.Common.Helpers;
using ImageManager.Core.Recognition;
using ImageManager.Infrastructure.Services.Inference;

namespace ImageManager.Infrastructure.Recognition;

/// <summary>
/// Atomic binary serializer for companion per-entry calibration &amp; guarded negative-cache snapshots
/// (<c>artist_feedback.bin</c> / <c>character_feedback.bin</c>).
/// Keeping feedback profiles in a companion file preserves 100% backward compatibility with existing
/// <c>artist_embeddings.bin</c> (v2) and <c>character_embeddings.bin</c> (v1) snapshots.
/// </summary>
public static class RecognitionFeedbackSnapshotSerializer
{
    public const string ArtistFeedbackFileName = "artist_feedback.bin";
    public const string CharacterFeedbackFileName = "character_feedback.bin";

    private const int FormatVersion = 1;
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("IMFB");

    public static string GetCompanionFilePath(string embeddingFilePath, bool isArtist)
    {
        var dir = Path.GetDirectoryName(embeddingFilePath) ?? string.Empty;
        return Path.Combine(dir, isArtist ? ArtistFeedbackFileName : CharacterFeedbackFileName);
    }

    public static void SaveAtomic(
        string path,
        int embeddingDim,
        IReadOnlyDictionary<string, RecognitionEntryRuntimeProfile> profiles)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var bw = new BinaryWriter(fs, Encoding.UTF8, leaveOpen: false))
            {
                bw.Write(Magic);
                bw.Write(FormatVersion);
                bw.Write(embeddingDim);
                bw.Write(profiles.Count);

                var normalizedCopy = new float[embeddingDim];
                foreach (var (name, profile) in profiles)
                {
                    bw.Write(name);
                    bw.Write(profile.CustomThreshold.HasValue);
                    if (profile.CustomThreshold.HasValue)
                        bw.Write(profile.CustomThreshold.Value);

                    bw.Write(profile.NegativeCacheEnabled);
                    bw.Write(profile.GrayZoneUpperBound);
                    bw.Write(profile.NegativeMarginDelta);

                    var validNegatives = profile.NegativeVectors
                        .Where(v => v != null && v.Length == embeddingDim)
                        .ToList();

                    bw.Write(validNegatives.Count);
                    foreach (var vec in validNegatives)
                    {
                        Array.Copy(vec, normalizedCopy, embeddingDim);
                        EmbeddingMath.Normalize(normalizedCopy);
                        for (int i = 0; i < embeddingDim; i++)
                            bw.Write(normalizedCopy[i]);
                    }
                }
            }

            File.Move(tempPath, path, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch (Exception cleanupEx)
            {
                AppLogger.Warn($"Failed to delete temporary feedback snapshot {tempPath}: {cleanupEx.Message}");
            }
            throw;
        }
    }

    public static Dictionary<string, RecognitionEntryRuntimeProfile> TryLoad(string path, int expectedDim)
    {
        var empty = new Dictionary<string, RecognitionEntryRuntimeProfile>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return empty;

        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: false);

            var magic = br.ReadBytes(4);
            if (magic.Length != 4 ||
                magic[0] != Magic[0] || magic[1] != Magic[1] || magic[2] != Magic[2] || magic[3] != Magic[3])
            {
                AppLogger.Warn($"Feedback snapshot has invalid magic header: {path}");
                return empty;
            }

            int version = br.ReadInt32();
            if (version != FormatVersion)
            {
                AppLogger.Warn($"Unsupported feedback snapshot version={version}: {path}");
                return empty;
            }

            int dim = br.ReadInt32();
            if (dim <= 0 || (expectedDim > 0 && dim != expectedDim))
            {
                AppLogger.Warn($"Feedback snapshot dimension mismatch expected={expectedDim} got={dim}: {path}");
                return empty;
            }

            int entryCount = br.ReadInt32();
            if (entryCount < 0 || entryCount > 1_000_000)
                return empty;

            var result = new Dictionary<string, RecognitionEntryRuntimeProfile>(entryCount, StringComparer.OrdinalIgnoreCase);
            for (int e = 0; e < entryCount; e++)
            {
                var name = br.ReadString();
                bool hasCustom = br.ReadBoolean();
                double? customThreshold = hasCustom ? br.ReadDouble() : null;
                bool negEnabled = br.ReadBoolean();
                double grayUpper = br.ReadDouble();
                double marginDelta = br.ReadDouble();

                int negCount = br.ReadInt32();
                if (negCount < 0 || negCount > 100_000)
                    throw new InvalidDataException($"Invalid negative vector count {negCount} for {name}");

                var negVectors = new List<float[]>(negCount);
                for (int n = 0; n < negCount; n++)
                {
                    var vec = new float[dim];
                    for (int i = 0; i < dim; i++)
                        vec[i] = br.ReadSingle();
                    EmbeddingMath.Normalize(vec);
                    negVectors.Add(vec);
                }

                result[name] = new RecognitionEntryRuntimeProfile(
                    EntryName: name,
                    CustomThreshold: customThreshold,
                    NegativeCacheEnabled: negEnabled,
                    GrayZoneUpperBound: grayUpper,
                    NegativeMarginDelta: marginDelta,
                    NegativeVectors: negVectors);
            }

            return result;
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"Failed to load companion feedback snapshot {path}, falling back to default rules: {ex.Message}");
            return empty;
        }
    }
}
