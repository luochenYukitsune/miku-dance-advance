# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

"""Run in the detached kit. No repository paths, producer cache, network or project references."""
import argparse
import json
import os
from pathlib import Path
import re
import shutil
from zipfile import ZipFile

from assets import (
    ALLOWED, APP, BEPU, BULLET, CONTRACT, PLUGINS, PLUGIN_LIBRARIES, RENDER, SHA40_RE,
    audit, check_notices, read_nuspec_metadata,
)
from offline import Dotnet, digest, read, require, save

KIT = Path(__file__).resolve().parent
FEED = KIT / "feed"
SAMPLE = KIT / "sample"
HELLO = "Mda.HelloPlugin"
NOTES = "Sample.Notes"
PLUGIN_IMAGES = {f"plugins/{folder}/{name}.dll" for name, folder in PLUGIN_LIBRARIES.items()}
PROVENANCE = "sdk-provenance.json"
SEMVER_RE = re.compile(r"^\d+\.\d+\.\d+(?:-[0-9A-Za-z][0-9A-Za-z.-]*)?\Z")
DEPENDENCY_VERSION_RE = re.compile(r"^[0-9A-Za-z][0-9A-Za-z.-]*(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\Z")
SHA256_RE = re.compile(r"^[0-9a-f]{64}\Z")
SELECTION_PROFILES = (
    ("bepu", "Bepu"),
    ("bullet", "Bullet"),
    ("dxc", "Modern"),
    ("plugin", "Plugin"),
)
ENTRIES = {
    "Cpu": [APP], "Bepu": [APP, BEPU], "Bullet": [APP, BULLET],
    "Modern": [APP, RENDER], "Plugin": [PLUGINS],
    **{name: [CONTRACT] for name in PLUGIN_LIBRARIES},
}
SOURCE = {
    "Cpu": ["CharacterHost", "Fixtures", "Cpu", "ContractV1", "Quickstart"],
    "Bepu": ["Ball", "Physics"], "Bullet": ["Ball", "Physics"],
    "Modern": ["CharacterHost", "Fixtures", "Modern"],
    "Plugin": ["Plugin"], HELLO: ["HelloPlugin"], NOTES: ["NotesPlugin"],
}
MISSING = {
    "Cpu": [APP + ".dll", "Yukiori.Physics.dll", "Yukiori.Core.dll", "Yukiori.Animation.dll",
            "Yukiori.Formats.dll", "ICSharpCode.SharpZipLib.dll"],
    "Bepu": [BEPU + ".dll", "BepuPhysics.dll", "BepuUtilities.dll"],
    "Bullet": [BULLET + ".dll", "mmd_bullet.dll"],
    "Modern": [RENDER + ".dll", "dxcompiler.dll", "dxil.dll", "dxc.exe"],
    "Plugin": [PLUGINS + ".dll", CONTRACT + ".dll"],
}


def check_release_package(path, entry, commit):
    name = entry["id"]
    require(path.is_file() and digest(path) == entry["sha256"], f"{name} release package digest mismatch")
    with ZipFile(path) as archive:
        meta = read_nuspec_metadata(archive)
    require(meta["id"] == name and meta["version"] == entry["version"], f"{name} nuspec identity mismatch")
    require(meta["repositoryCommit"] == commit, f"{name} nuspec repository commit mismatch")


