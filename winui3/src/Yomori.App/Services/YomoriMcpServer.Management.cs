using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using Yomori.Models;

namespace Yomori.Services;

public sealed partial class YomoriMcpServer
{
    private sealed record Preference(Func<AppConfig, object> Read, Action<AppConfig, object> Write,
        Func<JsonElement, object?> Parse, object Schema);

    private static Preference Bool(Func<AppConfig, bool> read, Action<AppConfig, bool> write) =>
        new(c => read(c), (c, v) => write(c, (bool)v),
            v => v.ValueKind is JsonValueKind.True or JsonValueKind.False ? (object)v.GetBoolean() : null,
            new { type = "boolean" });

    private static Preference Int(Func<AppConfig, int> read, Action<AppConfig, int> write, int min, int max) =>
        new(c => read(c), (c, v) => write(c, (int)v),
            v => v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n) && n >= min && n <= max ? (object)n : null,
            new { type = "integer", min, max });

    private static Preference Choice(Func<AppConfig, string> read, Action<AppConfig, string> write, params string[] values) =>
        new(c => read(c), (c, v) => write(c, (string)v),
            v => v.ValueKind == JsonValueKind.String && values.Contains(v.GetString(), StringComparer.Ordinal) ? v.GetString() : null,
            new { type = "string", values });

    private static readonly Dictionary<string, Preference> Preferences = new(StringComparer.Ordinal)
    {
        ["theme"] = Choice(c => c.Theme, (c, v) => c.Theme = v, "system", "dark", "light"),
        ["backdrop"] = Choice(c => c.Backdrop, (c, v) => c.Backdrop = v,
            WindowBackdrops.Items.Select(x => x.Key).ToArray()),
        ["backdropOpacity"] = Int(c => c.BackdropOpacity, (c, v) => c.BackdropOpacity = v, 0, 100),
        ["closeAction"] = Choice(c => c.Window.CloseAction, (c, v) => c.Window.CloseAction = v,
            CloseDecision.Items.Select(x => x.Key).ToArray()),
        ["showEmbeddedRdpFps"] = Bool(c => c.ShowEmbeddedRdpFps, (c, v) => c.ShowEmbeddedRdpFps = v),
        ["preferScriptMirror"] = Bool(c => c.PreferMirrorChyanForScripts, (c, v) => c.PreferMirrorChyanForScripts = v),
        ["updateChannel"] = Choice(c => c.UpdateChannel, (c, v) => c.UpdateChannel = v, UpdateChannels.Stable, UpdateChannels.Beta),
        ["updateCheckMode"] = Choice(c => c.UpdateCheckMode, (c, v) => c.UpdateCheckMode = v, UpdateCheckModes.Off, UpdateCheckModes.Notify),
        ["notifyOnTaskDone"] = Bool(c => c.Rdp.NotifyOnTaskDone, (c, v) => c.Rdp.NotifyOnTaskDone = v),
        ["notifyOnChannelDone"] = Bool(c => c.Rdp.NotifyOnChannelDone, (c, v) => c.Rdp.NotifyOnChannelDone = v),
        ["notifyOnAllDone"] = Bool(c => c.Rdp.NotifyOnAllDone, (c, v) => c.Rdp.NotifyOnAllDone = v),
        ["notifyLocalTaskDone"] = Bool(c => c.Rdp.NotifyLocalTaskDone, (c, v) => c.Rdp.NotifyLocalTaskDone = v),
        ["trimWorkingSetOnIdle"] = Bool(c => c.TrimWorkingSetOnIdle, (c, v) => c.TrimWorkingSetOnIdle = v),
        ["enableTimeoutScreenshot"] = Bool(c => c.EnableTimeoutScreenshot, (c, v) => c.EnableTimeoutScreenshot = v),
        ["enableLogErrorScreenshot"] = Bool(c => c.EnableLogErrorScreenshot, (c, v) => c.EnableLogErrorScreenshot = v),
    };

    private sealed record TaskReference(string Id);
    private readonly ConditionalWeakTable<TaskConfig, TaskReference> _taskReferences = new();
    private (string Channel, Func<bool> Apply)? _lastDailyUndo;

    private string TaskRef(TaskConfig task) => _taskReferences.GetValue(task, _ => new(Guid.NewGuid().ToString("N"))).Id;

    private Task<object> DailyManagementAsync(string tool, JsonElement args, string? bearer) => OnUiAsync<object>(() =>
    {
        var action = ReadString(args, "action");
        var settings = tool == "yomori_settings";
        if (action is null) return Err("invalid_argument: action");
        if (_access.TokenRequired && !_access.Authorized(bearer))
            return Err("not_allowed: 需要有效 Bearer 令牌。");
        var read = action == "list" || (settings && action == "get");
        if (!read && (!_enabled || !_vm.Config.McpAllowControl || !_access.TokenRequired ||
            !(settings ? _vm.Config.McpAllowPreferences : _vm.Config.McpAllowTaskPlan)))
            return Err("not_allowed: 请在设置中开启相应管理权限，并为本机服务配置 Bearer 令牌。");
        return settings ? ManagePreferences(action, args) : ManageTaskPlan(action, args);
    });

    private object ManagePreferences(string action, JsonElement args)
    {
        var config = _vm.Config;
        var current = Preferences.ToDictionary(x => x.Key, x => x.Value.Read(config), StringComparer.Ordinal);
        var revision = Revision(current);
        var key = ReadString(args, "key");
        if (action is "list" or "get")
        {
            if (!Fields(args, "action", "key") || (args.TryGetProperty("key", out _) &&
                (key is null || !Preferences.ContainsKey(key)))) return Err("invalid_argument: key");
            if (action == "list")
                return DailyResult(new { revision, settings = Preferences.Where(x => key is null || x.Key == key)
                    .ToDictionary(x => x.Key, x => x.Value.Schema) });
            return DailyResult(new { revision, values = current.Where(x => key is null || x.Key == key)
                .ToDictionary(x => x.Key, x => x.Value) });
        }
        if (action != "set" || !Fields(args, "action", "revision", "changes") ||
            !args.TryGetProperty("changes", out var changes) || changes.ValueKind != JsonValueKind.Object)
            return Err("invalid_argument: set 需要 revision 和 changes。");
        if (ReadString(args, "revision") != revision) return Err("stale: 先调用 get。");
        if (!_vm.CanEditScripts || ScriptTransferGate.Busy) return Err("busy: 正在执行任务或编辑配置。");

        var proposed = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var entry in changes.EnumerateObject())
        {
            if (!Preferences.TryGetValue(entry.Name, out var preference) ||
                preference.Parse(entry.Value) is not { } value || !proposed.TryAdd(entry.Name, value))
                return Err("invalid_argument: 包含未知、重复或不合法的设置。");
        }
        if (proposed.Count == 0) return Err("invalid_argument: changes 不能为空。");
        var changed = proposed.Where(x => !Equals(current[x.Key], x.Value)).ToArray();
        if (changed.Length != 0)
        {
            foreach (var entry in changed) Preferences[entry.Key].Write(config, entry.Value);
            if (!_vm.SaveConfig())
            {
                foreach (var entry in changed) Preferences[entry.Key].Write(config, current[entry.Key]);
                return Err("save_failed: 已恢复设置。");
            }
            _vm.PublishMcpPreferenceChanges(changed.Select(x => x.Key));
        }
        return DailyResult(new { revision = Revision(Preferences.ToDictionary(x => x.Key, x => x.Value.Read(config))),
            changed = changed.Select(x => x.Key).ToArray() });
    }

    private object ManageTaskPlan(string action, JsonElement args)
    {
        var channel = ReadString(args, "channelId");
        if (channel is null || !_vm.Config.Rdp.Channels.Any(x => x is not null && x.Id == channel))
            return Err("invalid_channel: 请用 yomori_status 返回的通道 ID。");
        var scope = TaskScopePlanner.TasksForScope(_vm.Tasks, channel);
        var projection = TaskProjection(scope);
        var revision = Revision(projection);
        if (action == "list")
        {
            if (!Fields(args, "action", "channelId", "offset", "limit", "includeSubtasks") ||
                ReadInt(args, "offset", 0, 0, int.MaxValue) is not { } offset ||
                ReadInt(args, "limit", 30, 1, 50) is not { } limit)
                return Err("invalid_argument: 分页参数不合法。");
            bool include = false;
            if (args.TryGetProperty("includeSubtasks", out var includeArg))
            {
                if (includeArg.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    return Err("invalid_argument: includeSubtasks 必须为布尔值。");
                include = includeArg.GetBoolean();
            }
            var tasks = include ? projection.Skip(offset).Take(limit).ToArray() :
                scope.Skip(offset).Take(limit).Select(task => (object)new
                {
                    taskRef = TaskRef(task), name = task.Name, kind = task.TaskKind, enabled = task.Enabled,
                    subtaskCount = task.Subtasks.Count,
                }).ToArray();
            var nextOffset = offset < scope.Count - limit ? (int?)(offset + limit) : null;
            return DailyResult(new { channelId = channel, revision, tasks, nextOffset });
        }
        if (!_vm.CanEditScripts || ScriptTransferGate.Busy) return Err("busy: 正在运行任务、传输脚本或编辑编排。");
        if (ReadString(args, "revision") != revision) return Err("stale: 先重新读取任务编排。");
        if (action == "undo")
        {
            if (!Fields(args, "action", "channelId", "revision")) return Err("invalid_argument");
            if (_lastDailyUndo is not { } last || last.Channel != channel ||
                !_vm.TryUndoMcpTaskEdit(last.Apply)) return Err("conflict: 最近没有可撤销的该通道 MCP 改动。");
            _lastDailyUndo = null;
            return TaskPlanSaved(channel);
        }

        var task = scope.FirstOrDefault(x => TaskRef(x) == ReadString(args, "taskRef"));
        if (task is null || task.IsFinishTask) return Err("invalid_task: 目标必须是同通道非收尾任务。");
        Action apply;
        Action restore;
        if (action is "enable" or "disable")
        {
            if (!Fields(args, "action", "channelId", "revision", "taskRef")) return Err("invalid_argument");
            var previous = task.Enabled;
            if (previous == (action == "enable")) return DailyResult(new { revision, changed = false });
            if (action == "enable" && task.IsScriptTask && !task.HasScriptPath)
                return Err("invalid_task: 请先配置可运行的脚本入口。");
            apply = () => task.Enabled = action == "enable";
            restore = () => task.Enabled = previous;
        }
        else if (action is "subtask_enable" or "subtask_disable")
        {
            if (!Fields(args, "action", "channelId", "revision", "taskRef", "subtaskRef"))
                return Err("invalid_argument");
            var subtaskRef = ReadString(args, "subtaskRef");
            var matches = task.Subtasks.Where(x => x.Id == subtaskRef).ToArray();
            if (matches.Length != 1) return Err("invalid_task: 找不到唯一子任务。");
            var previous = task.Subtasks;
            var index = previous.IndexOf(matches[0]);
            var enabled = action == "subtask_enable";
            if (previous[index].Enabled == enabled) return DailyResult(new { revision, changed = false });
            var draft = previous.Select(x => x.Clone()).ToList();
            draft[index].Enabled = enabled;
            apply = () => task.Subtasks = draft;
            restore = () => task.Subtasks = previous;
        }
        else if (action == "move")
        {
            if (!Fields(args, "action", "channelId", "revision", "taskRef", "anchorRef", "position"))
                return Err("invalid_argument");
            var anchor = scope.FirstOrDefault(x => TaskRef(x) == ReadString(args, "anchorRef"));
            var position = ReadString(args, "position");
            if (anchor is null || anchor == task || position is not ("before" or "after") ||
                (anchor.IsFinishTask && position == "after")) return Err("invalid_argument: 落点无效。");
            var moved = scope.ToList();
            moved.Remove(task);
            moved.Insert(moved.IndexOf(anchor) + (position == "after" ? 1 : 0), task);
            if (moved.SequenceEqual(scope)) return DailyResult(new { revision, changed = false });
            apply = () => TaskScopePlanner.ApplyScopeSequence(moved);
            restore = () => TaskScopePlanner.ApplyScopeSequence(scope);
        }
        else return Err("invalid_argument: 不支持的操作。");

        apply();
        if (!_vm.SaveConfig())
        {
            restore();
            _vm.RefreshScopeTasks();
            return Err("save_failed: 已恢复任务编排。");
        }
        _vm.RefreshScopeTasks();
        var after = PlanRevision(channel);
        bool Undo()
        {
            if (!_vm.CanEditScripts || ScriptTransferGate.Busy || PlanRevision(channel) != after) return false;
            restore();
            if (!_vm.SaveConfig())
            {
                apply();
                _vm.RefreshScopeTasks();
                return false;
            }
            _vm.RefreshScopeTasks();
            _vm.ScriptEditor?.ScriptEditSaved(null);
            return true;
        }
        Func<bool> undo = Undo;
        _lastDailyUndo = (channel, undo);
        _vm.RecordScriptUndo(undo);
        return TaskPlanSaved(channel);
    }

    private object[] TaskProjection(IEnumerable<TaskConfig> tasks) => tasks.Select(task => (object)new
    {
        taskRef = TaskRef(task), name = task.Name, kind = task.TaskKind, enabled = task.Enabled,
        subtasks = task.Subtasks.Select(s => new { subtaskRef = s.Id, name = s.Name, kind = s.Kind, enabled = s.Enabled }).ToArray(),
    }).ToArray();

    private string PlanRevision(string channel) => Revision(TaskProjection(TaskScopePlanner.TasksForScope(_vm.Tasks, channel)));
    private object TaskPlanSaved(string channel) => DailyResult(new { channelId = channel, revision = PlanRevision(channel), changed = true });

    private string Revision(object data) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { _sessionId, data })));
    private static object DailyResult(object data) => new { content = new[] { new { type = "text", text = JsonSerializer.Serialize(data, JsonWrite) } } };

    private static bool Fields(JsonElement args, params string[] names)
    {
        if (args.ValueKind != JsonValueKind.Object) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return args.EnumerateObject().All(p => names.Contains(p.Name, StringComparer.Ordinal) && seen.Add(p.Name));
    }

    private static int? ReadInt(JsonElement args, string key, int fallback, int min, int max) =>
        !args.TryGetProperty(key, out var value) ? fallback :
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int n) && n >= min && n <= max ? n : null;

    private static string? ReadString(JsonElement args, string key) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var value)
        && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 and <= 128 } s ? s : null;
}
