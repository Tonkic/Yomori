using System.Text.Json;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.ViewModels;

public sealed partial class MainViewModel
{
    internal sealed record QueueTarget(string task_id, string channel_id, string binding_digest);
    internal sealed record QueueRequest(string controller_id, string operation_id, string contract, string revision,
        string finish_digest, QueueTarget[] tasks,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        string? scope_channel = null);
    private sealed record QueueRow(string task_id, string channel_id, string task_ref, string binding_digest);
    private sealed record QueuePlan(string Revision, string Finish, QueueRow[] Rows, ExecutionPlan? Frozen,
        AgentSessionGateway? Gateway, string? Generation, string? Blocker);
    private sealed record BoundQueue(QueueOperation Operation, AgentSessionGateway Gateway, string ChannelId, string Generation)
    {
        internal string? CommandId { get; set; }
    }

    private readonly string _conditionalOwner = Guid.NewGuid().ToString("N");
    private ConditionalQueueJournal? _conditionalJournal;
    private BoundQueue? _boundQueue;
    private ConditionalQueueJournal QueueJournal => _conditionalJournal ??= new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Yomori",
        "ConditionalQueue", ConditionalQueueJournal.Digest(AppPaths.ConfigPath.ToUpperInvariant()), "receipts.json"));

    private bool BlocksManualQueueStart()
    {
        try { return _boundQueue is not null || QueueJournal.IsPending(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return true;
        }
    }

    private QueuePlan BuildConditionalPlan(string? scopeChannel = null)
    {
        var all = Tasks.ToArray();
        var channels = Config.Rdp.Channels.ToArray();
        var validScope = ConditionalQueueScope.IsValid(scopeChannel, channels.Select(c => c.Id));
        var positions = all.Select((t, index) => (t, index))
            .Where(x => validScope && ConditionalQueueScope.Includes(scopeChannel, x.t.ChannelId)).ToArray();
        var scopedTasks = positions.Select(x => x.t).ToArray();
        if (scopeChannel is not null)
            channels = channels.Where(c => validScope && ConditionalQueueScope.Includes(scopeChannel, c.Id)).ToArray();
        var rows = positions.Where(x => x.t.Enabled && x.t.IsScriptTask)
            .Select(x =>
            {
                var binding = x.t.Clone();
                binding.Enabled = true;
                binding.Order = 1;
                binding.Name = "";
                return new QueueRow(x.t.McpTaskId ?? "", x.t.ChannelId, ScriptSetup.LegacyTaskRef(x.index, x.t),
                    ConditionalQueueJournal.Digest(binding));
            }).ToArray();
        var finish = scopedTasks.Where(t => t.IsFinishTask && t.Enabled)
            .Select(t => new { channel_id = t.ChannelId, action = t.PostTaskAction, t.Order }).ToArray();
        var finishDigest = ConditionalQueueJournal.Digest(finish);
        var flags = new { RdpSettings.Enabled, Config.LocalExecutionEnabled, Config.ShutdownAfterDone,
            Config.AutoExitAfterDone, RdpSettings.AutoReturnToControllerSession, RdpSettings.UuSessionFixEnabled,
            Config.EnableTimeoutScreenshot, Config.EnableLogErrorScreenshot };
        var configDigest = ConditionalQueueJournal.Digest(new { rows, finishDigest, flags,
            order = scopedTasks.Select(t => new { t.Order, t.Enabled, t.McpTaskId, t.TaskKind }),
            channelDigests = channels.Select(c => ConditionalQueueJournal.Digest(c.Clone())) });
        string? blocker = null;
        if (!validScope) blocker = "invalid_scope_channel";
        else if (rows.Length is < 1 or > 128 || rows.Any(r => !ConditionalQueueJournal.Token(r.task_id))
            || rows.Select(r => r.task_id).Distinct(StringComparer.Ordinal).Count() != rows.Length)
            blocker = "task_ids_unavailable";
        else if (IsRunning || IsRdpBusy || _pendingScriptStarts > 0 || ScriptTransferGate.BlocksStart)
            blocker = "queue_busy";
        else if (!RdpSettings.Enabled || Config.ShutdownAfterDone || Config.AutoExitAfterDone
            || RdpSettings.AutoReturnToControllerSession || RdpSettings.UuSessionFixEnabled
            || finish.Any(t => t.action != SessionFinishModes.Keep)
            || scopedTasks.Any(t => t.Enabled && !t.IsScriptTask && !t.IsFinishTask))
            blocker = "unsupported_side_effect";
        var plan = RdpChannelPlanner.Plan(scopedTasks.Select(t => t.Clone()), channels.Select(c => c.Clone()).ToArray(),
            RdpSettings.Enabled, localEnabled: Config.LocalExecutionEnabled);
        // First integration deliberately proves one already-online local channel before multi-channel rollout.
        if (blocker is null && (rows.Select(x => x.channel_id).Distinct(StringComparer.Ordinal).Count() != 1
            || plan.LocalTasks.Count != 0 || plan.Skipped.Count != 0 || plan.ToLaunch.Count != 1
            || plan.ToLaunch[0].Tasks.Count(t => t.IsScriptTask) != rows.Length
            || !plan.ToLaunch[0].Tasks.Where(t => t.IsScriptTask).Select(t => t.McpTaskId)
                .SequenceEqual(rows.Select(r => r.task_id))))
            blocker = "unsupported_queue_scope";
        AgentSessionGateway? gateway = null;
        string? generation = null;
        if (blocker is null)
        {
            var channel = plan.ToLaunch[0].Channel;
            gateway = _agentSessions.FindExisting(channel);
            generation = gateway?.Server.CurrentGeneration;
            if (!RdpTargets.IsLocal(channel.Host) || gateway is not { IsOnline: true } || generation is null
                || channel.Id != rows[0].channel_id || !channel.CredentialSaved
                || !SupportsApprovedTasks(gateway, plan.ToLaunch[0].Tasks))
                blocker = "channel_agent_not_ready";
        }
        var revision = scopeChannel is null
            ? ConditionalQueueJournal.Digest(new { configDigest, generation })
            : ConditionalQueueJournal.Digest(new { configDigest, generation, scope_channel = scopeChannel });
        return new(revision, finishDigest, rows, blocker is null ? plan : null, gateway, generation, blocker);
    }

    private bool SupportsApprovedTasks(AgentSessionGateway gateway, IEnumerable<TaskConfig> tasks)
    {
        var server = gateway.Server;
        if (server.Implementation != "rust" || !server.SupportsMcpDesktop || !server.SupportsConditionalTerminal)
            return false;
        var scripts = tasks.Where(t => t.IsScriptTask).ToArray();
        return (!scripts.Any(t => t.UsesScriptExitCleanup) || AgentVersionInfo.IsAtLeast(server.AgentVersion, "3.2.3"))
            && (!scripts.Any(t => t.UsesOkWindowMonitor) || AgentVersionInfo.IsAtLeast(server.AgentVersion, "3.2.7"))
            && (!Config.EnableLogErrorScreenshot || !scripts.Any(t => t.ExternalLogActive)
                || AgentVersionInfo.IsAtLeast(server.AgentVersion, "3.2.5"))
            && (!scripts.Any(t => t.HasEnabledSubtasks) || AgentVersionInfo.IsAtLeast(server.AgentVersion, "3.0.4"));
    }

    internal object ConditionalIdentity() => new { controller_id = QueueJournal.Controller() };

    internal object ConditionalSnapshot(bool prepare = false, string? scopeChannel = null)
    {
        if (prepare && !IsRunning && _pendingScriptStarts == 0 && !BlocksManualQueueStart())
        {
            var used = new HashSet<string>(StringComparer.Ordinal);
            var changed = new List<(TaskConfig Task, string? Old)>();
            foreach (var t in Tasks.Where(t => t.IsScriptTask))
            {
                if (t.McpTaskId is { } id && ConditionalQueueJournal.Token(id) && used.Add(id)) continue;
                changed.Add((t, t.McpTaskId));
                t.McpTaskId = Guid.NewGuid().ToString("N");
                used.Add(t.McpTaskId);
            }
            if (changed.Count > 0 && !SaveConfig())
            {
                foreach (var (task, old) in changed) task.McpTaskId = old;
                throw new IOException("Task identity migration could not be persisted.");
            }
        }
        var snapshot = BuildConditionalPlan(scopeChannel);
        var blocked = BlocksManualQueueStart();
        return new { contract = ConditionalQueueJournal.Contract, controller_id = QueueJournal.Controller(),
            revision = snapshot.Revision, finish_digest = snapshot.Finish, tasks = snapshot.Rows,
            executable = snapshot.Frozen is not null && !blocked,
            blocker = snapshot.Blocker ?? (blocked ? "unresolved_operation" : null),
            finish_policy = "keep", max_channels = 1, scope_channel = scopeChannel };
    }

    internal object? ConditionalStart(QueueRequest request)
    {
        if (!ConditionalQueueJournal.Token(request.operation_id) || !ConditionalQueueJournal.Token(request.controller_id)
            || request.contract != ConditionalQueueJournal.Contract || request.tasks is not { Length: >= 1 and <= 128 }
            || request.tasks.Any(t => t is null) || request.revision is not { Length: 64 }
            || request.finish_digest is not { Length: 64 }) return null;
        var snap = BuildConditionalPlan(request.scope_channel);
        var targets = snap.Rows.Select(r => new QueueTarget(r.task_id, r.channel_id, r.binding_digest));
        var eligible = snap.Frozen is not null && _boundQueue is null && request.revision == snap.Revision
            && request.finish_digest == snap.Finish && request.tasks.SequenceEqual(targets);
        var (op, run) = QueueJournal.Reserve(request.controller_id, request.operation_id,
            ConditionalQueueJournal.Digest(request), _conditionalOwner, eligible);
        if (!run || op is null) return op?.Public(_conditionalOwner);
        var plan = snap.Frozen!;
        _boundQueue = new(op, snap.Gateway!, plan.ToLaunch[0].Channel.Id, snap.Generation!);
        // The same UI callback owns compare, durable reservation and frozen dispatch.
        // No interactive repair, reconnect, or preflight dialogs in this restricted entry point.
        StartCore(plan);
        return QueueJournal.Read(op.Controller, op.OperationId)?.Public(_conditionalOwner);
    }

    internal object? ConditionalReceipt(string controller, string operationId, string? expectedRun)
    {
        if (!ConditionalQueueJournal.Token(operationId)) return null;
        var receipt = QueueJournal.Read(controller, operationId);
        return receipt is not null && receipt.MatchesRun(expectedRun) ? receipt.Public(_conditionalOwner) : null;
    }

    internal object? ConditionalCancel(string controller, string operationId, string? run)
    {
        var receipt = QueueJournal.Cancel(controller, operationId, run, _conditionalOwner);
        if (receipt is null) return null;
        if (_boundQueue is { } active && active.Operation.OperationId == operationId && active.Operation.Controller == controller)
        {
            if (active.CommandId is { } command && !receipt.Terminal)
            {
                // A run-bound request must never fall through to an unbound stop.
                if (active.Gateway.Server.SendConditionalStop(active.Generation, command))
                    _runStoppedOrError = true;
                else
                    AppendLog("[MCP] 无法向原任务发送停止；未决保护保持。");
                RaisePanelChanged();
            }
            else if (active.CommandId is null && receipt.Terminal &&
                ActiveRunForScope(active.ChannelId) is { } session && ReferenceEquals(session.Gateway, active.Gateway))
            {
                RequestScopeStop(session);
                RaisePanelChanged();
            }
        }
        return QueueJournal.Read(controller, operationId)?.Public(_conditionalOwner);
    }

    private bool BindConditionalCommand(RdpChannelSession session, RdpCommand command, IReadOnlyList<TaskConfig> approvedTasks)
    {
        if (_boundQueue is not { } run) return true;
        if (run.ChannelId != session.ChannelId || !ReferenceEquals(run.Gateway, session.Gateway)
            || !run.Gateway.Server.IsCurrentGeneration(run.Generation)
            || !SupportsApprovedTasks(run.Gateway, approvedTasks) || session.StopBeforeCommand) return false;
        try
        {
            if (!QueueJournal.Set(run.Operation.Controller, run.Operation.OperationId, _conditionalOwner,
                x => x.CommandId is null ? x with { CommandId = command.Id } : null)) return false;
            run.CommandId = command.Id;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private void NoteConditionalNoWrite(BoundQueue run, string commandId)
    {
        try
        {
            QueueJournal.Set(run.Operation.Controller, run.Operation.OperationId, _conditionalOwner,
                row => ConditionalQueueJournal.RecordNoWrite(row, commandId));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            AppendLog("[MCP] 未派发回执无法持久化；保留未决保护。");
        }
    }

    private void NoteConditionalSend(string commandId)
    {
        if (_boundQueue is not { } run || run.CommandId != commandId) return;
        try
        {
            QueueJournal.Set(run.Operation.Controller, run.Operation.OperationId, _conditionalOwner,
                row => row.CommandId == commandId ? row with { Sent = true } : null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            AppendLog("[MCP] 已尝试下发；无法落盘发送确认，未决操作不会重发。");
        }
    }

    private bool ObserveConditionalAck(RdpChannelSession session, string commandId)
    {
        if (_boundQueue is not { } run || run.CommandId != commandId
            || !ReferenceEquals(run.Gateway, session.Gateway)) return false;
        var ack = run.Gateway.Server.ReadConditionalAck(run.Generation, commandId);
        if (ack is null) return false;
        try
        {
            QueueJournal.Set(run.Operation.Controller, run.Operation.OperationId, _conditionalOwner,
                row => ConditionalQueueJournal.FromAck(row, commandId, ack.Ok));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            AppendLog("[MCP] 未能持久化代理回执；未决操作不自动重发。");
        }
        return !ack.Ok;
    }

    private bool UpdateConditionalReceipt(string? commandId, RdpChannelTick tick)
    {
        if (_boundQueue is not { } run) return true;
        var status = tick.Status;
        if (run.CommandId is null || commandId != run.CommandId || status?.CommandId != run.CommandId
            || status.SourceGeneration != run.Generation
            || !run.Gateway.Server.IsCurrentGeneration(run.Generation)) return false;
        var final = ConditionalQueueJournal.TerminalFromAgent(status.Phase, status.TerminalOutcome);
        if (final is null) return false;
        try
        {
            QueueJournal.Set(run.Operation.Controller, run.Operation.OperationId, _conditionalOwner,
                row => row.CommandId == commandId ? row with { Status = final, Running = false } : null);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            AppendLog("[MCP] 回执持久化失败；保留运行保护并等待有效回执。");
            return false;
        }
    }

    private void EndConditionalBatch()
    {
        if (_boundQueue is not { } run) return;
        try
        {
            if (run.CommandId is null)
                QueueJournal.Set(run.Operation.Controller, run.Operation.OperationId, _conditionalOwner,
                    row => row with { Status = _runAbortRequested ? "cancelled" : "failed", NeverDispatched = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            AppendLog("[MCP] 未能持久化任务状态；未决操作不会自动重发。");
        }
        finally { _boundQueue = null; }
    }
}