def load_package_versions(kit=KIT, feed_packages=None, *, feed_dir=None):
    path = Path(kit) / PROVENANCE
    if not path.exists():
        return None
    require(path.is_file(), f"invalid {PROVENANCE}: not a file")
    try:
        data = read(path)
    except (OSError, UnicodeDecodeError, json.JSONDecodeError) as exc:
        raise RuntimeError(f"invalid {PROVENANCE}: {exc}") from exc
    require(isinstance(data, dict), f"invalid {PROVENANCE}: root must be an object")
    require(type(data.get("schemaVersion")) is int and data["schemaVersion"] == 1,
            f"invalid {PROVENANCE}: unsupported schemaVersion")
    require(data.get("mode") == "release", f"invalid {PROVENANCE}: mode must be release")
    release_version = data.get("version")
    require(isinstance(release_version, str) and bool(SEMVER_RE.match(release_version)),
            f"invalid {PROVENANCE}: invalid release version")
    commit = data.get("commitSha")
    require(isinstance(commit, str) and SHA40_RE.fullmatch(commit), f"invalid {PROVENANCE}: invalid commitSha")
    selection = data.get("selection")
    expected_keys = {key for key, _ in SELECTION_PROFILES}
    require(isinstance(selection, dict) and set(selection) == expected_keys
            and all(isinstance(selection[key], bool) for key in expected_keys),
            f"invalid {PROVENANCE}: invalid selection")
    expected_packages = set(ALLOWED["Cpu"])
    for key, profile in SELECTION_PROFILES:
        if selection[key]:
            expected_packages |= ALLOWED[profile]
    entries = data.get("packages")
    require(isinstance(entries, list) and len(entries) > 0,
            f"invalid {PROVENANCE}: packages must be a non-empty list")
    versions = {}
    seen_ids = set()
    seen_files = set()
    provenance_files = {}
    for entry in entries:
        require(isinstance(entry, dict), f"invalid {PROVENANCE}: package entry must be an object")
        pkg_id = entry.get("id")
        pkg_version = entry.get("version")
        pkg_kind = entry.get("kind")
        pkg_file = entry.get("file")
        pkg_sha256 = entry.get("sha256")
        require(isinstance(pkg_id, str) and bool(pkg_id) and pkg_id.strip() == pkg_id
                and "/" not in pkg_id and "\\" not in pkg_id,
                f"invalid {PROVENANCE}: invalid package id")
        lowered_id = pkg_id.lower()
        require(lowered_id not in seen_ids, f"invalid {PROVENANCE}: duplicate package id {pkg_id}")
        seen_ids.add(lowered_id)
        require(pkg_kind in ("yukiori", "dependency"),
                f"invalid {PROVENANCE}: invalid package kind for {pkg_id}")
        if pkg_id.startswith("Yukiori."):
            require(pkg_kind == "yukiori", f"invalid {PROVENANCE}: {pkg_id} must have kind yukiori")
            require(isinstance(pkg_version, str) and pkg_version == release_version,
                    f"version mismatch in {PROVENANCE}: {pkg_id} has {pkg_version!r}, expected {release_version!r}")
        else:
            require(pkg_kind == "dependency",
                    f"invalid {PROVENANCE}: non-Yukiori package {pkg_id} must have kind dependency")
            require(isinstance(pkg_version, str) and bool(DEPENDENCY_VERSION_RE.match(pkg_version)),
                    f"invalid {PROVENANCE}: invalid dependency version for {pkg_id}")
        require(isinstance(pkg_file, str) and bool(pkg_file) and "/" not in pkg_file and "\\" not in pkg_file,
                f"invalid {PROVENANCE}: invalid package file for {pkg_id}")
        # NuGet strips SemVer 2.0 +buildmetadata from .nupkg filenames and resolved lock/assets versions.
        normalized_version = pkg_version.split("+", 1)[0] if pkg_kind == "dependency" else pkg_version
        expected_file = f"{pkg_id}.{normalized_version}.nupkg"
        require(pkg_file.lower() == expected_file.lower(),
                f"invalid {PROVENANCE}: file {pkg_file} does not match {pkg_id}/{pkg_version}")
        lowered_file = pkg_file.lower()
        require(lowered_file not in seen_files, f"invalid {PROVENANCE}: duplicate package file {pkg_file}")
        seen_files.add(lowered_file)
        require(isinstance(pkg_sha256, str) and bool(SHA256_RE.match(pkg_sha256)),
                f"invalid {PROVENANCE}: invalid sha256 for {pkg_id}")
        versions[pkg_id] = normalized_version
        provenance_files[pkg_file] = pkg_sha256
    missing = sorted(expected_packages - versions.keys())
    require(not missing, f"missing package(s) in {PROVENANCE}: {', '.join(missing)}")
    extra = sorted(versions.keys() - expected_packages)
    require(not extra, f"unexpected package(s) in {PROVENANCE}: {', '.join(extra)}")
    if feed_packages is not None:
        require(provenance_files == feed_packages, f"{PROVENANCE} does not match packages.json")
        feed = Path(feed_dir) if feed_dir is not None else Path(kit) / "feed"
        for entry in entries:
            if entry["kind"] == "yukiori":
                check_release_package(feed / entry["file"], entry, commit)
    return versions


def package_version(name, versions):
    if versions is not None:
        require(name in versions, f"missing package version for {name}")
        return versions[name]
    return {CONTRACT: "4.0.0", RENDER: "2.0.0", PLUGINS: "2.0.0"}.get(name, "1.0.0")


def resolve_direct_references(name, versions=None):
    if versions is None:
        return {key: package_version(key, versions) for key in ENTRIES[name]}
    missing = [key for key in sorted(ALLOWED[name]) if key not in versions]
    require(not missing, f"missing package(s) for {name} in {PROVENANCE}: {', '.join(missing)}")
    return {key: versions[key] for key in ENTRIES[name]}


