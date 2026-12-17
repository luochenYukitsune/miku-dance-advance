# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

"""Build the vendored Bullet 2.75 core and the project's C ABI; no upstream scripts run."""
import argparse, hashlib, json, os, shutil, subprocess, time
from pathlib import Path
from bullet_soft_sources import (
    assert_no_host_paths,
    compiler_identity,
    portable_path,
    prepare_soft_sources,
    prepared_compile_files,
    sanitize_command,
    source_identity,
)

def default_output_path(repo_root: Path) -> Path:
    cache_root = os.environ.get('ModernCacheRoot', '').strip()
    base = (Path(cache_root) / 'bullet') if cache_root else (repo_root.parent / '.dev-cache/bullet')
    return base / 'rigid/mmd_bullet.dll'

def resolve_compiler(explicit: Path | None, repo_root: Path) -> Path:
    if explicit is not None:
        candidate = explicit.resolve()
        if not candidate.is_file():
            raise SystemExit(f'Zig compiler not found at --compiler path: {candidate}')
        return candidate
    which_zig = shutil.which('zig')
    if which_zig:
        return Path(which_zig).resolve()
    try:
        import ziglang
        exe = Path(ziglang.__file__).resolve().parent / ('zig.exe' if os.name == 'nt' else 'zig')
        if exe.is_file():
            return exe
    except ImportError:
        pass
    tools_dir = repo_root.parent / '.tools'
    for candidate in [tools_dir / 'zig/zig.exe', *sorted(tools_dir.glob('zig*/zig.exe'))]:
        if candidate.is_file():
            return candidate.resolve()
    raise SystemExit('Zig compiler not found. Pass --compiler <path/to/zig.exe>, add zig to PATH, install ziglang, or place it under .tools/zig/.')

root = Path(__file__).resolve().parent.parent
parser = argparse.ArgumentParser()
parser.add_argument('--compiler', type=Path, default=None)
parser.add_argument('--output', type=Path, default=default_output_path(root))
args = parser.parse_args()
compiler = resolve_compiler(args.compiler, root)
output = args.output.resolve()
output.parent.mkdir(parents=True, exist_ok=True)
source = root/'third_party/bullet-2.75/src'
# The upstream Bullet 2.75 CMake build excludes its abandoned C API source.
files = sorted(p for directory in ('BulletDynamics','BulletCollision','LinearMath') for p in (source/directory).rglob('*.cpp') if p.name != 'Bullet-C-API.cpp')
soft_native=root/'native/Mmd.Modern.Bullet.SoftBody'
soft_upstream,soft_compat,patches=prepare_soft_sources(soft_native,output.parent)
files += sorted((soft_native/'upstream/BulletSoftBody').glob('*.cpp'))
files += [soft_native/'mmd_bullet_soft.cpp',root/'native/Mmd.Modern.Bullet/mmd_bullet.cpp']
compile_files=prepared_compile_files(files,soft_native,soft_upstream,soft_compat)
if not files or not compiler.is_file():
    raise SystemExit('Provide a Zig compiler and the vendored Bullet 2.75 sources.')
env = dict(os.environ, TEMP=str(output.parent), TMP=str(output.parent), ZIG_GLOBAL_CACHE_DIR=str(output.parent/'zig-global'), ZIG_LOCAL_CACHE_DIR=str(output.parent/'zig-local'))
# Zig defaults to -mcpu=native; a build host with wider SIMD would emit instructions that fail DllMain on user CPUs.
# Bullet 2.75's profiler has a process-global CurrentNode and is unsafe when independent worlds step concurrently.
command = [str(compiler),'c++','-target','x86_64-windows-gnu','-mcpu=baseline','-shared','-std=c++17','-O2','-DNDEBUG','-DBT_NO_PROFILE=1','-DBT_HAS_ALIGNED_ALLOCATOR','-DMMD_BULLET_RIGID_PARALLEL=1','-Wno-nullability-completeness','-Wno-c++11-narrowing','-fno-fast-math','-ffp-contract=off','-I',str(soft_upstream),'-I',str(soft_compat),'-I',str(source),*map(str,compile_files),'-o',str(output)]
input_before=source_identity(root,soft_compat)
start = time.monotonic()
with (output.parent/'compile.stdout.log').open('w',encoding='utf-8') as stdout, (output.parent/'compile.stderr.log').open('w',encoding='utf-8') as stderr:
    result = subprocess.run(command,env=env,stdout=stdout,stderr=stderr,timeout=900)
input_after=source_identity(root,soft_compat)
input_stable=input_before==input_after
comp_info = compiler_identity(compiler)
sanitized_command = sanitize_command(command, compiler, root, output.parent)
manifest = dict(compilerExitCode=result.returncode,buildInputStable=input_stable,inputBefore=input_before,inputAfter=input_after,**comp_info,sourceFiles=[dict(path=str(p.relative_to(root)).replace('\\','/'),sha256=hashlib.sha256(p.read_bytes()).hexdigest()) for p in files+[soft_native/'mmd_soft_plane_collision.h',soft_native/'mmd_soft_attachment.h',root/'native/Mmd.Modern.Bullet/mmd_bullet.h',root/'native/Mmd.Modern.Bullet/mmd_bullet_parallel.h']],command=sanitized_command,exitCode=result.returncode if input_stable else 1,elapsedSeconds=time.monotonic()-start,output=portable_path(output,root,output.parent),target='x86_64-windows-gnu',cpu='baseline',bulletVersion='2.75',scalarPrecision='float32',upstreamModified=False,coupledSoftBodies=True,**patches)
manifest['compiledSourceFiles']=[dict(path=portable_path(p,root,output.parent),sha256=hashlib.sha256(p.read_bytes()).hexdigest()) for p in compile_files]
manifest['profilerDisabled']=True
if result.returncode == 0 and input_stable:
    manifest['sha256'] = hashlib.sha256(output.read_bytes()).hexdigest()
manifest_text = json.dumps(manifest,indent=2) + '\n'
assert_no_host_paths(manifest_text, forbidden_roots=(root, output.parent, compiler.parent))
(output.parent/'build-manifest.json').write_text(manifest_text,encoding='utf-8')
print(json.dumps({k:v for k,v in manifest.items() if k not in ('sourceFiles','command','inputBefore','inputAfter')},indent=2))
if result.returncode:
    print((output.parent/'compile.stderr.log').read_text(encoding='utf-8',errors='replace')[-8000:])
if not input_stable: print('Build rejected: a compiler input changed during compilation.')
raise SystemExit(manifest['exitCode'])
