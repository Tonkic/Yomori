using System.Text.Json;
using Yomori.Models;
using Yomori.Services;

internal static class McpLocalLaunchChecks
{
    internal static Task RunAsync()
    {
        var parsed = Parse("yomori_tasks", """{"action":"run_one","channelId":"target","taskRef":"ref"}""");
        Check(parsed.TaskRef == "ref" && parsed.ChannelId == "target", "missing exact identity");
        var create = Parse("yomori_script_task", """{"action":"create_local","channelId":"target","entryId":"entry"}""");
        Check(create.EntryId == "entry", "local registration id missing");
        Reject("yomori_tasks", """{"action":"run_one","channel":"account","task":"1"}""");
        Reject("yomori_tasks", """{"action":"run_one","channelId":"target","taskRef":"ref","args":"/c something"}""");
        Reject("yomori_tasks", """{"action":"run_one","channelId":"target","taskRef":"ref","taskRef":"other"}""");
        Reject("yomori_script_task", """{"action":"create_local","channelId":"target","entryId":"entry","path":"local.exe"}""");
        Reject("yomori_script_task", """{"action":"create_local","channelId":"target","entryId":"entry","enabled":true}""");

        var channel = new RdpChannel { Id = "target", User = "fixture", AgentPort = 4200 };
        var intended = new TaskConfig { ChannelId = channel.Id, ScriptPath = @"C:\Program Files\Fixture\launcher.exe",
            Name = "launcher", Enabled = false, ConfirmEnterDelaySeconds = 4, CloseGameOnScriptExit = true };
        var other = new TaskConfig { ChannelId = "other", ScriptPath = intended.ScriptPath, Name = intended.Name, Enabled = true };
        var reference = ScriptSetup.TaskReference(1, intended);
        Check(McpLocalLaunch.ResolveTask([other, intended], channel.Id, reference) == intended, "wrong task");
        Check(McpLocalLaunch.ResolveTask([other, intended], other.ChannelId, reference) is null, "cross-channel ref");
        Check(McpLocalLaunch.ResolveTask([intended, other], channel.Id, reference) is null, "reorder not stale");
        intended.Args = "changed";
        Check(McpLocalLaunch.ResolveTask([other, intended], channel.Id, reference) is null, "changed arguments accepted");
        intended.Args = "";
        intended.Subtasks = [new SubtaskConfig()];
        Check(!McpLocalLaunch.IsSimpleTask(intended), "composite task accepted");
        var entry = new McpLocalLaunch("entry", channel.Id, McpLocalLaunch.TargetKey(channel), intended.Name,
            intended.ScriptPath, "hash");
        Check(entry.Matches(channel), "approved target mismatch");
        channel.AgentPort++;
        Check(!entry.Matches(channel), "retarget still approved");

        var draft = entry.Task(enabled: false);
        var run = entry.Task(enabled: true);
        Check(!draft.Enabled && run.Enabled && !intended.Enabled && other.Enabled, "changed original queue");
        Check(run.WaitMode == WaitModes.FireAndContinue && !run.CloseGameOnScriptExit && run.ConfirmEnterDelaySeconds == 0 &&
            run.PostTaskAction == SessionFinishModes.Keep && !run.HasSubtasks && !run.UseArgs && run.Args.Length == 0,
            "inherited a side effect");
        Check(!JsonSerializer.Serialize(entry.Describe()).Contains("Program Files"), "full path leaked");
        Check(McpLocalLaunches.OpenVerified("launcher.exe", null, out _) is null, "relative path accepted");
        Check(McpLocalLaunches.OpenVerified(@"\\server\share\launcher.exe", null, out _) is null, "remote path accepted");

        var confirmations = new ScriptConfirmations();
        var token = confirmations.Issue(reference);
        Check(!confirmations.Consume(token, "different"), "confirmation not bound to request");
        Check(!confirmations.Consume(token, reference), "mismatched confirmation replayed");
        token = confirmations.Issue(reference);
        Check(confirmations.Consume(token, reference) && !confirmations.Consume(token, reference), "not one-use");
        return Task.CompletedTask;
    }

    private static ScriptRequest Parse(string tool, string json) =>
        ScriptRequest.Parse(tool, JsonSerializer.Deserialize<JsonElement>(json));

    private static void Reject(string tool, string json)
    {
        try { _ = Parse(tool, json); }
        catch (ArgumentException) { return; }
        throw new InvalidOperationException("accepted unexpected MCP arguments");
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }
}
