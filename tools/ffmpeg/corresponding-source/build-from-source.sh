#!/bin/bash
# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

set -euo pipefail
cd "$(dirname "$0")"
cp -a .cache build-recipes/
cd build-recipes
./makeimage.sh win64 gpl 9.0
python3 - <<'PY'
from pathlib import Path

script_path = Path('build.sh')
content = script_path.read_text(encoding='utf-8')

clone_anchor = "    git clone --filter=blob:none --branch='$GIT_BRANCH' '$FFMPEG_REPO' ffmpeg"
assert content.count(clone_anchor) == 1, 'Expected exact git clone anchor in build-recipes/build.sh'
content = content.replace(
    clone_anchor,
    '    mkdir ffmpeg; tar -xf /ffmpeg-source.tar.gz --strip-components=1 -C ffmpeg',
)

mount_anchor = '-v "$PWD/ffbuild":/ffbuild -v "$BUILD_SCRIPT":/build.sh'
assert content.count(mount_anchor) == 1, 'Expected exact docker volume anchor in build-recipes/build.sh'
content = content.replace(
    mount_anchor,
    mount_anchor + ' -v "$PWD/../ffmpeg-source.tar.gz":/ffmpeg-source.tar.gz:ro',
)

Path('build-exact-source.sh').write_text(content, encoding='utf-8', newline='\n')
PY
chmod +x build-exact-source.sh
bash ./build-exact-source.sh win64 gpl 9.0
