using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;

if (args.Length != 1) return 2;
var root = Path.GetFullPath(args[0]);
var component = Path.Combine(root, "Yomori.dll");
var resolver = new AssemblyDependencyResolver(component);
AssemblyLoadContext.Default.Resolving += (scope, name) => {
    var path = resolver.ResolveAssemblyToPath(name);
    return path is null || !Path.GetFullPath(path).StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
        ? null : scope.LoadFromAssemblyPath(path);
};
var interop = AssemblyLoadContext.Default.LoadFromAssemblyPath(component)
    .GetType("Yomori.Services.RdpNativeInterop", throwOnError: true)!;
const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
object?[] probe = [0u, 0u, "local-isolated-native-probe"];
var decoded = (bool)interop.GetMethod("TryProbeDecodeApi", flags)!.Invoke(null, probe)!;
var dirty = (bool)interop.GetMethod("SupportsDirtyApi", flags)!.Invoke(null, [probe[2]])!;
var stride = (bool)interop.GetMethod("SupportsMappedFrameCopy", flags)!.Invoke(null, [probe[2]])!;
using var self = Process.GetCurrentProcess();
foreach (string target in new[] { "ycn_rdp.dll", "freerdp3.dll", "winpr3.dll", "avcodec-63.dll" }) {
    var module = self.Modules.Cast<ProcessModule>().Single(x => x.ModuleName.Equals(target, StringComparison.OrdinalIgnoreCase));
    if (!module.FileName.Equals(Path.Combine(root, target), StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException($"{target} loaded from unexpected directory: {module.FileName}");
    using var file = File.OpenRead(module.FileName);
    Console.WriteLine($"{target}: {Convert.ToHexString(SHA256.HashData(file))}");
}
Console.WriteLine($"Original Yomori P/Invoke: eligible={decoded}, API={probe[0]}, caps=0x{probe[1]:X}, dirty={dirty}, mappedCopy={stride}");
return decoded && (uint)probe[0]! == 1u && (uint)probe[1]! == 31u && dirty && stride ? 0 : 1;
