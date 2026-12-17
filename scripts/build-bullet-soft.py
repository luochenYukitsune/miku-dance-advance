# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

"""Build independent Bullet 2.75 soft solver; preserve verified rigid ABI4."""
import argparse,hashlib,json,os,shutil,subprocess,time
from pathlib import Path

def default_output_path(repo_root:Path)->Path:
    cache_root=os.environ.get('ModernCacheRoot','').strip()
    base=(Path(cache_root)/'bullet') if cache_root else (repo_root.parent/'.dev-cache/bullet')
    return base/'soft/mmd_bullet_soft.dll'

def resolve_compiler(explicit:Path|None,repo_root:Path)->Path:
    if explicit is not None:
        candidate=explicit.resolve()
        if not candidate.is_file():raise SystemExit(f'Zig compiler not found at --compiler path: {candidate}')
        return candidate
    which_zig=shutil.which('zig')
    if which_zig:return Path(which_zig).resolve()
    try:
        import ziglang
        exe=Path(ziglang.__file__).resolve().parent/('zig.exe' if os.name=='nt' else 'zig')
        if exe.is_file():return exe
    except ImportError:
        pass
    tools_dir=repo_root.parent/'.tools'
    for candidate in [tools_dir/'zig/zig.exe',*sorted(tools_dir.glob('zig*/zig.exe'))]:
        if candidate.is_file():return candidate.resolve()
    raise SystemExit('Zig compiler not found. Pass --compiler <path/to/zig.exe>, add zig to PATH, install ziglang, or place it under .tools/zig/.')

r=Path(__file__).resolve().parent.parent
p=argparse.ArgumentParser();p.add_argument('--compiler',type=Path,default=None);p.add_argument('--output',type=Path,default=default_output_path(r));a=p.parse_args();compiler=resolve_compiler(a.compiler,r)
s=r/'third_party/bullet-2.75/src';n=r/'native/Mmd.Modern.Bullet.SoftBody';out=a.output.resolve();out.parent.mkdir(parents=True,exist_ok=True)
f=sorted(q for d in ('BulletDynamics','BulletCollision','LinearMath') for q in (s/d).rglob('*.cpp') if q.name!='Bullet-C-API.cpp')+sorted((n/'upstream/BulletSoftBody').glob('*.cpp'))+[n/'mmd_bullet_soft.cpp']
from bullet_soft_sources import (
    assert_no_host_paths,
    compiler_identity,
    portable_path,
    prepare_soft_sources,
    prepared_compile_files,
    sanitize_command,
    source_identity,
)
compat_upstream,compat_soft,patches=prepare_soft_sources(n,out.parent)
compile_files=prepared_compile_files(f,n,compat_upstream,compat_soft)
env=dict(os.environ,TEMP=str(out.parent),TMP=str(out.parent),ZIG_GLOBAL_CACHE_DIR=str(out.parent/'zig-global'),ZIG_LOCAL_CACHE_DIR=str(out.parent/'zig-local'))
# Zig defaults to -mcpu=native; pin the portable x86-64 baseline so the build host's SIMD does not leak into releases.
# The upstream profiler shares a process-global CurrentNode across independent solver worlds.
cmd=[str(compiler),'c++','-target','x86_64-windows-gnu','-mcpu=baseline','-shared','-std=c++17','-O2','-DNDEBUG','-DBT_NO_PROFILE=1','-DBT_HAS_ALIGNED_ALLOCATOR','-Wno-nullability-completeness','-Wno-c++11-narrowing','-fno-fast-math','-ffp-contract=off','-I',str(s),'-I',str(compat_upstream),'-I',str(compat_soft),*map(str,compile_files),'-o',str(out)]
input_before=source_identity(r,compat_soft)
t=time.monotonic()
with (out.parent/'stdout.log').open('w',encoding='utf-8') as so,(out.parent/'stderr.log').open('w',encoding='utf-8') as se: result=subprocess.run(cmd,env=env,stdout=so,stderr=se,timeout=900)
input_after=source_identity(r,compat_soft)
input_stable=input_before==input_after
comp_info=compiler_identity(compiler)
sanitized_cmd=sanitize_command(cmd,compiler,r,out.parent)
m=dict(compilerExitCode=result.returncode,buildInputStable=input_stable,inputBefore=input_before,inputAfter=input_after,**comp_info,command=sanitized_cmd,exitCode=result.returncode if input_stable else 1,seconds=time.monotonic()-t,output=portable_path(out,r,out.parent),abi=1,target='x86_64-windows-gnu',cpu='baseline',bulletVersion=275,scalarBytes=4,vendoredUpstreamModified=False,**patches,files=[dict(path=str(q.relative_to(r)).replace('\\','/'),sha256=hashlib.sha256(q.read_bytes()).hexdigest()) for q in f+[n/'mmd_soft_plane_collision.h']])
m['compiledSourceFiles']=[dict(path=portable_path(q,r,out.parent),sha256=hashlib.sha256(q.read_bytes()).hexdigest()) for q in compile_files]
m['profilerDisabled']=True
if not result.returncode and input_stable:m['sha256']=hashlib.sha256(out.read_bytes()).hexdigest()
manifest_text=json.dumps(m,indent=2)+'\n'
assert_no_host_paths(manifest_text,forbidden_roots=(r,out.parent,compiler.parent))
(out.parent/'build-manifest.json').write_text(manifest_text,encoding='utf-8');print(json.dumps({k:v for k,v in m.items() if k not in ('files','command','inputBefore','inputAfter')}))
if result.returncode:print((out.parent/'stderr.log').read_text(encoding='utf-8',errors='replace')[-9000:])
if not input_stable:print('Build rejected: a compiler input changed during compilation.')
raise SystemExit(m['exitCode'])
