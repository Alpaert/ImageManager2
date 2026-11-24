using System;
using System.Threading;
using System.Threading.Tasks;
using ImageManager.Core.Models;

namespace ImageManager.Core.Services;

/// <summary>
/// Service contract for standalone Kaloscope 3.0 artist vector backfilling and dual-track matching.
/// </summary>
public interface IArtistMatchingService
{
    Task<ArtistMatchResult> MatchArtistsAsync(
        ArtistMatchRequest request,
        IProgress<ArtistMatchProgress>? progress = null,
        CancellationToken cancellationToken = default);
}
