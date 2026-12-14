using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security;
using System.Threading;
using Microsoft.Win32;
using Yomori.Models;

namespace Yomori.Services;

internal static class ScriptLocalDiscovery
{
    internal const int ResultLimit = 40;
    private const int DirectoryLimit = 120;
    private const int RegistryLimit = 400;
    private const int FileLimit = 160;
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";
    private static readonly object RootGate = new();
    private static readonly List<string> LocalRoots = new();
    private static readonly EnumerationOptions Top = new()
    {
        IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint,
    };

    internal sealed record Found(LaunchProject Project, ScriptSetup.Entry Entry, string Source);
    internal sealed record Candidate(string Path, string Source);
    internal sealed record ScanResult(IReadOnlyList<Found> Entries, bool Truncated);

    internal static bool AddUserRoot(string path)
    {
        if (SafePath(path, directory: true) is not { } normalized) return false;
        lock (RootGate)
        {
            LocalRoots.RemoveAll(x => string.Equals(x, normalized, StringComparison.OrdinalIgnoreCase));
            if (LocalRoots.Count >= 4) LocalRoots.RemoveAt(0);
            LocalRoots.Add(normalized);
        }
        return true;
    }

    internal static ScanResult Scan(LaunchPresetLibrary library, IEnumerable<string> registered, string packageRoot,
        CancellationToken token, string? projectId = null)
    {
        string[] roots;
        lock (RootGate) roots = LocalRoots.ToArray();
        var projects = library.Projects.Where(x => projectId is null || x.Id == projectId).ToArray();
        var names = EntryNames(library, projects);
        var candidates = registered.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(40).Select(x => new Candidate(x, "registered")).ToList();
        var checkedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool truncated = false;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(5));
        var stop = budget.Token;

        void ReadFolder(string folder, string source, int depth)
        {
            if (stop.IsCancellationRequested || checkedDirectories.Count >= DirectoryLimit)
            {
                truncated = true;
                return;
            }
            if (SafePath(folder, directory: true) is not { } normalized || !checkedDirectories.Add(normalized))
                return;
            try
            {
                foreach (string name in names)
                {
                    if (stop.IsCancellationRequested) { truncated = true; return; }
                    var path = Path.Combine(normalized, name);
                    if (File.Exists(path)) candidates.Add(new Candidate(path, source));
                }
                if (depth == 0) return;
                // Enumerate at most two levels, without following junctions or enumerating a drive root.
                foreach (var child in Directory.EnumerateDirectories(normalized, "*", Top).Take(30))
                {
                    if (stop.IsCancellationRequested || checkedDirectories.Count >= DirectoryLimit)
                    {
                        truncated = true;
                        return;
                    }
                    ReadFolder(child, source, depth - 1);
                }
            }
            catch (Exception ex) when (IsScanError(ex)) { }
        }

