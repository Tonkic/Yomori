using System.Text.Json;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.ViewModels;

public sealed partial class MainViewModel
{
    internal sealed record QueueTarget(string task_id, string channel_id, string binding_digest);
    internal sealed record QueueRequest(string controller_id, string operation_id, string contract, string revision,
        string finish_digest, QueueTarget[] tasks);
    private sealed record QueueRow(string task_id, string channel_id, string task_ref, string binding_digest);
    private sealed record QueuePlan(string Revision, string Finish, QueueRow[] Rows, ExecutionPlan? Frozen,
        AgentSessionGateway? Gateway, string? Blocker);
    private sealed record BoundQueue(QueueOperation Operation, AgentSessionGateway Gateway, string ChannelId)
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

    private QueuePlan BuildConditionalPlan()
    {
        var all = Tasks.ToArray();
        var positions = all.Select((t, index) => (t, index));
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
        var channels = Config.Rdp.Channels.ToArray();
        var finish = all.Where(t => t.IsFinishTask && t.Enabled)
            .Select(t => new { channel_id = t.ChannelId, action = t.PostTaskAction, t.Order }).ToArray();
        var finishDigest = ConditionalQueueJournal.Digest(finish);
        var flags = new { RdpSettings.Enabled, Config.LocalExecutionEnabled, Config.ShutdownAfterDone,
            Config.AutoExitAfterDone, RdpSettings.AutoReturnToControllerSession, RdpSettings.UuSessionFixEnabled,
            Config.EnableTimeoutScreenshot, Config.EnableLogErrorScreenshot };
        var revision = ConditionalQueueJournal.Digest(new { rows, finishDigest, flags,
            order = all.Select(t => new { t.Order, t.Enabled, t.McpTaskId, t.TaskKind }),
            channelDigests = channels.Select(c => ConditionalQueueJournal.Digest(c.Clone())) });
        string? blocker = null;
        if (rows.Length is < 1 or > 128 || rows.Any(r => !ConditionalQueueJournal.Token(r.task_id)))
            blocker = "task_ids_unavailable";
        else if (IsRunning || IsRdpBusy || _pendingScriptStarts > 0 || ScriptTransferGate.BlocksStart)
            blocker = "queue_busy";
        else if (!RdpSettings.Enabled || Config.ShutdownAfterDone || Config.AutoExitAfterDone
            || RdpSettings.AutoReturnToControllerSession || RdpSettings.UuSessionFixEnabled
            || finish.Any(t => t.action != SessionFinishModes.Keep)
            || all.Any(t => t.Enabled && !t.IsScriptTask && !t.IsFinishTask))
            blocker = "unsupported_side_effect";
        var plan = RdpChannelPlanner.Plan(all.Select(t => t.Clone()), channels.Select(c => c.Clone()).ToArray(),
            RdpSettings.Enabled, localEnabled: Config.LocalExecutionEnabled);
        // First integration deliberately proves one already-online local channel before multi-channel rollout.
        if (blocker is null && (rows.Select(x => x.channel_id).Distinct(StringComparer.Ordinal).Count() != 1
            || plan.LocalTasks.Count != 0 || plan.Skipped.Count != 0 || plan.ToLaunch.Count != 1
            || plan.ToLaunch[0].Tasks.Count(t => t.IsScriptTask) != rows.Length
            || !plan.ToLaunch[0].Tasks.Where(t => t.IsScriptTask).Select(t => t.McpTaskId)
                .SequenceEqual(rows.Select(r => r.task_id))))
            blocker = "unsupported_queue_scope";
        AgentSessionGateway? gateway = null;
        if (blocker is null)
        {
            var channel = plan.ToLaunch[0].Channel;
            gateway = _agentSessions.FindExisting(channel);
            if (!RdpTargets.IsLocal(channel.Host) || gateway is not { IsOnline: true }
                || gateway.Server.Implementation != "rust" || !gateway.Server.SupportsMcpDesktop
                || channel.Id != rows[0].channel_id || !channel.CredentialSaved)
                blocker = "channel_agent_not_ready";
        }
        return new(revision, finishDigest, rows, blocker is null ? plan : null, gateway, blocker);
    }

