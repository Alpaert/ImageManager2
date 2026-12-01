using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ImageManager.App.Services;
using ImageManager.App.ViewModels;
using ImageManager.Common.Constants;
using ImageManager.Common.Helpers;
using ImageManager.Core.Models;

namespace ImageManager.App.Search;

public enum PopupPositionTrigger
{
    PopupOpen,
    LayoutOrScroll,
    InputPointer,
    InputKeyboard
}

/// <summary>
/// 协调主搜索栏的拖图识图、标签联想弹窗定位与失焦关闭、Co-Tag 循环高亮、主题切换与搜索框键盘交互。
/// </summary>
internal sealed class SearchBarInteractionController
{
    private const double DefaultPopupMaxWidth = 344;

    private readonly Window _window;
    private readonly Grid _rootGrid;
    private readonly Border _tagSearchBoxBorder;
    private readonly ScrollViewer _tagPillScrollViewer;
    private readonly TextBox _txtTagSearchA;
    private readonly Popup _tagSuggestionsPopup;
    private readonly Border _tagSuggestionsBorder;
    private readonly TextBox _txtCoTagFilterA;
    private readonly Button _btnWorkspaceSuggestions;
    private readonly ScrollViewer _thumbnailScrollViewer;
    private readonly Func<MainWindowViewModel> _requireVm;
    private readonly Func<string, Task> _handleImageSearchDropAsync;

    private WindowBase? _attachedPopupRoot;
    private bool _preserveTagSuggestionModeOnNextFocus;
    private bool _popupPositionUpdatePending;
    private bool _popupPositionLocked;

    public SearchBarInteractionController(
        Window window,
        Grid rootGrid,
        Border tagSearchBoxBorder,
        ScrollViewer tagPillScrollViewer,
        TextBox txtTagSearchA,
        Popup tagSuggestionsPopup,
        Border tagSuggestionsBorder,
        TextBox txtCoTagFilterA,
        Button btnWorkspaceSuggestions,
        ScrollViewer thumbnailScrollViewer,
        Func<MainWindowViewModel> requireVm,
        Func<string, Task> handleImageSearchDropAsync)
    {
        _window = window;
        _rootGrid = rootGrid;
        _tagSearchBoxBorder = tagSearchBoxBorder;
        _tagPillScrollViewer = tagPillScrollViewer;
        _txtTagSearchA = txtTagSearchA;
        _tagSuggestionsPopup = tagSuggestionsPopup;
        _tagSuggestionsBorder = tagSuggestionsBorder;
        _txtCoTagFilterA = txtCoTagFilterA;
        _btnWorkspaceSuggestions = btnWorkspaceSuggestions;
        _thumbnailScrollViewer = thumbnailScrollViewer;
        _requireVm = requireVm;
        _handleImageSearchDropAsync = handleImageSearchDropAsync;
    }

