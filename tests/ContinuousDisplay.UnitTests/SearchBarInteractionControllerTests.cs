using Avalonia.Controls;
using ImageManager.App.Search;
using Xunit;

namespace ContinuousDisplay.UnitTests;

public sealed class SearchBarInteractionControllerTests
{
    [Theory]
    [InlineData(28, 800, 300, 28)]       // 光标在左侧，弹窗紧跟光标左对齐
    [InlineData(320, 800, 300, 320)]     // 光标在中间，弹窗移动到插入点
    [InlineData(680, 800, 300, 500)]     // 光标靠近右边缘，钳制防止溢出搜索框右侧
    [InlineData(-12, 800, 300, 0)]       // 负偏移钳制为 0
    [InlineData(120, 240, 300, 0)]       // 搜索框比弹窗窄时保持左对齐
    [InlineData(double.NaN, 800, 300, 0)]
    public void ClampPopupHorizontalOffset_TracksCaretAndClampsWithinSearchBox(
        double caretX,
        double searchBoxWidth,
        double popupWidth,
        double expected)
    {
        var actual = SearchBarInteractionController.ClampPopupHorizontalOffset(caretX, searchBoxWidth, popupWidth);
        Assert.Equal(expected, actual, precision: 3);
    }

    [Fact]
    public void IsPointerOutsideSearchUi_RecognizesSearchBoxPopupAndToggleButton()
    {
        var root = new Grid();
        var searchBoxBorder = new Border();
        var searchBoxChild = new TextBox();
        searchBoxBorder.Child = searchBoxChild;

        var popupBorder = new Border();
        var popupFilterBox = new TextBox();
        popupBorder.Child = popupFilterBox;

        var toggleButton = new Button();
        var toggleLabel = new TextBlock();
        toggleButton.Content = toggleLabel;

        var sidebarNode = new TextBlock();

        root.Children.Add(searchBoxBorder);
        root.Children.Add(popupBorder);
        root.Children.Add(toggleButton);
        root.Children.Add(sidebarNode);

        Assert.False(SearchBarInteractionController.IsPointerOutsideSearchUi(
            searchBoxBorder, searchBoxBorder, popupBorder, toggleButton));
        Assert.False(SearchBarInteractionController.IsPointerOutsideSearchUi(
            searchBoxChild, searchBoxBorder, popupBorder, toggleButton));
        Assert.False(SearchBarInteractionController.IsPointerOutsideSearchUi(
            popupBorder, searchBoxBorder, popupBorder, toggleButton));
        Assert.False(SearchBarInteractionController.IsPointerOutsideSearchUi(
            popupFilterBox, searchBoxBorder, popupBorder, toggleButton));
        Assert.False(SearchBarInteractionController.IsPointerOutsideSearchUi(
            toggleButton, searchBoxBorder, popupBorder, toggleButton));
        Assert.False(SearchBarInteractionController.IsPointerOutsideSearchUi(
            toggleLabel, searchBoxBorder, popupBorder, toggleButton));

        // 点击侧边栏或空白根容器应判定为外部点击，触发自动关闭与离焦
        Assert.True(SearchBarInteractionController.IsPointerOutsideSearchUi(
            sidebarNode, searchBoxBorder, popupBorder, toggleButton));
        Assert.True(SearchBarInteractionController.IsPointerOutsideSearchUi(
            root, searchBoxBorder, popupBorder, toggleButton));
        Assert.True(SearchBarInteractionController.IsPointerOutsideSearchUi(
            null, searchBoxBorder, popupBorder, toggleButton));
    }

    [Theory]
    [InlineData(false, PopupPositionTrigger.PopupOpen, true)]
    [InlineData(false, PopupPositionTrigger.LayoutOrScroll, true)]
    [InlineData(false, PopupPositionTrigger.InputPointer, true)]
    [InlineData(false, PopupPositionTrigger.InputKeyboard, true)]
    [InlineData(true, PopupPositionTrigger.PopupOpen, false)]
    [InlineData(true, PopupPositionTrigger.LayoutOrScroll, false)]
    [InlineData(true, PopupPositionTrigger.InputPointer, true)]
    [InlineData(true, PopupPositionTrigger.InputKeyboard, true)]
    public void ShouldUpdatePopupPosition_RespectsCoTagAnchorLockUntilInputActivity(
        bool isLocked,
        PopupPositionTrigger trigger,
        bool expected)
    {
        Assert.Equal(expected, SearchBarInteractionController.ShouldUpdatePopupPosition(isLocked, trigger));
    }
}