    internal object ConditionalSnapshot()
    {
        if (!IsRunning && _pendingScriptStarts == 0 && !BlocksManualQueueStart())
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
        var snapshot = BuildConditionalPlan();
        return new { contract = ConditionalQueueJournal.Contract, controller_id = QueueJournal.Controller(),
            revision = snapshot.Revision, finish_digest = snapshot.Finish, tasks = snapshot.Rows,
            executable = snapshot.Frozen is not null && !BlocksManualQueueStart(),
            blocker = snapshot.Blocker ?? (BlocksManualQueueStart() ? "unresolved_operation" : null),
            finish_policy = "keep", max_channels = 1 };
    }

    internal object? ConditionalStart(QueueRequest request)
    {
        if (!ConditionalQueueJournal.Token(request.operation_id) || !ConditionalQueueJournal.Token(request.controller_id)
            || request.contract != ConditionalQueueJournal.Contract || request.tasks is not { Length: >= 1 and <= 128 }
            || request.tasks.Any(t => t is null) || request.revision is not { Length: 64 }
            || request.finish_digest is not { Length: 64 }) return null;
        var snap = BuildConditionalPlan();
        var targets = snap.Rows.Select(r => new QueueTarget(r.task_id, r.channel_id, r.binding_digest));
        var eligible = snap.Frozen is not null && _boundQueue is null && request.revision == snap.Revision
            && request.finish_digest == snap.Finish && request.tasks.SequenceEqual(targets);
        var (op, run) = QueueJournal.Reserve(request.controller_id, request.operation_id,
            ConditionalQueueJournal.Digest(request), _conditionalOwner, eligible);
        if (!run || op is null) return op?.Public(_conditionalOwner);
        var plan = snap.Frozen!;
        _boundQueue = new(op, snap.Gateway!, plan.ToLaunch[0].Channel.Id);
        // The same UI callback owns compare, durable reservation and frozen dispatch.
        // No interactive repair, reconnect, or preflight dialogs in this restricted entry point.
        StartCore(plan);
        return QueueJournal.Read(op.Controller, op.OperationId)?.Public(_conditionalOwner);
    }

    internal object? ConditionalReceipt(string controller, string operationId) =>
        ConditionalQueueJournal.Token(operationId) ? QueueJournal.Read(controller, operationId)?.Public(_conditionalOwner) : null;

    internal object? ConditionalCancel(string controller, string operationId, string? run)
    {
        var receipt = QueueJournal.Cancel(controller, operationId, run, _conditionalOwner);
        if (receipt is null) return null;
        if (_boundQueue is { } active && active.Operation.OperationId == operationId && active.Operation.Controller == controller)
        {
            if (receipt.Terminal)
                Stop();
            else if (active.CommandId is not null)
                Stop();
        }
        return QueueJournal.Read(controller, operationId)?.Public(_conditionalOwner);
    }

    private bool BindConditionalCommand(RdpChannelSession session, RdpCommand command)
    {
        if (_boundQueue is not { } run) return true;
        if (run.ChannelId != session.ChannelId || !ReferenceEquals(run.Gateway, session.Gateway)
            || !run.Gateway.IsOnline || session.StopBeforeCommand) return false;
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

    private void MarkConditionalRunning(string commandId, AckFrame? ack)
    {
        if (_boundQueue is not { } run || ack is not { Ok: true } || run.CommandId != commandId) return;
        try
        {
            QueueJournal.Set(run.Operation.Controller, run.Operation.OperationId, _conditionalOwner,
                row => row.CommandId == commandId ? row with { Running = true } : null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            AppendLog("[MCP] 未能持久化启动确认；运行仍按原命令追踪。");
        }
    }

    private void UpdateConditionalReceipt(string? commandId, RdpChannelTick tick)
    {
        var status = tick.Status;
        if (_boundQueue is not { } run || run.CommandId is null || commandId != run.CommandId
            || status?.CommandId != run.CommandId) return;
        var phase = status.Phase;
        var final = phase switch
        {
            "done" => tick.Abnormal || tick.FinishedAbnormal || status.Events.Any(e => e.IsAbnormal) ? "failed" : "completed",
            "stopped" => "cancelled",
            "error" => "failed",
            _ => null,
        };
        if (final is null) return;
        try
        {
            QueueJournal.Set(run.Operation.Controller, run.Operation.OperationId, _conditionalOwner,
                row => row.CommandId == commandId ? row with { Status = final, Running = false } : null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            AppendLog("[MCP] 回执持久化失败；未确认运行不会自动重发。");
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
