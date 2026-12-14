"""Assertions against independent allowed packages and the two actual SDK manifests."""
import hashlib
from pathlib import Path
from zipfile import ZipFile

from offline import digest, read, require

APP = "Yukiori.Application"
CONTRACT = "Yukiori.Plugins.Contracts"
RENDER = "Yukiori.Rendering.D3D12"
BULLET = "Yukiori.Physics.Bullet"
BEPU = "Yukiori.Physics.Bepu"
PLUGINS = "Yukiori.Plugins"
CPU = {APP, "Yukiori.Core", "Yukiori.Animation", "Yukiori.Formats", "Yukiori.Physics", "SharpZipLib"}
ALLOWED = {
    "Cpu": CPU,
    "Bepu": CPU | {BEPU, "BepuPhysics", "BepuUtilities"},
    "Bullet": CPU | {BULLET},
    "Modern": CPU | {RENDER, "Vortice.Direct3D12", "Vortice.D3DCompiler", "Vortice.DirectX", "Vortice.DXGI",
                     "Vortice.Mathematics", "SharpGen.Runtime", "SharpGen.Runtime.COM", "PolySharp"},
    "Plugin": {PLUGINS, CONTRACT},
    "Mda.HelloPlugin": {CONTRACT},
}
NATIVE = {
    BULLET: {"mmd_bullet.dll"},
    RENDER: {"dxc.exe", "dxil.dll", "dxcompiler.dll", "LICENSE-LLVM.txt", "LICENSE-MIT.txt", "LICENSE-MS.txt"},
}
TARGET = ".NETCoreApp,Version=v10.0/win-x64"


def library(name):
    if name.startswith("Yukiori."):
        tfm = "net10.0"
    elif name in {"Vortice.DirectX", "Vortice.Mathematics", "SharpGen.Runtime", "SharpGen.Runtime.COM"}:
        tfm = "net7.0"
    else:
        tfm = "net6.0"
    dll = "ICSharpCode.SharpZipLib" if name == "SharpZipLib" else name
    return {f"lib/{tfm}/{dll}.dll"}


def check_package(tool, key, metadata, selected, deps, output):
    name, version = key.split("/")
    filename = f"{name}.{version}.nupkg"
    cache = tool.packages / metadata["path"]
    archive = tool.feed / filename
    require(digest(archive) == digest(cache / filename.lower()), key + " package mismatch")
    managed = library(name)
    native = {"runtimes/win-x64/native/" + file for file in NATIVE.get(name, ())}
    require(set(selected.get("compile", {})) == managed, f"{key} compile {selected.get('compile')}")
    edges = selected.get("dependencies", {}).copy()
    if name in {"SharpGen.Runtime", "SharpGen.Runtime.COM"}:
        require(edges.pop("PolySharp") == "1.10.0", "unexpected build dependency")
    require(deps.get("dependencies", {}) == edges, key + " transitive edges")
    for item in (selected, deps):
        require(set(item.get("runtime", {})) == managed and set(item.get("native", {})) == native,
                f"{key} runtime {item}")
    files = {}
    with ZipFile(archive) as package:
        if name.startswith("Yukiori."):
            assets = [p for p in package.namelist() if p.startswith(("lib/", "ref/", "runtimes/"))
                      or p.lower().endswith((".dll", ".exe", ".targets", ".props"))]
            require(sorted(assets) == sorted(managed | native), key + " unexpected assets")
        for path in managed | native:
            file = Path(path).name
            expected = hashlib.sha256(package.read(path)).hexdigest()
            require(digest(cache / path) == digest(output / file) == expected, key + " asset " + path)
            files[file] = dict(package=key, asset=path, sha256=expected,
                               version=deps["runtime"][path]["assemblyVersion"] if path in managed else "native")
    return files


def check_location(field, entries, expected, *, config=False):
    # Count before comparing paths. Never log source URLs or runner-specific paths.
    require(isinstance(entries, list if config else dict), f"{field}: missing or invalid collection")
    require(len(entries) == 1, f"{field}: expected 1 entry, found {len(entries)}")
    value, = entries
    require(isinstance(value, str) and Path(value) == expected and
            not (config and value.endswith(("/", "\\"))), f"{field}: unexpected path")
    # Path equality folds case on Windows, even for case-sensitive directories.
    try:
        matches = expected.samefile(value)
    except OSError:
        matches = False
    require(matches, f"{field}: inaccessible or different filesystem entry")


def audit(tool, project, name, direct, output):
    assets = read(project / "obj/project.assets.json")
    restore = assets["project"]["restore"]
    check_location("restore.sources", restore.get("sources"), tool.feed)
    check_location("restore.configFilePaths", restore.get("configFilePaths"), tool.config, config=True)
    check_location("packageFolders", assets.get("packageFolders"), tool.packages)
    require(set(assets["targets"]) == {"net10.0", "net10.0/win-x64"}, "expected win-x64")
    selected = assets["targets"]["net10.0/win-x64"]
    require(set(selected) == set(assets["libraries"]) and
            {k.split("/")[0] for k in selected} == ALLOWED[name], f"{name} closure {list(selected)}")
    require({p.name for p in tool.packages.iterdir()} == {k.lower() for k in ALLOWED[name]}, "cache closure")
    deps = read(output / (name + ".deps.json"))
    active = deps["targets"][TARGET]
    own = name + "/1.0.0"
    build_only = {"PolySharp/1.10.0"} if name == "Modern" else set()
    require(deps["runtimeTarget"]["name"] == TARGET and set(active) == set(deps["libraries"]) ==
            (set(selected) - build_only) | {own}, f"{name} deps {list(active)}")
    require(active[own]["dependencies"] == direct, name + " entry dependencies")
    files = {}
    for key, item in selected.items():
        metadata = assets["libraries"][key]
        if key in build_only:
            require(item == {"type": "package", "build": {"buildTransitive/PolySharp.targets": {}}},
                    "PolySharp must stay build-only")
            require(digest(tool.feed / "polysharp.1.10.0.nupkg") ==
                    digest(tool.packages / metadata["path"] / "polysharp.1.10.0.nupkg"), "PolySharp mismatch")
            continue
        require(item["type"] == "package" and deps["libraries"][key]["sha512"] == "sha512-" + metadata["sha512"],
                key + " NuGet digest")
        package = check_package(tool, key, metadata, item, active[key], output)
        require(files.keys().isdisjoint(package), key + " duplicate asset")
        files.update(package)
    expected = {name + ".dll", name + ".deps.json", *files}
    if name != "Mda.HelloPlugin":
        expected.add(name + ".runtimeconfig.json")
    require({p.name for p in output.iterdir()} == expected, f"{name} unexpected output {list(output.iterdir())}")
    return dict(packages=sorted(selected), files=files)


def copy_notices(feed, packages, target):
    for key in packages:
        if not key.startswith("Yukiori."):
            continue
        with ZipFile(feed / (key.replace("/", ".") + ".nupkg")) as package:
            names = ["LICENSE", "THIRD_PARTY_NOTICES.md"]
            names.extend(n for n in package.namelist() if n.startswith("notices/LICENSE.") and n.endswith(".txt"))
            for name in names:
                file = target / Path(name).name
                data = package.read(name)
                require(not file.exists() or file.read_bytes() == data, "conflicting notice " + name)
                file.write_bytes(data)
