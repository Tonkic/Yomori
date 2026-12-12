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
    Console.WriteLine("Window MCP session checks passed.");

    async Task<FakeAgent> Connect()
    {
        var tcp = new TcpClient();
        try
        {
            await tcp.ConnectAsync("127.0.0.1", server.ListeningPort, deadline.Token);
            tcp.ReceiveTimeout = 5000;
            tcp.SendTimeout = 5000;
            var fake = new FakeAgent(tcp, user, key);
            // hello_ok is flushed before publication. The next ping confirms read-loop entry.
            fake.ConfirmReady();
            return fake;
        }
        catch { tcp.Dispose(); throw; }
    }

    async Task<(McpReplyFrame, string?)> Capture(FakeAgent fake, bool negotiate, string binding)
    {
        var capture = server.CaptureWindowAsync(processExe, deadline.Token);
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
