using ImageManager.Core.Models;

namespace ImageManager.Core.Services;

/// <summary>
/// 动态壁纸皮肤服务契约：
/// 负责从壁纸高速降采样提取主题色候选、按原比例无损直出高分辨率显示图像，
/// 以及仅在启用高斯模糊时离线按原图完整比例预计算模糊缓存。
/// </summary>
public interface IWallpaperSkinService
{
    /// <summary>快速采样图片（96×96），返回推荐主色列表与平均亮度评估。</summary>
    Task<WallpaperAnalysisResult> AnalyzeImageAsync(
        string imagePath,
        WallpaperToneMode toneMode = WallpaperToneMode.Auto,
        CancellationToken ct = default);

    /// <summary>
    /// 加载用于主窗口与预览框的高清显示图像字节：
    /// 常规分辨率且无需 EXIF 纠偏的原图直接零损耗读取源文件；
    /// 仅当超出 <paramref name="maxEdge"/> 或需 EXIF 方向纠偏时使用高质量 CatmullRom 重采样并输出无损 PNG。
    /// </summary>
    Task<byte[]?> LoadDisplayImageBytesAsync(
        string imagePath,
        int maxEdge = 4096,
        CancellationToken ct = default);

    /// <summary>
    /// 当启用高斯模糊（BlurRadius &gt; 0.1）时，保留原图完整比例离线预计算模糊缓存文件；
    /// 当模糊度为 0 时返回 null，直接使用原图渲染以保持最高清晰度。
    /// </summary>
    Task<string?> BakeWallpaperAsync(
        WallpaperSkinConfig config,
        string cacheDirectory,
        int maxEdge = 2560,
        double referenceViewportWidth = WallpaperBlurMath.DefaultReferenceViewportWidth,
        double referenceViewportHeight = WallpaperBlurMath.DefaultReferenceViewportHeight,
        CancellationToken ct = default);
}
