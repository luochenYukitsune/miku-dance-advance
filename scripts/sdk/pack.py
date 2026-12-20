# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

"""Produce a local-only NuGet feed and copy a source-only consumer next to it."""
import argparse
import base64
import hashlib
import json
import os
from pathlib import Path
import platform
import re
import shutil
import subprocess
from xml.etree import ElementTree as ET
from zipfile import ZipFile

from assets import linked_notices, notice_target, package_notices
from offline import Dotnet, digest, read, require, save

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[1]
CPU = ["Core", "Animation", "Formats", "Physics", "Application"]
SEMVER_RE = re.compile(r"^\d+\.\d+\.\d+(?:-[0-9A-Za-z][0-9A-Za-z.-]*)?\Z")
SHA40_RE = re.compile(r"^[0-9a-f]{40}\Z")
WINDOWS_DRIVE_RE = re.compile(r"(?:^|[^A-Za-z0-9_])[A-Za-z]:[\\/]")
UNIX_HOST_ROOT_RE = re.compile(r'(?:^|["\s=])/(?:home|Users|tmp|var|opt|root|mnt|private)/')
LOCAL_ONLY_DESCRIPTION = "Local-verification-only"
DEFAULT_RELEASE_DESCRIPTION = "Yukiori SDK package"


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


def validate_release_options(options):
    if not options.release:
        require(options.version is None, "--version requires --release")
        require(options.description is None, "--description requires --release")
        require(options.commit is None, "--commit requires --release")
        return None
    require(bool(options.version) and bool(SEMVER_RE.match(options.version)),
            "invalid or missing --version for --release (expected SemVer X.Y.Z[-prerelease])")
    description = options.description if options.description is not None else DEFAULT_RELEASE_DESCRIPTION
    description = description.strip()
    require(bool(description), "--description must not be empty")
    require(LOCAL_ONLY_DESCRIPTION.lower() not in description.lower(),
            "release mode description must not reference Local-verification-only")
    commit = options.commit.lower() if options.commit is not None else resolve_git_commit(REPO)
    require(bool(SHA40_RE.match(commit)), "invalid --commit (expected 40-character hex SHA)")
    return dict(version=options.version, description=description, commit=commit)


def resolve_git_commit(repo_root):
    result = subprocess.run(
        ["git", "-C", str(repo_root), "rev-parse", "HEAD"],
        capture_output=True, text=True, timeout=30
    )
    require(result.returncode == 0, f"failed to resolve git HEAD commit (exit {result.returncode})")
    commit = result.stdout.strip().lower()
    require(bool(SHA40_RE.match(commit)), "unexpected git HEAD commit format")
    return commit


def read_nuspec_metadata(archive):
    nuspecs = [name for name in archive.namelist() if name.endswith(".nuspec") and "/" not in name]
    require(len(nuspecs) == 1, f"expected 1 root .nuspec in package, found {len(nuspecs)}")
    root = ET.fromstring(archive.read(nuspecs[0]))
    ns = ""
    if root.tag.startswith("{") and "}" in root.tag:
        ns = root.tag[:root.tag.index("}") + 1]
    metadata = root.find(ns + "metadata")
    require(metadata is not None, "missing <metadata> in .nuspec")

    def field(tag):
        node = metadata.find(ns + tag)
        return node.text.strip() if node is not None and node.text else ""

    repo_node = metadata.find(ns + "repository")
    repo_commit = (repo_node.attrib.get("commit") or "").strip().lower() if repo_node is not None else ""
    return dict(
        id=field("id"),
        version=field("version"),
        description=field("description"),
        repositoryCommit=repo_commit,
    )


def assert_no_host_paths(text, forbidden_roots=()):
    require(WINDOWS_DRIVE_RE.search(text) is None, "host Windows path leaked into sdk-provenance.json")
    require(UNIX_HOST_ROOT_RE.search(text) is None, "host POSIX path leaked into sdk-provenance.json")
    require("\\\\\\\\" not in text, "host UNC path leaked into sdk-provenance.json")
    lowered = text.lower()
    for root_path in forbidden_roots:
        if not root_path:
            continue
        raw = str(Path(root_path).resolve())
        for variant in (raw, raw.replace("\\", "/"), raw.replace("\\", "\\\\")):
            if variant:
                require(variant.lower() not in lowered, "host root path leaked into sdk-provenance.json")


