using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ImageManager.App.ViewModels;
using ImageManager.Common.Helpers;
using ImageManager.Core.Catalog.Duplicates;

namespace ImageManager.App.Catalog.Duplicates;

/// <summary>
/// 「已忽略非重复图片对」独立管理子 ViewModel：负责加载、展示、单条恢复与全量清空。
/// </summary>
public sealed partial class DuplicateIgnoredManagerViewModel : ViewModelBase
{
    private readonly IDuplicateIgnoreRepository _ignoreRepository;
    private readonly Action<string> _setStatus;
    private readonly Func<string, string, Task<bool>>? _confirmAsync;

    public ObservableCollection<DuplicateIgnoredPairItemViewModel> Items { get; } = new();

    [ObservableProperty] private bool _isOpen;
    [ObservableProperty] private int _count;

    public DuplicateIgnoredManagerViewModel(
        IDuplicateIgnoreRepository ignoreRepository,
        Action<string> setStatus,
        Func<string, string, Task<bool>>? confirmAsync = null)
    {
        _ignoreRepository = ignoreRepository ?? throw new ArgumentNullException(nameof(ignoreRepository));
        _setStatus = setStatus ?? throw new ArgumentNullException(nameof(setStatus));
        _confirmAsync = confirmAsync;
    }

    public Func<string, string, Task<bool>>? ConfirmActionAsync { get; set; }

    public async Task RefreshCountAsync(CancellationToken ct = default)
    {
        try
        {
            var ignored = await _ignoreRepository.LoadIgnoredPairSetAsync(ct);
            Count = ignored.Count;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.Warn($"[DuplicateIgnoredManager] 加载忽略数量失败: {ex.Message}");
        }
    }

    public async Task<int> AddIgnoredGroupAsync(IReadOnlyList<long> imageMetaIds, CancellationToken ct = default)
    {
        var inserted = await _ignoreRepository.AddIgnoredGroupAsync(imageMetaIds, ct);
        Count += inserted;
        return inserted;
    }

    [RelayCommand]
    public async Task OpenAsync()
    {
        IsOpen = true;
        await RefreshListAsync();
    }

    [RelayCommand]
    public void Close() => IsOpen = false;

    [RelayCommand]
    public async Task RestorePairAsync(DuplicateIgnoredPairItemViewModel? item)
    {
        if (item is null)
            return;

        try
        {
            if (await _ignoreRepository.RemoveIgnoredPairAsync(item.ImageIdA, item.ImageIdB))
            {
                Items.Remove(item);
                Count = Math.Max(0, Count - 1);
                _setStatus($"已恢复忽略记录：{item.FileNameA} ↔ {item.FileNameB}（下次扫描可重新检出）。");
            }
        }
        catch (Exception ex)
        {
            _setStatus($"恢复忽略记录失败：{ex.Message}");
            AppLogger.Warn($"[DuplicateIgnoredManager] 恢复忽略对失败: {ex.Message}");
        }
    }

    [RelayCommand]
    public async Task ClearAllAsync()
    {
        if (Items.Count == 0)
            return;

        var confirm = ConfirmActionAsync ?? _confirmAsync;
        if (confirm is not null &&
            !await confirm("清空已忽略名单", $"确定清空全部 {Items.Count} 条非重复忽略记录吗？"))
        {
            return;
        }

        try
        {
            var removed = await _ignoreRepository.ClearAllAsync();
            Items.Clear();
            Count = 0;
            _setStatus($"已清空全部 {removed} 条忽略记录。");
        }
        catch (Exception ex)
        {
            _setStatus($"清空忽略名单失败：{ex.Message}");
            AppLogger.Warn($"[DuplicateIgnoredManager] 清空忽略名单失败: {ex.Message}");
        }
    }

    private async Task RefreshListAsync()
    {
        try
        {
            var rows = await _ignoreRepository.GetIgnoredPairsAsync(500);
            Items.Clear();
            foreach (var row in rows)
                Items.Add(new DuplicateIgnoredPairItemViewModel(row));
            Count = Items.Count;
        }
        catch (Exception ex)
        {
            _setStatus($"加载已忽略名单失败：{ex.Message}");
            AppLogger.Warn($"[DuplicateIgnoredManager] 加载忽略名单失败: {ex.Message}");
        }
    }
}
