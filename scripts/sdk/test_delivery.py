# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

"""Integration checks for ordinary SDK projects. Run against a fresh, trusted local feed."""
import argparse
import os
from pathlib import Path
from xml.etree import ElementTree as ET

from offline import Dotnet, digest, require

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
BULLET = "Yukiori.Physics.Bullet"
RENDER = "Yukiori.Rendering.D3D12"
COMPONENTS = ["Core", "Animation", "Formats", "Physics", "Application"]
HOST = b"Host license\r\n"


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


def create_project(root, references, content=""):
    root.mkdir(parents=True)
    items = "".join(f'<PackageReference Include="{name}" Version="1.0.0" />' for name in references)
    (root / "Host.csproj").write_text(f"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <RuntimeIdentifier>win-x64</RuntimeIdentifier>
  </PropertyGroup>
  <ItemGroup>
    {items}
    <None Update="LICENSE" CopyToOutputDirectory="Always" CopyToPublishDirectory="Always" />
    {content}
  </ItemGroup>
</Project>
""", encoding="utf-8")
    (root / "Program.cs").write_text("System.Console.WriteLine(1);", encoding="utf-8")
    (root / "LICENSE").write_bytes(HOST)


def invoke(tool, root, action, diagnostic=None):
    output = tool.run(root, action, "-c", "Release", "--no-restore", "--disable-build-servers",
                      "-p:UseSharedCompilation=false", expected=1 if diagnostic else 0)
    if diagnostic:
        require(diagnostic in output, output)


def verify_output(directory, expected):
    require((directory / "LICENSE").read_bytes() == HOST, "host LICENSE overwritten")
    root = directory / NOTICES
    actual = {p.relative_to(root): p.read_bytes() for p in root.rglob("*") if p.is_file()}
    require(actual == expected, f"notice mismatch in {directory}: {list(actual)}")


def exercise(tool, root, refs, parts):
    create_project(root, refs)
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
    for path in (PMM, SABA):
        for action, directory in (("build", build), ("publish", build / "publish")):
            existing = directory / NOTICES / path
            original = existing.read_bytes()
            existing.write_bytes(HOST)
            invoke(tool, root, action, "Existing file conflicts with Yukiori notice")
            require(existing.read_bytes() == HOST, "overwritten destination")
            existing.write_bytes(original)
            print("PASS", action, "existing conflict", path, flush=True)
        package_conflict(tool, root, build, expected, path)

    # A valid flat copy must not conceal loss of the link target in the package.
    package = tool.packages / "yukiori.animation/1.0.0"
    require((package / "notices" / BABYLON.name).read_bytes() == expected[BABYLON], "flat copy")
    (package / BABYLON).rename(package / "absent")
    invoke(tool, root, "publish", "Missing Yukiori notice")
    verify_output(build / "publish", expected)
    print("PASS missing linked copy with flat notice", flush=True)


def package_conflict(tool, root, build, expected, path):
    # Make one copy internally consistent but different from the other selected packages.
    package = tool.packages / "yukiori.formats/1.0.0"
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


def host_conflict(tool, root, action, path):
    item = f'<None Update="other.txt" TargetPath="Licenses/Yukiori/{path.as_posix()}" CopyTo{action}Directory="Always" />'
    create_project(root, [APP], item)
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


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("feed", type=Path)
    parser.add_argument("work", type=Path)
    parser.add_argument("--bullet", action="store_true")
    parser.add_argument("--modern", action="store_true")
    args = parser.parse_args()
    work = args.work.resolve()
    cache = Path(os.environ["ModernCacheRoot"]).resolve() / "delivery"
    require(not work.is_relative_to(REPO) and not cache.is_relative_to(REPO), "use external paths")
    work.mkdir(parents=True)
    cache.mkdir(parents=True)
    cases = [("Cpu", [APP], COMPONENTS), ("Direct", ["Yukiori.Formats"], ["Core", "Formats"]),
             ("Multi", [APP, "Yukiori.Physics", "Yukiori.Animation"], COMPONENTS)]
    if args.bullet:
        cases.append(("Bullet", [APP, BULLET], [*COMPONENTS, "Physics.Bullet"]))
    if args.modern:
        cases.append(("Modern", [APP, RENDER], [*COMPONENTS, "Rendering.D3D12"]))
    for name, refs, parts in cases:
        exercise(Dotnet(cache / name, args.feed), work / name, refs, parts)
    for action in ("Output", "Publish"):
        for path in (Path("LICENSE"), BABYLON):
            name = action if path.name == "LICENSE" else action + "-nested"
            host_conflict(Dotnet(cache / name, args.feed), work / name, action, path)


if __name__ == "__main__":
    main()
