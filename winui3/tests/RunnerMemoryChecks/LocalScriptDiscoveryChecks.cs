using System.Text.Json;
using Yomori.Models;

namespace Yomori.Services;

public sealed partial class YomoriMcpServer
{
    internal static async Task CheckLocalDiscoveryAsync()
    {
        var server = new YomoriMcpServer();
        var root = Directory.CreateTempSubdirectory("yomori-local-fixture-").FullName;
        try { await server.ExerciseLocalDiscoveryAsync(root); }
        finally
        {
            server._listenerCts.Cancel();
            server._listenerCts.Dispose();
            Directory.Delete(root, recursive: true);
            Directory.Delete(server.PackageRoot, recursive: true);
        }
    }

    private async Task ExerciseLocalDiscoveryAsync(string root)
    {
        string Fixture(string folder, string file, bool executable = true)
        {
            var path = Path.Combine(Directory.CreateDirectory(Path.Combine(root, folder)).FullName, file);
            if (executable) File.Copy(Environment.ProcessPath!, path);
            else File.WriteAllText(path, "not a Windows program");
            return path;
        }

        var ok = Fixture("installed", "ok-ef.exe");
        var zzz = Fixture("checkout", OneDragonInstallation.SourceLauncher);
        var fake = Fixture("fake", "ok-ef.exe", false);
        var wrapper = Fixture("scripts", "onedragon.cmd", false);
        var library = LaunchPresetStore.Library;
        var fixtures = new[] { ok, ok, zzz, fake, wrapper };
        var found = ScriptLocalDiscovery.Resolve(library, fixtures.Select(x =>
            new ScriptLocalDiscovery.Candidate(x, "selected_folder")), PackageRoot, default);
        Check(found.Entries.Count == 2 && found.Entries.Select(x => x.Project.Id).ToHashSet().SetEquals(["okef", "zzz"]),
            "native executable identity, deduplication and invalid candidate refusal");
        Check(found.Entries.All(x => !x.Entry.Managed && x.Entry.Choices.Count > 0), "local unmanaged presets");
        Check(ScriptLocalDiscovery.RegistryExecutable("\"C:\\Apps\\launcher.exe\",0") == @"C:\Apps\launcher.exe", "quoted icon");
        Check(ScriptLocalDiscovery.RegistryExecutable(@"C:\Apps\launcher.exe /run") is null, "no command parsing");

        // This is a real installation, not a collection. A complex dependency tree must
        // not consume any of the selected-directory budget once its launcher is identified.
        var checkout = Path.GetDirectoryName(zzz)!;
        for (int i = 0; i < 35; i++)
            Directory.CreateDirectory(Path.Combine(checkout, "dependency-" + i, "nested"));
        Directory.CreateDirectory(Path.Combine(checkout, ".venv", "Lib"));
        var nativeRoot = ScriptLocalDiscovery.Scan(library, Array.Empty<string>(), PackageRoot, default,
            selectedRoots: [checkout], includeSystem: false);
        Check(!nativeRoot.Truncated && nativeRoot.SelectedDirectories == 1 &&
            nativeRoot.Entries.Any(x => x.Project.Id == "zzz"), "confirmed install does not descend");

        // The 31st eligible directory is a lookahead. The whole collection cannot be
        // reported complete, even with global budget remaining.
        var collection = Directory.CreateDirectory(Path.Combine(root, "collection")).FullName;
        for (int i = 0; i < 31; i++) Directory.CreateDirectory(Path.Combine(collection, "folder-" + i));
        var partial = ScriptLocalDiscovery.Scan(library, [ok], PackageRoot, default,
            selectedRoots: [collection], includeSystem: false);
        Check(partial.Truncated && partial.SelectedDirectories == 31 &&
            partial.Entries.Any(x => x.Project.Id == "okef" && x.Source == "registered"),
            "lookahead reports incomplete collection without blocking a registered entry");

        // Unrelated installed applications must be filtered before probing valid directories.
        var registry = Enumerable.Range(0, 112).Select(i => new ScriptLocalDiscovery.RegistryHint(
            $"Unrelated Office Component {i}", Directory.CreateDirectory(Path.Combine(root, "component-" + i)).FullName,
            $"unrelated-component-{i}.exe,0")).ToList();
        registry.Add(new("OK-EF 2.0", Path.GetDirectoryName(ok), null)); // DisplayName.
        registry.Add(new("Local Utility", checkout, $"{zzz},0"));   // DisplayIcon.
        var registryScan = ScriptLocalDiscovery.Scan(library, Array.Empty<string>(), PackageRoot, default,
            selectedRoots: [], includeSystem: false, registryHints: registry);
        Check(!registryScan.Truncated && registryScan.AutomaticDirectories == 2 &&
            registryScan.Entries.Where(x => x.Source == "registry").Select(x => x.Project.Id)
                .ToHashSet().SetEquals(["okef", "zzz"]), "registry relevance before directory budget");

        _vm.RdpSettings.Enabled = true;
        _vm.RdpSettings.Channels = [new RdpChannel { Id = "existing", User = "fixture", Enabled = true },
            new RdpChannel { Id = "new", User = "fixture2", Enabled = true }];
        _vm.Tasks.Add(new TaskConfig { ChannelId = "existing", ScriptPath = zzz });
        var listed = await ScriptsAsync("yomori_scripts", JsonSerializer.SerializeToElement(new { action = "discover", projectId = "zzz" }));
        var text = JsonSerializer.SerializeToElement(listed).GetProperty("content")[0].GetProperty("text").GetString()!;
        Check(!text.Contains("yomori-local-fixture") && !text.Contains(root), "no path in discovery");
        var match = JsonSerializer.Deserialize<JsonElement>(text).GetProperty("entries").EnumerateArray()
            .First(x => x.GetProperty("source").GetString() == "registered");
        var entry = match.GetProperty("entry");
        var id = entry.GetProperty("entryId").GetString()!;
        var preset = entry.GetProperty("presets")[0].GetProperty("presetId").GetString();

        async Task<JsonElement> Bind(string? confirmation = null)
        {
            var args = new Dictionary<string, string>
            {
                ["action"] = "create", ["projectId"] = "zzz", ["channelId"] = "new",
                ["entryId"] = id, ["presetId"] = preset!,
            };
            if (confirmation is not null) args["confirmation"] = confirmation;
            var result = await ScriptsAsync("yomori_script_task", JsonSerializer.SerializeToElement(args));
            return JsonSerializer.SerializeToElement(result).GetProperty("structuredContent");
        }
        var preview = await Bind();
        Check(preview.GetProperty("status").GetString() == "confirmation_required" && _vm.Tasks.Count == 1,
            "read and preview do not mutate tasks");
        var confirmation = preview.GetProperty("confirmation").GetString();
        _vm.SaveOk = false;
        Check((await Bind(confirmation)).GetProperty("status").GetString() == "save_failed" && _vm.Tasks.Count == 1,
            "save failure rolls back");
        _vm.SaveOk = true;
        var fresh = (await Bind()).GetProperty("confirmation").GetString();
        Check((await Bind(fresh)).GetProperty("status").GetString() == "saved", "local reference binds");
        var added = _vm.Tasks.Single(x => x.ChannelId == "new" && x.IsScriptTask);
        Check(!added.Enabled && added.ScriptPath == zzz, "bind native executable, never enable automatically");
        var persisted = JsonSerializer.Deserialize<TaskConfig>(JsonSerializer.Serialize(added))!;
        Check(persisted.ScriptProjectId == "zzz" && persisted.ScriptPath == zzz && !persisted.Enabled,
            "binding and project identity persist");
        var installed = await ScriptsAsync("yomori_scripts", JsonSerializer.SerializeToElement(
            new { action = "installed", projectId = "zzz", channelId = "new" }));
        var rows = JsonSerializer.SerializeToElement(installed).GetProperty("structuredContent");
        Check(rows.GetProperty("entries").EnumerateArray().Any(x =>
            x.GetProperty("projectId").GetString() == "zzz" &&
            x.GetProperty("entry").GetProperty("file").GetString() == OneDragonInstallation.SourceLauncher &&
            !x.GetProperty("entry").GetProperty("managed").GetBoolean()), "installed lists bound source launcher as unmanaged");
        Check(ScriptSetup.Entries(library, library.Projects.Single(x => x.Id == "zzz"), PackageRoot,
            [persisted.ScriptPath]).Any(x => x.Path == persisted.ScriptPath && !x.Managed),
            "reloaded binding retains installed listing");

        File.SetLastWriteTimeUtc(zzz, File.GetLastWriteTimeUtc(zzz).AddMinutes(-10));
        Check((await Bind()).GetProperty("status").GetString() == "stale", "changed launcher invalidates reference");
        _localEntries[id] = _localEntries[id] with { Expiry = Environment.TickCount64 - 1 };
        Check((await Bind()).GetProperty("status").GetString() == "stale", "expired references refused");
    }
}