    public void Attach()
    {
        _window.AddHandler(
            InputElement.PointerPressedEvent,
            OnWindowPointerPressed,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        _window.Deactivated += OnHostDeactivated;
        _window.PositionChanged += OnWindowPositionChanged;
        _window.SizeChanged += (_, _) => ScheduleUpdatePopupPosition();

        _tagSearchBoxBorder.PointerPressed += OnTagSearchBoxBorderPointerPressed;
        _tagPillScrollViewer.PointerWheelChanged += OnTagPillScrollWheelChanged;
        _tagPillScrollViewer.ScrollChanged += (_, _) => ScheduleUpdatePopupPosition();

        _tagSuggestionsPopup.Opened += OnPopupOpened;
        _tagSuggestionsPopup.Closed += OnPopupClosed;
        _tagSuggestionsBorder.SizeChanged += (_, _) => ScheduleUpdatePopupPosition(PopupPositionTrigger.LayoutOrScroll);

        _txtTagSearchA.AddHandler(InputElement.PointerPressedEvent, OnTagSearchInputPointerPressed, RoutingStrategies.Tunnel);
        _txtTagSearchA.PropertyChanged += OnTagSearchBoxPropertyChanged;
        _txtTagSearchA.PointerReleased += (_, _) => ScheduleUpdatePopupPosition(PopupPositionTrigger.InputPointer);
        _txtTagSearchA.KeyUp += OnTagSearchInputKeyUp;
        _txtCoTagFilterA.KeyDown += OnCoTagFilterKeyDown;
    }

    /// <summary>
    /// 判定在当前锚点锁定状态下，指定触发源是否应触发弹窗重定位。
    /// 共现模式鼠标连点锁定后，忽略被动布局/滚动漂移，仅在重新打开、点击输入框或键盘操作输入框时恢复跟随。
    /// </summary>
    internal static bool ShouldUpdatePopupPosition(bool isLocked, PopupPositionTrigger trigger) =>
        !isLocked || trigger is PopupPositionTrigger.InputPointer or PopupPositionTrigger.InputKeyboard;

    /// <summary>
    /// 将基于光标 X 坐标计算出的弹窗左边缘偏移钳制在搜索框可用宽度内，避免溢出右侧边界。
    /// </summary>
    internal static double ClampPopupHorizontalOffset(double caretX, double searchBoxWidth, double popupWidth)
    {
        if (double.IsNaN(caretX) || double.IsInfinity(caretX))
            return 0;

        var effectivePopupWidth = popupWidth > 0 ? popupWidth : DefaultPopupMaxWidth;
        var maxOffset = searchBoxWidth > 0
            ? Math.Max(0, searchBoxWidth - effectivePopupWidth)
            : Math.Max(0, caretX);
        return Math.Clamp(caretX, 0, maxOffset);
    }

    /// <summary>
    /// 判断一次主窗口点击是否命中在“搜索框 / 联想弹窗 / 标签联想切换按钮”之外。
    /// </summary>
    internal static bool IsPointerOutsideSearchUi(
        Visual? source,
        Visual searchBoxBorder,
        Visual popupContentBorder,
        Visual toggleButton)
    {
        if (source is null)
            return true;

        return !IsVisualWithin(source, searchBoxBorder) &&
               !IsVisualWithin(source, popupContentBorder) &&
               !IsVisualWithin(source, toggleButton);
    }

    private static bool IsVisualWithin(Visual source, Visual ancestor)
    {
        if (ReferenceEquals(source, ancestor))
            return true;

        foreach (var current in source.GetVisualAncestors())
        {
            if (ReferenceEquals(current, ancestor))
                return true;
        }

        if (source is ILogical logicalSource)
        {
            foreach (var current in logicalSource.GetLogicalAncestors())
            {
                if (ReferenceEquals(current, ancestor))
                    return true;
            }
        }

        return false;
    }

    private bool HasFocusableChildTarget(Visual? source)
    {
        var current = source;
        while (current is not null && !ReferenceEquals(current, _rootGrid))
        {
            if (current is InputElement { Focusable: true, IsEffectivelyEnabled: true })
                return true;
            current = current.GetVisualParent();
        }

        return false;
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
            DismissTagSuggestionsAndBlur();
            return;
        }

        UpdatePopupPosition();
        if (_txtTagSearchA.IsFocused)
            await vm.OnTagSearchGotFocusAsync();
        else
            _txtTagSearchA.Focus();
    }

