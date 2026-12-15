using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Yomori.Services;

internal enum DirectGpuReleaseReason
{
    Resize, Rebind, RendererDispose, BridgeStop, FatalCleanup, CreateFailed, ReplaceWithLegacyTexture,
}

/// <summary>Allowlisted, bounded diagnostics. Never write resource names, SIDs, paths or exceptions.</summary>
internal static class DirectGpuTextureDiagnostics
{
    private const int MaxEntries = 1024;
    private static readonly object Gate = new();
    private static int _entries;
    private static readonly Lazy<int> Session = new(() =>
    {
        try { using var process = Process.GetCurrentProcess(); return process.SessionId; }
        catch (Exception) { return -1; }
    });
    private static readonly Lazy<string?> ControllerHash = new(() => HashFile(Environment.ProcessPath));
    private static readonly Lazy<string?> PackageAgentHash = new(() =>
        HashFile(Path.Combine(RdpSessionService.ShippedAgentDir, "Yomori.Agent.exe")));
    private static readonly UTF8Encoding Utf8 = new(false);
    private static readonly Guid Device1 = new("A04BFB29-08EF-43D6-A49C-A9BDBDCBE686");
    private static readonly Guid Texture2D = new("6F15AAF2-D208-4E89-9AB4-489535D34F9C");

#if YOMORI_DIRECT_GPU_DIAGNOSTIC_BUILD
    internal static bool Enabled { get; } = !Array.Exists(Environment.GetCommandLineArgs(), a => a == "--no-direct-gpu-diagnostics");
#else
    internal static bool Enabled { get; } = Array.Exists(Environment.GetCommandLineArgs(), a => a == "--direct-gpu-diagnostics");
#endif

