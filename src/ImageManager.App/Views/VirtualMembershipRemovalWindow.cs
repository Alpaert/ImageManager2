using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;
using ImageManager.Core.Models;

namespace ImageManager.App.Views;

internal sealed class VirtualMembershipRemovalWindow : Window
{
    internal sealed record Candidate(VirtualFolderMembership Membership, string FilePath, string FolderPath)
    {
        public bool IsChecked { get; set; }
        public string FileName => Path.GetFileName(FilePath);
    }

    public VirtualMembershipRemovalWindow(IReadOnlyList<Candidate> candidates)
    {
        Title = "选择要移出的关联";
        Width = 560;
        Height = 440;
        MinWidth = 400;
        MinHeight = 320;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var list = new ListBox
        {
            ItemsSource = candidates,
            ItemTemplate = new FuncDataTemplate<Candidate>((candidate, _) =>
            {
                if (candidate == null) return null;
                var check = new CheckBox
                {
                    Content = new StackPanel
                    {
                        Children =
                        {
                            new TextBlock { Text = candidate.FileName, TextTrimming = TextTrimming.CharacterEllipsis },
                            new TextBlock { Text = candidate.FolderPath, Opacity = 0.75, TextTrimming = TextTrimming.CharacterEllipsis }
                        }
                    }
                };
                check.Bind(ToggleButton.IsCheckedProperty, new Binding(nameof(Candidate.IsChecked)) { Mode = BindingMode.TwoWay });
                ToolTip.SetTip(check, $"{candidate.FilePath}\n{candidate.FolderPath}");
                return check;
            })
        };

        var hint = new TextBlock { Text = "勾选要移出的关联。源文件会保留。", TextWrapping = TextWrapping.Wrap };
        var cancel = new Button { Content = "取消", IsCancel = true };
        var remove = new Button { Content = "移出所选关联", IsDefault = true };
        cancel.Click += (_, _) => Close(null);
        remove.Click += (_, _) =>
        {
            var chosen = candidates.Where(candidate => candidate.IsChecked).Select(candidate => candidate.Membership).ToArray();
            if (chosen.Length == 0)
                hint.Text = "请先勾选至少一条关联。";
            else
                Close(chosen);
        };
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8, Children = { cancel, remove }
        };
        Grid.SetRow(list, 1);
        Grid.SetRow(buttons, 2);
        Content = new Grid
        {
            Margin = new Thickness(20), RowSpacing = 10, RowDefinitions = new RowDefinitions("Auto,*,Auto"),
            Children = { hint, list, buttons }
        };
    }
}
