using System.Text.Json;
using System.Xml.Linq;
using Xunit;

namespace Mmd.Modern.Tests;

public sealed class YukioriRuntimeBoundaryTests
{
    [Theory]
    [InlineData("Core")]
    [InlineData("Animation")]
    [InlineData("Application")]
    [InlineData("Physics.Runtime")]
    public void CpuEvaluationDoesNotRequirePresentationOrRenderers(string project)
        => AssertIsolated(project, "Mmd.Modern.App", "Mmd.Modern.Rendering", "Mmd.Modern.ViewOutput",
            "Avalonia", "SukiUI", "Microsoft.WindowsDesktop.App", "Vortice");

    [Theory]
    [InlineData("Rendering.D3D12")]
    [InlineData("ViewOutput.D3D12")]
    public void ModernCannotReachClassic(string project)
        => AssertIsolated(project, "Mmd.Modern.Rendering.D3D9", "Mmd.Modern.ViewOutput.D3D9", "Vortice.Direct3D9");

    [Theory]
    [InlineData("Rendering.D3D9.Compatibility")]
    [InlineData("ViewOutput.D3D9.Compatibility")]
    public void ClassicCannotReachModern(string project)
        => AssertIsolated(project, "Mmd.Modern.Rendering.D3D12", "Mmd.Modern.ViewOutput.D3D12", "Vortice.Direct3D12");

    private static void AssertIsolated(string project, params string[] forbiddenFamilies)
    {
        string root = StageCAcceptanceAndDecouplingTests.FindRepoRoot();
        var paths = XDocument.Load(Path.Combine(root, "Mmd.Modern.slnx")).Descendants("Project")
            .Select(item => item.Attribute("Path")!.Value);
        string entry = Assert.Single(paths, path => Path.GetFileNameWithoutExtension(path) == $"Mmd.Modern.{project}");
        string entryPath = Path.GetFullPath(entry, root);

        // Walk declared references even if the compiler elides an unused assembly.
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Visit(entryPath, project);

        // NuGet also records dependencies introduced by packages and imported build logic.
        string lockPath = Path.Combine(Path.GetDirectoryName(entryPath)!, "packages.lock.json");
        using var graph = JsonDocument.Parse(File.ReadAllBytes(lockPath));
        foreach (var framework in graph.RootElement.GetProperty("dependencies").EnumerateObject())
        foreach (var dependency in framework.Value.EnumerateObject())
            Check(dependency.Name, $"{project} ({framework.Name} lock)");

        void Visit(string path, string chain)
        {
            if (!visited.Add(path)) return;
            var xml = XDocument.Load(path);
            foreach (var item in xml.Descendants())
            {
                if (item.Attribute("Include") is not { } include) continue;
                if (item.Name == "ProjectReference")
                {
                    string? output = (string?)item.Attribute("ReferenceOutputAssembly")
                        ?? (string?)item.Element("ReferenceOutputAssembly");
                    if (string.Equals(output, "false", StringComparison.OrdinalIgnoreCase)) continue;

                    string target = Path.GetFullPath(include.Value, Path.GetDirectoryName(path)!);
                    string name = Path.GetFileNameWithoutExtension(target);
                    Check(name, chain);
                    Visit(target, $"{chain} -> {name}");
                }
                else if (item.Name.LocalName is "PackageReference" or "FrameworkReference" or "Reference")
                {
                    Check(include.Value.Split(',')[0].Trim(), chain);
                }
            }
        }

        void Check(string name, string chain)
        {
            foreach (string family in forbiddenFamilies)
                if (name.Equals(family, StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith(family + ".", StringComparison.OrdinalIgnoreCase))
                    Assert.Fail($"Forbidden runtime dependency: {chain} -> {name}");
        }
    }
}
