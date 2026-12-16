#!/usr/bin/env python3
# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

"""List the texture format strings effects declare in their annotations."""
import argparse
import collections
import pathlib
import re

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("corpus_directory", help="directory containing effect files")
args = parser.parse_args()
root = pathlib.Path(args.corpus_directory)
if not args.corpus_directory or not root.is_dir():
    parser.error(f"corpus directory not found: {args.corpus_directory!r}")

pattern = re.compile(r'string\s+Format\s*=\s*"([^"]+)"')
values = collections.Counter()
for path in root.rglob("*"):
    if path.suffix.lower() not in {".fx", ".fxsub", ".fxm", ".fxh"}:
        continue
    text = path.read_bytes().decode("cp932", "replace")
    for match in pattern.finditer(text):
        values[match.group(1)] += 1
for name, count in values.most_common():
    print(f"{count:4d}  {name}")