def project(root, name, versions=None):
    root.mkdir(parents=True)
    for source in SOURCE[name]:
        shutil.copyfile(SAMPLE / (source + ".cs"), root / (source + ".cs"))
    if name not in PLUGIN_LIBRARIES:
        shutil.copyfile(KIT / "Host.cs", root / "Host.cs")
    direct = resolve_direct_references(name, versions)
    references = "".join(f'<PackageReference Include="{key}" Version="[{version}]" />'
                         for key, version in direct.items())
    file = root / (name + ".csproj")
    file.write_text(f"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <RuntimeIdentifier>win-x64</RuntimeIdentifier>
    <SelfContained>false</SelfContained>
    <UseAppHost>false</UseAppHost>
    <OutputType>{"Library" if name in PLUGIN_LIBRARIES else "Exe"}</OutputType>
    <DefineConstants>{name.upper() if name in ("Bepu", "Bullet") else ""}</DefineConstants>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
    <CopyLocalLockFileAssemblies>true</CopyLocalLockFileAssemblies>
  </PropertyGroup>
  <ItemGroup>{references}</ItemGroup>
</Project>
""", encoding="utf-8")
    return file, direct


def build(work, cache, name, versions=None):
    tool = Dotnet(cache / name, FEED)
    root = work / "build" / name
    file, direct = project(root, name, versions=versions)
    tool.restore(root, file)
    tool.build(root, file)
    output = root / "bin/Release/net10.0/win-x64"
    checked = audit(tool, root, name, direct, output)
    if versions is not None:
        for identity in checked["packages"]:
            pkg_id, pkg_ver = identity.split("/", 1)
            require(versions.get(pkg_id) == pkg_ver,
                    f"resolved package version mismatch for {pkg_id}: got {pkg_ver}, expected {versions.get(pkg_id)}")
    if name not in PLUGIN_LIBRARIES:
        publish = work / "publish" / name
        tool.run(root, "publish", file, "-c", "Release", "--no-build", "--no-restore",
                 "--disable-build-servers", "-p:DebugType=none", "-o", publish)
        check_notices(tool.feed, checked["packages"], publish)
    return output, checked


def install_plugin(work, cache, target, name, manifest, versions):
    output, checked = build(work, cache, name, versions=versions)
    plugin = target / "plugins" / PLUGIN_LIBRARIES[name]
    plugin.mkdir(parents=True)
    for suffix in (".dll", ".deps.json"):
        shutil.copyfile(output / (name + suffix), plugin / (name + suffix))
    shutil.copyfile(SAMPLE / manifest, plugin / "mda-plugin.json")
    return checked


def stage_legacy_manifests(target):
    # Use distinct IDs and retain a valid entry assembly so rejection must cite the legacy API.
    source = target / "plugins" / PLUGIN_LIBRARIES[NOTES]
    manifest = read(source / "mda-plugin.json")
    for api in (1, 2):
        legacy = source.parent / f"legacy-{api}"
        shutil.copytree(source, legacy)
        save(legacy / "mda-plugin.json", dict(manifest, apiVersion=api, id=f"legacy-{api}"))


def missing_package(work, cache, packages, key, versions=None):
    identity, = (p for p in packages if p.split("/")[0] == key)
    omitted = identity.replace("/", ".").lower() + ".nupkg"
    partial = work / ("without-" + key)
    partial.mkdir()
    for file in FEED.iterdir():
        if file.name.lower() != omitted:
            shutil.copyfile(file, partial / file.name)
    tool = Dotnet(cache / partial.name, partial)
    file, _ = project(work / "build" / partial.name, "Cpu", versions=versions)
    output = tool.restore(file.parent, file, expected=1)
    errors = [s for s in output.splitlines() if ": error " in s]
    require(len(errors) == 1 and f"error NU1101: Unable to find package {key}." in errors[0], output)
    return "NU1101 " + key


def check_rejection(tool, work, target, name, file, wrong=False):
    kind = "hash" if wrong else "missing"
    rejected = work / "reject" / name / (kind + "-" + file)
    shutil.copytree(target, rejected, ignore=shutil.ignore_patterns(file))
    if wrong:
        shutil.copyfile(target / "Yukiori.Physics.dll", rejected / file)
    message = f"REJECT {kind} {file}"
    output = tool.run(rejected, name + ".dll", tool.root, expected=20)
    require(output.splitlines()[1:] == [message], output)
    return message


def check_run(tool, target, name, checked):
    output = tool.run(target, name + ".dll", tool.root)
    lines = output.splitlines()
    require(lines[0].startswith("ISOLATED pid=") and lines[1] == "START", output)
    passed = [s[5:] for s in lines if s.startswith("PASS ")]
    if name == "Cpu":
        require([s[:3] for s in passed] == [f"{c}{n:02}" for c, end in (("P", 9), ("H", 6), ("C", 2))
                                          for n in range(1, end + 1)], output)
    elif name == "Plugin":
        require(passed == ["hello-enable-execute-disable", "legacy-manifests-rejected", "notes-storage-release"], output)
    else:
        require(len(passed) == 1, output)
    loaded = {}
    for line in lines:
        if not line.startswith("LOAD "):
            continue
        _, file, version, image = line.split()
        require(file not in loaded, "duplicate load " + file)
        if file in PLUGIN_IMAGES:
            require(version == "1.0.0.0" and image == digest(target / file), file)
        else:
            asset = checked["files"][file]
            require((version, image) == (asset["version"], asset["sha256"]), line)
        loaded[file] = version
    required = {f for f in checked["files"] if f.startswith("Yukiori.")}
    if name == "Bepu":
        required.update(["BepuPhysics.dll", "BepuUtilities.dll"])
    if name == "Bullet":
        required.add("mmd_bullet.dll")
    if name == "Modern":
        required.update(["dxcompiler.dll", "dxil.dll", "Vortice.Direct3D12.dll"])
    if name == "Plugin":
        required.update(PLUGIN_IMAGES)
    require(required <= loaded.keys(), f"missing loads {required - loaded.keys()}")
    require(not any(tool.packages.iterdir()), "runtime cache used")
    return dict(passed=passed, loaded=loaded, trace=[s for s in lines if s.startswith("TRACE ")])


def verify(work, cache, name, versions=None):
    output, checked = build(work, cache, name, versions=versions)
    target = work / "run" / name
    shutil.copytree(output, target)
    check_notices(FEED, checked["packages"], target)
    if name == "Plugin":
        checked["plugin"] = install_plugin(work, cache, target, HELLO, "mda-plugin.json", versions)
        checked["notes"] = install_plugin(work, cache, target, NOTES, "notes.json", versions)
        stage_legacy_manifests(target)
    files = {p.relative_to(target).as_posix(): digest(p) for p in target.rglob("*") if p.is_file()}
    for file, item in checked["files"].items():
        require(files[file] == item["sha256"], "staging drift " + file)
    save(target / "payload.json", files)
    tool = Dotnet(cache / ("run-" + name), work / "empty")
    checked.update(check_run(tool, target, name, checked))
    rejected = [check_rejection(tool, work, target, name, file) for file in MISSING[name]]
    if name == "Cpu":
        rejected.append(check_rejection(tool, work, target, name, "Yukiori.Core.dll", wrong=True))
        for key in ("Yukiori.Physics", "SharpZipLib"):
            rejected.append(missing_package(work, cache, checked["packages"], key, versions=versions))
    checked["rejected"] = rejected
    return checked


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path, help="fresh external work directory")
    parser.add_argument("--also", nargs="+", choices=["Bepu", "Bullet", "Plugin", "Modern"], default=[])
    args = parser.parse_args()
    feed_packages = {p.name: digest(p) for p in FEED.iterdir()}
    require(feed_packages == read(KIT / "packages.json"), "feed drift")
    versions = load_package_versions(KIT, feed_packages=feed_packages)
    work = args.output.resolve()
    cache = Path(os.environ["ModernCacheRoot"]).resolve() / "consumer"
    require(not cache.exists() and not work.exists(), "use fresh output and consumer cache directories")
    # Fail before restore if dotnet could discover a developer's checkout settings above the sample.
    for parent in work.parents:
        for file in ("Directory.Build.props", "Directory.Build.targets", "Directory.Build.rsp",
                     "Directory.Packages.props", "global.json"):
            require(not (parent / file).exists(), f"use a clean work directory outside {parent / file}")
    require(not cache.is_relative_to(KIT) and not work.is_relative_to(KIT), "keep the kit read-only")
    require(len(set(args.also)) == len(args.also), "duplicate profile")
    profiles = ["Cpu", *args.also]
    if versions is not None:
        for name in profiles:
            resolve_direct_references(name, versions)
            if name == "Plugin":
                for library in sorted(PLUGIN_LIBRARIES):
                    resolve_direct_references(library, versions)
    work.mkdir(parents=True)
    (work / "empty").mkdir()
    cache.mkdir(parents=True)
    results = {}
    for name in profiles:
        result = verify(work, cache, name, versions=versions)
        results[name] = result
        save(work / "results.json", results)
        print(name, len(result["passed"]), "behavior,", len(result["rejected"]), "expected rejections", flush=True)


if __name__ == "__main__":
    main()
