# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

"""Private copy instrumentation for PerfBench's 30 Hz shared physics playback."""
import argparse
import csv
import hashlib
import json
import math
import os
from pathlib import Path
import re
import shutil
import statistics
import subprocess
from datetime import datetime, timedelta, timezone


HERE = Path(__file__).resolve().parent
PROJECT = "Yukiori.Physics"
ENTRY = "public IReadOnlyDictionary<Guid, Matrix4x4[]> Step(IReadOnlyList<SharedPhysicsActorSample> samples)\n    {"
STEP = "backend.Step((float)CharacterPhysicsSession.FixedStepSeconds);"


def hash_file(path):
    with path.open("rb") as file:
        digest = hashlib.sha256()
        for chunk in iter(lambda: file.read(1 << 20), b""):
            digest.update(chunk)
        return digest.hexdigest()


def instrument(path):
    code = path.read_text(encoding="utf-8-sig")
    if code.count(ENTRY) != 1 or code.count(STEP) != 1:
        raise ValueError("The shared Step entry or the backend dispatch changed. Confirm the instrumentation boundaries.")
    code = code.replace(ENTRY, ENTRY + "\n        using var stepTimingSample = StepTimingProbe.Begin();")
    code = code.replace(STEP, """var stepTimingBytes = GC.GetAllocatedBytesForCurrentThread();
            var stepTimingStamp = System.Diagnostics.Stopwatch.GetTimestamp();
            """ + STEP + """
            StepTimingProbe.SolverTicks = System.Diagnostics.Stopwatch.GetTimestamp() - stepTimingStamp;
            StepTimingProbe.SolverBytes = GC.GetAllocatedBytesForCurrentThread() - stepTimingBytes;""")
    path.write_text(code, encoding="utf-8")


def prepare(args):
    root = args.source_root.resolve()
    source = root / "src" / PROJECT
    bench = args.bench.resolve(strict=True)
    if bench.name != "PerfBench.dll":
        raise ValueError("--bench must be the built PerfBench.dll.")
    cache = args.cache.resolve() / "step-timing"
    if cache.is_relative_to(bench.parent) or cache.is_relative_to(source) or bench.is_relative_to(cache):
        raise ValueError("Use a new cache outside the source project and the input application directory.")
    cache.mkdir(parents=True, exist_ok=False)
    private = cache / "source"
    app = cache / "app"
    shutil.copytree(source, private, ignore=shutil.ignore_patterns("bin", "obj", "*.lock.json"))
    instrument(private / "SharedCharacterPhysicsSession.cs")
    shutil.copy2(HERE / "StepTimingProbe.cs", private)
    project = private / (PROJECT + ".csproj")
    # All compilation and implicit restore happen in the new cache. The physics project has zero packages.
    nuget = cache / "NuGet.Config"
    nuget.write_text("<configuration><packageSources><clear/></packageSources></configuration>", encoding="utf-8")
    output = cache / "compiled"
    subprocess.run([args.dotnet, "build", str(project), "-c", "Release", "-p:RestoreConfigFile=" + str(nuget),
                    "-o", str(output), "-p:DirectoryBuildPropsPath=" + str(root / "Directory.Build.props"),
                    "-p:ModernCacheRoot=" + str(cache / "build"), "-p:RestorePackagesWithLockFile=false",
                    "-p:RestoreLockedMode=false", "-p:NuGetAudit=false", "-p:ImportDirectoryBuildTargets=false",
                    "-p:UseSharedCompilation=false", "--disable-build-servers"], check=True)
    shutil.copytree(bench.parent, app)
    library = PROJECT + ".dll"
    original = hash_file(app / library)
    shutil.copy2(output / library, app / library)
    if (output / (PROJECT + ".pdb")).is_file():
        shutil.copy2(output / (PROJECT + ".pdb"), app)
    manifest = {"sourceSharedSha256": hash_file(source / "SharedCharacterPhysicsSession.cs"),
                "originalPhysicsSha256": original, "instrumentedPhysicsSha256": hash_file(app / library),
                "benchSha256": hash_file(bench), "recorderSha256": hash_file(HERE / "StepTimingProbe.cs")}
    (app / "step-timing.json").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    print(app / bench.name)