def build_provenance(tool, feed, yukiori_names, options, release_cfg):
    yukiori_set = set(yukiori_names)
    packages = []
    for path in sorted(feed.glob("*.nupkg")):
        raw = path.read_bytes()
        sha512_raw = hashlib.sha512(raw).digest()
        with ZipFile(path) as archive:
            meta = read_nuspec_metadata(archive)
        packages.append(dict(
            file=path.name,
            id=meta["id"],
            version=meta["version"],
            kind="yukiori" if meta["id"] in yukiori_set else "dependency",
            bytes=len(raw),
            sha256=hashlib.sha256(raw).hexdigest(),
            sha512=sha512_raw.hex(),
            nupkgSha512Base64=base64.b64encode(sha512_raw).decode("ascii"),
        ))
    dotnet_version = tool.run(REPO, "--version").strip().splitlines()[0].strip()
    return dict(
        schemaVersion=1,
        mode="release",
        version=release_cfg["version"],
        commitSha=release_cfg["commit"],
        description=release_cfg["description"],
        deterministic=True,
        continuousIntegrationBuild=True,
        selection=dict(
            bepu=bool(options.bepu),
            bullet=bool(options.bullet),
            dxc=bool(options.dxc),
            plugin=bool(options.plugin),
        ),
        toolchain=dict(
            dotnetExe=tool.exe.name,
            dotnetVersion=dotnet_version,
            pythonVersion=platform.python_version(),
        ),
        packages=packages,
    )


def produce(tool, projects, feed, *, release_cfg=None):
    for project in projects:
        notice_import = write_notice_import(tool, project)
        tool.restore(REPO, project, locked=True)
        pack_args = [
            "--output", feed,
            "-p:Authors=Yukiori",
            f"-p:CustomAfterMicrosoftCommonTargets={HERE / 'LocalPack.targets'}",
        ]
        if release_cfg is not None:
            ver = release_cfg["version"]
            commit = release_cfg["commit"]
            pack_args.extend([
                f"-p:Description={release_cfg['description']}",
                f"-p:PackageVersion={ver}",
                f"-p:Version={ver}",
                f"-p:InformationalVersion={ver}+{commit[:12]}",
                f"-p:RepositoryCommit={commit}",
                "-p:ContinuousIntegrationBuild=true",
                "-p:Deterministic=true",
                f"-p:PathMap={REPO}=/_/",
            ])
        else:
            pack_args.append(f"-p:Description={LOCAL_ONLY_DESCRIPTION}")
        tool.build(REPO, project, *pack_args, pack=True)
        name = project.stem
        dll = name + ".dll"
        built = tool.root / "bin" / name / "Release/net10.0" / dll
        if release_cfg is not None:
            package = feed / f"{name}.{release_cfg['version']}.nupkg"
            require(package.is_file(), f"{name} expected release package {package.name}")
        else:
            package, = feed.glob(name + ".[0-9]*.nupkg")
        with ZipFile(package) as archive:
            if release_cfg is not None:
                meta = read_nuspec_metadata(archive)
                require(meta["version"] == release_cfg["version"], f"{name} nuspec version mismatch")
                require(meta["description"] == release_cfg["description"], f"{name} nuspec description mismatch")
                require(meta["repositoryCommit"] == release_cfg["commit"], f"{name} nuspec repository commit mismatch")
                require(LOCAL_ONLY_DESCRIPTION.lower() not in meta["description"].lower(),
                        f"{name} release package carries local-only description")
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
    parser.add_argument("--release", action="store_true",
                        help="produce deterministic versioned packages with sdk-provenance.json (never local-only)")
    parser.add_argument("--version", type=str, default=None,
                        help="explicit SemVer package version (required with --release)")
    parser.add_argument("--description", type=str, default=None,
                        help="optional release package description (requires --release)")
    parser.add_argument("--commit", type=str, default=None,
                        help="explicit 40-char git commit SHA (optional with --release; defaults to git HEAD)")
    options = parser.parse_args()
    release_cfg = validate_release_options(options)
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
    produce(tool, projects, feed, release_cfg=release_cfg)
    copy_sample(kit, options.plugin)
    files = {p.name: digest(p) for p in sorted(feed.glob("*.nupkg"))}
    save(kit / "packages.json", files)
    if release_cfg is not None:
        provenance = build_provenance(tool, feed, names, options, release_cfg)
        provenance_text = json.dumps(provenance, indent=2, sort_keys=True) + "\n"
        assert_no_host_paths(provenance_text, forbidden_roots=(REPO, kit, cache))
        (kit / "sdk-provenance.json").write_text(provenance_text, encoding="utf-8")
        print(f"Release SDK kit {release_cfg['version']}:", len(files), "packages", kit)
    else:
        print("Local verification only:", len(files), "packages", kit)


def copy_sample(kit, plugin):
    for file in ("verify.py", "offline.py", "assets.py", "Host.cs", "CONTRACT.md"):
        shutil.copyfile(HERE / file, kit / file)
    (kit / "sample").mkdir()
    for file in ("Cpu", "ContractV1", "Quickstart", "CharacterHost", "Fixtures", "Ball", "Physics", "Modern", "Plugin"):
        source = HERE / "sample" / (file + ".cs")
        shutil.copyfile(source, kit / "sample" / source.name)
    if plugin:
        for name in ("NotesPlugin.cs", "notes.json"):
            shutil.copyfile(HERE / "sample" / name, kit / "sample" / name)
        for name in ("HelloPlugin.cs", "mda-plugin.json"):
            shutil.copyfile(REPO / "examples/Mda.HelloPlugin" / name, kit / "sample" / name)


if __name__ == "__main__":
    main()
