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
    private const int SelectedDirectoryBudget = 64;
    private const int ChildLimit = 30;
    private const int ChildInspectionLimit = 100;
    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "venv", "node_modules", "__pycache__", "logs", "log", "cache", "caches",
        "assets", "config", "plugins", "site-packages", "src",
    };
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
    internal sealed record ScanResult(IReadOnlyList<Found> Entries, bool Truncated,
        int SelectedDirectories = 0, int AutomaticDirectories = 0);
    internal sealed record RegistryHint(string? Name, string? Location, string? Icon);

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
        CancellationToken token, string? projectId = null, IReadOnlyList<string>? selectedRoots = null, bool includeSystem = true,
        IReadOnlyList<RegistryHint>? registryHints = null)
    {
        string[] roots;
        lock (RootGate) roots = (selectedRoots ?? LocalRoots).Take(4).ToArray();
        var projects = library.Projects.Where(x => projectId is null || x.Id == projectId).ToArray();
        var names = EntryNames(library, projects);
        var allNames = projectId is null ? names : EntryNames(library, library.Projects);
        var candidates = registered.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(40).Select(x => new Candidate(x, "registered")).ToList();
        bool truncated = false;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(5));
        using var autoBudget = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
        autoBudget.CancelAfter(TimeSpan.FromSeconds(2.5));

        void ReadFolder(string folder, string source, int depth, HashSet<string> visited, int limit, CancellationToken stop)
        {
            if (stop.IsCancellationRequested)
            {
                truncated = true;
                return;
            }
            if (SafePath(folder, directory: true) is not { } normalized || visited.Contains(normalized))
                return;
            if (visited.Count >= limit)
            {
                truncated = true;
                return;
            }
            visited.Add(normalized);
            try
            {
                bool installation = false;
                foreach (string name in (depth > 0 ? allNames : names))
                {
                    if (stop.IsCancellationRequested) { truncated = true; return; }
                    var path = Path.Combine(normalized, name);
                    if (!File.Exists(path)) continue;
                    if (names.Contains(name)) candidates.Add(new Candidate(path, source));
                    if (!installation && depth > 0)
                        installation = Recheck(library, path, source, packageRoot) is not null;
                }
                // An installation root has its own native entry; dependencies and scripts beneath
                // it are not additional installed projects. A collection folder is searched below.
                if (depth == 0 || installation) return;
                int inspected = 0, eligible = 0;
                foreach (var child in Directory.EnumerateDirectories(normalized, "*", Top))
                {
                    if (stop.IsCancellationRequested || ++inspected > ChildInspectionLimit)
                    {
                        truncated = true;
                        return;
                    }
                    var name = Path.GetFileName(child);
                    if (name.StartsWith('.') || SkippedDirectories.Contains(name)) continue;
                    if (++eligible > ChildLimit || visited.Count >= limit)
                    {
                        truncated = true;
                        return;
                    }
                    ReadFolder(child, source, depth - 1, visited, limit, stop);
                }
            }
            catch (Exception ex) when (IsScanError(ex)) { }
        }

        // Partition directory and time budgets: a selected collection cannot starve automatic sources.
        var automatic = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void ReadAutomatic(string path, string source, int depth = 0) =>
            ReadFolder(path, source, depth, automatic, DirectoryLimit - SelectedDirectoryBudget, autoBudget.Token);

        var aliases = RegistryAliases(projects);
        void ReadRegistryHint(RegistryHint hint)
        {
            var icon = RegistryExecutable(hint.Icon);
            var recognizedIcon = icon is not null && names.Contains(Path.GetFileName(icon));
            if (recognizedIcon) candidates.Add(new Candidate(icon!, "registry"));
            if (hint.Location is not { Length: > 0 } location) return;
            // The registry's many unrelated InstallLocation values are hints, not scan roots.
            // Select a relevant record before probing the filesystem or spending directory slots.
            if (recognizedIcon || RegistryNameMatches(hint.Name, aliases) ||
                RegistryNameMatches(Path.GetFileName(Path.TrimEndingDirectorySeparator(location.Trim().Trim('"'))), aliases))
                ReadAutomatic(location, "registry");
        }

        if (includeSystem)
        {
            foreach (var project in projects)
            {
                ReadAutomatic(ScriptSetup.Folder(packageRoot, project), "managed_directory", 1);
                if (autoBudget.IsCancellationRequested) break;
            }
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (Path.IsPathFullyQualified(appData))
            {
                foreach (var name in names)
                {
                    if (autoBudget.IsCancellationRequested) break;
                    var stem = Path.GetFileNameWithoutExtension(name);
                    ReadAutomatic(Path.Combine(appData, stem), "known_location");
                    ReadAutomatic(Path.Combine(appData, "Programs", stem), "known_location");
                }
            }
        }
        if (registryHints is not null)
        {
            foreach (var hint in registryHints.Take(RegistryLimit))
            {
                if (autoBudget.IsCancellationRequested) break;
                ReadRegistryHint(hint);
            }
        }
        else if (includeSystem && OperatingSystem.IsWindows() && !autoBudget.IsCancellationRequested)
            VisitRegistry(autoBudget.Token, ReadRegistryHint);
        if (includeSystem || registryHints is not null) truncated |= autoBudget.IsCancellationRequested;

        int selectedCount = 0;
        foreach (var root in roots)
        {
            var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            ReadFolder(root, "selected_folder", 2, selected, SelectedDirectoryBudget / roots.Length, budget.Token);
            selectedCount += selected.Count;
        }
        token.ThrowIfCancellationRequested();
        var result = Resolve(library, candidates, packageRoot, token, projectId);
        return result with { Truncated = result.Truncated || truncated || budget.IsCancellationRequested,
            SelectedDirectories = selectedCount, AutomaticDirectories = automatic.Count };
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

    private static HashSet<string> RegistryAliases(IEnumerable<LaunchProject> projects)
    {
        var aliases = new HashSet<string>(StringComparer.Ordinal);
        foreach (var project in projects)
        {
            void Add(string? value)
            {
                var key = RegistryNameKey(value);
                if (key.Length >= 3 && key is not ("game" or "main" or "launcher" or "start" or "setup" or "assistant" or "runtime"))
                    aliases.Add(key);
            }
            Add(project.Id);
            Add(project.Name);
            Add(project.MirrorChyanRid);
            foreach (var entry in project.Entries)
            {
                var stem = RegistryNameKey(Path.GetFileNameWithoutExtension(entry));
                Add(stem);
                foreach (var suffix in new[] { "runtimelauncher", "launcher" })
                    if (stem.Length > suffix.Length && stem.EndsWith(suffix, StringComparison.Ordinal))
                        Add(stem[..^suffix.Length]);
            }
        }
        return aliases;
    }

    private static bool RegistryNameMatches(string? value, HashSet<string> aliases)
    {
        var key = RegistryNameKey(value);
        return key.Length != 0 && (aliases.Contains(key) ||
            aliases.Any(alias => alias.Length >= 4 && key.Contains(alias, StringComparison.Ordinal)));
    }

    private static string RegistryNameKey(string? value) =>
        value is { Length: > 0 and <= 512 }
            ? new string(value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray()) : string.Empty;

    private static void VisitRegistry(CancellationToken token, Action<RegistryHint> visit)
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
                        if (app is not null)
                            visit(new RegistryHint(app.GetValue("DisplayName") as string,
                                app.GetValue("InstallLocation") as string, app.GetValue("DisplayIcon") as string));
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
