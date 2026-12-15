using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Helpers;
using Yomori.Services;

namespace Yomori.Views;

public sealed partial class TasksPage
{
    private bool _mcpLaunchDialogOpen;

    private async void OnManageMcpLaunchEntries(object sender, RoutedEventArgs e)
    {
        if (_mcpLaunchDialogOpen || App.MainWindow is not { } window) return;
        var channel = VM.SelectedScope is { } scope ? VM.LocalMcpLaunchChannel(scope.Id) : null;
        if (channel is null || !CommitPendingFormEdits() || !VM.CanEditScripts || ScriptTransferGate.Busy)
        {
            await DialogHelper.ShowMessageAsync("无法管理 MCP 启动入口", "请选中一个启用的本机副会话，并等待任务或脚本传输结束。");
            return;
        }

        _mcpLaunchDialogOpen = true;
        try
        {
            var target = McpLocalLaunch.TargetKey(channel);
            bool Current() => _isPageLoaded && VM.CanEditScripts && !ScriptTransferGate.Busy &&
                ReferenceEquals(VM.LocalMcpLaunchChannel(channel.Id), channel) &&
                VM.SelectedScope?.Id == channel.Id && McpLocalLaunch.TargetKey(channel) == target;
            var list = new ComboBox { Header = "已批准入口", DisplayMemberPath = nameof(McpLocalLaunch.Name),
                ItemsSource = McpLocalLaunches.Read().Where(entry => entry.ChannelId == channel.Id).ToArray() };
            var content = new StackPanel { Spacing = 12 };
            content.Children.Add(new TextBlock
            {
                Text = $"通道「{channel.DisplayName}」。只批准 Program Files 中签名有效的 EXE。"
                    + "允许 AI 在这个副会话无参数启动该文件，不会自动添加或启动任务。文件变化后需重新批准。",
                TextWrapping = TextWrapping.Wrap,
            });
            content.Children.Add(list);
            var dialog = new ContentDialog
            {
                Title = "MCP 启动入口", Content = content, PrimaryButtonText = "选择启动程序",
                SecondaryButtonText = "撤销选中入口", CloseButtonText = "取消", IsSecondaryButtonEnabled = false,
            };
            list.SelectionChanged += (_, _) => dialog.IsSecondaryButtonEnabled = list.SelectedItem is McpLocalLaunch;
            var choice = await DialogHelper.ShowAsync(dialog);
            if (!await DialogHelper.ToUiThreadAsync(window) || !Current()) return;
            if (choice == ContentDialogResult.Secondary && list.SelectedItem is McpLocalLaunch selected)
            {
                McpLocalLaunches.Set(selected, revoke: true);
                await DialogHelper.ShowMessageAsync("已撤销", "任务配置保留，但 MCP 不再能添加或启动该入口。");
                return;
            }
            if (choice != ContentDialogResult.Primary) return;
            var path = await DialogHelper.PickOpenFileAsync(("已安装的启动程序", ".exe"));
            if (!await DialogHelper.ToUiThreadAsync(window) || path is null || !Current()) return;
            var verification = await Task.Run(() =>
            {
                using var file = McpLocalLaunches.OpenVerified(path, null, out var hash);
                return file is null ? null : hash;
            });
            if (!await DialogHelper.ToUiThreadAsync(window) || !Current()) return;
            if (verification is null)
            {
                await DialogHelper.ShowMessageAsync("入口未批准", "请选择 Program Files 中签名有效的本机 EXE。");
                return;
            }
            var approve = await DialogHelper.ShowMessageAsync("允许 MCP 启动此程序？",
                $"副会话：{channel.DisplayName}\n程序：{path}\n只允许无参数启动。以后可在这里撤销。",
                closeText: "取消", primaryText: "批准此入口");
            if (!await DialogHelper.ToUiThreadAsync(window) || approve != ContentDialogResult.Primary || !Current()) return;
            var name = VM.SelectedTask is { } task && string.Equals(task.ScriptPath, path, StringComparison.OrdinalIgnoreCase)
                ? task.DisplayName : Path.GetFileNameWithoutExtension(path);
            McpLocalLaunches.Set(new(Guid.NewGuid().ToString("N"), channel.Id, target, name, path, verification), revoke: false);
            await DialogHelper.ShowMessageAsync("已批准", "MCP 可以查询并添加此入口，或单独运行匹配的已登记任务。");
        }
        catch (Exception error)
        {
            FailureLog.Write("mcp-local-launch.ui", error);
            await DialogHelper.ShowMessageAsync("无法保存 MCP 启动入口", "未能读取或写入本机登记，请检查程序安装目录。");
        }
        finally { _mcpLaunchDialogOpen = false; }
    }
}
