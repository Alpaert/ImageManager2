using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.VisualTree;
using ImageManager.App.ViewModels;
using ImageManager.App.Views.Settings;
using ImageManager.Common.Constants;
using ImageManager.Common.Helpers;
using ImageManager.Core.Models;

namespace ImageManager.App.Recognition;

public sealed record SamplePreviewSequence(
    List<string> Paths,
    int StartIndex,
    string? ErrorMessage = null);

/// <summary>
/// Manages opening native <see cref="PreviewWindow"/> sessions from sample thumbnail grids
/// inside <c>CustomLibraryManagerWindow</c>: off-thread path validation, single active window
/// coordination (protecting shared <c>ImagePreloader</c>), size/position persistence, and cleanup.
/// </summary>
public sealed class SamplePreviewLauncher : IDisposable
{
    private PreviewWindow? _activePreview;
    private CancellationTokenSource? _pendingCts;
    private int _openGeneration;
    private bool _disposed;

    public static SamplePreviewSequence BuildPreviewSequence(
        IEnumerable<string> candidatePaths,
        string targetFilePath,
        Func<string, bool>? fileExists = null)
    {
        if (string.IsNullOrWhiteSpace(targetFilePath))
            return new SamplePreviewSequence([], -1, "未找到样本文件路径，无法查看大图");

        if (!FileTypeConstants.IsImageFile(targetFilePath))
            return new SamplePreviewSequence([], -1, "当前文件不是可预览的图片格式");

        var exists = fileExists ?? File.Exists;
        if (!exists(targetFilePath))
            return new SamplePreviewSequence([], -1, $"原图文件不存在或已被移动：{Path.GetFileName(targetFilePath)}");

        var paths = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int targetIndex = -1;

        foreach (var rawPath in candidatePaths)
        {
            if (string.IsNullOrWhiteSpace(rawPath) || !seen.Add(rawPath))
                continue;

            bool isTarget = string.Equals(rawPath, targetFilePath, StringComparison.OrdinalIgnoreCase);
            if (!isTarget && (!FileTypeConstants.IsImageFile(rawPath) || !exists(rawPath)))
                continue;

            if (isTarget)
                targetIndex = paths.Count;

            paths.Add(rawPath);
        }

        if (targetIndex < 0)
        {
            paths.Insert(0, targetFilePath);
            targetIndex = 0;
        }

        return new SamplePreviewSequence(paths, targetIndex);
    }

    public static bool IsFromInteractiveControl(object? source)
    {
        var current = source as Visual;
        while (current != null)
        {
            if (current is Button or ToggleButton or CheckBox or TextBox or ComboBox)
                return true;

            current = current.GetVisualParent();
        }

        return false;
    }

    public async Task OpenAsync(
        Window owner,
        IReadOnlyList<string> candidatePaths,
        string targetFilePath,
        AppSettings? appSettings,
        Func<Task>? saveSettingsAsync,
        Action<string>? onStatusMessage = null,
        CancellationToken ct = default)
    {
        if (_disposed || !owner.IsVisible)
            return;

        int generation = Interlocked.Increment(ref _openGeneration);
        CancelPendingOpen();

        var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _pendingCts = linkedCts;
        var token = linkedCts.Token;

        SamplePreviewSequence sequence;
        try
        {
            sequence = await Task.Run(
                () => BuildPreviewSequence(candidatePaths, targetFilePath),
                token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[SamplePreviewLauncher] 构建预览列表失败: {ex.Message}");
            onStatusMessage?.Invoke($"无法打开大图预览：{ex.Message}");
            return;
        }

        if (_disposed || generation != _openGeneration || token.IsCancellationRequested || !owner.IsVisible)
            return;

        if (sequence.Paths.Count == 0)
        {
            if (!string.IsNullOrWhiteSpace(sequence.ErrorMessage))
                onStatusMessage?.Invoke(sequence.ErrorMessage);
            return;
        }

        try
        {
            CloseActivePreview();

            var win = PreviewWindow.Create(sequence.Paths, sequence.StartIndex);
            ApplyWindowPlacement(win, owner, appSettings);

            _activePreview = win;
            win.Closed += (_, _) =>
            {
                if (ReferenceEquals(_activePreview, win))
                    _activePreview = null;

                PersistWindowPlacement(win, appSettings, saveSettingsAsync);
            };

            win.Show(owner);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[SamplePreviewLauncher] 打开大图预览窗口失败 ({targetFilePath}): {ex.Message}");
            onStatusMessage?.Invoke($"无法打开大图预览：{ex.Message}");
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        Interlocked.Increment(ref _openGeneration);
        CancelPendingOpen();
        CloseActivePreview();
    }

    private static void ApplyWindowPlacement(PreviewWindow win, Window owner, AppSettings? appSettings)
    {
        if (appSettings is { PreviewWidth: > 0 })
            win.Width = appSettings.PreviewWidth;
        if (appSettings is { PreviewHeight: > 0 })
            win.Height = appSettings.PreviewHeight;

        var pv = win.DataContext as PreviewViewModel;
        if (pv != null && appSettings != null)
        {
            pv.SavedLeft = appSettings.PreviewLeft;
            pv.SavedTop = appSettings.PreviewTop;
        }

        win.WindowStartupLocation = WindowStartupLocation.Manual;
        if (pv != null && !double.IsNaN(pv.SavedLeft) && !double.IsNaN(pv.SavedTop))
        {
            win.Position = new PixelPoint((int)pv.SavedLeft, (int)pv.SavedTop);
            return;
        }

        var bounds = (owner.Screens.ScreenFromVisual(owner) ?? owner.Screens.Primary)?.WorkingArea
            ?? new PixelRect(0, 0, 1920, 1080);
        int width = (int)(double.IsFinite(win.Width) && win.Width > 0 ? win.Width : 960);
        int height = (int)(double.IsFinite(win.Height) && win.Height > 0 ? win.Height : 720);
        win.Position = new PixelPoint(
            bounds.X + Math.Max(0, (bounds.Width - width) / 2),
            bounds.Y + Math.Max(0, (bounds.Height - height) / 2));
    }

    private static void PersistWindowPlacement(
        PreviewWindow win,
        AppSettings? appSettings,
        Func<Task>? saveSettingsAsync)
    {
        if (appSettings == null)
            return;

        if (double.IsFinite(win.Width) && win.Width > 0)
            appSettings.PreviewWidth = win.Width;
        if (double.IsFinite(win.Height) && win.Height > 0)
            appSettings.PreviewHeight = win.Height;

        if (win.DataContext is PreviewViewModel pv)
        {
            appSettings.PreviewLeft = pv.SavedLeft;
            appSettings.PreviewTop = pv.SavedTop;
        }

        if (saveSettingsAsync != null)
            TaskHelper.FireAndForget(saveSettingsAsync, "SamplePreview.SaveSettings");
    }

    private void CloseActivePreview()
    {
        var previous = _activePreview;
        _activePreview = null;
        if (previous == null)
            return;

        try
        {
            previous.Close();
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[SamplePreviewLauncher] 关闭已有大图预览窗口失败: {ex.Message}");
        }
    }

    private void CancelPendingOpen()
    {
        var cts = Interlocked.Exchange(ref _pendingCts, null);
        if (cts == null)
            return;

        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
        finally { cts.Dispose(); }
    }
}