def utc_ticks(timestamp):
    # DateTimeOffset's seventh fractional digit represents 100 ns; Python 3.9/3.10 fromisoformat rejects Z and >6 digits.
    match = re.fullmatch(r"(\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2})(?:\.(\d+))?(Z|[+-]\d{2}:\d{2})", timestamp)
    if not match:
        raise ValueError(f"Unsupported ISO-8601 timestamp with offset: {timestamp!r}")
    prefix, fraction, offset = match.groups()
    padded = (fraction or "").ljust(7, "0")
    normalized = f"{prefix}.{padded[:6]}{'+00:00' if offset == 'Z' else offset}"
    date = datetime.fromisoformat(normalized)
    delta = date.astimezone(timezone.utc) - datetime(1, 1, 1, tzinfo=timezone.utc)
    micros = delta // timedelta(microseconds=1)
    return micros * 10 + int(padded[6])


def percentile(values, p):
    ordered = sorted(values)
    position = (len(ordered) - 1) * p
    lo = math.floor(position)
    return ordered[lo] + (position - lo) * (ordered[math.ceil(position)] - ordered[lo])


def summarize(play, trace):
    result = json.loads(play.read_text(encoding="utf-8-sig"))
    if result["status"] != "ok" or not result["poseAdvanced"] or result["config"]["physics"] != "shared":
        raise ValueError("A successful, advancing shared-world playback run is required.")
    start, end = (utc_ticks(result[k]) for k in ("playWindowStartUtc", "playWindowEndUtc"))
    with trace.open(encoding="utf-8-sig", newline="") as file:
        rows = [{k: int(v) for k, v in row.items()} for row in csv.DictReader(file) if start <= int(row["utc"]) <= end]
    frames, config, metrics = result["frames"], result["config"], result["metrics"]
    n = config["frames"]
    # Bench playback advances 1/30 s; CharacterPhysicsSession.FixedStepSeconds is 1/120 s.
    if n < 1 or len(rows) != 4*n or any(len(frames[k]) != n for k in ("poseMs", "frameMs")):
        raise ValueError(f"Expected {n} frames and {4*n} shared/solver step pairs; got {len(rows)} pairs.")
    if len(frames["seekMs"]) != config["seeks"]:
        raise ValueError("Missing seek samples.")
    if any(row["hz"] <= 0 or not 0 <= row["pureTicks"] <= row["totalTicks"]
           or not 0 <= row["pureBytes"] <= row["totalBytes"] for row in rows):
        raise ValueError("Missing or inconsistent solver/shared measurements.")
    world = [row["pureTicks"]*1000 / row["hz"] for row in rows]
    sync = [sum(row["totalTicks"]*1000 / row["hz"] for row in rows[i:i+4]) for i in range(0, len(rows), 4)]
    def distribution(values):
        return dict(mean=statistics.fmean(values), p50=percentile(values, .5),
                    p95=percentile(values, .95), maximum=max(values)) if values else None
    # Pair the four solver samples with their own pose frame before computing tails.
    # Independent percentiles can come from different frames and cannot be subtracted.
    kernel = [sum(world[i:i+4]) for i in range(0, len(world), 4)]
    synchronization = [shared_ms - kernel_ms for shared_ms, kernel_ms in zip(sync, kernel)]
    outside = [pose_ms - shared_ms for pose_ms, shared_ms in zip(frames["poseMs"], sync)]
    tail = sorted(range(n), key=frames["poseMs"].__getitem__)[-math.ceil(n / 20):]
    paired = dict(solverMs=distribution(kernel), synchronizationMs=distribution(synchronization),
                  outsideSharedMs=distribution(outside), slowestPoseFrames=[i+1 for i in tail],
                  slowestPoseMeansMs={name: statistics.fmean(values[i] for i in tail)
                      for name, values in (("solver", kernel), ("synchronization", synchronization),
                                           ("outsideShared", outside), ("pose", frames["poseMs"]))})
    total = metrics["play.gc.allocBytesPerFrame"]
    pure = sum(row["pureBytes"] for row in rows) / n
    shared = sum(row["totalBytes"] for row in rows) / n
    return dict(solver=config["solver"], actualBackend=result["rigidBackend"], frames=n, fixedSteps=len(rows),
                seekSamples=len(frames["seekMs"]), pairedFrameStages=paired, worldStepMs=distribution(world), sharedStepMsPerFrame=distribution(sync),
                poseMs=distribution(frames["poseMs"]), frameMs=distribution(frames["frameMs"]), seekMs=distribution(frames["seekMs"]),
                fps=metrics["play.fps"], allocatedBytesPerFrame=dict(process=total, solverCaller=pure,
                    synchronizationCaller=shared-pure, remainingProcess=total-shared),
                collections={k: round(metrics[f"play.gc.{k}Per100Frames"]*n/100) for k in ("gen0","gen1","gen2")})


