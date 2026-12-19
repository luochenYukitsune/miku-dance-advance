# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

"""Integration checks for ordinary SDK projects and simulated closed-source game distributions.
Run against a fresh, trusted local or release-mode feed."""
import argparse
import os
from pathlib import Path
import shutil
from xml.etree import ElementTree as ET

from offline import Dotnet, digest, read, require
from test_deployment_isolation import audit_distribution_tree
import verify

REPO = Path(__file__).resolve().parents[2]
NOTICES = Path("Licenses/Yukiori")
SABA = Path("third_party/saba/LICENCE.txt")
BABYLON = Path("src/Yukiori.Animation/LICENSE.BabylonMmd.txt")
CREDITS = Path("src/Yukiori.Physics.Bullet/LICENSE.BulletCredits.txt")
GIMPACT = Path("src/Yukiori.Physics.Bullet/GIMPACT-LICENSE-ZLIB.TXT")
SMAA = Path("third_party/smaa/LICENSE.txt")
FSR1 = Path("third_party/fsr1/LICENSE.txt")
FSR_API = Path("third_party/fsr-api/LICENSE.md")
FSR_API_3P = Path("third_party/fsr-api/3rdpartynotice.md")
XESS_API = Path("third_party/xess-api/LICENSE.txt")
XESS_API_3P = Path("third_party/xess-api/third-party-programs.txt")
SHARPGEN = Path("third_party/nuget-notices/UP-10/LICENSE.txt")
VORTICE_WINDOWS = Path("third_party/nuget-notices/UP-13/LICENSE")
VORTICE_MATH = Path("third_party/nuget-notices/UP-14/LICENSE")
PMM = Path("third_party/nanoem-pmm/LICENSE.MIT")
APP = "Yukiori.Application"
BEPU = "Yukiori.Physics.Bepu"
BULLET = "Yukiori.Physics.Bullet"
RENDER = "Yukiori.Rendering.D3D12"
PLUGINS = "Yukiori.Plugins"
CONTRACT = "Yukiori.Plugins.Contracts"
COMPONENTS = ["Core", "Animation", "Formats", "Physics", "Application"]
HOST = b"Host license\r\n"
GAME_LICENSE = b"Proprietary Closed-Source Game EULA - All Rights Reserved.\r\n"
GAME_ASSET = b"STARLIGHT-CLOSED-GAME-PAK-V1"


def expected_files(parts):
    # Independent of package metadata and the kit's deployment code.
    links = [Path("LICENSE"), Path("LICENSING.md"), PMM, PMM.with_name("LICENSE.md"), PMM.with_name("LICENSE.MPL")]
    if set(parts) & {"Formats", "Animation", "Physics", "Application"}:
        links.append(SABA)
    if "Animation" in parts:
        links.append(BABYLON)
    if "Physics.Bullet" in parts:
        links.extend([CREDITS, GIMPACT])
    if "Rendering.D3D12" in parts:
        links.extend([SMAA, FSR1, FSR_API, FSR_API_3P, XESS_API, XESS_API_3P,
                      SHARPGEN, VORTICE_WINDOWS, VORTICE_MATH])
    declaration = Path("THIRD_PARTY_NOTICES.md")
    files = {path: (REPO / path).read_bytes() for path in [declaration, *links]}
    for path in links:
        require(files[declaration].count(f"]({path.as_posix()})".encode()) == 1, f"broken link {path}")
    for part in parts:
        project_dir = REPO / "src" / ("Yukiori." + part)
        for path in sorted((*project_dir.glob("LICENSE.*.txt"), *project_dir.glob("GIMPACT-LICENSE-*.TXT"))):
            data = path.read_bytes()
            require(files.setdefault(Path(path.name), data) == data, "conflicting source " + path.name)
    if "Rendering.D3D12" in parts:
        for path in (REPO / "tools/dxc/licenses").glob("LICENSE-*.txt"):
            data = path.read_bytes()
            require(files.setdefault(Path(path.name), data) == data, "conflicting source " + path.name)
    return files


def package_version(name, versions):
    if versions is not None:
        require(name in versions, f"missing package version for {name}")
        return versions[name]
    return "3.0.0" if name == CONTRACT else "1.0.0"


