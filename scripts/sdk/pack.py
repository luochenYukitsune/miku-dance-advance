# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

"""Produce a local-only NuGet feed and copy a source-only consumer next to it."""
import argparse
import os
from pathlib import Path
import shutil
from xml.etree import ElementTree as ET
from zipfile import ZipFile

from assets import linked_notices, notice_target, package_notices
from offline import Dotnet, digest, read, require, save

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[1]
CPU = ["Core", "Animation", "Formats", "Physics", "Application"]


def seed(projects, packages, source):
    source.mkdir()
    for project in projects:
        lock = project.parent / "packages.lock.json"
        for name, item in read(lock)["dependencies"]["net10.0"].items():
            if item["type"] == "Project":
                continue
            key, version = name.lower(), item["resolved"]
            package = f"{key}.{version}.nupkg"
            shutil.copyfile(packages / key / version / package, source / package)


def stage_native(options, root):
    # Rigid Bullet only. No soft bridge, MatCap, upscaler or editor binaries.
    if options.bullet:
        require(options.bullet.name == "mmd_bullet.dll", "expected rigid mmd_bullet.dll")
        rigid = root / "Yukiori.Physics.Bullet"
        rigid.mkdir()
        shutil.copyfile(options.bullet, rigid / options.bullet.name)
    if options.dxc:
        modern = root / "Yukiori.Rendering.D3D12"
        modern.mkdir()
        for entry in read(REPO / "tools/dxc/manifest.json")["files"]:
            src = options.dxc / entry["path"]
            require(digest(src) == entry["sha256"], f"DXC hash mismatch: {src.name}")
            shutil.copyfile(src, modern / src.name)


def project_notices(directory):
    return sorted((*directory.glob("LICENSE.*.txt"), *directory.glob("GIMPACT-LICENSE-*.TXT")))


def write_notice_import(tool, project):
    # List exact files at pack time. A glob in the consumer would silently omit a missing file.
    name = project.stem
    files = {path: REPO / path for path in ("LICENSE", "THIRD_PARTY_NOTICES.md", *linked_notices(name))}
    for source in project_notices(project.parent):
        files["notices/" + source.name] = source
    for source in (tool.root / name).glob("LICENSE-*.txt"):
        files["runtimes/win-x64/native/" + source.name] = source

    # Generate the producer inputs and transitive consumer list from one mapping.
    pack = ET.Element("Project")
    content = ET.SubElement(pack, "ItemGroup")
    root = ET.Element("Project")
    items = ET.SubElement(root, "ItemGroup")
    for path, source in sorted(files.items()):
        if not path.startswith("runtimes/"):
            ET.SubElement(content, "Content", Include=str(source), Pack="true", PackagePath=path.rpartition("/")[0] + "/")
        target = notice_target(path)
        ET.SubElement(items, "_YukioriNotice", Include="$(MSBuildThisFileDirectory)../" + path,
                      TargetPath="Licenses/Yukiori/" + target, Sha256=digest(source))
    ET.SubElement(root, "Import", Project="$(MSBuildThisFileDirectory)Yukiori.Notices.xml",
                  Condition="'$(_YukioriNoticesImported)' != 'true'")
    ET.indent(root)
    output = tool.root / "notices" / (name + ".targets")
    output.parent.mkdir(parents=True, exist_ok=True)
    ET.indent(pack)
    ET.ElementTree(pack).write(output.with_suffix(".props"), encoding="utf-8")
    ET.ElementTree(root).write(output, encoding="utf-8")
    return output


