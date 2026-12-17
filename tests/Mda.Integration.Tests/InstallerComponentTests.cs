// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class InstallerComponentTests
{
    private const string HostDll = "classic-host/Mda.ViewOutput.D3D9.Compatibility.dll";

    [Theory]
    [InlineData(true, HostDll, false)]
    [InlineData(false, HostDll, true)]
    [InlineData(false, "tools/classic/classic-runtime.json", true)]
    [InlineData(false, "Mda.App.dll", false)]
    [InlineData(true, "Mda.App.exe", false)]
    [InlineData(true, "Mmd.Modern.App.exe", true)]
    [InlineData(false, "Mmd.Modern.App.dll", true)]
    [InlineData(false, "Mmd.Modern.App.runtimeconfig.json", true)]
    [InlineData(true, "Mmd.Modern.App.deps.json", true)]
    public void PackageEditorSelectsPublishFilesByComponent(bool full, string relative, bool excluded)
    {
        RunPowerShell("""
            Import-Functions 'package-editor.ps1' @('Test-ExcludedPublishFile')
            $includeClassic = $env:MDA_TEST_FULL -eq 'true'
            $actual = Test-ExcludedPublishFile $env:MDA_TEST_RELATIVE
            if ($actual -ne ($env:MDA_TEST_EXCLUDED -eq 'true')) {
                throw "Incorrect packaging selection: full=$includeClassic, path=$env:MDA_TEST_RELATIVE, excluded=$actual"
            }
            """, ("MDA_TEST_FULL", full ? "true" : "false"),
            ("MDA_TEST_RELATIVE", relative), ("MDA_TEST_EXCLUDED", excluded ? "true" : "false"));
    }

    [Theory]
    [InlineData(false, true, true, true)]
    [InlineData(false, false, false, true)]
    [InlineData(true, true, false, true)]
    [InlineData(true, true, true, true)]
    [InlineData(false, false, false, false)]
    public void InstallationVerifierChecksSelectedComponentAndRequiresAllClassicHostFiles(
        bool classicSelected, bool classicPackaged, bool hostPackaged, bool noticePackaged)
    {
        string install = Path.Combine(Path.GetTempPath(), "mda-components-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(install);
        try
        {
            string[] shared =
            [
                "Mda.App.exe", "Mda.App.dll", "Mda.App.runtimeconfig.json",
                "Mda.App.deps.json", "coreclr.dll", "hostfxr.dll", "hostpolicy.dll", "System.Private.CoreLib.dll",
                "Yukiori.Rendering.D3D12.dll", "Yukiori.ViewOutput.D3D12.dll", "mmd_bullet.dll", "mmd_bullet_soft.dll",
                "mmd_mikktspace.dll", "libSkiaSharp.dll", "libHarfBuzzSharp.dll", "av_libglesv2.dll",
                "tools/dxc/dxc.exe", "tools/dxc/dxcompiler.dll", "tools/ffmpeg/ffmpeg.exe", "tools/ffmpeg/ffprobe.exe",
                "plugins/mda.style.star-rail/Mda.StylePlugin.StarRail.dll",
                "plugins/mda.style.star-rail/Mda.StylePlugin.StarRail.deps.json", "plugins/mda.style.star-rail/mda-plugin.json",
                "plugins/mda.style.wuthering-waves/Mda.StylePlugin.WutheringWaves.dll",
                "plugins/mda.style.wuthering-waves/Mda.StylePlugin.WutheringWaves.deps.json", "plugins/mda.style.wuthering-waves/mda-plugin.json",
                "plugins/mda.style.endfield/Mda.StylePlugin.Endfield.dll",
                "plugins/mda.style.endfield/Mda.StylePlugin.Endfield.deps.json", "plugins/mda.style.endfield/mda-plugin.json",
            ];
            const string notice = "licenses/source/src/Yukiori.Formats/LICENSE.MikuDanceStudio.txt";
            string[] classicRuntime =
            [
                "classic-runtime.json", "Mda.D3D9.Compatibility.dll", "d3dx9_43.dll", "d3dcompiler_43.dll",
                "provenance.json", "licenses/Microsoft.DXSDK.D3DX/LICENSE.txt", "licenses/Microsoft.DXSDK.D3DX/NOTICE.md",
                "licenses/Microsoft.DXSDK.D3DX/README.md", "licenses/Microsoft.DXSDK.D3DX/Microsoft.DXSDK.D3DX.nuspec",
                "licenses/MikuDanceStudio/LICENSE",
            ];
            string[] host =
            [
                HostDll, "classic-host/Mda.ViewOutput.D3D9.Compatibility.deps.json",
                "classic-host/Mda.Rendering.D3D9.Compatibility.dll",
            ];
            var manifestFiles = new List<object>();
            foreach (string path in shared)
                Add(path, installed: true);
            if (noticePackaged) Add(notice, installed: true);
            if (classicPackaged)
                foreach (string path in classicRuntime)
                    Add("tools/classic/" + path, installed: classicSelected);
            // Model a broken Full package whose manifest omits the whole host, or a valid Full
            // package installed with Classic deselected, where the manifest still lists the host.
            if (hostPackaged)
                foreach (string path in host)
                    Add(path, installed: classicSelected);
            File.WriteAllText(Path.Combine(install, "package-manifest.json"),
                JsonSerializer.Serialize(new { schemaVersion = 1, product = "MDA", version = "1.0.0",
                    selfContained = true, runtime = "win-x64", classicComponentIncluded = classicPackaged, files = manifestFiles }));

            RunPowerShell("""
                Import-Functions 'verify-editor-installation.ps1' @(
                    'Assert-InstalledPayload', 'Get-FileIdentity', 'Test-ChildPath', 'Test-SamePath', 'ConvertTo-NormalizedVersion')
                $taskInstall = $env:MDA_TEST_INSTALL
                $selected = $env:MDA_TEST_FULL -eq 'true'
                $failure = $null
                try { $null = Assert-InstalledPayload '1.0.0' $selected } catch { $failure = $_ }
                if ($env:MDA_TEST_EXPECTED_ERROR) {
                    if ($null -eq $failure -or "$failure" -notlike $env:MDA_TEST_EXPECTED_ERROR) {
                        throw "Expected error matching $env:MDA_TEST_EXPECTED_ERROR; got: $failure"
                    }
                } elseif ($null -ne $failure) {
                    throw "Installing Modern from a Full package must not require Classic files: $failure"
                }
                """, ("MDA_TEST_INSTALL", install), ("MDA_TEST_FULL", classicSelected ? "true" : "false"),
                ("MDA_TEST_EXPECTED_ERROR", classicPackaged && !hostPackaged ? "*classic-host/*" : !noticePackaged ? $"*{notice}*" : ""));

            void Add(string path, bool installed)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(path);
                manifestFiles.Add(new { path, bytes = bytes.Length, sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant() });
                if (!installed) return;
                string destination = Path.Combine(install, path);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.WriteAllBytes(destination, bytes);
            }
        }
        finally { Directory.Delete(install, recursive: true); }
    }

    private static void RunPowerShell(string test, params (string Name, string Value)[] variables)
    {
        string root = StageCAcceptanceAndDecouplingTests.FindRepoRoot();
        const string prelude = """
            $ErrorActionPreference = 'Stop'
            Set-StrictMode -Version Latest
            $scripts = Join-Path $env:MDA_TEST_REPO 'scripts'
            $shared = Join-Path $scripts 'installer-components.ps1'
            if (Test-Path -LiteralPath $shared) { . $shared }
            function Import-Functions([string]$File, [string[]]$Names) {
                $path = Join-Path $scripts $File
                $tokens = $errors = $null
                $ast = [System.Management.Automation.Language.Parser]::ParseFile($path, [ref]$tokens, [ref]$errors)
                if ($errors.Count -ne 0) { throw ($errors | Out-String) }
                foreach ($name in $Names) {
                    $definition = $ast.Find({ param($node)
                        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name
                    }, $false)
                    if ($null -eq $definition) { throw "Required production function not found: $name" }
                    . ([scriptblock]::Create(($definition.Extent.Text -replace '^function ', 'function script:')))
                }
            }
            """;
        var start = new ProcessStartInfo("powershell")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            CreateNoWindow = true, WorkingDirectory = root,
        };
        start.Environment.Remove("PSModulePath");
        start.Environment["MDA_TEST_REPO"] = root;
        foreach (var (name, value) in variables) start.Environment[name] = value;
        foreach (string arg in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-EncodedCommand",
            Convert.ToBase64String(Encoding.Unicode.GetBytes(prelude + "\n" + test)) })
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        bool exited = process.WaitForExit(120_000);
        if (!exited)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
        }
        Assert.True(exited, "Component verification timed out.");
        Assert.True(process.ExitCode == 0, output.GetAwaiter().GetResult() + error.GetAwaiter().GetResult());
    }
}
