using Yomori.Models;
using Yomori.Services;

namespace Yomori.ViewModels;

public sealed partial class MainViewModel
{
    internal RdpChannel? LocalMcpLaunchChannel(string id)
    {
        var matches = Config.Rdp.Channels.Where(c =>
            c is not null && string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length == 1 && matches[0].Id == id && RdpTargets.IsLocal(matches[0].Host, matches[0].Id) &&
            !string.Equals(BareUserName(matches[0].User), Environment.UserName, StringComparison.OrdinalIgnoreCase) &&
            TaskScopePlanner.IsScopeUsable(matches[0], RdpSettings.Enabled) ? matches[0] : null;
    }

    internal async Task<(string Status, string? CommandId)> RunMcpLauncherAsync(
        RdpChannel channel, McpLocalLaunch entry, FileStream verifiedFile)
    {
        bool tracked = false;
        try
        {
            if (!CanEditScripts || IsRdpBusy || ScriptTransferGate.Busy) return ("busy", null);
            if (!ReferenceEquals(LocalMcpLaunchChannel(channel.Id), channel) || !entry.Matches(channel))
                return ("stale", null);
            if (!_agentSessions.IsOnline(channel) || !RdpSessionService.IsSessionActive(channel.User)) return ("agent_not_ready", null);

            var session = CreateRunSession(channel, 1, mcpLaunchOnly: true);
            if (session.Gateway is not AgentSessionGateway agent || !agent.Server.IsOnline ||
                agent.Server.Implementation != "rust" || !agent.Server.SupportsMcpDesktop)
                return ("agent_not_ready", null);
            var next = _sessions.FindIndex(s => s.ChannelId == channel.Id);
            if (next < 0) _sessions.Add(session);
            else _sessions[next] = session;
            BeginRunBatch();
            if (!_runBatch.Register(session)) return ("registration_failed", null);
            session.McpLaunchFileLock = verifiedFile;
            tracked = true;
            RunCompletionStep("run.launch-set-running", _runBatch.Id, () => IsRunning = true);
            RunCompletionStep("run.launch-select-session", _runBatch.Id, () => ActiveSession = session);
            RunCompletionStep("run.launch-publish", _runBatch.Id, RaiseSessionsChanged);
            if (!RunCompletionStep("dispatch.start-polling", _runBatch.Id, StartRdpPolling))
            {
                FinishScopeStartup(session, "无法启动通道状态轮询", _runBatch.Id);
                return ("polling_failed", null);
            }

            await RunChannelAsync(session, [entry.Task(enabled: true)]);
            return session.CommandId is { } id ? ("dispatched", id) : ("not_confirmed", null);
        }
        finally { if (!tracked) verifiedFile.Dispose(); }
    }
}