def produce(tool, projects, feed):
    for project in projects:
        notice_import = write_notice_import(tool, project)
        tool.restore(REPO, project, locked=True)
        tool.build(REPO, project, "--output", feed, "-p:Authors=Yukiori",
                   "-p:Description=Local-verification-only",
                   f"-p:CustomAfterMicrosoftCommonTargets={HERE / 'LocalPack.targets'}", pack=True)
        name = project.stem
        dll = name + ".dll"
        built = tool.root / "bin" / name / "Release/net10.0" / dll
        package, = feed.glob(name + ".[0-9]*.nupkg")
        with ZipFile(package) as archive:
            notices = package_notices(archive, name)
            for path in linked_notices(name):
                require(notices[path] == (REPO / path).read_bytes(), name + " packed notice " + path)
            require(notices["THIRD_PARTY_NOTICES.md"] == (REPO / "THIRD_PARTY_NOTICES.md").read_bytes(),
                    name + " packed declaration")
            require(notices["LICENSE"] == (REPO / "LICENSE").read_bytes(), name + " packed license")
            require(archive.read("lib/net10.0/" + dll) == built.read_bytes(), name + " packed DLL")
            expected = {"notices/" + path.name: path.read_bytes() for path in project_notices(project.parent)}
            packed = {path: data for path, data in notices.items() if path.startswith("notices/")}
            require(packed == expected, name + " packed notices")
            for source in (notice_import, HERE / "Yukiori.Notices.xml"):
                require(archive.read("buildTransitive/" + source.name) == source.read_bytes(), name + " notice import")
            for asset in (tool.root / name).glob("*"):
                require(archive.read("runtimes/win-x64/native/" + asset.name) == asset.read_bytes(),
                        name + " packed native asset " + asset.name)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("kit", type=Path, help="new directory outside the checkout")
    parser.add_argument("--packages", type=Path, required=True, help="producer's local NuGet package folder")
    parser.add_argument("--bepu", action="store_true")
    parser.add_argument("--bullet", type=Path, help="locally built rigid bridge DLL")
    parser.add_argument("--dxc", type=Path, help="enable Modern using the pinned extracted DXC release")
    parser.add_argument("--plugin", action="store_true")
    options = parser.parse_args()
    kit = options.kit.resolve()
    cache = Path(os.environ["ModernCacheRoot"]).resolve() / "producer"
    require(not kit.is_relative_to(REPO) and not cache.is_relative_to(REPO)
            and not cache.is_relative_to(kit) and not kit.is_relative_to(cache), "separate kit, cache and repo")
    parts = CPU.copy()
    if options.bepu:
        parts.append("Physics.Bepu")
    if options.bullet:
        parts.append("Physics.Bullet")
    if options.dxc:
        parts.append("Rendering.D3D12")
    if options.plugin:
        parts.extend(["Plugins.Contracts", "Plugins"])
    names = ["Yukiori." + part for part in parts]
    projects = [REPO / "src" / name / (name + ".csproj") for name in names]
    require(not cache.exists(), "use a fresh ModernCacheRoot")
    kit.mkdir(parents=True)
    tool = Dotnet(cache, cache / "source")
    seed(projects, options.packages, tool.feed)
    stage_native(options, cache)
    feed = kit / "feed"
    shutil.copytree(tool.feed, feed)
    produce(tool, projects, feed)
    copy_sample(kit, options.plugin)
    files = {p.name: digest(p) for p in sorted(feed.glob("*.nupkg"))}
    save(kit / "packages.json", files)
    print("Local verification only:", len(files), "packages", kit)


def copy_sample(kit, plugin):
    for file in ("verify.py", "offline.py", "assets.py", "Host.cs", "CONTRACT.md"):
        shutil.copyfile(HERE / file, kit / file)
    (kit / "sample").mkdir()
    for file in ("Cpu", "ContractV1", "Quickstart", "CharacterHost", "Fixtures", "Ball", "Physics", "Modern", "Plugin"):
        source = HERE / "sample" / (file + ".cs")
        shutil.copyfile(source, kit / "sample" / source.name)
    if plugin:
        for name in ("HelloPlugin.cs", "mda-plugin.json"):
            shutil.copyfile(REPO / "examples/Mda.HelloPlugin" / name, kit / "sample" / name)


if __name__ == "__main__":
    main()
