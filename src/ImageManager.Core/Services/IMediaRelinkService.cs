using ImageManager.Core.Models;

namespace ImageManager.Core.Services;

public interface IMediaRelinkService
{
    Task<MediaRelinkResult> RelinkAsync(MediaRelinkRequest request, CancellationToken cancellationToken = default);
}
