"""Integration checks for ordinary SDK projects. Run against a fresh, trusted local feed."""
import argparse
import os
from pathlib import Path

from offline import Dotnet, digest, require

REPO = Path(__file__).resolve().parents[2]
NOTICES = Path("Licenses/Yukiori")
PMM = Path("third_party/nanoem-pmm/LICENSE.MIT")
APP = "Yukiori.Application"
BULLET = "Yukiori.Physics.Bullet"
COMPONENTS = ["Core", "Animation", "Formats", "Physics", "Application"]
HOST = b"Host license\r\n"


def expected_files(parts):
    # Independent of package metadata and the kit's deployment code.
    files = {path: (REPO / path).read_bytes() for path in
             (Path("LICENSE"), Path("THIRD_PARTY_NOTICES.md"), PMM, PMM.with_name("LICENSE.md"))}
    for part in parts:
        for path in (REPO / "src" / ("Yukiori." + part)).glob("LICENSE.*.txt"):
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
    for action, directory in (("build", build), ("publish", build / "publish")):
        existing = directory / NOTICES / PMM
        original = existing.read_bytes()
        existing.write_bytes(HOST)
        invoke(tool, root, action, "Existing file conflicts with Yukiori notice")
        require(existing.read_bytes() == HOST, "overwritten destination")
        existing.write_bytes(original)
        print("PASS", action, "existing conflict", flush=True)

    # Make one copy internally consistent but different from the other selected packages.
    source = tool.packages / "yukiori.formats/1.0.0" / PMM
    manifest = source.parents[2] / "buildTransitive/Yukiori.Formats.targets"
    saved = source.read_bytes()
    xml = manifest.read_bytes()
    old_hash = digest(source).encode()
    require(xml.count(old_hash) == 1, "PMM entry in package manifest")
    source.write_bytes(HOST)
    manifest.write_bytes(xml.replace(old_hash, digest(source).encode()))
    invoke(tool, root, "build", "Conflicting Yukiori notices for")
    verify_output(build, expected)
    manifest.write_bytes(xml)
    source.write_bytes(saved)
    print("PASS mixed package conflict", flush=True)

    # Another package carries a good PMM copy. That must not mask a missing or corrupt input.
    source.rename(source.with_suffix(".absent"))
    invoke(tool, root, "build", "Missing Yukiori notice")
    print("PASS missing transitive copy", flush=True)
    source.write_bytes(HOST)
    invoke(tool, root, "publish", "Conflicting Yukiori notice bytes")
    print("PASS corrupt transitive copy", flush=True)


def host_conflict(tool, root, action):
    item = f'<None Update="other.txt" TargetPath="Licenses/Yukiori/LICENSE" CopyTo{action}Directory="Always" />'
    create_project(root, [APP], item)
    (root / "other.txt").write_bytes(HOST)
    tool.restore(root, "Host.csproj")
    command = "build" if action == "Output" else "publish"
    invoke(tool, root, command, "Host content conflicts with Yukiori notice")
    output = root / "bin/Release/net10.0/win-x64"
    if command == "publish":
        output /= "publish"
    require(not (output / NOTICES / "LICENSE").exists(), "published conflicting content")
    preexisting = output / NOTICES / "LICENSE"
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
    for name, refs, parts in cases:
        exercise(Dotnet(cache / name, args.feed), work / name, refs, parts)
    for action in ("Output", "Publish"):
        host_conflict(Dotnet(cache / action, args.feed), work / action, action)


if __name__ == "__main__":
    main()
