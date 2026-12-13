using System.Collections.Concurrent;
using System.Text.Json;
using Yomori.Models;

namespace Yomori.Services;

public sealed partial class YomoriMcpServer
{
    private readonly ConcurrentDictionary<string, FrameStream> _frames = new();
    private readonly FrameCloseReceipts _frameCloseReceipts = new();
    private readonly SemaphoreSlim _frameLimit = new(8, 8);
    private System.Threading.Timer? _frameTimer;

    private sealed class FrameStream : IDisposable
    {
        public readonly string Id = Guid.NewGuid().ToString("N");
        public readonly SemaphoreSlim Gate = new(1, 1);
        public required AgentSessionServer Server;
        public required DirectGpuBridge Bridge;
        public required string Channel, Generation, Format;
        public required long Luid;
        public required int Epoch, Width, Height;
        public required DirectFrameSlot Slot;
        public required CancellationToken Lifetime;
        public required SemaphoreSlim Limit;
        public string? Exe, Binding;
        public bool Control;
        public long Last, Used = Environment.TickCount64;
        public McpReplyFrame? Outstanding;
        private int _disposed;
        public bool Invalid => Lifetime.IsCancellationRequested || Server.CaptureEpoch(Generation) != Epoch ||
            !Bridge.IsGpuActive || Bridge.PreferredAdapterLuid != Luid;
        public bool Expired => Invalid || Environment.TickCount64 - Used >= (Outstanding == null ? 30000 : 5000);
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { Slot.Dispose(); } finally { Limit.Release(); }
        }
    }

    private Task<DirectGpuBridge?> FrameBridgeAsync(string id, AgentSessionServer server) => OnUiAsync<DirectGpuBridge?>(() =>
    {
        var channel = _vm.Config.Rdp.Channels.SingleOrDefault(c => c != null && c.Id == id);
        if (channel == null || !ReferenceEquals(server, _vm.FindExistingAgentServer(channel)))
            throw new InvalidOperationException("取帧通道已更换");
        var surface = _vm.GetSurfaceClient(id);
        var bridge = surface?.DirectBridge as DirectGpuBridge;
        if (!_vm.IsDirectGpuMode && bridge == null) return null;
        if (!_vm.IsDirectGpuMode || surface?.State != RdpClientState.Connected || bridge is not { IsGpuActive: true } || bridge.PreferredAdapterLuid == 0)
            throw new InvalidOperationException("直连显存源未就绪或连接方式已更换，拒绝降级截图");
        return bridge;
    });

    private async Task ValidateAsync(FrameStream stream)
    {
        if (!ReferenceEquals(await FrameBridgeAsync(stream.Channel, stream.Server).ConfigureAwait(false), stream.Bridge)
            || stream.Invalid || (stream.Control && !_vm.Config.McpAllowControl))
            throw new InvalidOperationException("显存连接或权限已改变");
    }

    private void ReapFrames(bool all = false)
    {
        foreach (var entry in _frames)
        {
            var s = entry.Value;
            if (!s.Gate.Wait(0)) continue;
            try
            {
                if ((all || s.Expired) && _frames.TryRemove(entry.Key, out _))
                    _frameCloseReceipts.DisposeAndRemember(s.Id, s.Dispose);
            }
            finally { s.Gate.Release(); }
        }
    }

    private async Task<FrameStream> OpenFrameAsync(string id, AgentSessionServer server, DirectGpuBridge bridge,
        string? exe, string format, bool control, int[]? crop = null)
    {
        CancellationToken lifetime;
        lock (_lifecycleGate) lifetime = _listenerCts?.Token ?? throw new InvalidOperationException("MCP 已关闭");
        if (!_frameLimit.Wait(0)) throw new InvalidOperationException("显存订阅数量已达上限");
        DirectFrameSlot? slot = null;
        try
        {
            var (channel, active) = await ResolveExactChannelAsync(id).ConfigureAwait(false);
            if (channel == null || active != server || !LocalMcpAccess.CanOpen(exe != null, control, _vm.Config.McpAllowControl))
                throw new InvalidOperationException("目标通道或控制权限不可用");
            var (info, generation, epoch) = await server.CaptureGpuAsync(new McpCallFrame { Op = "gpu_info", ProcessExe = exe }, null, lifetime).ConfigureAwait(false);
            if (!long.TryParse(info.Data, out var luid) || luid == 0 || luid != bridge.PreferredAdapterLuid ||
                info.FrameSeq != 0 || info.Width != info.SourceWidth || info.Height != info.SourceHeight ||
                (exe == null ? info.WindowBinding != null || info.Width != bridge.Width || info.Height != bridge.Height : string.IsNullOrEmpty(info.WindowBinding)))
                throw new InvalidOperationException("无法核验显存源、窗口或适配器，请检查代理版本");
            slot = new DirectFrameSlot(luid, info.Width, info.Height, channel.User, format, crop);
            var stream = new FrameStream { Server = server, Bridge = bridge, Generation = generation, Lifetime = lifetime,
                Epoch = epoch, Luid = luid, Width = info.Width, Height = info.Height, Channel = channel.Id,
                Slot = slot, Format = format, Exe = exe, Binding = info.WindowBinding, Control = control, Limit = _frameLimit };
            await ValidateAsync(stream).ConfigureAwait(false);
            return stream;
        }
        catch { slot?.Dispose(); _frameLimit.Release(); throw; }
    }

    private async Task<(McpReplyFrame Reply, string Png)> ReadFrameAsync(FrameStream s, CancellationToken token,
        int maxWidth = 0, string? lease = null)
    {
        await ValidateAsync(s).ConfigureAwait(false);
        var op = s.Format == "png" ? "gpu_png" : s.Control ? "gpu_control" : "gpu_read";
        var (r, _, _) = await s.Server.CaptureGpuAsync(new McpCallFrame { Op = op, Text = s.Slot.Target,
            Key = s.Binding ?? "", ProcessExe = s.Exe, Width = s.Width, Height = s.Height, Button = lease ?? "" },
            s.Generation, token, s.Epoch).ConfigureAwait(false);
        if (r.Width != s.Width || r.Height != s.Height || r.SourceWidth != s.Width || r.SourceHeight != s.Height ||
            r.FrameSeq <= s.Last || !long.TryParse(r.Data, out var ticks) || ticks != r.FrameSeq ||
            (s.Exe == null ? r.WindowBinding != null : s.Control ? r.WindowBinding != null :
             r.WindowBinding != s.Binding && !(op == "gpu_png" && r.WindowBinding == null)))
            throw new InvalidOperationException("显存帧序号、目标或尺寸无效");
        CheckAge(r);
        token.ThrowIfCancellationRequested();
        var png = s.Slot.Deliver(ticks, maxWidth);
        await ValidateAsync(s).ConfigureAwait(false);
        CheckAge(r);
        token.ThrowIfCancellationRequested();
        s.Last = ticks;
        return (r, png);
    }

    private static void CheckAge(McpReplyFrame reply)
    {
        var age = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - reply.CapturedAtMs;
        if (age is < 0 or >= 5000) throw new InvalidOperationException("显存帧时间无效或已过期");
    }

    private async Task<McpReplyFrame> ConfirmAsync(FrameStream s, McpReplyFrame source)
    {
        await ValidateAsync(s).ConfigureAwait(false);
        CheckAge(source);
        if (s.Exe == null || source.WindowBinding != null) return source;
        var (r, _, _) = await s.Server.CaptureGpuAsync(new McpCallFrame { Op = "gpu_confirm", Text = s.Slot.Target, Key = source.Data },
            s.Generation, s.Lifetime, s.Epoch).ConfigureAwait(false);
        if (string.IsNullOrEmpty(r.WindowBinding) || r.Data != source.Data || r.CapturedAtMs != source.CapturedAtMs ||
            r.FrameSeq <= 0 || r.Width != s.Width || r.Height != s.Height || r.SourceWidth != s.Width || r.SourceHeight != s.Height)
            throw new InvalidOperationException("窗口观察确认不匹配");
        await ValidateAsync(s).ConfigureAwait(false);
        CheckAge(r);
        return r;
    }

    private async Task<(McpReplyFrame Reply, string? Generation)> CapturePngAsync(string id, AgentSessionServer server,
        DirectGpuBridge bridge, string? exe, int[]? crop, int maxWidth, string? lease)
    {
        if (exe != null && (crop != null || maxWidth != 0)) throw new InvalidOperationException("窗口观察必须使用原生客户区");
        using var s = await OpenFrameAsync(id, server, bridge, exe, "png", false, crop).ConfigureAwait(false);
        var (source, png) = await ReadFrameAsync(s, s.Lifetime, maxWidth, lease).ConfigureAwait(false);
        var r = await ConfirmAsync(s, source).ConfigureAwait(false);
        (r.Width, r.Height) = s.Slot.Layout.Scaled(maxWidth);
        r.Data = png;
        return (r, s.Generation);
    }

    private async Task<object> FramesAsync(JsonElement args)
    {
        string? Text(string key) => args.TryGetProperty(key, out var value) ? value.GetString() : null;
        var action = Text("action");
        string[] keys = action switch {
            "open" => ["action", "channel_id", "scope", "process_exe", "format", "for_input"],
            "acquire" => ["action", "stream", "after_seq", "timeout_ms"],
            "release" => ["action", "stream", "source_seq"],
            "close" => ["action", "stream"], _ => [] };
        var fields = args.EnumerateObject().Select(p => p.Name).ToArray();
        if (fields.Any(k => !keys.Contains(k)) || fields.Distinct().Count() != fields.Length) return Err("帧操作参数错误");
        if (action == "open")
        {
            var id = Text("channel_id");
            var exe = Text("process_exe");
            var scope = Text("scope");
            var format = Text("format") ?? "d3d11";
            var control = args.TryGetProperty("for_input", out var flag) && flag.GetBoolean();
            if (string.IsNullOrWhiteSpace(id) || format is not ("d3d11" or "bgra8") || scope is not ("window" or "channel") ||
                (scope == "window" ? string.IsNullOrWhiteSpace(exe) : exe != null || control)) return Err("订阅范围或格式无效");
            var (channel, server) = await ResolveExactChannelAsync(id).ConfigureAwait(false);
            if (channel == null || server == null || await FrameBridgeAsync(channel.Id, server).ConfigureAwait(false) is not { } bridge)
                return Err("需要确切且已连接的直连通道");
            var opened = await OpenFrameAsync(channel.Id, server, bridge, exe, format, control).ConfigureAwait(false);
            lock (_lifecycleGate)
            {
                if (opened.Invalid || !_frames.TryAdd(opened.Id, opened)) { opened.Dispose(); return Err("帧订阅已失效"); }
            }
            return Ok(new { stream = opened.Id, channelId = opened.Channel, sessionGeneration = opened.Generation,
                width = opened.Width, height = opened.Height, format, scope, forInput = control, adapterLuid = opened.Luid.ToString() });
        }
        var streamId = Text("stream") ?? "";
        if (!_frames.TryGetValue(streamId, out var s))
            return _frameCloseReceipts.Confirms(action, streamId)
                ? Ok(new { stream = streamId, closed = true }) : Err("帧流不存在");
        if (!s.Gate.Wait(0)) return Err("帧流正在处理请求");
        bool retire = false;
        try
        {
            // The reaper may have acquired and released the gate since TryGetValue.
            if (!_frames.ContainsKey(s.Id))
                return _frameCloseReceipts.Confirms(action, streamId)
                    ? Ok(new { stream = streamId, closed = true }) : Err("订阅已过期");
            if (action == "close") { retire = true; return Ok(new { stream = s.Id, closed = true }); }
            if (s.Expired) throw new InvalidOperationException("帧流已过期");
            if (action == "release")
            {
                if (s.Outstanding is not { } pending || args.GetProperty("source_seq").GetInt64() != s.Last)
                    return Err("不能归还其他帧");
                s.Slot.CheckReturned();
                var r = await ConfirmAsync(s, pending).ConfigureAwait(false);
                s.Outstanding = null;
                s.Used = Environment.TickCount64;
                return Ok(new { stream = s.Id, sourceSeq = s.Last, sessionGeneration = s.Generation, channelId = s.Channel,
                    windowBinding = r.WindowBinding, frameSeq = r.FrameSeq, capturedAtMs = r.CapturedAtMs });
            }
            if (s.Outstanding != null || args.GetProperty("after_seq").GetInt64() != s.Last) return Err("请先归还上一帧并使用最近的源序号");
            var timeout = args.TryGetProperty("timeout_ms", out var ms) ? ms.GetInt32() : 4000;
            if (timeout is < 1 or > 5000) return Err("超时范围为 1–5000 毫秒");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(s.Lifetime);
            deadline.CancelAfter(timeout);
            var (source, _) = await ReadFrameAsync(s, deadline.Token).ConfigureAwait(false);
            s.Outstanding = source;
            s.Used = Environment.TickCount64;
            var cpu = s.Format == "bgra8";
            return Ok(new { stream = s.Id, sourceSeq = s.Last, slotGeneration = s.Id, channelId = s.Channel,
                sessionGeneration = s.Generation, capturedAtMs = source.CapturedAtMs, width = s.Width, height = s.Height,
                format = s.Format, resource = s.Slot.Resource, adapterLuid = s.Luid.ToString(),
                stride = cpu ? s.Width * 4 : 0, length = cpu ? s.Width * s.Height * 4 + 16 : 0,
                acquireKey = cpu ? (int?)null : 1, releaseKey = cpu ? (int?)null : 0 });
        }
        catch { retire = true; throw; }
        finally
        {
            try
            {
                if ((retire || s.Invalid) && _frames.TryRemove(s.Id, out _))
                    _frameCloseReceipts.DisposeAndRemember(s.Id, s.Dispose);
            }
            finally { s.Gate.Release(); }
        }
    }
}