    public async Task WorkspaceTheme_ClickAsync()
    {
        var vm = _requireVm();
        var activePalette = ThemeSkinManager.ActivePalette;
        var hasWallpaper = activePalette is { HasWallpaperSkin: true };
        var currentlyDark = hasWallpaper
            ? !activePalette!.IsLightTone
            : !string.Equals(vm.AppSettings.ThemeVariant, "Light", StringComparison.OrdinalIgnoreCase);
        var targetDark = !currentlyDark;

        vm.AppSettings.ThemeVariant = targetDark ? "Dark" : "Light";
        if (hasWallpaper)
            vm.AppSettings.WallpaperToneMode = (targetDark ? WallpaperToneMode.Dark : WallpaperToneMode.Light).ToString();

        ThemeSkinManager.RefreshAfterBaseThemeToggle(vm.AppSettings);
        if (hasWallpaper)
            vm.StatusText = targetDark
                ? "已切换壁纸透叠为深色模式"
                : "已切换壁纸透叠为浅色模式";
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
                ApplyCoTagChipState(border, vm.GetCoTagState(tag.Name));

            _preserveTagSuggestionModeOnNextFocus = true;
            if (wasCoTagMode)
                _popupPositionLocked = true;

            ScrollPillsToEnd();
            _txtTagSearchA.Focus();
            _txtTagSearchA.CaretIndex = _txtTagSearchA.Text?.Length ?? 0;
            if (!wasCoTagMode)
                ScheduleUpdatePopupPosition(PopupPositionTrigger.PopupOpen);
        }
    }

    internal static void ApplyCoTagChipState(Border border, int state)
    {
        border.Classes.Set("co-tag-and", state == 1);
        border.Classes.Set("co-tag-or", state == 2);
        border.Classes.Set("co-tag-not", state == 3);
    }

    public void TagPill_Click(object? sender)
    {
        if (sender is Button { Tag: TagFilterChipItem chip })
        {
            _requireVm().SearchWorkspace.TagPills.CycleChipKind(chip);
            ScrollPillsToEnd();
            ScheduleUpdatePopupPosition(PopupPositionTrigger.LayoutOrScroll);
        }
    }

    public void TagPillRemove_Click(object? sender)
    {
        if (sender is Button { Tag: TagFilterChipItem chip })
        {
            _requireVm().SearchWorkspace.TagPills.RemoveChip(chip);
            ScheduleUpdatePopupPosition(PopupPositionTrigger.LayoutOrScroll);
        }
    }

    public void ClearTagSearchInput_Click()
    {
        _preserveTagSuggestionModeOnNextFocus = false;
        _popupPositionLocked = false;
        _requireVm().ClearTagSearchInputCommand.Execute(null);
        _tagPillScrollViewer.Offset = new Vector(0, _tagPillScrollViewer.Offset.Y);
        BlurTagSearchInputs();
    }

    public void TagUntaggedShortcut_Click()
    {
        _popupPositionLocked = false;
        _requireVm().SearchWorkspace.TagSuggestions.SelectOnlyUntagged();
        ScrollPillsToEnd();
        _txtTagSearchA.Focus();
        ScheduleUpdatePopupPosition(PopupPositionTrigger.PopupOpen);
    }

    public void TxtTagSearch_GotFocus(object? sender)
    {
        if (sender is not TextBox searchBox)
            return;

        if (!_popupPositionLocked)
            UpdatePopupPosition();
        var preserveCurrentMode = _preserveTagSuggestionModeOnNextFocus;
        _preserveTagSuggestionModeOnNextFocus = false;
        Dispatcher.UIThread.Post(() =>
        {
            if (searchBox.IsFocused)
            {
                if (!_popupPositionLocked)
                    UpdatePopupPosition();
                _ = _requireVm().OnTagSearchGotFocusAsync(preserveCurrentMode);
            }
        }, DispatcherPriority.Background);
    }

    public async Task TxtTagSearch_KeyDownAsync(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            var vm = _requireVm();
            if (vm.IsTagSearchPopupOpen || _txtTagSearchA.IsFocused)
            {
                DismissTagSuggestionsAndBlur();
                e.Handled = true;
            }
            return;
        }

        if (e.Key == Key.Back && sender is TextBox backspaceBox && !IsImeComposing(backspaceBox))
        {
            _popupPositionLocked = false;
            var isEmptyOrAtStart = string.IsNullOrEmpty(backspaceBox.Text) ||
                                   (backspaceBox.CaretIndex == 0 && backspaceBox.SelectionStart == backspaceBox.SelectionEnd);
            if (isEmptyOrAtStart && _requireVm().SearchWorkspace.TagPills.RemoveLastChip())
            {
                ScheduleUpdatePopupPosition(PopupPositionTrigger.InputKeyboard);
                e.Handled = true;
                return;
            }
        }

        if (e.Key == Key.Enter && sender is TextBox textBox && !IsImeComposing(textBox))
        {
            var vm = _requireVm();
            vm.PreSearchScrollOffset = _thumbnailScrollViewer.Offset.Y;
            await vm.SearchByTagCommand.ExecuteAsync(null);
            ScrollPillsToEnd();
            _rootGrid.Focus();
            e.Handled = true;
            return;
        }

        if (!IsModifierOnlyKey(e.Key))
        {
            _popupPositionLocked = false;
            ScheduleUpdatePopupPosition(PopupPositionTrigger.InputKeyboard);
        }
    }

    public void BtnStopSearch_Click() => _requireVm().StopSearchCommand.Execute(null);

    private async void OnCoTagFilterKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DismissTagSuggestionsAndBlur();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter && sender is TextBox textBox && !IsImeComposing(textBox))
        {
            var vm = _requireVm();
            vm.PreSearchScrollOffset = _thumbnailScrollViewer.Offset.Y;
            await vm.SearchByTagCommand.ExecuteAsync(null);
            DismissTagSuggestionsAndBlur();
            e.Handled = true;
        }
    }

    private void OnWindowPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_window.DataContext is not MainWindowViewModel vm)
            return;

        var isSearchActive = vm.IsTagSearchPopupOpen ||
                             _txtTagSearchA.IsFocused ||
                             _txtCoTagFilterA.IsFocused ||
                             _tagSuggestionsBorder.IsKeyboardFocusWithin;
        if (!isSearchActive)
            return;

        var source = e.Source as Visual;
        if (!IsPointerOutsideSearchUi(source, _tagSearchBoxBorder, _tagSuggestionsBorder, _btnWorkspaceSuggestions))
            return;

        vm.DismissTagSearchSuggestions();

        if (!HasFocusableChildTarget(source))
        {
            BlurTagSearchInputs();
        }
        else
        {
            // 若点击的控件本身未接管键盘焦点（如不可聚焦容器、部分按钮/画廊区域），补做一次离焦
            Dispatcher.UIThread.Post(() =>
            {
                if (_txtTagSearchA.IsFocused || _txtCoTagFilterA.IsFocused || _tagSuggestionsBorder.IsKeyboardFocusWithin)
                    BlurTagSearchInputs();
            }, DispatcherPriority.Input);
        }
    }

    private void OnHostDeactivated(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_window.DataContext is not MainWindowViewModel vm)
                return;

            var isSearchActive = vm.IsTagSearchPopupOpen ||
                                 _txtTagSearchA.IsFocused ||
                                 _txtCoTagFilterA.IsFocused ||
                                 _tagSuggestionsBorder.IsKeyboardFocusWithin;
            if (!isSearchActive)
                return;

            if (_window.IsActive || IsPopupWindowActive())
                return;

            DismissTagSuggestionsAndBlur();
        }, DispatcherPriority.Input);
    }

    private void OnWindowPositionChanged(object? sender, PixelPointEventArgs e)
    {
        if (_window.DataContext is MainWindowViewModel { IsTagSearchPopupOpen: true })
            DismissTagSuggestionsAndBlur();
    }

    private void OnPopupOpened(object? sender, EventArgs e)
    {
        _popupPositionLocked = false;
        AttachPopupRootDeactivated();
        UpdatePopupPosition();
        ScheduleUpdatePopupPosition(PopupPositionTrigger.PopupOpen);
    }

    private void OnPopupClosed(object? sender, EventArgs e)
    {
        _popupPositionLocked = false;
    }

    private void AttachPopupRootDeactivated()
    {
        var popupRoot = TopLevel.GetTopLevel(_tagSuggestionsBorder) as WindowBase;
        if (ReferenceEquals(popupRoot, _window))
            popupRoot = null;
        if (ReferenceEquals(popupRoot, _attachedPopupRoot))
            return;

        if (_attachedPopupRoot is not null)
            _attachedPopupRoot.Deactivated -= OnHostDeactivated;

        _attachedPopupRoot = popupRoot;
        if (_attachedPopupRoot is not null)
            _attachedPopupRoot.Deactivated += OnHostDeactivated;
    }

    private bool IsPopupWindowActive()
    {
        var popupRoot = TopLevel.GetTopLevel(_tagSuggestionsBorder) as WindowBase;
        return popupRoot is { IsActive: true };
    }

    private void DismissTagSuggestionsAndBlur()
    {
        _popupPositionLocked = false;
        if (_window.DataContext is MainWindowViewModel vm)
            vm.DismissTagSearchSuggestions();
        BlurTagSearchInputs();
    }

    private void BlurTagSearchInputs()
    {
        if (_txtTagSearchA.IsFocused || _txtCoTagFilterA.IsFocused || _tagSuggestionsBorder.IsKeyboardFocusWithin)
            _rootGrid.Focus();
    }

    private void OnTagSearchInputPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _popupPositionLocked = false;
        ScheduleUpdatePopupPosition(PopupPositionTrigger.InputPointer);
    }

    private void OnTagSearchInputKeyUp(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Escape || IsModifierOnlyKey(e.Key))
            return;

        _popupPositionLocked = false;
        ScheduleUpdatePopupPosition(PopupPositionTrigger.InputKeyboard);
    }

    private static bool IsModifierOnlyKey(Key key) =>
        key is Key.LeftShift or Key.RightShift or Key.LeftCtrl or Key.RightCtrl or
            Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin;

    private void OnTagSearchBoxPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == TextBox.TextProperty)
        {
            if (!string.IsNullOrEmpty(_txtTagSearchA.Text))
            {
                _popupPositionLocked = false;
                ScheduleUpdatePopupPosition(PopupPositionTrigger.InputKeyboard);
            }
            else
            {
                ScheduleUpdatePopupPosition(PopupPositionTrigger.LayoutOrScroll);
            }
            return;
        }

        if (e.Property == TextBox.CaretIndexProperty || e.Property == Visual.BoundsProperty)
            ScheduleUpdatePopupPosition(PopupPositionTrigger.LayoutOrScroll);
    }

    private void ScheduleUpdatePopupPosition(PopupPositionTrigger trigger = PopupPositionTrigger.LayoutOrScroll)
    {
        if (!ShouldUpdatePopupPosition(_popupPositionLocked, trigger))
            return;

        if (trigger is PopupPositionTrigger.InputPointer or PopupPositionTrigger.InputKeyboard)
            _popupPositionLocked = false;

        if (_popupPositionUpdatePending)
            return;

        _popupPositionUpdatePending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _popupPositionUpdatePending = false;
            if (ShouldUpdatePopupPosition(_popupPositionLocked, trigger))
                UpdatePopupPosition();
        }, DispatcherPriority.Render);
    }

    private void OnTagSearchBoxBorderPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is Visual source && source.FindAncestorOfType<Button>(includeSelf: true) is not null)
            return;

        _popupPositionLocked = false;
        if (!_txtTagSearchA.IsFocused)
            _txtTagSearchA.Focus();
        ScheduleUpdatePopupPosition(PopupPositionTrigger.InputPointer);
    }

    private void OnTagPillScrollWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        var maxX = Math.Max(0, _tagPillScrollViewer.Extent.Width - _tagPillScrollViewer.Viewport.Width);
        if (maxX <= 0)
            return;

        var delta = Math.Abs(e.Delta.X) > 0.01 ? e.Delta.X : e.Delta.Y;
        var nextX = Math.Clamp(_tagPillScrollViewer.Offset.X - delta * 36, 0, maxX);
        _tagPillScrollViewer.Offset = new Vector(nextX, _tagPillScrollViewer.Offset.Y);
        e.Handled = true;
    }

    private void ScrollPillsToEnd()
    {
        Dispatcher.UIThread.Post(() =>
        {
            var maxX = Math.Max(0, _tagPillScrollViewer.Extent.Width - _tagPillScrollViewer.Viewport.Width);
            if (maxX > 0)
                _tagPillScrollViewer.Offset = new Vector(maxX, _tagPillScrollViewer.Offset.Y);
        }, DispatcherPriority.Render);
    }

    private void UpdatePopupPosition()
    {
        var caretX = ResolveCaretXRelativeToSearchBox();
        var searchBoxWidth = _tagSearchBoxBorder.Bounds.Width;
        var horizontalPadding = _tagSuggestionsBorder.Padding.Left + _tagSuggestionsBorder.Padding.Right;
        var measuredGlassWidth = _tagSuggestionsBorder.Bounds.Width - horizontalPadding;
        var popupWidth = measuredGlassWidth > 0
            ? measuredGlassWidth
            : DefaultPopupMaxWidth;
        var clampedX = ClampPopupHorizontalOffset(caretX, searchBoxWidth, popupWidth);
        var anchorHeight = Math.Max(1, _tagSearchBoxBorder.Bounds.Height);
        var nextRect = new Rect(clampedX, 0, 1, anchorHeight);

        if (_tagSuggestionsPopup.PlacementRect != nextRect)
            _tagSuggestionsPopup.PlacementRect = nextRect;
    }

    private double ResolveCaretXRelativeToSearchBox()
    {
        var presenter = _txtTagSearchA.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault();
        if (presenter?.TextLayout is { } layout)
        {
            var textLength = _txtTagSearchA.Text?.Length ?? 0;
            var caretIndex = Math.Clamp(_txtTagSearchA.CaretIndex, 0, textLength);
            var caretRect = layout.HitTestTextPosition(caretIndex);
            var translated = presenter.TranslatePoint(new Point(caretRect.X, 0), _tagSearchBoxBorder);
            if (translated.HasValue)
                return translated.Value.X;
        }

        var boxOrigin = _txtTagSearchA.TranslatePoint(new Point(0, 0), _tagSearchBoxBorder);
        return boxOrigin?.X ?? 0;
    }
}
