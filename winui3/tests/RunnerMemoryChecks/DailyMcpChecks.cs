using System.Text.Json;
using Yomori.Models;

namespace Yomori.Services;

public sealed partial class YomoriMcpServer
{
    private LocalMcpAccess _access = new("test-token");
    private readonly bool _enabled = true;
    private readonly string _sessionId = "check-session";
    private static readonly JsonSerializerOptions JsonWrite = new();
    private static object Err(string message) => new { isError = true, content = new[] { new { text = message } } };

    internal static async Task CheckDailyAsync()
    {
        var host = new YomoriMcpServer();
        try { await host.ExerciseDailyAsync(); }
        finally
        {
            host._listenerCts.Cancel();
            host._listenerCts.Dispose();
            Directory.Delete(host.PackageRoot, true);
        }
    }

    private async Task ExerciseDailyAsync()
    {
        const string settings = "yomori_settings", plan = "yomori_task_plan", bearer = "Bearer test-token";
        const string channelId = "alpha";
        async Task<(bool Error, string Text)> Call(string tool, object args, string? authorization = bearer)
        {
            var response = JsonSerializer.SerializeToElement(
                await DailyManagementAsync(tool, JsonSerializer.SerializeToElement(args), authorization));
            return (response.TryGetProperty("isError", out _), response.GetProperty("content")[0].GetProperty("text").GetString()!);
        }
        async Task<JsonElement> Read(string tool, object args)
        {
            var response = await Call(tool, args);
            Check(!response.Error, response.Text);
            return JsonSerializer.Deserialize<JsonElement>(response.Text);
        }
        static string Value(JsonElement value, string key) => value.GetProperty(key).GetString()!;

        var cfg = _vm.Config;
        Check(!cfg.McpAllowPreferences && !cfg.McpAllowTaskPlan, "management defaults must be off");
        Check((await Call(settings, new { action = "get" }, null)).Error, "configured bearer required");
        Check(!(await Read(settings, new { action = "list" })).ToString().Contains("mcp"), "no permission keys");
        var settingsRev = Value(await Read(settings, new { action = "get" }), "revision");
        var update = new { action = "set", revision = settingsRev, changes = new { theme = "dark", notifyOnTaskDone = false } };
        Check((await Call(settings, update)).Error, "disabled preference permission");
        cfg.McpAllowPreferences = true;
        cfg.McpAllowControl = false;
        Check((await Call(settings, update)).Error, "master control disabled");
        cfg.McpAllowControl = true;
        _access = new LocalMcpAccess(null);
        Check((await Call(settings, update)).Error, "write without configured bearer");
        _access = new LocalMcpAccess("test-token");
        Check((await Call(settings, new { action = "set", revision = settingsRev,
            changes = new { theme = "dark", secret = "forbidden" } })).Error && cfg.Theme != "dark", "whole batch validation");
        _vm.SaveOk = false;
        Check((await Call(settings, update)).Error && cfg.Theme != "dark" && cfg.Rdp.NotifyOnTaskDone, "settings rollback");
        _vm.SaveOk = true;
        Check(!(await Call(settings, update)).Error && cfg.Theme == "dark" && !cfg.Rdp.NotifyOnTaskDone, "persist settings");
        Check((await Call(settings, update)).Error, "stale settings revision");

        cfg.Rdp.Channels = [new RdpChannel { Id = channelId }, new RdpChannel { Id = "beta" }];
        var first = new TaskConfig { ChannelId = channelId, Name = "first", Order = 1,
            ScriptPath = @"C:\private\script.cmd", Subtasks = [new SubtaskConfig { Id = "kid" }] };
        var second = new TaskConfig { ChannelId = channelId, Name = "second", Order = 2 };
        var tail = TaskConfig.CreateFinish(channelId, 3);
        var other = new TaskConfig { ChannelId = "beta", Name = "other", Order = 4 };
        _vm.Tasks.AddRange([first, second, tail, other]);
        var page = await Read(plan, new { action = "list", channelId, limit = 1 });
        Check(page.GetProperty("nextOffset").GetInt32() == 1 && page.GetProperty("tasks").GetArrayLength() == 1, "bounded listing");
        Check(!page.ToString().Contains("kid") && !page.ToString().Contains("private"), "compact projection");
        var all = await Read(plan, new { action = "list", channelId, includeSubtasks = true });
        Check(all.ToString().Contains("kid") && !all.ToString().Contains("private"), "safe detail");
        var rev = Value(all, "revision");
        var rows = all.GetProperty("tasks");
        var move = new { action = "move", channelId, revision = rev, taskRef = Value(rows[1], "taskRef"),
            anchorRef = Value(rows[0], "taskRef"), position = "before" };
        Check((await Call(plan, move)).Error, "disabled orchestration permission");
        cfg.McpAllowTaskPlan = true;
        _vm.CanEditScripts = false;
        Check((await Call(plan, move)).Error, "running/uncommitted editing");
        _vm.CanEditScripts = true;
        _vm.SaveOk = false;
        Check((await Call(plan, move)).Error && first.Order < second.Order, "order rollback");
        _vm.SaveOk = true;
        Check(!(await Call(plan, move)).Error && second.Order < first.Order && tail.Order == 3 && other.Order == 4, "scope order");
        Check((await Call(plan, move)).Error, "stale task plan");
        var after = await Read(plan, new { action = "list", channelId });
        Check(!(await Call(plan, new { action = "undo", channelId, revision = Value(after, "revision") })).Error &&
            first.Order < second.Order, "undo latest scoped move");
        var subtask = await Read(plan, new { action = "list", channelId, includeSubtasks = true });
        Check(!(await Call(plan, new { action = "subtask_disable", channelId, revision = Value(subtask, "revision"),
            taskRef = Value(subtask.GetProperty("tasks")[0], "taskRef"), subtaskRef = "kid" })).Error &&
            !first.Subtasks[0].Enabled, "subtask toggle");
    }
}
