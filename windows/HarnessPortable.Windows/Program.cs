using Velopack;
using System.Reflection;
using System.Runtime.Loader;
using System.Runtime.InteropServices;
using System.Text;

namespace HarnessPortable.Windows;

/// <summary>
/// Custom entry point so Velopack can handle install/update/uninstall hooks
/// before WPF starts. Must be the first code that runs.
/// </summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        VelopackApp.Build().Run();

        var profile = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ui-plugins.json"));
        AppContext.SetData("HarnessPortable.PluginManifest", profile);
        var platform = "windows"u8.ToArray();
        var slot = "ui"u8.ToArray();
        int Resolve(byte[]? output) => hp_resolve_v1(profile, (nuint)profile.Length, platform, (nuint)platform.Length,
            slot, (nuint)slot.Length, 1, output, (nuint)(output?.Length ?? 0));
        int length = Resolve(null);
        if (length <= 0) throw new InvalidDataException($"Invalid Windows UI plugin profile ({length}).");
        var name = new byte[length];
        if (Resolve(name) != length) throw new InvalidDataException("Unable to resolve Windows UI plugin.");
        var entry = Encoding.UTF8.GetString(name);
        if (entry.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            var library = NativeLibrary.Load(PackagedFile(entry));
            var start = NativeLibrary.GetExport(library, "hp_ui_run_v1");
            return Marshal.GetDelegateForFunctionPointer<RunNativeUi>(start)();
        }

        var type = Type.GetType(entry, assembly => AssemblyLoadContext.Default.LoadFromAssemblyPath(
            PackagedFile(assembly.Name + ".dll")), null, throwOnError: true)!;
        var run = type.GetMethod("Run", BindingFlags.Public | BindingFlags.Static, Type.EmptyTypes)
            ?? throw new MissingMethodException(type.FullName, "Run");
        return run.CreateDelegate<Func<int>>()();
    }

    private static string PackagedFile(string name)
    {
        if (string.IsNullOrEmpty(name) || Path.GetFileName(name) != name || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidDataException("UI provider must be a packaged library filename.");
        return Path.Combine(AppContext.BaseDirectory, name);
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int RunNativeUi();

    [DllImport("harness_kernel", CallingConvention = CallingConvention.Cdecl)]
    private static extern int hp_resolve_v1(byte[] profile, nuint profileLength, byte[] platform, nuint platformLength,
        byte[] service, nuint serviceLength, uint abi, [Out] byte[]? output, nuint capacity);
}
