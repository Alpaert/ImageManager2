using System.IO;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ImageManager.App.ViewModels;
using ImageManager.Common.Constants;
using ImageManager.Common.Helpers;
using ImageManager.Core.Models;

namespace ImageManager.App.Search;

/// <summary>
/// 协调主搜索栏的拖图识图、标签联想弹窗、Co-Tag 循环高亮、主题切换与搜索框键盘交互。
/// </summary>
internal sealed class SearchBarInteractionController
{
    private readonly Grid _rootGrid;
    private readonly TextBox _txtTagSearchA;
    private readonly ScrollViewer _thumbnailScrollViewer;
    private readonly Func<MainWindowViewModel> _requireVm;
    private readonly Func<string, Task> _handleImageSearchDropAsync;

    private bool _preserveTagSuggestionModeOnNextFocus;

    public SearchBarInteractionController(
        Grid rootGrid,
        TextBox txtTagSearchA,
        ScrollViewer thumbnailScrollViewer,
        Func<MainWindowViewModel> requireVm,
        Func<string, Task> handleImageSearchDropAsync)
    {
        _rootGrid = rootGrid;
        _txtTagSearchA = txtTagSearchA;
        _thumbnailScrollViewer = thumbnailScrollViewer;
        _requireVm = requireVm;
        _handleImageSearchDropAsync = handleImageSearchDropAsync;
    }

    /// <summary>Extract the first image file path from DragEventArgs</summary>
    internal static string? ExtractFirstImagePath(DragEventArgs e)
    {
        var dt = e.DataTransfer;
        if (dt == null) return null;
        var exts = FileTypeConstants.AllMediaExtensions.ToArray();

        foreach (var item in dt.Items)
        {
            // Method 1: GetText (works for internal drags with SetText)
            try
            {
                var m = item.GetType().GetMethod("GetText");
                if (m != null)
                {
                    var text = m.Invoke(item, null) as string;
                    if (!string.IsNullOrEmpty(text))
                    {
                        foreach (var line in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            var t = line.Trim();
                            if (exts.Contains(Path.GetExtension(t).ToLower()) && File.Exists(t))
                                return t;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"读取拖拽文本路径失败: {ex.Message}");
            }

            // Method 2: Try all formats for file paths
            try
            {
                foreach (var fmt in item.Formats)
                {
                    try
                    {
                        var raw = item.TryGetRaw(fmt);
                        if (raw == null) continue;

                        if (raw is string s && !string.IsNullOrEmpty(s))
                        {
                            foreach (var line in s.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                            {
                                var t = line.Trim();
                                if (exts.Contains(Path.GetExtension(t).ToLower()) && File.Exists(t))
                                    return t;
                            }
                        }
                        if (raw is System.Collections.IEnumerable en)
                        {
                            foreach (var obj in en)
                            {
                                var p = obj?.ToString();
                                if (p != null)
                                {
                                    var pathProp = obj?.GetType().GetProperty("Path");
                                    if (pathProp != null)
                                    {
                                        var uri = pathProp.GetValue(obj);
                                        var localPath = uri?.GetType().GetProperty("LocalPath")?.GetValue(uri) as string;
                                        if (localPath != null && exts.Contains(Path.GetExtension(localPath).ToLower()) && File.Exists(localPath))
                                            return localPath;
                                    }
                                    if (exts.Contains(Path.GetExtension(p).ToLower()) && File.Exists(p))
                                        return p;
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Warn($"解析拖拽原始格式失败: {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"枚举拖拽数据格式失败: {ex.Message}");
            }
        }
        return null;
    }

    internal static bool IsImeComposing(TextBox textBox) =>
        textBox.GetVisualDescendants()
            .OfType<TextPresenter>()
            .Any(presenter => !string.IsNullOrEmpty(presenter.PreeditText));

    public void DragSearchZone_DragOver(DragEventArgs e)
    {
        e.DragEffects = DragDropEffects.Copy;
        e.Handled = true;
    }

    public async Task DragSearchZone_DropAsync(DragEventArgs e)
    {
        if (e.Handled) return;
        e.Handled = true;
        var firstImage = ExtractFirstImagePath(e);
        if (firstImage != null)
            await _handleImageSearchDropAsync(firstImage);
    }

    public void WorkspaceTagTab_Click() => _txtTagSearchA.Focus();

    public async Task WorkspaceSuggestions_ClickAsync()
    {
        var vm = _requireVm();
        if (vm.IsTagSearchPopupOpen)
        {
            vm.IsTagSearchPopupOpen = false;
            return;
        }

        if (_txtTagSearchA.IsFocused)
            await vm.OnTagSearchGotFocusAsync();
        else
            _txtTagSearchA.Focus();
    }

    public async Task WorkspaceTheme_ClickAsync()
    {
        var vm = _requireVm();
        var dark = string.Equals(vm.AppSettings.ThemeVariant, "Light", StringComparison.OrdinalIgnoreCase);
        vm.AppSettings.ThemeVariant = dark ? "Dark" : "Light";
        ImageManager.App.App.ApplyColors(dark);
        await vm.SaveSettingsAsync();
    }

    public async Task TagSuggestion_ClickAsync(object? sender)
    {
        if (sender is Button btn && btn.Tag is TagCount tag)
        {
            var vm = _requireVm();
            vm.PreSearchScrollOffset = _thumbnailScrollViewer.Offset.Y;
            var wasCoTagMode = vm.IsSuggestionCoTagMode;
            await vm.SelectTagSuggestionCommand.ExecuteAsync(tag);

            if (wasCoTagMode && btn.Content is Border border)
            {
                var state = vm.GetCoTagState(tag.Name);
                border.Background = state switch
                {
                    1 => new SolidColorBrush(Color.Parse("#86D9B0")), // green: AND
                    2 => new SolidColorBrush(Color.Parse("#8CB8E8")), // blue: AND-each
                    3 => new SolidColorBrush(Color.Parse("#E8A0A0")), // red: NOT
                    _ => null
                };
            }

            _preserveTagSuggestionModeOnNextFocus = true;
            _txtTagSearchA.Focus();
            _txtTagSearchA.CaretIndex = _txtTagSearchA.Text?.Length ?? 0;
        }
    }

    public void TxtTagSearch_GotFocus(object? sender)
    {
        if (sender is not TextBox searchBox)
            return;

        var preserveCurrentMode = _preserveTagSuggestionModeOnNextFocus;
        _preserveTagSuggestionModeOnNextFocus = false;
        Dispatcher.UIThread.Post(() =>
        {
            if (searchBox.IsFocused)
                _ = _requireVm().OnTagSearchGotFocusAsync(preserveCurrentMode);
        }, DispatcherPriority.Background);
    }

    public async Task TxtTagSearch_KeyDownAsync(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && sender is TextBox textBox && !IsImeComposing(textBox))
        {
            var vm = _requireVm();
            vm.PreSearchScrollOffset = _thumbnailScrollViewer.Offset.Y;
            await vm.SearchByTagCommand.ExecuteAsync(null);
            _rootGrid.Focus();
            e.Handled = true;
        }
    }

    public void BtnStopSearch_Click() => _requireVm().StopSearchCommand.Execute(null);
}
