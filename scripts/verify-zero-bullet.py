# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

"""Verify the built Modern test suite in a fresh process with Bullet physically absent.

Run after a Release build of Mda.Integration.Tests with both native Bullet bridges present.
Pass the directory containing Mda.Integration.Tests.dll and a new evidence directory:

  python scripts/verify-zero-bullet.py --test-output <test-build> --out <new-directory>
"""

import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import xml.etree.ElementTree as ET


ENTRY = "Mda.Integration.Tests"
BULLET = "Yukiori.Physics.Bullet"


def is_native(name):
    return name.lower().startswith(("mmd_bullet", "libmmd_bullet"))


def runtime_library(path):
    return path.suffix.lower() in (".dll", ".dylib", ".so") or ".so." in path.name.lower()


def run_group(dotnet, app, output, mode, group, count):
    report = output / (mode + ".xml")
    env = os.environ.copy()
    for name in ("DOTNET_ADDITIONAL_DEPS", "DOTNET_SHARED_STORE", "DOTNET_STARTUP_HOOKS"):
        env.pop(name, None)
    temp = output / "tmp"
    temp.mkdir(exist_ok=True)
    env.update(TMPDIR=str(temp), TMP=str(temp), TEMP=str(temp), MMD_ZERO_BULLET_MODE=mode)
    command = [dotnet, str(app / (ENTRY + ".dll")), "-class", ENTRY + "." + group,
               "-noLogo", "-noColor", "-xml", str(report)]
    subprocess.run(command, cwd=app, env=env, check=True)
    tests = ET.parse(report).findall(".//test")
    if len(tests) != count or any(test.get("result") != "Pass" for test in tests):
        raise RuntimeError(f"{mode} expected {count} passes. Inspect {report}.")
    return [test.get("name") for test in tests]


def verify(args):
    source = args.test_output.resolve(strict=True)
    out = args.out.resolve()
    dotnet = shutil.which(args.dotnet)
    if dotnet is None:
        raise FileNotFoundError(f"Cannot locate {args.dotnet}")
    if out.is_relative_to(source) or source.is_relative_to(out):
        raise ValueError("Use a new output directory separate from the input build.")
    deps_name = ENTRY + ".deps.json"
    config_name = ENTRY + ".runtimeconfig.json"
    deps = json.loads((source / deps_name).read_text(encoding="utf-8-sig"))
    for name in (ENTRY + ".dll", BULLET + ".dll", config_name):
        if not (source / name).is_file():
            raise FileNotFoundError(source / name)

    out.mkdir(parents=True, exist_ok=False)
    app = out / "app"
    app.mkdir()
    native = []
    for path in source.rglob("*"):
        if not path.is_file() or not runtime_library(path):
            continue
        relative = path.relative_to(source)
        if len(relative.parts) > 1 and relative.parts[0] != "runtimes":
            continue
        target = app / relative
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(path, target)
        if is_native(path.name):
            native.append(target)
    if not any("mmd_bullet." in p.name.lower() for p in native) or not any("mmd_bullet_soft." in p.name.lower() for p in native):
        raise ValueError("The complete control requires both native Bullet bridges in the input build.")
    shutil.copyfile(source / deps_name, app / deps_name)
    shutil.copyfile(source / config_name, app / config_name)
    identities = sorted([*app.glob("Mda.*.dll"), *app.glob("Yukiori.*.dll"), *app.glob("Bepu*.dll"),
                         *native, app / deps_name, app / config_name])
    inputs = {p.relative_to(app).as_posix(): hashlib.sha256(p.read_bytes()).hexdigest() for p in identities}

    results = {}
    controls = "ZeroBulletIsolationTests"
    results["complete"] = run_group(dotnet, app, out, "complete", controls, 1)
    for path in native:
        path.unlink()
    for target in deps["targets"].values():
        for package in target.values():
            for group in ("native", "runtimeTargets"):
                entries = package.get(group, {})
                for asset in list(entries):
                    if is_native(Path(asset).name):
                        del entries[asset]
    private_deps = app / deps_name
    private_deps.write_text(json.dumps(deps), encoding="utf-8")
    results["native-missing"] = run_group(dotnet, app, out, "native-missing", controls, 1)

    for dll in app.rglob(BULLET + ".dll"):
        dll.unlink()
    for libraries in [deps["libraries"], *deps["targets"].values()]:
        for key in list(libraries):
            if key.split("/")[0] == BULLET:
                del libraries[key]
            else:
                libraries[key].get("dependencies", {}).pop(BULLET, None)
    content = json.dumps(deps)
    if BULLET in content or any(is_native(p.name) or p.name == BULLET + ".dll" for p in app.rglob("*")):
        raise RuntimeError("The private payload still contains Bullet.")
    private_deps.write_text(content, encoding="utf-8")
    results["managed-missing"] = run_group(dotnet, app, out, "managed-missing", controls, 1)
    results["projects"] = run_group(dotnet, app, out, "projects", "ZeroBulletProjectTests", 5)

    (out / "summary.json").write_text(json.dumps({"assemblies": inputs, "passed": results}, indent=2), encoding="utf-8")
    print(f"Passed three Bullet controls and five isolated project scenarios. See {out}.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--test-output", type=Path, required=True)
    parser.add_argument("--out", type=Path, required=True)
    parser.add_argument("--dotnet", default="dotnet", help="dotnet host executable")
    verify(parser.parse_args())
