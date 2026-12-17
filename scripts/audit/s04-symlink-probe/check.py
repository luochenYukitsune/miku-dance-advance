"""Read only the fixed 43 rows on a stationary local filesystem. No link resolution."""
import csv
import hashlib
import io
import json
import os
from pathlib import Path
import stat
import sys

PIN = 'dd512efdda9f39b7cbe7991c40d07dc440ab69cb6ceb8dcea0443596d8d1e1a7'
# Project suffix -> first document, published DLL row, published PDB row (including header).
EXPECTED = {
    'Animation':(15,278,279), 'Application':(144,280,281), 'Core':(54,282,283),
    'Formats':(39,284,285), 'Physics':(10,290,291), 'Physics.Bepu':(30,286,287),
    'Physics.Bullet':(5,288,289), 'Physics.Runtime':(3,292,293), 'Plugins':(13,296,297),
    'Plugins.Contracts':(9,294,295), 'Rendering.D3D12':(121,298,299),
    'ViewOutput':(36,302,305), 'ViewOutput.D3D12':(35,300,301), 'ViewOutput.FFmpeg':(9,303,304)
}
if os.name == 'nt':
    import ctypes
    from ctypes import wintypes as win
    attributes = ctypes.WinDLL('kernel32', use_last_error=True).GetFileAttributesW
    attributes.argtypes = [win.LPCWSTR]
    attributes.restype = win.DWORD


def require(ok, reason):
    if not ok:
        raise ValueError(reason)


def digest(data):
    return hashlib.sha256(data).hexdigest()


def check_component(path, directory, label):
    if os.name == 'nt':
        flags = attributes(str(path))
        require(flags != 0xffffffff, 'missing '+label)
        require(not flags & stat.FILE_ATTRIBUTE_REPARSE_POINT, 'redirected '+label)
        require(bool(flags & stat.FILE_ATTRIBUTE_DIRECTORY) == directory, 'type '+label)
    else:
        try:
            mode = path.lstat().st_mode
        except FileNotFoundError:
            raise ValueError('missing '+label) from None
        require(not stat.S_ISLNK(mode), 'redirected '+label)
        require(stat.S_ISDIR(mode) if directory else stat.S_ISREG(mode), 'type '+label)


def guarded(path, directory, label):
    # Do not call resolve, is_file, open or stat on a descendant before validating its parents.
    require(path.is_absolute() and '..' not in path.parts, 'root')
    if os.name == 'nt':
        require(len(path.drive)==2 and path.drive[1]==':' and
                all(':' not in part and not part.endswith(('.', ' ')) for part in path.parts[1:]), 'root')
    for ancestor in reversed(path.parents):
        check_component(ancestor, True, label)
    check_component(path, directory, label)
    return path


def validate(rows):
    require(len(rows)==42, 'scope')
    seen = set()
    paths = set()
    identities = {}
    for row in rows:
        name = row['path']
        require(name.isascii() and not any(c in name for c in '\\:\0') and
                all(p not in ('','.','..') and not p.endswith(('.', ' ')) for p in name.split('/')), 'path')
        require(name.casefold() not in paths, 'duplicate path')
        paths.add(name.casefold())
        project = row['project']
        short = project.removeprefix('Yukiori.')
        require(short in EXPECTED and project == 'Yukiori.'+short and name.startswith('obj/'+project+'/'), 'owner')
        key = project,row['document']
        require(key not in seen, 'duplicate document')
        seen.add(key)
        first,dll,pdb = EXPECTED[short]
        leaves = [project+'.GlobalUsings.g.cs','.NETCoreApp,Version=v10.0.AssemblyAttributes.cs',
                  project+'.AssemblyInfo.cs']
        expected = {str(first+i):f'obj/{project}/Release/net10.0/{leaf}' for i,leaf in enumerate(leaves)}
        require(expected.get(key[1])==name, 'document mapping')
        require((row['dllLine'],row['pdbLine']) == (str(dll),str(pdb)), 'published mapping')
        require(row['version']==('3.0.0' if short=='Plugins.Contracts' else '1.0.0'), 'version')
        identity = tuple(row[k] for k in ('dllSha256','pdbSha256','mvid','pdbGuid','pdbStamp'))
        require(identities.setdefault(project,identity)==identity, 'project group')
        require(row['prior']=='record-only' and row['algorithm']=='sha256' and
                row['sha256']==row['pdbDigest'] and row['indexVisiblePoints']=='0', 'record')
    require(len(set(identities.values()))==14, 'identities')


def record_group(groups, key, data):
    require(groups.setdefault(key,data)==data, 'inconsistent group')


def verify(root, manifest):
    guarded(root,True,'root')
    raw = guarded(manifest,False,'table').read_bytes()
    require(digest(raw)==PIN, 'manifest')
    rows = list(csv.DictReader(io.StringIO(raw.decode('utf-8')),delimiter='\t'))
    validate(rows)
    groups = {}
    for row in rows:
        label = row['project']+'#'+row['document']+' '+row['path']
        path = guarded(root/row['path'],False,label)
        data = path.read_bytes()
        require(len(data)==int(row['bytes']) and digest(data)==row['sha256'], 'bytes '+label)
        record_group(groups,row['sha256'],data)
    return dict(projects=len(EXPECTED),documents=len(rows),distinct=len(groups),
                bytes=sum(int(row['bytes']) for row in rows))


if __name__ == '__main__':
    if len(sys.argv)!=3:
        sys.exit('expected absolute BUILD_ROOT and GENERATED_TSV')
    try:
        print(json.dumps(verify(Path(sys.argv[1]),Path(sys.argv[2]))))
    except (ValueError,OSError) as exc:
        sys.exit(str(exc) if isinstance(exc,ValueError) else 'unreadable input')
