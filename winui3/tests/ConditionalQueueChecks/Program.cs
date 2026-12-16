using Yomori.Services;

static void Check(bool condition, string reason)
{
    if (!condition) throw new InvalidOperationException(reason);
}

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
    Console.WriteLine("Conditional queue journal checks passed.");
}
finally
{
    // These two files were created exclusively in a unique fixture directory.
    File.Delete(path);
    File.Delete(path + ".lock");
    Directory.Delete(root);
}
