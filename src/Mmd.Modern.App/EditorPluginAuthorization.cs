using System.Security.Cryptography;
using System.Text;
using Mmd.Modern.Plugins;
using Mmd.Modern.Plugins.Contracts;

namespace Mmd.Modern.App;

/// <summary>Only the editor build grants defaults. A folder name or a declared ID is not proof of origin.</summary>
internal static class EditorPluginAuthorization
{
    internal static readonly Func<PluginInfo, bool> IsBundled = PluginPackage.CreateBundlePolicy(
        typeof(EditorPluginAuthorization).Assembly, Path.Combine(AppContext.BaseDirectory, "plugins"));

    // Store neither machine-specific paths nor user names in the grant file.
    internal static string Grant(PluginInfo plugin)
    {
        string location = OperatingSystem.IsWindows() ? plugin.Directory.ToUpperInvariant() : plugin.Directory;
        string identity = $"{PluginHostInfo.CurrentApiVersion}\0{location}\0{plugin.Id}\0{plugin.Package!.Digest}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
    }
}
