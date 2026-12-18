using Yomori.Models;
using Yomori.Services;

namespace Yomori.ViewModels;

public sealed partial class MainViewModel
{
    internal bool CanEditMcpConfiguration => CanEditScripts && !IsRdpBusy
        && !ScriptTransferGate.BlocksStart && !BlocksManualQueueStart();

    internal event Action? McpDisplayPreferencesChanged;

    internal void RefreshMcpDisplayPreferences(bool clientModeChanged)
    {
        if (clientModeChanged && !ClientModes.UsesMstscax(RdpSettings.ClientMode))
            CloseIdleMstscaxChannels();
        RequestSurfaceRefresh();
        Post(() => McpDisplayPreferencesChanged?.Invoke());
    }

    internal void RefreshMcpAppearance() => Post(() =>
    {
        App.MainWindow?.ApplyThemePreference(Config.Theme);
        App.MainWindow?.ApplyBackdrop();
        McpDisplayPreferencesChanged?.Invoke();
    });

    internal bool SaveMcpConfiguration(Action apply, Action rollback, bool channelsChanged = false, bool tasksChanged = false)
    {
        if (!CanEditMcpConfiguration) return false;
        var orders = Tasks.Select(t => (t, t.Order)).ToArray();
        var saved = TrySaveEdit("mcp.config-edit", Guid.NewGuid().ToString("N"), apply, () =>
        {
            rollback();
            foreach (var (task, order) in orders) task.Order = order;
            Config.Tasks = new(Tasks);
        }, syncStartup: false);
        if (!saved) return false;
        if (channelsChanged) ReloadChannels(refreshReadiness: false);
        if (tasksChanged)
        {
            TaskListRevision++;
            RefreshChannelScopes();
        }
        return true;
    }
}
