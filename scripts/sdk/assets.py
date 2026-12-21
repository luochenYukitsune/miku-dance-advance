# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

"""Assertions against independent allowed packages and the two actual SDK manifests."""
import hashlib
from pathlib import Path
import re
from xml.etree import ElementTree as ET
from zipfile import ZipFile

from offline import digest, read, require

SHA40_RE = re.compile(r"^[0-9a-f]{40}\Z")
APP = "Yukiori.Application"
CONTRACT = "Yukiori.Plugins.Contracts"
RENDER = "Yukiori.Rendering.D3D12"
BULLET = "Yukiori.Physics.Bullet"
BEPU = "Yukiori.Physics.Bepu"
PLUGINS = "Yukiori.Plugins"
CPU = {APP, "Yukiori.Core", "Yukiori.Animation", "Yukiori.Formats", "Yukiori.Physics", "SharpZipLib"}
PLUGIN_LIBRARIES = {"Mda.HelloPlugin": "mda.hello", "Sample.Notes": "sample.notes"}
ALLOWED = {
    "Cpu": CPU,
    "Bepu": CPU | {BEPU, "BepuPhysics", "BepuUtilities"},
    "Bullet": CPU | {BULLET},
    "Modern": CPU | {RENDER, "Vortice.Direct3D12", "Vortice.D3DCompiler", "Vortice.DirectX", "Vortice.DXGI",
                     "Vortice.Mathematics", "SharpGen.Runtime", "SharpGen.Runtime.COM", "PolySharp"},
    "Plugin": {PLUGINS, CONTRACT},
    **{name: {CONTRACT} for name in PLUGIN_LIBRARIES},
}
NATIVE = {
    BULLET: {"mmd_bullet.dll"},
    RENDER: {"dxc.exe", "dxil.dll", "dxcompiler.dll", "LICENSE-LLVM.txt", "LICENSE-MIT.txt", "LICENSE-MS.txt"},
}
TARGET = ".NETCoreApp,Version=v10.0/win-x64"


def read_nuspec_metadata(archive):
    nuspecs = [name for name in archive.namelist() if name.endswith(".nuspec") and "/" not in name]
    require(len(nuspecs) == 1, f"expected 1 root .nuspec in package, found {len(nuspecs)}")
    root = ET.fromstring(archive.read(nuspecs[0]))
    ns = ""
    if root.tag.startswith("{") and "}" in root.tag:
        ns = root.tag[:root.tag.index("}") + 1]
    def unique(parent, tag):
        matches = parent.findall(ns + tag)
        require(len(matches) <= 1, f"duplicate <{tag}> in .nuspec")
        return matches[0] if matches else None

    metadata = unique(root, "metadata")
    require(metadata is not None, "missing <metadata> in .nuspec")

    def field(tag):
        node = unique(metadata, tag)
        return node.text.strip() if node is not None and node.text else ""

    repo_node = unique(metadata, "repository")
    repo_commit = (repo_node.attrib.get("commit") or "").strip().lower() if repo_node is not None else ""
    return dict(
        id=field("id"),
        version=field("version"),
        description=field("description"),
        repositoryCommit=repo_commit,
    )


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
            targets = f"buildTransitive/{name}.targets"
            require(selected.get("build") == {targets: {}}, key + " notice targets not imported")
            assets = [p for p in package.namelist() if p.startswith(("lib/", "ref/", "runtimes/", "buildTransitive/"))
                      or p.lower().endswith((".dll", ".exe", ".targets", ".props"))]
            expected = managed | native | {targets, "buildTransitive/Yukiori.Notices.xml"}
            require(sorted(assets) == sorted(expected), key + " unexpected assets")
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
    check_notices(tool.feed, selected, output)
    expected = {name + ".dll", name + ".deps.json", "Licenses", *files}
    if name not in PLUGIN_LIBRARIES:
        expected.add(name + ".runtimeconfig.json")
    require({p.name for p in output.iterdir()} == expected, f"{name} unexpected output {list(output.iterdir())}")
    return dict(packages=sorted(selected), files=files)


