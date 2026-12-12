using System.Net.Sockets;
using Yomori.Services;

const string user = "window-check";
const string processExe = "sample.exe";
var keyPath = Path.GetTempFileName();
var key = AgentKeyStore.DeriveKey("fixture-password", user);
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
try
{
    File.WriteAllText(keyPath, key);
    using var server = new AgentSessionServer(0, user, keyPath, Console.WriteLine);
    server.Start();
    using var legacy = await Connect();
    var absent = server.CaptureWindowAsync(processExe, deadline.Token);
    var capabilities = legacy.Expect("window_capabilities");
    Require(capabilities.ProcessExe is null, "Capability probe must use the old wire shape");
    legacy.Reply(capabilities, false, "", "unknown op");
    var (missing, missingGeneration) = await absent;
    Require(!missing.Ok && missingGeneration is null, "Missing capability must not yield a binding");

    var gpu = server.CaptureGpuAsync(new McpCallFrame { Op = "gpu_info", ProcessExe = processExe }, null, deadline.Token);
    var info = legacy.Expect("gpu_info");
    Require(info.ProcessExe == processExe, "GPU scope lost on wire");
    legacy.Reply(info, false, "", "unknown op");
    await ExpectRejection(gpu);
    var probe = server.CaptureGpuAsync(new McpCallFrame { Op = "gpu_info" }, null, deadline.Token);
    legacy.Reply(legacy.Expect("gpu_info"), true, "123");
    var (_, pinned, epoch) = await probe;
    var request = new McpCallFrame { Op = "gpu_read", Width = 1920, Height = 1080, Text = "slot", Key = "binding", ProcessExe = processExe };
    var pending = server.CaptureGpuAsync(request, pinned, deadline.Token, epoch);
    var wire = legacy.Expect("gpu_read");
    Require(wire is { Width: 1920, Height: 1080, Text: "slot", Key: "binding", ProcessExe: processExe }, "GPU slot lost on wire");
    server.RevokeCaptures();
    legacy.Reply(wire, true, "1");
    await ExpectRejection(pending);
    await ExpectRejection(server.CaptureGpuAsync(new McpCallFrame { Op = "gpu_confirm" }, pinned, deadline.Token, epoch));

    static async Task ExpectRejection(Task operation)
    {
        try { await operation; } catch (InvalidOperationException) { return; }
        throw new Exception("A rejected or revoked GPU request returned a frame");
    }

    var desktop = server.CallMcpAsync(new McpCallFrame { Op = "observe" }, TimeSpan.FromSeconds(5), deadline.Token);
    legacy.Reply(legacy.Expect("observe"), true, "desktop");
    Require((await desktop).Data == "desktop", "Legacy desktop calls must still work");

    using var first = await Connect();
    var (frame1, generation1) = await Capture(first, negotiate: true, "first-binding");
    Require(frame1.Ok && frame1.WindowBinding == "first-binding" && server.IsCurrentGeneration(generation1), "First window frame lacked a current generation");

    var replaced = server.CaptureWindowAsync(processExe, deadline.Token);
    first.Expect("observe_window"); // The capability is cached only for this TCP connection.
    using var second = await Connect();
    var (discarded, discardedGeneration) = await replaced;
    Require(!discarded.Ok && discardedGeneration is null && !server.IsCurrentGeneration(generation1), "An interrupted connection retained its generation");

    var (frame2, generation2) = await Capture(second, negotiate: true, "second-binding");
    Require(frame2.Ok && frame2.WindowBinding == "second-binding" && generation2 != generation1
        && server.IsCurrentGeneration(generation2), "The new connection must negotiate and use a new generation");

    McpCallFrame Press() => new() { Op = "window_input", Key = "W",
        WindowInput = new WindowInputFrame { Action = "key_down", Binding = "second-binding", FrameSeq = 2, LeaseId = "mock-lease" } };
    Require(!(await server.WindowInputAsync(generation1!, Press(), deadline.Token)).Ok, "Old generation must not dispatch on new connection");
    var unsupportedInput = server.WindowInputAsync(generation2!, Press(), deadline.Token);
    var inputProbe = second.Expect("window_input_capabilities");
    Require(inputProbe.WindowInput is null, "Capability probe must omit extension fields");
    second.Reply(inputProbe, false, "", "unsupported");
    Require(!(await unsupportedInput).Ok, "Old agents must not receive window inputs");

    var interrupted = server.WindowInputAsync(generation2!, Press(), deadline.Token);
    var pendingProbe = second.Expect("window_input_capabilities");
    Require(!(await server.WindowInputAsync(generation2!, new McpCallFrame { Op = "window_input_stop" }, deadline.Token)).Ok,
        "Stop must not send an unsupported command during negotiation");
    second.Reply(pendingProbe, true, "window_input_v1");
    Require(!(await interrupted).Ok, "Stop must fence the input waiting on negotiation");

    var noReply = server.WindowInputAsync(generation2!, Press(), deadline.Token);
    second.Reply(second.Expect("window_input_capabilities"), true, "window_input_v1");
    var down = second.Expect("window_input");
    Require(down.WindowInput is { Action: "key_down", FrameSeq: 2, LeaseId: "mock-lease" } && down.Key == "W", "Input fields lost on wire");
    // Lose the down reply. The next request must be a targeted stop, not another down.
    second.Reply(second.Expect("window_input_stop"), true, "");
    var uncertain = await noReply;
    Require(!uncertain.Ok && uncertain.DeliveryUncertain && uncertain.CleanupConfirmed == true,
        "Timeout must report failure and confirm cleanup separately");

    var release = server.WindowInputAsync(generation2!, new McpCallFrame { Op = "window_input", Key = "W",
        WindowInput = new WindowInputFrame { Action = "key_up", LeaseId = "mock-lease" } }, deadline.Token);
    var up = second.Expect("window_input");
    Require(up.WindowInput is { Action: "key_up", FrameSeq: null }, "Up must not require a fresh frame");
    second.Reply(up, true, "");
    Require((await release).Ok, "Explicit up reply not relayed");

    using var otherServer = new AgentSessionServer(0, user, keyPath, Console.WriteLine);
    otherServer.Start();
    using var other = await Connect(otherServer);
    var (_, otherGeneration) = await Capture(other, negotiate: true, "other-binding", otherServer);
    var otherInput = otherServer.WindowInputAsync(otherGeneration!, Press(), deadline.Token);
    other.Reply(other.Expect("window_input_capabilities"), true, "window_input_v1");
    var otherDown = other.Expect("window_input");
    var stopSecond = server.WindowInputAsync(generation2!, new McpCallFrame { Op = "window_input_stop" }, deadline.Token);
    second.Reply(second.Expect("window_input_stop"), true, "");
    Require((await stopSecond).Ok, "Directed stop did not get the target connection's reply");
    other.Reply(otherDown, true, "");
    Require((await otherInput).Ok, "Directed stop must not invalidate input on another connection");

    var inFlight = server.WindowInputAsync(generation2!, Press(), deadline.Token);
    second.Expect("window_input");
    using var third = await Connect();
    var disconnected = await inFlight;
    Require(!disconnected.Ok && disconnected.DeliveryUncertain && disconnected.CleanupConfirmed == false,
        "Replacing a connection must report unconfirmed cleanup without retrying its input");
    var (frame3, _) = await Capture(third, negotiate: true, "third-binding");
    Require(frame3.Ok, "Old input or its cleanup leaked into the replacement connection");
    Console.WriteLine("Window MCP session checks passed.");

    async Task<FakeAgent> Connect(AgentSessionServer? target = null)
    {
        var tcp = new TcpClient();
        try
        {
            await tcp.ConnectAsync("127.0.0.1", (target ?? server).ListeningPort, deadline.Token);
            tcp.ReceiveTimeout = 5000;
            tcp.SendTimeout = 5000;
            var fake = new FakeAgent(tcp, user, key);
            // hello_ok is flushed before publication. The next ping confirms read-loop entry.
            fake.ConfirmReady();
            return fake;
        }
        catch { tcp.Dispose(); throw; }
    }

    async Task<(McpReplyFrame, string?)> Capture(FakeAgent fake, bool negotiate, string binding, AgentSessionServer? target = null)
    {
        var capture = (target ?? server).CaptureWindowAsync(processExe, deadline.Token);
        if (negotiate) fake.Reply(fake.Expect("window_capabilities"), true, "window_capture_v1");
        var observe = fake.Expect("observe_window");
        Require(observe.ProcessExe == processExe, "Process selector changed in flight");
        fake.Reply(observe, true, "frame", binding: binding);
        return await capture;
    }
}
finally { File.Delete(keyPath); }

