# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

"""Shared process boundary for the local packer and the standalone Windows consumer."""
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
from xml.sax.saxutils import quoteattr


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def read(path):
    # Do not let a repeated JSON key hide another restore source or cache.
    def unique(pairs):
        data = dict(pairs)
        require(len(data) == len(pairs), "duplicate JSON key in SDK manifest")
        return data

    return json.loads(path.read_bytes(), object_pairs_hook=unique)


def save(path, data):
    path.write_text(json.dumps(data, indent=2, sort_keys=True) + "\n", encoding="utf-8")


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


class Dotnet:
    def __init__(self, root, feed):
        self.root = root.resolve()
        self.root.mkdir(parents=True)
        self.feed = feed.resolve()
        self.packages = self.root / "packages"
        self.packages.mkdir()
        self.config = self.root / "offline.config"
        self.config.write_text('<configuration><packageSources><clear/><add key="local" value='
                               + quoteattr(str(self.feed)) + '/></packageSources><fallbackPackageFolders>'
                               '<clear/></fallbackPackageFolders></configuration>', encoding="utf-8")
        self.exe = Path(shutil.which("dotnet.exe")).resolve()
        system = Path(os.environ["SystemRoot"])
        # Do not inherit development search paths, startup hooks, shader overrides or NuGet plugins.
        self.env = dict(SystemRoot=str(system), WINDIR=str(system), COMSPEC=str(system / "System32/cmd.exe"),
                        PATH=os.pathsep.join(map(str, (self.exe.parent, system / "System32", system))),
                        ModernCacheRoot=str(self.root), NUGET_PACKAGES=str(self.packages),
                        DOTNET_ROOT=str(self.exe.parent), DOTNET_ROOT_X64=str(self.exe.parent),
                        DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_NOLOGO="1", DOTNET_CLI_UI_LANGUAGE="en-US",
                        DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE="1", DOTNET_GENERATE_ASPNET_CERTIFICATE="false",
                        DOTNET_ADD_GLOBAL_TOOLS_TO_PATH="0", DOTNET_CLI_USE_MSBUILD_SERVER="0",
                        MSBUILDDISABLENODEREUSE="1", MSBUILDENABLEWORKLOADRESOLVER="false",
                        NUGET_CERT_REVOCATION_MODE="offline")
        for key in ("ProgramFiles(x86)", "ProgramFiles", "ProgramData", "TEMP", "TMP", "HOME", "USERPROFILE",
                    "LOCALAPPDATA", "APPDATA", "DOTNET_CLI_HOME",
                    "NUGET_HTTP_CACHE_PATH", "NUGET_PLUGINS_CACHE_PATH", "NUGET_SCRATCH",
                    "MMD_DXC_CACHE", "MMD_DLSS_LOG_DIRECTORY"):
            folder = self.root / key
            folder.mkdir()
            self.env[key] = str(folder)

    def run(self, cwd, *args, expected=0):
        result = subprocess.run([self.exe, *args], cwd=cwd, env=self.env, stdout=subprocess.PIPE,
                                stderr=subprocess.STDOUT, encoding="utf-8")
        with (self.root / "commands.log").open("a", encoding="utf-8") as log:
            print(cwd, ">", subprocess.list2cmdline([self.exe, *args]), "exit", result.returncode,
                  result.stdout, file=log, sep="\n")
        require(result.returncode == expected, f"{args[0]} exit {result.returncode}\n{result.stdout}")
        return result.stdout

    def restore(self, cwd, project, *, locked=False, expected=0):
        if not locked:
            require(not any(self.packages.iterdir()), "consumer package cache must be empty")
        return self.run(cwd, "restore", project, *(["--locked-mode"] if locked else []),
                        "--configfile", self.config, "--source", self.feed, "--packages", self.packages,
                        "--no-http-cache", "--disable-build-servers", "-p:NuGetAudit=false",
                        "-p:RestoreFallbackFolders=", "-p:DisableImplicitNuGetFallbackFolder=true",
                        "-p:DisableImplicitLibraryPacksFolder=true", expected=expected)

    def build(self, cwd, project, *args, pack=False):
        self.run(cwd, "pack" if pack else "build", project, "-c", "Release", "--no-restore",
                 "--disable-build-servers", "-p:DebugType=none", "-p:UseSharedCompilation=false", *args)