# Paths are relative to THIRD_PARTY_NOTICES.md in both the package and the delivered tree.
PMM_LICENSE = "third_party/nanoem-pmm/LICENSE.MIT"
PMM_BOUNDARY = "third_party/nanoem-pmm/LICENSE.md"
PMM_MPL = "third_party/nanoem-pmm/LICENSE.MPL"
PMM_NOTICES = {
    PMM_LICENSE: "3dc45b6240fe47a018d4969a68e1a0cd44ed958955ce9985b8ac2d4022d58d2c",
    PMM_BOUNDARY: "bb379cc488b532eb9acb6706d771811718ed8967dcf6a3e5e0f9783a5b1eb2e9",
    PMM_MPL: "c76f740d1521b9bed9ca7a04ad526c310493c62621b1341d623b431736533b30",
}
SABA = "third_party/saba/LICENCE.txt"
BABYLON = "src/Yukiori.Animation/LICENSE.BabylonMmd.txt"
BULLET_CREDITS = "src/Yukiori.Physics.Bullet/LICENSE.BulletCredits.txt"
BULLET_GIMPACT = "src/Yukiori.Physics.Bullet/GIMPACT-LICENSE-ZLIB.TXT"
SMAA = "third_party/smaa/LICENSE.txt"
FSR1 = "third_party/fsr1/LICENSE.txt"
FSR_API = "third_party/fsr-api/LICENSE.md"
FSR_API_3P = "third_party/fsr-api/3rdpartynotice.md"
XESS_API = "third_party/xess-api/LICENSE.txt"
XESS_API_3P = "third_party/xess-api/third-party-programs.txt"
SHARPGEN = "third_party/nuget-notices/UP-10/LICENSE.txt"
VORTICE_WINDOWS = "third_party/nuget-notices/UP-13/LICENSE"
VORTICE_MATH = "third_party/nuget-notices/UP-14/LICENSE"
LINK_DIGESTS = {
    **PMM_NOTICES,
    "LICENSING.md": "14ccf76e214b9c6d505c15b30faa19bc17ce64a2832757a4b1b4e156a418616e",
    SABA: "940b824d6b1a4dffbcb6a4faa4d7c84a60d7695ea892ad1a343653ed84aceaea",
    BABYLON: "a85a4046ee03cb97c4bf68e1853baad659c7980757cb7ba7aaa969a242d80e07",
    BULLET_CREDITS: "09e673a87af9d6eba659c0950816994edec0a073d69a166ef49f09b554bd7c83",
    BULLET_GIMPACT: "e01817b7ba3e5d2fd4b938d6073c9d630a0f92ffce2f4ee51afcb053cb267130",
    SMAA: "2b848b67ba50ac40b53e11cf1ccdaee2a190ca83b4652cba695a5f1ce81f52ae",
    FSR1: "db089274ce766da70f5b7d791029c3486f9f9e27c8c79c652689603d3192e802",
    FSR_API: "6757f2fec461238da6f84f83536ec195e8c036b1773a06f6f34301b9ed8c0963",
    FSR_API_3P: "94401a90486d1b53b528bb7f845a7b8daf7227b60eb7c0fc3b8c5571ba202a27",
    XESS_API: "784be42c39a4a4d03cf85d88e15e59d75828fca773ce45b8dbfffbd7eaf208df",
    XESS_API_3P: "e8d8899dbfc4de0e8ca25560be9358e03c1405d7c956d20a1838c3c709b9b51c",
    SHARPGEN: "1cc7abd1e97575838535484bef6e4ab14e81681ddf7837672acede5fca1d4e30",
    VORTICE_WINDOWS: "82bd4e84d144bebbb519ed05899f0ceaeaf2e0f95160ac32fd8cc388710c76d0",
    VORTICE_MATH: "67b43fad882eac66cca5fda0f331790744e4d36286a52bd64190cb7bf72f4eb0",
}
# Formats includes Saba ports even though it has no flat LICENSE.Saba.txt.
COMPONENT_LINKS = {
    APP: (SABA,), "Yukiori.Formats": (SABA,), "Yukiori.Physics": (SABA,),
    "Yukiori.Animation": (SABA, BABYLON), BULLET: (BULLET_CREDITS, BULLET_GIMPACT),
    RENDER: (SMAA, FSR1, FSR_API, FSR_API_3P, XESS_API, XESS_API_3P,
             SHARPGEN, VORTICE_WINDOWS, VORTICE_MATH),
}
BUILD_ONLY_PACKAGES = frozenset({"PolySharp"})
# Every external runtime NuGet package across all SDK profiles must map to a shipped license original.
EXTERNAL_RUNTIME_NOTICES = {
    "SharpZipLib": ("Yukiori.Formats", "notices/LICENSE.SharpZipLib.txt"),
    "BepuPhysics": (BEPU, "notices/LICENSE.Bepu.txt"),
    "BepuUtilities": (BEPU, "notices/LICENSE.Bepu.txt"),
    "SharpGen.Runtime": (RENDER, SHARPGEN),
    "SharpGen.Runtime.COM": (RENDER, SHARPGEN),
    "Vortice.Direct3D12": (RENDER, VORTICE_WINDOWS),
    "Vortice.D3DCompiler": (RENDER, VORTICE_WINDOWS),
    "Vortice.DirectX": (RENDER, VORTICE_WINDOWS),
    "Vortice.DXGI": (RENDER, VORTICE_WINDOWS),
    "Vortice.Mathematics": (RENDER, VORTICE_MATH),
}