        // A selected folder receives budget before automatic sources.
        foreach (var root in roots) ReadFolder(root, "selected_folder", 2);
        foreach (var project in projects)
        {
            ReadFolder(ScriptSetup.Folder(packageRoot, project), "managed_directory", 1);
            if (stop.IsCancellationRequested) break;
        }
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (Path.IsPathFullyQualified(appData))
        {
            foreach (var name in names)
            {
                if (stop.IsCancellationRequested) break;
                var stem = Path.GetFileNameWithoutExtension(name);
                ReadFolder(Path.Combine(appData, stem), "known_location", 0);
                ReadFolder(Path.Combine(appData, "Programs", stem), "known_location", 0);
            }
        }
        if (OperatingSystem.IsWindows() && !stop.IsCancellationRequested)
            VisitRegistry(stop, location => ReadFolder(location, "registry", 0),
                icon => candidates.Add(new Candidate(icon, "registry")));
        token.ThrowIfCancellationRequested();
        // Even if topology discovery times out, preserve validated entries already gathered.
        var result = Resolve(library, candidates, packageRoot, token, projectId);
        return result with { Truncated = result.Truncated || truncated || stop.IsCancellationRequested };
    }

    private static HashSet<string> EntryNames(LaunchPresetLibrary library, IEnumerable<LaunchProject> projects) =>
        new(projects.SelectMany(p => p.Entries.Concat(
            LaunchPresetResolver.FindFrontend(library, p.Frontend)?.Entries ?? Enumerable.Empty<string>()))
            .Where(x => Path.GetExtension(x).Equals(".exe", StringComparison.OrdinalIgnoreCase) && x == Path.GetFileName(x)),
            StringComparer.OrdinalIgnoreCase);

    internal static ScanResult Resolve(LaunchPresetLibrary library, IEnumerable<Candidate> candidates,
        string packageRoot, CancellationToken token, string? projectId = null)
    {
        var names = EntryNames(library, library.Projects.Where(x => projectId is null || x.Id == projectId));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hits = new List<Found>();
        var inspected = 0;
        foreach (var candidate in candidates)
        {
            token.ThrowIfCancellationRequested();
            if (!names.Contains(Path.GetFileName(candidate.Path)) ||
                SafePath(candidate.Path, directory: false) is not { } path || !seen.Add(path)) continue;
            if (inspected++ >= FileLimit || hits.Count >= ResultLimit) return new(hits, true);
            if (Recheck(library, path, candidate.Source, packageRoot) is { } hit &&
                (projectId is null || hit.Project.Id == projectId)) hits.Add(hit);
        }
        return new(hits, false);
    }

    // Recheck at binding time. Source paths and paths supplied by the MCP client are never executed.
    internal static Found? Recheck(LaunchPresetLibrary library, string path, string source, string packageRoot)
    {
        try
        {
            if (!EntryNames(library, library.Projects).Contains(Path.GetFileName(path)) ||
                SafePath(path, directory: false) is not { } verified ||
                !ScriptPackageService.IsWindowsExecutable(verified)) return null;
            var profile = LaunchPresetStore.BuildProfile(verified, library);
            var resolution = LaunchPresetResolver.Resolve(library, verified, profile);
            if (resolution.Project is not { } project || Path.GetDirectoryName(verified) is not { } folder ||
                !ScriptPackageService.FindEntries(project, folder, includeSubdirectories: false, library: library)
                    .Contains(verified, StringComparer.OrdinalIgnoreCase)) return null;
            var managed = verified.StartsWith(ScriptSetup.Folder(packageRoot, project) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase);
            var choices = LaunchPresetResolver.BuildChoices(resolution, profile, out _).Where(x => x.Verified).ToList();
            var log = LaunchPresetResolver.ResolveLog(library, resolution, profile, verified, useKnownLogLocation: true);
            var version = ScriptInstalledVersion.Normalize(ScriptInstalledVersion.Read(project, verified)?.Value);
            if (version?.Length > 64) version = null;
            var info = new FileInfo(verified);
            var id = ScriptSetup.Digest(new { project.Id, library.Rev, path = verified, info.Length, info.LastWriteTimeUtc,
                version, choices, log });
            return new(project, new ScriptSetup.Entry(id, verified, version, managed, choices, log), source);
        }
        catch (Exception ex) when (IsScanError(ex)) { return null; }
    }

    internal static string? RegistryExecutable(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var value = raw.Trim();
        if (value.StartsWith('"'))
        {
            var end = value.IndexOf('"', 1);
            return end > 1 && ValidSuffix(value[(end + 1)..]) ? value[1..end] : null;
        }
        var ext = value.LastIndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (ext < 1) return null;
        return ValidSuffix(value[(ext + 4)..]) ? value[..(ext + 4)] : null;

        static bool ValidSuffix(string rawSuffix)
        {
            var suffix = rawSuffix.Trim();
            return suffix.Length == 0 || (suffix.StartsWith(',') && int.TryParse(suffix[1..], out _));
        }
    }

    private static void VisitRegistry(CancellationToken token, Action<string> folder, Action<string> icon)
    {
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            if (token.IsCancellationRequested) return;
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var key = root.OpenSubKey(UninstallKey, writable: false);
                if (key is null) continue;
                foreach (var name in key.GetSubKeyNames().Take(RegistryLimit))
                {
                    if (token.IsCancellationRequested) return;
                    try
                    {
                        using var app = key.OpenSubKey(name, writable: false);
                        if (app?.GetValue("InstallLocation") is string dir) folder(dir);
                        if (RegistryExecutable(app?.GetValue("DisplayIcon") as string) is { } executable) icon(executable);
                    }
                    catch (Exception ex) when (IsScanError(ex)) { }
                }
            }
            catch (Exception ex) when (IsScanError(ex)) { }
        }
    }

    private static string? SafePath(string value, bool directory)
    {
        try
        {
            var input = value.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(input) || input.StartsWith(@"\\", StringComparison.Ordinal) ||
                input.Contains('%') || input.AsSpan(2).Contains(':')) return null;
            var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(input));
            if (string.Equals(path, Path.GetPathRoot(path), StringComparison.OrdinalIgnoreCase) ||
                !ScriptSetup.LocalPath(path)) return null;
            return directory ? Directory.Exists(path) ? path : null :
                Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(path) ? path : null;
        }
        catch (Exception ex) when (IsScanError(ex)) { return null; }
    }

    private static bool IsScanError(Exception ex) => ex is IOException or UnauthorizedAccessException or SecurityException
        or ArgumentException or NotSupportedException;
}