def run(args):
    bench = args.bench.resolve(strict=True)
    manifest = json.loads((bench.parent / "step-timing.json").read_text(encoding="utf-8"))
    if hash_file(bench) != manifest["benchSha256"] or hash_file(bench.parent / (PROJECT+".dll")) != manifest["instrumentedPhysicsSha256"]:
        raise ValueError("The instrumented app changed since prepare.")
    out = args.out.resolve()
    out.mkdir(parents=True, exist_ok=False)
    trace, play = out / "steps.csv", out / "play.json"
    env = {**os.environ, "PERFBENCH_STEP_CSV": str(trace), "PERFBENCH_STEP_CAPACITY": str(4*(args.warmup+args.frames+120))}
    subprocess.run([args.dotnet, str(bench), "play", "--model", str(args.model.resolve(strict=True)),
                    "--characters", str(args.characters), "--physics", "shared", "--solver", args.solver,
                    "--size", args.size, "--gi", "off", "--warmup", str(args.warmup), "--frames", str(args.frames),
                    "--serial-frames", "0", "--seeks", str(args.seeks), "--out", str(play)], env=env, check=True)
    stats = summarize(play, trace)
    stats["build"] = manifest
    (out / "stats.json").write_text(json.dumps(stats, indent=2, allow_nan=False)+"\n", encoding="utf-8")
    print(out / "stats.json")


def main():
    cli = argparse.ArgumentParser(description=__doc__)
    modes = cli.add_subparsers(dest="mode", required=True)
    build = modes.add_parser("prepare", help="build an instrumented copy beside the input application")
    build.add_argument("--source-root", type=Path, default=HERE.parents[2])
    build.add_argument("--cache", required=True, type=Path)
    play = modes.add_parser("run", help="run one solver, validate the fixed-step samples, and write stats.json")
    play.add_argument("--model", required=True, type=Path)
    play.add_argument("--out", required=True, type=Path)
    play.add_argument("--solver", required=True, choices=["Bullet", "BepuMmd", "Bepu"])
    play.add_argument("--characters", type=int, default=1)
    play.add_argument("--warmup", type=int, default=120)
    play.add_argument("--frames", type=int, default=180)
    play.add_argument("--seeks", type=int, default=5)
    play.add_argument("--size", default="320x180")
    for mode in (build, play):
        mode.add_argument("--dotnet", default="dotnet")
        mode.add_argument("--bench", required=True, type=Path)
    args = cli.parse_args()
    (prepare if args.mode == "prepare" else run)(args)


if __name__ == "__main__":
    main()
