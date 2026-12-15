using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Yomori.Models;

namespace Yomori.Services;

// This registry is device-local and is deliberately not part of exported task configurations.
internal sealed record McpLocalLaunch(string Id, string ChannelId, string Target, string Name, string Path, string Sha256)
{
    internal bool Matches(RdpChannel channel) => ChannelId == channel.Id && Target == TargetKey(channel);
    internal static string TargetKey(RdpChannel c) =>
        ScriptSetup.Digest(new { c.Id, c.Host, c.User, c.AgentPort, c.BridgePath });

    internal static bool IsSimpleTask(TaskConfig t) => t.IsScriptTask && !t.HasSubtasks &&
        string.IsNullOrWhiteSpace(t.Args) && !t.IsPendingScriptSetup &&
        ScriptSetup.EntryType(t.ScriptPath) == "executable";

    internal static TaskConfig? ResolveTask(IEnumerable<TaskConfig> tasks, string channel, string? taskRef) =>
        tasks.Select((task, index) => (task, index))
            .Where(row => row.task.ChannelId == channel && IsSimpleTask(row.task) &&
                ScriptSetup.TaskReference(row.index, row.task) == taskRef)
            .Select(row => row.task).SingleOrDefault();

    // Build a minimal snapshot; never inherit cleanup, automatic Enter, or other side effects.
    internal TaskConfig Task(bool enabled) => new()
    {
        ChannelId = ChannelId, Name = Name, ScriptPath = Path, Enabled = enabled,
        TaskKind = TaskKinds.Script, CloseGameOnScriptExit = false, WaitMode = WaitModes.FireAndContinue,
    };

    internal object Describe() => new { entryId = Id, channelId = ChannelId, name = Name, file = System.IO.Path.GetFileName(Path) };
}

internal static class McpLocalLaunches
{
    private static string RegistryPath => Path.Combine(AppPaths.BaseDir, "mcp-local-launches.json");

    internal static McpLocalLaunch[] Read()
    {
        if (!UnderProgramFiles(RegistryPath) || !ScriptSetup.LocalPath(RegistryPath))
            throw new IOException("本机入口登记只支持 Program Files 下的安装版。");
        try
        {
            using var input = File.OpenRead(RegistryPath);
            if (input.Length > 256 * 1024) throw new IOException("入口登记文件过大。");
            return JsonSerializer.Deserialize<McpLocalLaunch[]>(input) ?? [];
        }
        catch (FileNotFoundException) { return []; }
    }

    internal static void Set(McpLocalLaunch entry, bool revoke)
    {
        var items = Read().Where(e => !SameSlot(e, entry)).ToList();
        if (!revoke)
        {
            if (items.Count >= 64) throw new IOException("本机登记入口已达上限。");
            items.Add(entry);
        }
        var staged = RegistryPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, items);
                output.Flush(flushToDisk: true);
            }
            File.Move(staged, RegistryPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(staged)) File.Delete(staged);
        }
    }

    internal static bool SameSlot(McpLocalLaunch a, McpLocalLaunch b) =>
        a.ChannelId == b.ChannelId && string.Equals(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);

    internal static FileStream? OpenVerified(string path, string? expectedHash, out string hash)
    {
        hash = "";
        if (ScriptSetup.EntryType(path) != "executable" || !ScriptSetup.LocalPath(path)) return null;
        // Avoid user-writable download/source folders and executable search paths.
        if (!UnderProgramFiles(path)) return null;
        FileStream? input = null;
        try
        {
            input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length is <= 0 or > 512L * 1024 * 1024 || !ScriptSetup.LocalPath(path) ||
                !ScriptPackageService.IsWindowsExecutable(path) || !Authenticode(path, input)) return null;
            hash = Convert.ToHexString(SHA256.HashData(input));
            if (expectedHash is not null && hash != expectedHash) return null;
            var verified = input;
            input = null;
            return verified;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        finally { input?.Dispose(); }
    }

    private static bool UnderProgramFiles(string path) =>
        new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 }
            .Select(folder => Environment.GetFolderPath(folder)).Any(root => root.Length > 0 &&
                path.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase));

    // WinVerifyTrust returns zero only for verified trust. Never display credential prompts.
    private static bool Authenticode(string path, FileStream input)
    {
        var file = new TrustFile
        {
            Size = (uint)Marshal.SizeOf<TrustFile>(), Path = path,
            File = input.SafeFileHandle.DangerousGetHandle(),
        };
        var filePtr = Marshal.AllocHGlobal(Marshal.SizeOf<TrustFile>());
        try
        {
            Marshal.StructureToPtr(file, filePtr, false);
            var data = new TrustData
            {
                Size = (uint)Marshal.SizeOf<TrustData>(), UiChoice = 2, Choice = 1,
                File = filePtr, ProviderFlags = 0x1000, // WTD_CACHE_ONLY_URL_RETRIEVAL
            };
            var genericVerifyV2 = new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");
            return WinVerifyTrust(new IntPtr(-1), ref genericVerifyV2, ref data) == 0;
        }
        finally
        {
            Marshal.DestroyStructure<TrustFile>(filePtr);
            Marshal.FreeHGlobal(filePtr);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TrustFile
    {
        internal uint Size;
        [MarshalAs(UnmanagedType.LPWStr)] internal string Path;
        internal IntPtr File, KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData
    {
        internal uint Size;
        internal IntPtr Policy, Client;
        internal uint UiChoice, Revocation, Choice;
        internal IntPtr File;
        internal uint StateAction;
        internal IntPtr State, Url;
        internal uint ProviderFlags, UiContext;
        internal IntPtr SignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref TrustData data);
}
