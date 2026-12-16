# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

"""Run in the detached kit. No repository paths, producer cache, network or project references."""
import argparse
import os
from pathlib import Path
import shutil

from assets import APP, BEPU, BULLET, CONTRACT, PLUGINS, RENDER, audit, check_notices
from offline import Dotnet, digest, read, require, save

KIT = Path(__file__).resolve().parent
FEED = KIT / "feed"
SAMPLE = KIT / "sample"
HELLO = "Mda.HelloPlugin"
ENTRIES = {
    "Cpu": [APP], "Bepu": [APP, BEPU], "Bullet": [APP, BULLET],
    "Modern": [APP, RENDER], "Plugin": [PLUGINS], HELLO: [CONTRACT],
}
SOURCE = {
    "Cpu": ["CharacterHost", "Fixtures", "Cpu", "ContractV1", "Quickstart"],
    "Bepu": ["Ball", "Physics"], "Bullet": ["Ball", "Physics"],
    "Modern": ["CharacterHost", "Fixtures", "Modern"],
    "Plugin": ["Plugin"], HELLO: ["HelloPlugin"],
}
MISSING = {
    "Cpu": [APP + ".dll", "Yukiori.Physics.dll", "Yukiori.Core.dll", "Yukiori.Animation.dll",
            "Yukiori.Formats.dll", "ICSharpCode.SharpZipLib.dll"],
    "Bepu": [BEPU + ".dll", "BepuPhysics.dll", "BepuUtilities.dll"],
    "Bullet": [BULLET + ".dll", "mmd_bullet.dll"],
    "Modern": [RENDER + ".dll", "dxcompiler.dll", "dxil.dll", "dxc.exe"],
    "Plugin": [PLUGINS + ".dll", CONTRACT + ".dll"],
}


def project(root, name):
    root.mkdir(parents=True)
    for source in SOURCE[name]:
        shutil.copyfile(SAMPLE / (source + ".cs"), root / (source + ".cs"))
    if name != HELLO:
        shutil.copyfile(KIT / "Host.cs", root / "Host.cs")
    direct = {key: "3.0.0" if key == CONTRACT else "1.0.0" for key in ENTRIES[name]}
    references = "".join(f'<PackageReference Include="{key}" Version="[{version}]" />'
                         for key, version in direct.items())
    file = root / (name + ".csproj")
    file.write_text(f"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <RuntimeIdentifier>win-x64</RuntimeIdentifier>
    <SelfContained>false</SelfContained>
    <UseAppHost>false</UseAppHost>
    <OutputType>{"Library" if name == HELLO else "Exe"}</OutputType>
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


def build(work, cache, name):
    tool = Dotnet(cache / name, FEED)
    root = work / "build" / name
    file, direct = project(root, name)
    tool.restore(root, file)
    tool.build(root, file)
    output = root / "bin/Release/net10.0/win-x64"
    checked = audit(tool, root, name, direct, output)
    if name != HELLO:
        publish = work / "publish" / name
        tool.run(root, "publish", file, "-c", "Release", "--no-build", "--no-restore",
                 "--disable-build-servers", "-p:DebugType=none", "-o", publish)
        check_notices(tool.feed, checked["packages"], publish)
    return output, checked


def install_plugin(work, cache, target):
    output, checked = build(work, cache, HELLO)
    plugin = target / "plugins/mda.hello"
    plugin.mkdir(parents=True)
    for suffix in (".dll", ".deps.json"):
        shutil.copyfile(output / (HELLO + suffix), plugin / (HELLO + suffix))
    shutil.copyfile(SAMPLE / "mda-plugin.json", plugin / "mda-plugin.json")
    return checked


def missing_package(work, cache, packages, key):
    identity, = (p for p in packages if p.split("/")[0] == key)
    omitted = identity.replace("/", ".").lower() + ".nupkg"
    partial = work / ("without-" + key)
    partial.mkdir()
    for file in FEED.iterdir():
        if file.name.lower() != omitted:
            shutil.copyfile(file, partial / file.name)
    tool = Dotnet(cache / partial.name, partial)
    file, _ = project(work / "build" / partial.name, "Cpu")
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
    else:
        require(len(passed) == 1, output)
    loaded = {}
    for line in lines:
        if not line.startswith("LOAD "):
            continue
        _, file, version, image = line.split()
        require(file not in loaded, "duplicate load " + file)
        if file == "plugins/mda.hello/Mda.HelloPlugin.dll":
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
        required.add("plugins/mda.hello/Mda.HelloPlugin.dll")
    require(required <= loaded.keys(), f"missing loads {required - loaded.keys()}")
    require(not any(tool.packages.iterdir()), "runtime cache used")
    return dict(passed=passed, loaded=loaded, trace=[s for s in lines if s.startswith("TRACE ")])


def verify(work, cache, name):
    output, checked = build(work, cache, name)
    target = work / "run" / name
    shutil.copytree(output, target)
    check_notices(FEED, checked["packages"], target)
    if name == "Plugin":
        checked["plugin"] = install_plugin(work, cache, target)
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
            rejected.append(missing_package(work, cache, checked["packages"], key))
    checked["rejected"] = rejected
    return checked


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path, help="fresh external work directory")
    parser.add_argument("--also", nargs="+", choices=["Bepu", "Bullet", "Plugin", "Modern"], default=[])
    args = parser.parse_args()
    require({p.name: digest(p) for p in FEED.iterdir()} == read(KIT / "packages.json"), "feed drift")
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
    work.mkdir(parents=True)
    (work / "empty").mkdir()
    cache.mkdir(parents=True)
    results = {}
    for name in ["Cpu", *args.also]:
        result = verify(work, cache, name)
        results[name] = result
        save(work / "results.json", results)
        print(name, len(result["passed"]), "behavior,", len(result["rejected"]), "expected rejections", flush=True)


if __name__ == "__main__":
    main()
