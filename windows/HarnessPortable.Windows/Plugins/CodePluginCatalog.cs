using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HarnessPortable.Windows.Plugins;

internal sealed record CodePlugin(string Id, string Name, string Platform, string Service, uint Abi, string Entry, bool Enabled)
{
    [JsonIgnore] public string Details => $"{Platform} · {Id}";
    [JsonIgnore] public string Status => Enabled ? "已启用" : "未启用";
}

internal static class CodePluginCatalog
{
    private static readonly Lazy<CodePlugin[]> Catalog = new(() =>
    {
        var manifest = AppContext.GetData("HarnessPortable.PluginManifest") as byte[]
            ?? File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ui-plugins.json"));
        var platform = "windows"u8.ToArray();
        int Read(byte[]? output) => hp_plugin_catalog_v1(manifest, (nuint)manifest.Length,
            platform, (nuint)platform.Length, output, (nuint)(output?.Length ?? 0));
        var size = Read(null);
        if (size <= 0) throw new InvalidDataException($"Invalid code plugin catalog ({size}).");
        var result = new byte[size];
        if (Read(result) != size) throw new InvalidDataException("Could not read the code plugin catalog.");
        return JsonSerializer.Deserialize<CodePlugin[]>(result, JsonSerializerOptions.Web)!;
    });

    public static IReadOnlyList<CodePlugin> All => Catalog.Value;

    [DllImport("harness_kernel", CallingConvention = CallingConvention.Cdecl)]
    private static extern int hp_plugin_catalog_v1(byte[] profile, nuint profileLength, byte[] platform,
        nuint platformLength, [Out] byte[]? output, nuint capacity);
}