def create_project(root, references, content="", versions=None, *, project_name="Host",
                   output_type="Exe", license_bytes=HOST, program_cs=None, extra_props=""):
    root.mkdir(parents=True)
    items = "".join(
        f'<PackageReference Include="{name}" Version="[{package_version(name, versions)}]" />'
        for name in references
    )
    license_item = ""
    if license_bytes is not None:
        license_item = '<None Update="LICENSE" CopyToOutputDirectory="Always" CopyToPublishDirectory="Always" />'
        (root / "LICENSE").write_bytes(license_bytes)
    (root / f"{project_name}.csproj").write_text(f"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <OutputType>{output_type}</OutputType>
    <RuntimeIdentifier>win-x64</RuntimeIdentifier>
    {extra_props}
  </PropertyGroup>
  <ItemGroup>
    {items}
    {license_item}
    {content}
  </ItemGroup>
</Project>
""", encoding="utf-8")
    if program_cs is not None:
        (root / "Program.cs").write_text(program_cs, encoding="utf-8")
    elif output_type == "Exe":
        (root / "Program.cs").write_text("System.Console.WriteLine(1);", encoding="utf-8")


def invoke(tool, root, action, diagnostic=None, extra_args=()):
    output = tool.run(root, action, "-c", "Release", "--no-restore", "--disable-build-servers",
                      "-p:UseSharedCompilation=false", *extra_args, expected=1 if diagnostic else 0)
    if diagnostic:
        require(diagnostic in output, output)


def verify_output(directory, expected):
    require((directory / "LICENSE").read_bytes() == HOST, "host LICENSE overwritten")
    root = directory / NOTICES
    actual = {p.relative_to(root): p.read_bytes() for p in root.rglob("*") if p.is_file()}
    require(actual == expected, f"notice mismatch in {directory}: {list(actual)}")


def exercise(tool, root, refs, parts, versions=None):
    create_project(root, refs, versions=versions)
    tool.restore(root, "Host.csproj")
    expected = expected_files(parts)
    build = root / "bin/Release/net10.0/win-x64"
    for action in ("build", "publish", "publish"):
        directory = build if action == "build" else build / "publish"
        invoke(tool, root, action)
        verify_output(directory, expected)
        print("PASS", root.name, action, len(expected), flush=True)

    if root.name != "Cpu":
        return
    anim_ver = package_version("Yukiori.Animation", versions)
    formats_ver = package_version("Yukiori.Formats", versions)
    for path in (PMM, SABA):
        for action, directory in (("build", build), ("publish", build / "publish")):
            existing = directory / NOTICES / path
            original = existing.read_bytes()
            existing.write_bytes(HOST)
            invoke(tool, root, action, "Existing file conflicts with Yukiori notice")
            require(existing.read_bytes() == HOST, "overwritten destination")
            existing.write_bytes(original)
            print("PASS", action, "existing conflict", path, flush=True)
        package_conflict(tool, root, build, expected, path, formats_ver)

    # A valid flat copy must not conceal loss of the link target in the package.
    package = tool.packages / "yukiori.animation" / anim_ver.lower()
    require((package / "notices" / BABYLON.name).read_bytes() == expected[BABYLON], "flat copy")
    (package / BABYLON).rename(package / "absent")
    invoke(tool, root, "publish", "Missing Yukiori notice")
    verify_output(build / "publish", expected)
    print("PASS missing linked copy with flat notice", flush=True)


def package_conflict(tool, root, build, expected, path, formats_ver="1.0.0"):
    # Make one copy internally consistent but different from the other selected packages.
    package = tool.packages / "yukiori.formats" / formats_ver.lower()
    source = package / path
    manifest = package / "buildTransitive/Yukiori.Formats.targets"
    saved = source.read_bytes()
    xml = manifest.read_bytes()
    doc = ET.fromstring(xml)
    if path == PMM:
        require(xml.count(digest(source).encode()) == 1, "PMM entry in package manifest")
    entry, = (item for item in doc.iter("_YukioriNotice")
              if item.get("TargetPath") == "Licenses/Yukiori/" + path.as_posix())
    require(entry.get("Sha256") == digest(source), "notice entry in package manifest")
    source.write_bytes(HOST)
    entry.set("Sha256", digest(source))
    manifest.write_bytes(ET.tostring(doc, encoding="utf-8"))
    invoke(tool, root, "build", "Conflicting Yukiori notices for")
    verify_output(build, expected)
    manifest.write_bytes(xml)
    source.write_bytes(saved)
    print("PASS mixed package conflict", flush=True)

    # Another package carries a good copy. That must not mask a missing or corrupt input.
    source.rename(source.with_suffix(".absent"))
    invoke(tool, root, "build", "Missing Yukiori notice")
    print("PASS missing transitive copy", flush=True)
    source.write_bytes(HOST)
    invoke(tool, root, "publish", "Conflicting Yukiori notice bytes")
    verify_output(build / "publish", expected)
    source.write_bytes(saved)
    print("PASS corrupt transitive copy", path, flush=True)


def host_conflict(tool, root, action, path, versions=None):
    item = f'<None Update="other.txt" TargetPath="Licenses/Yukiori/{path.as_posix()}" CopyTo{action}Directory="Always" />'
    create_project(root, [APP], item, versions=versions)
    (root / "other.txt").write_bytes(HOST)
    tool.restore(root, "Host.csproj")
    command = "build" if action == "Output" else "publish"
    invoke(tool, root, command, "Host content conflicts with Yukiori notice")
    output = root / "bin/Release/net10.0/win-x64"
    if command == "publish":
        output /= "publish"
    require(not (output / NOTICES / path).exists(), "published conflicting content")
    preexisting = output / NOTICES / path
    preexisting.parent.mkdir(parents=True, exist_ok=True)
    preexisting.write_bytes(b"untouched")
    invoke(tool, root, command, "Host content conflicts with Yukiori notice")
    require(preexisting.read_bytes() == b"untouched", "changed original destination")
    require((root / "other.txt").read_bytes() == HOST, "changed host source")
    print("PASS", command, "scheduled content conflict", flush=True)


CLOSED_SOURCE_GAME_PROGRAM = """using System;
using System.IO;
using System.Linq;
using System.Runtime.Loader;
using System.Threading;
using System.Threading.Tasks;
using Yukiori.Animation;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;

internal static class Program
{
    private static async Task<int> Main()
    {
        var baseDir = AppContext.BaseDirectory;
        var licenseText = File.ReadAllText(Path.Combine(baseDir, "LICENSE"));
        if (!licenseText.Contains("Proprietary Closed-Source Game EULA", StringComparison.Ordinal))
            throw new InvalidOperationException("Host proprietary LICENSE missing or overwritten.");
        var assetBytes = File.ReadAllBytes(Path.Combine(baseDir, "Data", "scene.pak"));
        if (assetBytes.Length == 0)
            throw new InvalidOperationException("Proprietary game asset missing.");
        Console.WriteLine("GAME_ASSET_OK");
        Console.WriteLine($"YUKIORI_FPS={FramePlaybackClock.FramesPerSecond}");

        const string pluginId = "mda.hello";
        const string capability = PluginCapabilities.EditorCommands;
        var pluginsRoot = Path.Combine(baseDir, "plugins");
        await using var manager = new PluginManager(
            new(new Version(0, 1, 22), 3, "zh-CN"),
            [new(capability, typeof(IPluginCommand))]);

        var scan = await manager.RefreshAsync([pluginsRoot], CancellationToken.None);
        if (!scan.Succeeded || manager.Plugins.Count != 1 || manager.Plugins[0].State != PluginState.Disabled)
            throw new InvalidOperationException("Plugin discovery must keep newly deployed plugin disabled.");
        if (manager.Extensions.GetExtensions<IPluginCommand>(capability).Any())
            throw new InvalidOperationException("Disabled plugin must not expose commands.");
        Console.WriteLine("PLUGIN_DISCOVERED_DISABLED");

        var enabled = await manager.EnableAsync(pluginId, CancellationToken.None);
        if (!enabled.Succeeded)
            throw new InvalidOperationException($"Plugin enable failed: {enabled.Diagnostic}");
        var command = manager.Extensions.GetExtensions<IPluginCommand>(capability).Single();
        var alc = AssemblyLoadContext.GetLoadContext(command.Value.GetType().Assembly);
        if (alc is not { IsCollectible: true })
            throw new InvalidOperationException("Plugin must execute inside a collectible AssemblyLoadContext.");
        bool unloading = false;
        alc.Unloading += _ => unloading = true;
        var exec = await command.Value.ExecuteAsync(
            new PluginCommandContext("zh-CN", WorkspaceSelectionSummary.Empty, null),
            CancellationToken.None);
        if (command.RegistrationId != "hello" || !exec.Message.Contains("3", StringComparison.Ordinal))
            throw new InvalidOperationException($"Unexpected plugin execution output: {exec.Message}");
        Console.WriteLine("PLUGIN_ENABLED_API3_COLLECTIBLE");

        var disabled = await manager.DisableAsync(pluginId, CancellationToken.None);
        if (!disabled.Succeeded || !unloading || manager.Extensions.GetExtensions<IPluginCommand>(capability).Any())
            throw new InvalidOperationException("Plugin disable failed to unload or withdraw command.");
        var repeatDisable = await manager.DisableAsync(pluginId, CancellationToken.None);
        if (!repeatDisable.Succeeded || manager.Plugins[0].State != PluginState.Disabled)
            throw new InvalidOperationException("Repeated plugin disable must remain idempotent.");
        Console.WriteLine("PLUGIN_DISABLED_UNLOADED_IDEMPOTENT");
        return 0;
    }
}
"""


def build_hello_plugin(tool, root, versions=None):
    create_project(
        root,
        [CONTRACT],
        versions=versions,
        project_name="Mda.HelloPlugin",
        output_type="Library",
        license_bytes=None,
        extra_props="<Nullable>enable</Nullable><ImplicitUsings>enable</ImplicitUsings><DebugType>none</DebugType>",
    )
    example_dir = REPO / "examples/Mda.HelloPlugin"
    shutil.copyfile(example_dir / "HelloPlugin.cs", root / "HelloPlugin.cs")
    tool.restore(root, "Mda.HelloPlugin.csproj")
    invoke(tool, root, "build", extra_args=("-p:DebugType=none",))
    return root / "bin/Release/net10.0/win-x64", example_dir / "mda-plugin.json"


def snapshot_tree(root):
    return {p.relative_to(root).as_posix(): digest(p) for p in root.rglob("*") if p.is_file()}


def exercise_closed_source_game(feed, cache, work, refs, parts, versions=None, kit_root=None):
    plugin_tool = Dotnet(cache / "ClosedSourceGame-PluginBuild", feed)
    plugin_out, plugin_manifest = build_hello_plugin(plugin_tool, work / "ClosedSourceGame-PluginBuild", versions)

    game_root = work / "ClosedSourceGame"
    game_tool = Dotnet(cache / "ClosedSourceGame", feed)
    asset_item = '<None Update="Data\\scene.pak" CopyToOutputDirectory="Always" CopyToPublishDirectory="Always" />'
    create_project(
        game_root,
        refs,
        content=asset_item,
        versions=versions,
        project_name="StarlightClosedGame",
        output_type="Exe",
        license_bytes=GAME_LICENSE,
        program_cs=CLOSED_SOURCE_GAME_PROGRAM,
        extra_props="<SelfContained>false</SelfContained><UseAppHost>false</UseAppHost><Nullable>enable</Nullable><DebugType>none</DebugType>",
    )
    data_dir = game_root / "Data"
    data_dir.mkdir()
    (data_dir / "scene.pak").write_bytes(GAME_ASSET)

    game_tool.restore(game_root, "StarlightClosedGame.csproj")
    expected = expected_files(parts)
    invoke(game_tool, game_root, "build", extra_args=("-p:DebugType=none",))
    publish_dir = game_root / "bin/Release/net10.0/win-x64/publish"
    invoke(game_tool, game_root, "publish", extra_args=("-p:DebugType=none",))
    first_publish_snapshot = snapshot_tree(publish_dir)
    require(bool(first_publish_snapshot), "first dotnet publish produced no files")
    invoke(game_tool, game_root, "publish", extra_args=("-p:DebugType=none",))
    second_publish_snapshot = snapshot_tree(publish_dir)
    require(
        first_publish_snapshot == second_publish_snapshot,
        "repeated dotnet publish changed published file list or SHA-256 digests",
    )

    dist_dir = work / "ClosedSourceGame-Dist"
    shutil.copytree(publish_dir, dist_dir)
    plugin_dest = dist_dir / "plugins/mda.hello"
    plugin_dest.mkdir(parents=True)
    for suffix in (".dll", ".deps.json"):
        shutil.copyfile(plugin_out / ("Mda.HelloPlugin" + suffix), plugin_dest / ("Mda.HelloPlugin" + suffix))
    shutil.copyfile(plugin_manifest, plugin_dest / "mda-plugin.json")

    audit = audit_distribution_tree(
        dist_dir,
        expected_notices=expected,
        host_license_bytes=GAME_LICENSE,
        required_plugins=("mda.hello",),
        expected_assets={"Data/scene.pak": GAME_ASSET},
        allow_pdb=False,
        release_provenance_kit=kit_root,
    )

    empty_feed = work / "ClosedSourceGame-EmptyFeed"
    empty_feed.mkdir()
    run_tool = Dotnet(cache / "ClosedSourceGame-Run", empty_feed)
    stdout = run_tool.run(dist_dir, "StarlightClosedGame.dll")
    stdout_lines = stdout.splitlines()
    for marker in (
        "GAME_ASSET_OK",
        "YUKIORI_FPS=30",
        "PLUGIN_DISCOVERED_DISABLED",
        "PLUGIN_ENABLED_API3_COLLECTIBLE",
        "PLUGIN_DISABLED_UNLOADED_IDEMPOTENT",
    ):
        require(marker in stdout_lines, f"missing runtime marker {marker} in:\n{stdout}")
    require(not any(run_tool.packages.iterdir()), "closed-source game runtime touched NuGet package cache")
    print(
        "PASS ClosedSourceGame",
        f"notices={audit['noticesAudited']}",
        f"plugins={','.join(audit['pluginsAudited'])}",
        f"version={audit['provenanceVersion'] or 'local'}",
        flush=True,
    )


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("feed", type=Path)
    parser.add_argument("work", type=Path)
    parser.add_argument("--bepu", action="store_true")
    parser.add_argument("--bullet", action="store_true")
    parser.add_argument("--modern", action="store_true")
    parser.add_argument("--plugin", action="store_true")
    parser.add_argument("--closed-source-game", action="store_true")
    args = parser.parse_args()
    feed = args.feed.resolve()
    work = args.work.resolve()
    cache = Path(os.environ["ModernCacheRoot"]).resolve() / "delivery"
    require(not work.is_relative_to(REPO) and not cache.is_relative_to(REPO), "use external paths")
    work.mkdir(parents=True)
    cache.mkdir(parents=True)

    provenance_path = feed.parent / verify.PROVENANCE
    kit_root = None
    versions = None
    if provenance_path.exists() or provenance_path.is_symlink():
        kit_root = feed.parent
        feed_packages = {}
        for entry in feed.iterdir():
            require(entry.is_file(), f"unexpected non-file entry in feed: {entry.name}")
            feed_packages[entry.name] = digest(entry)
        packages_manifest = kit_root / "packages.json"
        if packages_manifest.exists() or packages_manifest.is_symlink():
            require(packages_manifest.is_file(), "invalid packages.json: not a file")
            require(feed_packages == read(packages_manifest), "feed drift against packages.json")
        versions = verify.load_package_versions(kit_root, feed_packages=feed_packages)

    cases = [("Cpu", [APP], COMPONENTS), ("Direct", ["Yukiori.Formats"], ["Core", "Formats"]),
             ("Multi", [APP, "Yukiori.Physics", "Yukiori.Animation"], COMPONENTS)]
    if args.bepu:
        cases.append(("Bepu", [APP, BEPU], [*COMPONENTS, "Physics.Bepu"]))
    if args.bullet:
        cases.append(("Bullet", [APP, BULLET], [*COMPONENTS, "Physics.Bullet"]))
    if args.modern:
        cases.append(("Modern", [APP, RENDER], [*COMPONENTS, "Rendering.D3D12"]))
    if args.plugin:
        cases.append(("Plugin", [PLUGINS], ["Plugins", "Plugins.Contracts"]))
    for name, refs, parts in cases:
        exercise(Dotnet(cache / name, feed), work / name, refs, parts, versions=versions)
    for action in ("Output", "Publish"):
        for path in (Path("LICENSE"), BABYLON):
            name = action if path.name == "LICENSE" else action + "-nested"
            host_conflict(Dotnet(cache / name, feed), work / name, action, path, versions=versions)
    if args.closed_source_game:
        game_refs = [APP, PLUGINS]
        game_parts = [*COMPONENTS, "Plugins", "Plugins.Contracts"]
        if args.bepu:
            game_refs.append(BEPU)
            game_parts.append("Physics.Bepu")
        if args.bullet:
            game_refs.append(BULLET)
            game_parts.append("Physics.Bullet")
        if args.modern:
            game_refs.append(RENDER)
            game_parts.append("Rendering.D3D12")
        exercise_closed_source_game(feed, cache, work, game_refs, game_parts, versions=versions, kit_root=kit_root)


if __name__ == "__main__":
    main()