    internal static string ResourceId(string resourceName) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(resourceName)).AsSpan(0, 8)).ToLowerInvariant();

    internal static string? ValidateHash(string? value) =>
        value is { Length: 64 } && value.All(Uri.IsHexDigit) ? value.ToLowerInvariant() : null;

    private static string? HashFile(string? path)
    {
        try
        {
            if (path is null) return null;
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }
        catch (Exception) { return null; }
    }

    internal static void Identity(long generation, string? remoteHash, int agentPid, int agentSession)
    {
        if (!Enabled) return;
        try
        {
            var actual = ValidateHash(remoteHash);
            var expected = PackageAgentHash.Value;
            var comparison = actual is null || expected is null ? "unavailable" : actual == expected ? "match" : "mismatch";
            Write("identity", -1, "-", FormattableString.Invariant(
                $"generation={generation} agent_pid={agentPid} agent_session={agentSession} agent_sha256={actual ?? "-"} bundle_agent_sha256={expected ?? "-"} controller_sha256={ControllerHash.Value ?? "-"} identity={comparison}"));
        }
        catch (Exception) { }
    }

    internal static void Slot(string stage, int slot, string id, int hr, int? deviceReason = null)
    {
        if (!Enabled) return;
        Write(stage, slot, id, FormattableString.Invariant(
            $"hresult=0x{hr:X8} removed={(deviceReason.HasValue ? "0x" + deviceReason.Value.ToString("X8", CultureInfo.InvariantCulture) : "-")}"));
    }

    internal static void DuplicateResize(int slot, string id, long generation, uint width, uint height) =>
        Write("duplicate-resize-ignored", slot, id, FormattableString.Invariant(
            $"generation={generation} size={width}x{height}"));

    internal static void Release(int slot, string id, DirectGpuReleaseReason reason, long generation,
        bool firstFramePresented, uint oldWidth, uint oldHeight, uint nextWidth, uint nextHeight)
    {
        if (!Enabled) return;
        var stage = reason switch
        {
            DirectGpuReleaseReason.Resize => "resize",
            DirectGpuReleaseReason.Rebind => "rebind",
            DirectGpuReleaseReason.RendererDispose => "renderer-dispose",
            DirectGpuReleaseReason.BridgeStop => "bridge-stop",
            DirectGpuReleaseReason.FatalCleanup => "fatal-cleanup",
            DirectGpuReleaseReason.CreateFailed => "create-failed",
            DirectGpuReleaseReason.ReplaceWithLegacyTexture => "replace-with-legacy-texture",
            _ => "unknown",
        };
        Write("release-request", slot, id, FormattableString.Invariant(
            $"release_reason={stage} generation={generation} first_frame_presented={(firstFramePresented ? 1 : 0)} old_size={oldWidth}x{oldHeight} new_size={nextWidth}x{nextHeight}"));
    }

    internal static void Descriptor(int slot, string id, uint width, uint height, long luid)
    {
        if (!Enabled) return;
        Write("create-begin", slot, id, FormattableString.Invariant(
            $"luid=0x{luid:X16} device_flags=0x20 feature_levels=11_0,10_1 width={width} height={height} format=87 mips=1 array=1 sample_count=1 sample_quality=0 usage=0 bind=0x28 cpu=0 misc=0x802 access=0x80000001"));
    }

    internal static void Publish(string resource, long generation, bool rebind)
    {
        if (!Enabled) return;
        try
        {
            for (int i = 0; i < 2; i++)
                Write("publish-request", i, ResourceId($"{resource}_{i}"),
                    FormattableString.Invariant($"generation={generation} rebind={(rebind ? 1 : 0)}"));
        }
        catch (Exception) { }
    }

    // Isolated same-process, same-device name lookup. Never copy, present or wait.
    // The returned reference belongs only to this probe and is always released.
    internal static unsafe int SelfOpen(IntPtr device, string resourceName)
    {
        IntPtr dev1 = IntPtr.Zero, texture = IntPtr.Zero;
        try
        {
            var iid = Device1;
            int hr = Marshal.QueryInterface(device, ref iid, out dev1);
            if (hr < 0 || dev1 == IntPtr.Zero) return hr < 0 ? hr : unchecked((int)0x80004003);
            var open = (delegate* unmanaged[Stdcall]<IntPtr, char*, uint, Guid*, IntPtr*, int>)(*(IntPtr**)dev1)[49];
            var textureIid = Texture2D;
            fixed (char* name = resourceName)
            {
                hr = open(dev1, name, 0x80000001u, &textureIid, &texture);
            }
            return hr >= 0 && texture == IntPtr.Zero ? unchecked((int)0x80004003) : hr;
        }
        catch (Exception error) { return error.HResult; }
        finally
        {
            ReleaseProbeReference(texture);
            ReleaseProbeReference(dev1);
        }
    }

    private static void ReleaseProbeReference(IntPtr pointer)
    {
        try { if (pointer != IntPtr.Zero) Marshal.Release(pointer); }
        catch (Exception) { }
    }

    private static void Write(string stage, int slot, string resource, string values)
    {
        try
        {
            long utc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long tick = Environment.TickCount64;
            lock (Gate)
            {
                if (_entries >= MaxEntries) return;
                int n = ++_entries;
                var directory = FailureLog.EmergencyDirectory;
                if (directory is null) return;
                Directory.CreateDirectory(directory);
                var path = Path.Combine(directory, $"direct-gpu-controller-{Environment.ProcessId}.log");
                var line = FormattableString.Invariant(
                    $"direct-gpu.texture-diag v=1 role=controller pid={Environment.ProcessId} session={Session.Value} seq={n} utc_ms={utc} tick_ms={tick} stage={stage} slot={slot} resource={resource} {values}");
                if (n == 1) File.WriteAllText(path, line + Environment.NewLine, Utf8);
                else File.AppendAllText(path, line + Environment.NewLine, Utf8);
            }
        }
        catch (Exception) { /* A diagnostic failure must not alter capture or cleanup. */ }
    }
}
