using System.Text.Json;
using Yomori.Models;

namespace Yomori.Services;

public sealed partial class YomoriMcpServer
{
    private async Task<object> LocalLaunchAsync(string tool, JsonElement raw)
    {
        ScriptRequest request;
        try { request = ScriptRequest.Parse(tool, raw); }
        catch (ArgumentException) { return ScriptError("invalid_arguments", "请使用准确的通道 ID 和已登记引用；不接受路径、参数或命令。"); }

        var trace = Guid.NewGuid().ToString("N")[..12];
        try
        {
            CancellationToken lifetime;
            lock (_lifecycleGate) lifetime = _listenerCts?.Token ?? new CancellationToken(true);
            return await OnUiAsync(() => LocalLaunchOnUiAsync(request, lifetime, trace)).Unwrap().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            FailureLog.Write("mcp-local-launch.request", error, trace);
            return ScriptError("unavailable", $"未能核对本机入口或运行状态。诊断编号 {trace}");
        }
    }

    private async Task<object> LocalLaunchOnUiAsync(ScriptRequest request, CancellationToken lifetime, string trace)
    {
        lifetime.ThrowIfCancellationRequested();
        var channel = _vm.LocalMcpLaunchChannel(request.ChannelId!);
        if (channel is null) return ScriptError("invalid_channel", "请指定已启用的本机副会话通道。");
        var entries = McpLocalLaunches.Read().Where(e => e.Matches(channel)).ToArray();
        if (request.Action == "approved_local")
            return Ok(new { entries = entries.Select(e => e.Describe()).ToArray() });
        if (!_vm.Config.McpAllowControl)
            return ScriptError("read_only", "本机 MCP 控制未启用。");
        if (!_vm.CanEditScripts || _vm.IsRdpBusy || ScriptTransferGate.Busy)
            return ScriptError("busy", "队列、通道或脚本正在操作，请稍后重新预览。");

        var task = ResolveTask();
        bool run = request.Action == "run_one";
        if (run && task is null) return ScriptError("stale", "请重新查询指定通道的脚本任务。");
        var entry = run
            ? entries.SingleOrDefault(e => string.Equals(e.Path, task!.ScriptPath, StringComparison.OrdinalIgnoreCase))
            : entries.SingleOrDefault(e => e.Id == request.EntryId);
        if (entry is null)
            return ScriptError("not_approved", "请先在本机任务编排中批准对应入口。");

        // Keep the exact file open without write/delete sharing through the launch attempt and agent completion.
        var verifiedFile = await Task.Run(() => McpLocalLaunches.OpenVerified(entry.Path, entry.Sha256, out _), lifetime);
        if (verifiedFile is null) return ScriptError("entry_changed", "启动器文件或签名已变更，请在本机重新批准。");

        bool transferred = false;
        try { return await OnUiAsync(CommitAsync).Unwrap().ConfigureAwait(false); }
        finally { if (!transferred) verifiedFile.Dispose(); }

        async Task<object> CommitAsync()
        {
            // This UI continuation is the admission boundary. Re-check anything that could change during I/O.
            lifetime.ThrowIfCancellationRequested();
            if (!_vm.Config.McpAllowControl || !_vm.CanEditScripts || _vm.IsRdpBusy || ScriptTransferGate.Busy ||
                !ReferenceEquals(_vm.LocalMcpLaunchChannel(channel.Id), channel) || !entry.Matches(channel) ||
                !McpLocalLaunches.Read().Contains(entry) || run && !ReferenceEquals(ResolveTask(), task))
                return ScriptError("stale", "任务、通道或授权已变更，请重新预览。");
            if (!run && _vm.Tasks.Any(t => t.IsScriptTask && t.ChannelId == channel.Id &&
                string.Equals(t.ScriptPath, entry.Path, StringComparison.OrdinalIgnoreCase)))
                return ScriptError("conflict", "此通道已经登记了相同启动器。");

            var digest = ScriptSetup.Digest(new { request = request with { Confirmation = null },
                entry, listener = lifetime.GetHashCode() });
            var preview = new { action = request.Action, channelId = channel.Id,
                name = task?.DisplayName ?? entry.Name, file = Path.GetFileName(entry.Path), starts = run, queueChanged = !run };
            if (request.Confirmation is null)
                return Ok(new { status = "confirmation_required", preview,
                    confirmation = _scriptConfirmations.Issue(digest), expiresIn = 120 });
            if (!_scriptConfirmations.Consume(request.Confirmation, digest))
                return ScriptError("stale", "请重新预览并确认。");

            if (!run)
                return _vm.SaveScriptEdit(null, entry.Task(enabled: false), trace)
                    ? Ok(new { status = "saved", channelId = channel.Id, enabled = false, started = false })
                    : ScriptError("save_failed", $"任务未保存。诊断编号 {trace}");

            transferred = true;
            var result = await _vm.RunMcpLauncherAsync(channel, entry, verifiedFile);
            if (result.Status != "dispatched")
                return ScriptError(result.Status, "未确认目标代理接受启动指令；请先查询通道和目标窗口，勿直接重试。");
            return Ok(new { status = result.Status, channelId = channel.Id, commandId = result.CommandId, windowReady = false });
        }

        TaskConfig? ResolveTask() => McpLocalLaunch.ResolveTask(_vm.Tasks, channel.Id, request.TaskRef);
    }
}
