using Yomori.Services;

internal static class ConditionalQueueCases
{
    private static void Check(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }

    internal static void Run()
    {
        string[] configured = ["one", "two"];
        Check(ConditionalQueueScope.IsValid(null, configured), "legacy scope stays unchanged");
        Check(ConditionalQueueScope.IsValid("one", configured) && !ConditionalQueueScope.IsValid("One", configured),
            "new scope requires the exact configured ID");
        Check(!ConditionalQueueScope.IsValid("one", ["one", "ONE"]) && !ConditionalQueueScope.IsValid("unknown", configured),
            "ambiguous and unknown channels must not dispatch");
        Check(new string?[] { null, "", "one", "two", "one" }.Where(id => ConditionalQueueScope.Includes("one", id))
            .SequenceEqual(new[] { "one", "one" }), "others and local tasks stay out of the frozen plan");
        var wire = ConditionalQueueScope.WireValue(new { executable = true, blocker = (string?)null, run_id = (string?)null });
        var omitNull = new System.Text.Json.JsonSerializerOptions {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        };
        var encoded = System.Text.Json.JsonSerializer.Serialize(wire, omitNull);
        using var parsed = System.Text.Json.JsonDocument.Parse(encoded);
        Check(parsed.RootElement.GetProperty("blocker").ValueKind == System.Text.Json.JsonValueKind.Null
            && parsed.RootElement.GetProperty("run_id").ValueKind == System.Text.Json.JsonValueKind.Null,
            "ordinary MCP null omission must not break the conditional wire contract");

        var root = Path.Combine(Path.GetTempPath(), "yomori-conditional-checks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "receipts.json");
        try
        {
            var store = new ConditionalQueueJournal(path);
            var controller = store.Controller();
            Check(store.Cancel(controller, "early-stop", null, "owner") is { Terminal: true, NeverDispatched: true }, "cancel before start");
            Check(store.Reserve(controller, "early-stop", "approved", "owner", true) is
                ({ Status: "cancelled", RunId: null }, false), "tombstone must prevent start");
            Check(store.Reserve(controller, "changed", "old", "owner", false) is
                ({ Status: "conflict", NeverDispatched: true }, false), "changed scope must not run");
            var (first, created) = store.Reserve(controller, "same", "approved", "owner", true);
            Check(created && first is { Terminal: false, RunId: not null }, "reserve");
            var restarted = new ConditionalQueueJournal(path);
            Check(restarted.Controller() == controller && restarted.Read(controller, "same") == first, "durable binding");
            Check(restarted.Reserve(controller, "same", "approved", "restarted", true) == (first, false), "replayed start");
            Check(restarted.Reserve(controller, "same", "new", "restarted", true) == (null, false), "same ID different request");
            Check(restarted.Reserve(controller, "another", "approved", "restarted", true) is
                ({ Status: "conflict" }, false), "pending operation blocks a second process");
            Check(!restarted.Set(controller, "same", "restarted", r => r with { Status = "completed" }), "foreign writer");
            Check(!first!.MatchesRun("wrong-run") && first.MatchesRun(first.RunId), "receipt requires the expected run when supplied");
            Check(store.Cancel(controller, "same", "wrong-run", "owner") is null, "wrong run cannot cancel");
            Check(store.Set(controller, "same", "owner", r => r with { CommandId = "command1" }), "record before dispatch");
            Check(store.Cancel(controller, "same", first!.RunId, "owner") is { Terminal: false }, "cancel request is not proof");
            Check(store.Set(controller, "same", "owner", r => r with { Status = "cancelled" }), "confirmed terminal");
            Check(!restarted.IsPending() && restarted.Read(controller, "same") is { Terminal: true }, "persist release");
            Check(!store.Set(controller, "same", "owner", r => r with { Status = "completed" }), "terminal is immutable");
            Check(store.Read("replaced-controller", "same") is null && store.Cancel("replaced-controller", "same", null, "owner") is null,
                "controller mismatch");
            using (new FileStream(path + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                try { restarted.Controller(); throw new InvalidOperationException("store ignored process lock"); }
                catch (IOException) { }
            }
            Check(ConditionalQueueJournal.TerminalFromAgent("done", "") is null, "old split frame is not a terminal");
            Check(ConditionalQueueJournal.TerminalFromAgent("done", "cancelled") is null, "conflicting terminal is unknown");
            Check(ConditionalQueueJournal.TerminalFromAgent("stopped", "cancelled") == "cancelled", "bound stop");
            Check(ConditionalQueueJournal.TerminalFromAgent("done", "completed") == "completed", "bound completion");
            Check(ConditionalQueueJournal.TerminalFromAgent("error", "failed") == "failed", "bound error");
            var (rejected, reserved) = restarted.Reserve(controller, "busy-ack", "approved", "owner", true);
            Check(reserved && rejected is not null, "second operation is reserved after terminal");
            Check(store.Set(controller, "busy-ack", "owner", r => r with { CommandId = "bound-command" }), "bind command");
            Check(!store.Set(controller, "busy-ack", "owner", r => ConditionalQueueJournal.FromAck(r, "wrong", false)),
                  "wrong ACK cannot write terminal");
            Check(restarted.IsPending(), "missing ACK leaves guard");
            Check(restarted.Set(controller, "busy-ack", "owner", r => ConditionalQueueJournal.FromAck(r, "bound-command", false)),
                  "late same-command reject recorded once");
            Check(restarted.Read(controller, "busy-ack") is { Terminal: true, Status: "failed", NeverDispatched: true, Running: false }
                  && !new ConditionalQueueJournal(path).IsPending(), "reject releases only its durable reservation");
            Check(store.Reserve(controller, "prewrite", "approved", "owner", true) is (_, true), "reserve prewrite");
            Check(store.Set(controller, "prewrite", "owner", r => r with { CommandId = "prewrite-cmd" }), "bind prewrite");
            Check(!store.Set(controller, "prewrite", "owner", r => ConditionalQueueJournal.RecordNoWrite(r, "foreign")),
                  "no-write proof must belong to the original command");
            Check(store.IsPending() && ConditionalQueueJournal.RecordNoWrite(
                store.Read(controller, "prewrite")! with { Sent = true }, "prewrite-cmd") is null,
                "no-write proof cannot replace known send");
            Check(store.Set(controller, "prewrite", "owner", r => ConditionalQueueJournal.RecordNoWrite(r, "prewrite-cmd"))
                && restarted.Read(controller, "prewrite") is { Status: "failed", NeverDispatched: true }
                && !restarted.IsPending(), "deterministic no-write releases only this operation");
            Console.WriteLine("Conditional queue journal checks passed.");
        }
        finally
        {
            // These two files were created exclusively in a unique fixture directory.
            File.Delete(path);
            File.Delete(path + ".lock");
            Directory.Delete(root);
        }
    }
}