static void Require(bool valid, string message)
{
    if (!valid) throw new InvalidOperationException(message);
}

sealed class FakeAgent : IDisposable
{
    private readonly TcpClient _tcp;
    private readonly AgentFrameReader _reader;
    private readonly AgentFrameWriter _writer;

    public FakeAgent(TcpClient tcp, string user, string key)
    {
        _tcp = tcp;
        var stream = tcp.GetStream();
        _reader = new(stream);
        _writer = new(stream);
        var challenge = (ChallengeFrame)_reader.ReadFrame()!;
        var nonce = new byte[16];
        _writer.Write(new AuthFrame { Mac = Convert.ToBase64String(AgentKeyStore.ComputeMac(key, Convert.FromBase64String(challenge.Nonce), nonce)), AgentNonce = Convert.ToBase64String(nonce) });
        _writer.Write(new HelloFrame { AgentVersion = "3.2.5", Impl = "rust", User = user });
        if (_reader.ReadFrame() is not HelloOkFrame) throw new InvalidOperationException("Mock agent denied");
    }

    public void ConfirmReady()
    {
        _writer.Write(new PingFrame { Type = AgentMessageTypes.Ping, T = 42 });
        if (_reader.ReadFrame() is not PingFrame { Type: AgentMessageTypes.Pong, T: 42 })
            throw new InvalidOperationException("Mock agent handshake incomplete");
    }

    public McpCallFrame Expect(string op) => _reader.ReadFrame() is McpCallFrame call && call.Op == op
        ? call : throw new InvalidOperationException($"Expected {op}");

    public void Reply(McpCallFrame call, bool ok, string data, string error = "", string? binding = null) => _writer.Write(
        new McpReplyFrame { Id = call.Id, Ok = ok, Data = data, Error = error, WindowBinding = binding });

    public void Dispose() => _tcp.Dispose();
}

namespace Yomori.Models
{
    // This check links the production TCP protocol but does not submit task commands.
    public sealed class TaskConfig { public bool HasEnabledSubtasks => false; }
    public sealed class RdpTaskEvent { }
    public sealed class RdpCandidateProcess { }
    internal sealed class AnalyzedTaskError { }
}

namespace Yomori.Services
{
    public sealed class RuntimeRecord { }
    public sealed class RuntimeHistoryItem
    {
        public int Count { get; set; }
        public long TotalSeconds { get; set; }
        public double AverageSeconds { get; set; }
        public string AverageText { get; set; } = "";
        public long LastSeconds { get; set; }
        public string LastText { get; set; } = "";
        public string LastTime { get; set; } = "";
    }
}