def linked_notices(project):
    return ("LICENSING.md", *PMM_NOTICES, *COMPONENT_LINKS.get(project, ()))


def notice_target(path):
    return path if path in LINK_DIGESTS else Path(path).name


def check_pmm_links(declaration):
    # The SDK ships one labelled notice line in the PMM section. A link elsewhere
    # cannot stand in for either role, even when both originals are in the package.
    heading = b"## nanoem PMM document component (MIT)"
    lines = declaration.splitlines()
    require(lines.count(heading) == 1, "missing notice link section")
    section = []
    for line in lines[lines.index(heading) + 1:]:
        if line.startswith(b"## "):
            break
        if b"Full notices:" in line or b"component boundaries:" in line:
            section.append(line)
    full = f"- Full notices: [`{PMM_LICENSE}`]({PMM_LICENSE}), ".encode()
    boundary = f"component boundaries: [`LICENSE.md`]({PMM_BOUNDARY}).".encode()
    require(len(section) == 1 and section[0].startswith(full), "missing notice link " + PMM_LICENSE)
    require(section[0] == full + boundary, "missing notice link " + PMM_BOUNDARY)


def package_notices(package, project):
    # Name lookup selects the last duplicate. Compare every physical entry.
    linked = linked_notices(project)
    unique = ("THIRD_PARTY_NOTICES.md", *PMM_NOTICES)
    notices = {}
    for entry in package.infolist():
        name = entry.filename
        if entry.is_dir():
            continue
        if name in unique:
            require(name not in notices, "missing or duplicate notice " + name)
        elif name.startswith(("third_party/", "src/", "native/")):
            require(name in linked, "unexpected notice " + name)
        elif name not in ("LICENSE", "LICENSING.md") and not (
                (name.startswith(("notices/LICENSE.", "runtimes/win-x64/native/LICENSE-")) and name.endswith(".txt"))
                or (name.startswith("notices/GIMPACT-LICENSE-") and name.endswith(".TXT"))):
            continue
        data = package.read(entry)
        require(name not in notices or notices[name] == data, "conflicting notice " + name)
        notices[name] = data

    for name in ("LICENSE", "THIRD_PARTY_NOTICES.md", *linked):
        require(name in notices, "missing or duplicate notice " + name)
    declaration = notices["THIRD_PARTY_NOTICES.md"]
    check_pmm_links(declaration)
    for path in ("LICENSE", *linked):
        require(declaration.count(f"]({path})".encode()) == 1, "missing notice link " + path)
    for path in linked:
        require(hashlib.sha256(notices[path]).hexdigest() == LINK_DIGESTS[path], "wrong notice " + path)
        if path.startswith("src/"):
            flat = "notices/" + Path(path).name
            require(notices.get(flat) == notices[path], "missing or conflicting notice " + flat)
    legacy = "notices/LICENSE.Nanoem.txt"
    if legacy in notices:
        require(notices[legacy] == notices[PMM_LICENSE], "conflicting notice " + legacy)
    return notices


def collect_notices(feed, packages):
    expected = {}
    for key in packages:
        if not key.startswith("Yukiori."):
            continue
        with ZipFile(feed / (key.replace("/", ".") + ".nupkg")) as package:
            notices = package_notices(package, key.split("/")[0])
        for name, data in notices.items():
            path = notice_target(name)
            require(path not in expected or expected[path] == data, "conflicting notice " + name)
            expected[path] = data
    return expected


def check_external_runtime_notices(packages, expected):
    for key in packages:
        pkg_id = key.split("/")[0]
        if pkg_id.startswith("Yukiori.") or pkg_id in BUILD_ONLY_PACKAGES:
            continue
        require(pkg_id in EXTERNAL_RUNTIME_NOTICES, "unmapped external runtime package " + pkg_id)
        owner, notice_path = EXTERNAL_RUNTIME_NOTICES[pkg_id]
        target = notice_target(notice_path)
        require(target in expected, f"missing external runtime notice {target} for {pkg_id} (owner {owner})")


def check_notices(feed, packages, output):
    # Read only: a missing transitive import must fail here, never be repaired by the sample.
    expected = collect_notices(feed, packages)
    check_external_runtime_notices(packages, expected)
    root = output / "Licenses/Yukiori"
    for path, data in expected.items():
        file = root / path
        require(file.is_file(), "missing notice " + path)
        require(file.read_bytes() == data, "conflicting notice " + path)
    actual = {p.relative_to(root).as_posix() for p in root.rglob("*") if p.is_file()}
    require(actual == set(expected), "unexpected notices " + str(actual - set(expected)))
