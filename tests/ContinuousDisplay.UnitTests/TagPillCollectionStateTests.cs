using ImageManager.App.Search;
using ImageManager.Core.Search;
using Xunit;

namespace ContinuousDisplay.UnitTests;

public sealed class TagPillCollectionStateTests
{
    [Fact]
    public void PillsAutoGroupInGreenBlueRedOrder()
    {
        var state = new TagPillCollectionState();
        state.AddOrUpdateChip("模糊", TagFilterKind.Exclude);
        state.AddOrUpdateChip("黑丝", TagFilterKind.IncludeAny);
        state.AddOrUpdateChip("洛茜", TagFilterKind.IncludeAll);
        state.AddOrUpdateChip("白丝", TagFilterKind.IncludeAny);
        state.AddOrUpdateChip("制服", TagFilterKind.IncludeAll);

        Assert.Equal(
            new[] { ("洛茜", TagFilterKind.IncludeAll), ("制服", TagFilterKind.IncludeAll), ("黑丝", TagFilterKind.IncludeAny), ("白丝", TagFilterKind.IncludeAny), ("模糊", TagFilterKind.Exclude) },
            state.Chips.Select(c => (c.TagName, c.Kind)).ToArray());

        var query = state.BuildQuery();
        Assert.Equal(["洛茜", "制服"], query.IncludeAllTags);
        Assert.Equal(["黑丝", "白丝"], query.IncludeAnyTags);
        Assert.Equal(["模糊"], query.ExcludeTags);
        Assert.False(query.OnlyUntagged);
    }

    [Fact]
    public void CycleChipAndCoTagStateStaySynchronized()
    {
        var state = new TagPillCollectionState();

        Assert.Equal(1, state.CycleCoTagChip("黑丝"));
        Assert.Equal(1, state.GetChipState("黑丝"));

        Assert.Equal(2, state.CycleCoTagChip("黑丝"));
        Assert.Equal(2, state.GetChipState("黑丝"));

        Assert.Equal(3, state.CycleCoTagChip("黑丝"));
        Assert.Equal(3, state.GetChipState("黑丝"));

        Assert.Equal(0, state.CycleCoTagChip("黑丝"));
        Assert.Empty(state.Chips);

        state.AddOrUpdateChip("洛茜", TagFilterKind.IncludeAll);
        var chip = Assert.Single(state.Chips);
        state.CycleChipKind(chip);
        Assert.Equal(TagFilterKind.IncludeAny, chip.Kind);
        state.CycleChipKind(chip);
        Assert.Equal(TagFilterKind.Exclude, chip.Kind);
        state.CycleChipKind(chip);
        Assert.Equal(TagFilterKind.IncludeAll, chip.Kind);
    }

    [Fact]
    public void CommitPendingInputAndUntaggedExclusivityWorkCorrectly()
    {
        var state = new TagPillCollectionState();
        Assert.True(state.CommitPendingInput("anon (画师)"));
        Assert.True(state.CommitPendingInput("R-18"));
        Assert.True(state.CommitPendingInput("-模糊"));

        var query = state.BuildQuery();
        Assert.Equal(["anon (画师)", "R-18"], query.IncludeAllTags);
        Assert.Equal(["模糊"], query.ExcludeTags);

        // 切到“无标签”时自动互斥清除普通胶囊
        Assert.True(state.CommitPendingInput("-every"));
        Assert.True(state.IsOnlyUntagged);
        Assert.True(state.BuildQuery().OnlyUntagged);

        // 再添加普通胶囊时自动清除“无标签”
        state.AddOrUpdateChip("银发", TagFilterKind.IncludeAll);
        Assert.False(state.IsOnlyUntagged);
        Assert.Equal(["银发"], state.BuildQuery().IncludeAllTags);

        // Backspace 移除最后一个胶囊
        Assert.True(state.RemoveLastChip());
        Assert.False(state.HasChips);
        Assert.True(state.BuildQuery().IsEmpty);
    }
}
