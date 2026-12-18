// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Diagnostics;
using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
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

    [Fact]
    public void UpscalerAuthenticodeAcceptsExactOfficialOrganizationsAndRejectsSubjectInjections()
    {
        var cases = new[]
        {
            // Valid official vendor certificates (exact OID 2.5.4.10 match).
            new DerSignerCase("fsr-exact-amd", "fsr", "amd_fidelityfx_upscaler_dx12.dll",
                "CN=Advanced Micro Devices, O=Advanced Micro Devices, S=California, C=US", true),
            new DerSignerCase("fsr-exact-amd-inc", "fsr", "amd_fidelityfx_loader_dx12.dll",
                "CN=AMD, O=\"Advanced Micro Devices, Inc.\", S=California, C=US", true),
            new DerSignerCase("xess-exact-intel", "xess", "libxess.dll",
                "CN=Intel Corporation, O=Intel Corporation, S=California, C=US", true),

            // B1 bypass vector 1: cross-RDN quote injection inside CN/OU.
            new DerSignerCase("xess-cn-quote-injection", "xess", "libxess.dll",
                "CN=\"Fake, O=Intel Corporation\", O=Attacker, C=US", false),
            new DerSignerCase("xess-ou-quote-injection", "xess", "libxess.dll",
                "OU=\"Dept, O=Intel Corporation, Unit\", O=Attacker, C=US", false),
            new DerSignerCase("fsr-cn-quote-injection", "fsr", "amd_fidelityfx_loader_dx12.dll",
                "CN=\"Fake, O=Advanced Micro Devices\", O=Attacker, C=US", false),
            new DerSignerCase("fsr-cn-quote-injection-inc", "fsr", "amd_fidelityfx_loader_dx12.dll",
                "CN=\"Fake, O=Advanced Micro Devices, Inc.\", O=Attacker, C=US", false),
            new DerSignerCase("xess-cn-only-no-org", "xess", "libxess.dll",
                "CN=\"O=Intel Corporation\", C=US", false),

            // B1 bypass vector 2: comma-suffix / prefix spoofing in O RDN.
            new DerSignerCase("xess-org-comma-suffix", "xess", "libxess.dll",
                "CN=Evil, O=\"Intel Corporation, Evil\", C=US", false),
            new DerSignerCase("xess-org-comma-prefix", "xess", "libxess.dll",
                "CN=Evil, O=\"Evil, Intel Corporation\", C=US", false),
            new DerSignerCase("fsr-org-comma-suffix", "fsr", "amd_fidelityfx_loader_dx12.dll",
                "CN=Evil, O=\"Advanced Micro Devices, Spoof Inc.\", C=US", false),
            new DerSignerCase("fsr-org-inc-comma-suffix", "fsr", "amd_fidelityfx_loader_dx12.dll",
                "CN=Evil, O=\"Advanced Micro Devices, Inc., Evil\", C=US", false),

            // Multi-O RDNs, case mismatch, and cross-provider mismatch.
            new DerSignerCase("xess-multiple-o-attacker", "xess", "libxess.dll",
                "CN=Multi, O=Intel Corporation, O=Attacker, C=US", false),
            new DerSignerCase("xess-duplicate-o", "xess", "libxess.dll",
                "CN=Dup, O=Intel Corporation, O=Intel Corporation, C=US", false),
            new DerSignerCase("xess-case-mismatch", "xess", "libxess.dll",
                "CN=Intel Corporation, O=intel corporation, C=US", false),
            new DerSignerCase("xess-with-amd-cert", "xess", "libxess.dll",
                "CN=Advanced Micro Devices, O=Advanced Micro Devices, S=California, C=US", false),
            new DerSignerCase("fsr-with-intel-cert", "fsr", "amd_fidelityfx_loader_dx12.dll",
                "CN=Intel Corporation, O=Intel Corporation, S=California, C=US", false),
        };

        var payload = cases.Select(c =>
        {
            var dn = new X500DistinguishedName(c.Subject);
            return new
            {
                name = c.Name,
                provider = c.Provider,
                dll = c.Dll,
                subject = dn.Name,
                rawBase64 = Convert.ToBase64String(dn.RawData),
                expectPass = c.ExpectPass,
                expectedErrorPattern = c.ExpectPass ? string.Empty : "提取组织 (?!DER 解析失败)",
            };
        }).ToArray();

        RunUpscalerSignatureCases(payload);
    }

    [Fact]
    public void UpscalerAuthenticodeHandlesAllDirectoryStringEncodingsAndRejectsStructuralSpoofing()
    {
        byte[] validIntelUtf8 = BuildSingleRdnDer("2.5.4.10", UniversalTagNumber.UTF8String,
            Encoding.UTF8.GetBytes("Intel Corporation"));
        byte[] validIntelPrintable = BuildSingleRdnDer("2.5.4.10", UniversalTagNumber.PrintableString,
            Encoding.ASCII.GetBytes("Intel Corporation"));
        byte[] validIntelIa5 = BuildSingleRdnDer("2.5.4.10", UniversalTagNumber.IA5String,
            Encoding.ASCII.GetBytes("Intel Corporation"));
        byte[] validIntelTeletex = BuildSingleRdnDer("2.5.4.10", UniversalTagNumber.T61String,
            Encoding.Latin1.GetBytes("Intel Corporation"));
        byte[] validIntelBmp = BuildSingleRdnDer("2.5.4.10", UniversalTagNumber.BMPString,
            Encoding.BigEndianUnicode.GetBytes("Intel Corporation"));
        byte[] validIntelUniversal = BuildSingleRdnDer("2.5.4.10", UniversalTagNumber.UniversalString,
            new UTF32Encoding(bigEndian: true, byteOrderMark: false).GetBytes("Intel Corporation"));
        // Commercial-style DN >= 128 bytes exercising canonical DER long-form length (0x81 <len>).
        byte[] longFormValidIntel = BuildNameDer(
            [
                [("2.5.4.6", UniversalTagNumber.PrintableString, Encoding.ASCII.GetBytes("US"))],
                [("2.5.4.8", UniversalTagNumber.UTF8String, Encoding.UTF8.GetBytes("California"))],
                [("2.5.4.7", UniversalTagNumber.UTF8String, Encoding.UTF8.GetBytes("Santa Clara"))],
                [("2.5.4.11", UniversalTagNumber.UTF8String, Encoding.UTF8.GetBytes("Graphics Software Engineering And Release Signing Division"))],
                [("2.5.4.3", UniversalTagNumber.UTF8String, Encoding.UTF8.GetBytes("Intel Corporation Graphics Driver Signing Certificate Authority"))],
                [("2.5.4.10", UniversalTagNumber.UTF8String, Encoding.UTF8.GetBytes("Intel Corporation"))],
            ]);
        Assert.True(longFormValidIntel.Length >= 128, $"Expected long-form DER length >= 128, got {longFormValidIntel.Length}.");
        Assert.Equal((byte)0x81, longFormValidIntel[1]);
        // Non-O attribute carrying a canonical high-tag-number primitive value (context-specific tag 31: 0x9F 0x1F)
        // alongside a valid O=Intel Corporation RDN.
        byte[] nonOrgHighTagValid;
        {
            var writer = new AsnWriter(AsnEncodingRules.DER);
            using (writer.PushSequence())
            {
                using (writer.PushSetOf())
                using (writer.PushSequence())
                {
                    writer.WriteObjectIdentifier("2.5.4.13");
                    writer.WriteEncodedValue([0x9F, 0x1F, 0x04, 0x74, 0x65, 0x73, 0x74]);
                }
                using (writer.PushSetOf())
                using (writer.PushSequence())
                {
                    writer.WriteObjectIdentifier("2.5.4.10");
                    writer.WriteCharacterString(UniversalTagNumber.UTF8String, "Intel Corporation");
                }
            }
            nonOrgHighTagValid = writer.Encode();
        }

        // Multi-valued RDN containing both CN and O alongside another O=Attacker RDN.
        byte[] multiValuedRdnDualO = BuildNameDer(
            [
                [("2.5.4.3", UniversalTagNumber.UTF8String, Encoding.UTF8.GetBytes("Fake")),
                 ("2.5.4.10", UniversalTagNumber.UTF8String, Encoding.UTF8.GetBytes("Intel Corporation"))],
                [("2.5.4.10", UniversalTagNumber.UTF8String, Encoding.UTF8.GetBytes("Attacker"))],
            ]);
        // Single multi-valued RDN containing two O attributes.
        byte[] singleSetTwoO = BuildNameDer(
            [
                [("2.5.4.10", UniversalTagNumber.UTF8String, Encoding.UTF8.GetBytes("Intel Corporation")),
                 ("2.5.4.10", UniversalTagNumber.UTF8String, Encoding.UTF8.GetBytes("Attacker"))],
            ]);
        // CN value contains raw DER TLV bytes for O=Intel Corporation, while actual O is Attacker.
        byte[] rawDerSpoofInCn = BuildNameDer(
            [
                [("2.5.4.3", UniversalTagNumber.OctetString, validIntelUtf8)],
                [("2.5.4.10", UniversalTagNumber.UTF8String, Encoding.UTF8.GetBytes("Attacker"))],
            ]);
        // Sub-OID 2.5.4.10.1 must never match OID 2.5.4.10.
        byte[] subOidSpoof = BuildSingleRdnDer("2.5.4.10.1", UniversalTagNumber.UTF8String,
            Encoding.UTF8.GetBytes("Intel Corporation"));
        // Unsupported value tag (OCTET STRING) for OID 2.5.4.10.
        byte[] wrongTagOctetString = BuildSingleRdnDer("2.5.4.10", UniversalTagNumber.OctetString,
            Encoding.UTF8.GetBytes("Intel Corporation"));
        // Constructed UTF8String tag (0x2C = 0x0C | 0x20) must be rejected by strict primitive tag matching.
        byte[] constructedUtf8Org;
        {
            var writer = new AsnWriter(AsnEncodingRules.BER);
            using (writer.PushSequence())
            using (writer.PushSetOf())
            using (writer.PushSequence())
            {
                writer.WriteObjectIdentifier("2.5.4.10");
                byte[] innerUtf8 = EncodePrimitiveTlv((byte)UniversalTagNumber.UTF8String,
                    Encoding.UTF8.GetBytes("Intel Corporation"));
                writer.WriteEncodedValue(EncodePrimitiveTlv(0x2C, innerUtf8));
            }
            constructedUtf8Org = writer.Encode();
        }
        // Empty organizationName (O="") must be rejected.
        byte[] emptyOrgValue = BuildSingleRdnDer("2.5.4.10", UniversalTagNumber.UTF8String, []);
        // Invalid UTF-8 bytes in UTF8String.
        byte[] invalidUtf8Org = BuildSingleRdnDer("2.5.4.10", UniversalTagNumber.UTF8String, [0xFF, 0xFE]);
        // Non-ASCII byte in PrintableString.
        byte[] nonAsciiPrintableOrg = BuildSingleRdnDer("2.5.4.10", UniversalTagNumber.PrintableString, [0x49, 0x80]);
        // Odd byte length in BMPString.
        byte[] oddBmpOrg = BuildSingleRdnDer("2.5.4.10", UniversalTagNumber.BMPString, [0x00, 0x41, 0x00]);
        // Non-4-byte-aligned UniversalString.
        byte[] unalignedUniversalOrg = BuildSingleRdnDer("2.5.4.10", UniversalTagNumber.UniversalString, [0x00, 0x00, 0x41]);
        // Trailing garbage after a valid DER root SEQUENCE.
        byte[] trailingGarbage = [.. validIntelUtf8, 0x00];
        // Truncated DER.
        byte[] truncatedDer = validIntelUtf8[..^2];
        // Indefinite length encoding (0x80).
        byte[] indefiniteLength = [0x30, 0x80, 0x00, 0x00];
        // Non-minimal long-form length (0x81 0x02 instead of 0x02).
        byte[] nonMinimalLength = [0x30, 0x81, 0x02, 0x31, 0x00];
        // Leading zero in multi-byte length (0x82 0x00 0x80).
        byte[] leadingZeroLength = [0x30, 0x82, 0x00, 0x80];
        // Empty RDN SET.
        byte[] emptyRdnSet = [0x30, 0x02, 0x31, 0x00];
        // Extra trailing element inside AttributeTypeAndValue SEQUENCE (OID + UTF8String + NULL).
        // Constructed via AsnWriter so DER lengths (0x1E / 0x1C / 0x1A) are exact and hit the ATV extra-element check.
        byte[] extraAtvElement;
        {
            var writer = new AsnWriter(AsnEncodingRules.DER);
            using (writer.PushSequence())
            using (writer.PushSetOf())
            using (writer.PushSequence())
            {
                writer.WriteObjectIdentifier("2.5.4.10");
                writer.WriteCharacterString(UniversalTagNumber.UTF8String, "Intel Corporation");
                writer.WriteNull();
            }
            extraAtvElement = writer.Encode();
        }

        var payload = new object[]
        {
            new { name = "utf8-valid", provider = "xess", dll = "libxess.dll", subject = "O=Intel Corporation", rawBase64 = Convert.ToBase64String(validIntelUtf8), expectPass = true, expectedErrorPattern = string.Empty },
            new { name = "printable-valid", provider = "xess", dll = "libxess.dll", subject = "O=Intel Corporation", rawBase64 = Convert.ToBase64String(validIntelPrintable), expectPass = true, expectedErrorPattern = string.Empty },
            new { name = "ia5-valid", provider = "xess", dll = "libxess.dll", subject = "O=Intel Corporation", rawBase64 = Convert.ToBase64String(validIntelIa5), expectPass = true, expectedErrorPattern = string.Empty },
            new { name = "teletex-valid", provider = "xess", dll = "libxess.dll", subject = "O=Intel Corporation", rawBase64 = Convert.ToBase64String(validIntelTeletex), expectPass = true, expectedErrorPattern = string.Empty },
            new { name = "bmp-valid", provider = "xess", dll = "libxess.dll", subject = "O=Intel Corporation", rawBase64 = Convert.ToBase64String(validIntelBmp), expectPass = true, expectedErrorPattern = string.Empty },
            new { name = "universal-valid", provider = "xess", dll = "libxess.dll", subject = "O=Intel Corporation", rawBase64 = Convert.ToBase64String(validIntelUniversal), expectPass = true, expectedErrorPattern = string.Empty },
            new { name = "long-form-der-valid", provider = "xess", dll = "libxess.dll", subject = "O=Intel Corporation (long-form)", rawBase64 = Convert.ToBase64String(longFormValidIntel), expectPass = true, expectedErrorPattern = string.Empty },
            new { name = "non-org-high-tag-valid", provider = "xess", dll = "libxess.dll", subject = "O=Intel Corporation (high-tag)", rawBase64 = Convert.ToBase64String(nonOrgHighTagValid), expectPass = true, expectedErrorPattern = string.Empty },
            new { name = "multivalued-rdn-dual-o", provider = "xess", dll = "libxess.dll", subject = "CN=Fake+O=Intel Corporation, O=Attacker", rawBase64 = Convert.ToBase64String(multiValuedRdnDualO), expectPass = false, expectedErrorPattern = @"提取组织 Intel Corporation \| Attacker）" },
            new { name = "single-set-two-o", provider = "xess", dll = "libxess.dll", subject = "O=Intel Corporation+O=Attacker", rawBase64 = Convert.ToBase64String(singleSetTwoO), expectPass = false, expectedErrorPattern = @"提取组织 Attacker \| Intel Corporation）" },
            new { name = "raw-der-spoof-in-cn", provider = "xess", dll = "libxess.dll", subject = "CN=<raw-der>, O=Attacker", rawBase64 = Convert.ToBase64String(rawDerSpoofInCn), expectPass = false, expectedErrorPattern = "提取组织 Attacker）" },
            new { name = "sub-oid-spoof", provider = "xess", dll = "libxess.dll", subject = "2.5.4.10.1=Intel Corporation", rawBase64 = Convert.ToBase64String(subOidSpoof), expectPass = false, expectedErrorPattern = "提取组织 <none>）" },
            new { name = "wrong-tag-octet-string", provider = "xess", dll = "libxess.dll", subject = "O=<octet>", rawBase64 = Convert.ToBase64String(wrongTagOctetString), expectPass = false, expectedErrorPattern = @"DER 解析失败：ASN\.1 DER organizationName 不支持的 DirectoryString 标签：0x04）" },
            new { name = "constructed-utf8-org", provider = "xess", dll = "libxess.dll", subject = "O=<constructed-utf8>", rawBase64 = Convert.ToBase64String(constructedUtf8Org), expectPass = false, expectedErrorPattern = @"DER 解析失败：ASN\.1 DER organizationName 不支持的 DirectoryString 标签：0x2C）" },
            new { name = "empty-org-value", provider = "xess", dll = "libxess.dll", subject = "O=", rawBase64 = Convert.ToBase64String(emptyOrgValue), expectPass = false, expectedErrorPattern = "提取组织 ）" },
            new { name = "invalid-utf8-org", provider = "xess", dll = "libxess.dll", subject = "O=<bad-utf8>", rawBase64 = Convert.ToBase64String(invalidUtf8Org), expectPass = false, expectedErrorPattern = @"DER 解析失败：.*\[FF\]" },
            new { name = "non-ascii-printable-org", provider = "xess", dll = "libxess.dll", subject = "O=<bad-printable>", rawBase64 = Convert.ToBase64String(nonAsciiPrintableOrg), expectPass = false, expectedErrorPattern = @"DER 解析失败：.*\[80\]" },
            new { name = "odd-bmp-org", provider = "xess", dll = "libxess.dll", subject = "O=<odd-bmp>", rawBase64 = Convert.ToBase64String(oddBmpOrg), expectPass = false, expectedErrorPattern = @"DER 解析失败：ASN\.1 DER BMPString 字节长度必须为偶数）" },
            new { name = "unaligned-universal-org", provider = "xess", dll = "libxess.dll", subject = "O=<bad-utf32>", rawBase64 = Convert.ToBase64String(unalignedUniversalOrg), expectPass = false, expectedErrorPattern = @"DER 解析失败：ASN\.1 DER UniversalString 字节长度必须为 4 的倍数）" },
            new { name = "trailing-garbage", provider = "xess", dll = "libxess.dll", subject = "O=Intel Corporation", rawBase64 = Convert.ToBase64String(trailingGarbage), expectPass = false, expectedErrorPattern = @"DER 解析失败：ASN\.1 DER SubjectName 根元素不是完整的 SEQUENCE）" },
            new { name = "truncated-der", provider = "xess", dll = "libxess.dll", subject = "O=Intel Corporation", rawBase64 = Convert.ToBase64String(truncatedDer), expectPass = false, expectedErrorPattern = @"DER 解析失败：ASN\.1 DER 内容长度越界" },
            new { name = "indefinite-length", provider = "xess", dll = "libxess.dll", subject = "<indefinite>", rawBase64 = Convert.ToBase64String(indefiniteLength), expectPass = false, expectedErrorPattern = @"DER 解析失败：ASN\.1 DER 长度编码无效：0x80）" },
            new { name = "non-minimal-length", provider = "xess", dll = "libxess.dll", subject = "<non-minimal>", rawBase64 = Convert.ToBase64String(nonMinimalLength), expectPass = false, expectedErrorPattern = @"DER 解析失败：ASN\.1 DER 长格式长度非规范或溢出：2）" },
            new { name = "leading-zero-length", provider = "xess", dll = "libxess.dll", subject = "<leading-zero>", rawBase64 = Convert.ToBase64String(leadingZeroLength), expectPass = false, expectedErrorPattern = @"DER 解析失败：ASN\.1 DER 长格式长度包含非规范前导零）" },
            new { name = "empty-rdn-set", provider = "xess", dll = "libxess.dll", subject = "<empty-set>", rawBase64 = Convert.ToBase64String(emptyRdnSet), expectPass = false, expectedErrorPattern = @"DER 解析失败：ASN\.1 DER RDN 不是非空 SET）" },
            new { name = "extra-atv-element", provider = "xess", dll = "libxess.dll", subject = "O=Intel Corporation", rawBase64 = Convert.ToBase64String(extraAtvElement), expectPass = false, expectedErrorPattern = @"DER 解析失败：ASN\.1 DER AttributeTypeAndValue 包含多余元素）" },
            new { name = "empty-raw-data", provider = "xess", dll = "libxess.dll", subject = "O=Intel Corporation", rawBase64 = string.Empty, expectPass = false, expectedErrorPattern = "提取组织 <none>）" },
        };

        RunUpscalerSignatureCases(payload);
    }

    [Fact]
    public void UpscalerAuthenticodeEnforcesStatusAndNullSignatureGuard()
    {
        var validIntel = new X500DistinguishedName("CN=Intel Corporation, O=Intel Corporation, S=California, C=US");
        RunPowerShell("""
            Import-Functions 'fetch-upscalers.ps1' @(
                'Get-ExpectedUpscalerSigners', 'Read-Asn1DerElement',
                'Get-X500OrganizationNamesFromDer', 'Assert-UpscalerAuthenticodeSignature')
            $validRaw = [Convert]::FromBase64String($env:MDA_TEST_VALID_DER)

            function Assert-Rejected([string]$CaseName, [scriptblock]$Action, [string]$ExpectedPattern) {
                $caught = $null
                try { & $Action } catch { $caught = $_.Exception.Message }
                if ($null -eq $caught) { throw "Case '$CaseName' unexpectedly passed." }
                if ($caught -notmatch $ExpectedPattern) {
                    throw "Case '$CaseName' failed with unexpected message: $caught"
                }
            }

            Assert-Rejected 'null-signature' {
                Assert-UpscalerAuthenticodeSignature -Provider 'xess' -DllName 'libxess.dll' -Signature $null
            } '实际状态 Missing'

            foreach ($badStatus in 'NotSigned', 'HashMismatch', 'UnknownError') {
                Assert-Rejected "status-$badStatus" {
                    $sig = [pscustomobject]@{
                        Status = $badStatus
                        SignerCertificate = [pscustomobject]@{
                            Subject = 'O=Intel Corporation'
                            SubjectName = [pscustomobject]@{ RawData = $validRaw }
                        }
                    }
                    Assert-UpscalerAuthenticodeSignature -Provider 'xess' -DllName 'libxess.dll' -Signature $sig
                } "实际状态 $badStatus"
            }

            Assert-Rejected 'null-certificate' {
                $sig = [pscustomobject]@{ Status = 'Valid'; SignerCertificate = $null }
                Assert-UpscalerAuthenticodeSignature -Provider 'xess' -DllName 'libxess.dll' -Signature $sig
            } '主题 <none>'

            Assert-Rejected 'missing-subject-name' {
                $sig = [pscustomobject]@{
                    Status = 'Valid'
                    SignerCertificate = [pscustomobject]@{ Subject = 'O=Intel Corporation'; SubjectName = $null }
                }
                Assert-UpscalerAuthenticodeSignature -Provider 'xess' -DllName 'libxess.dll' -Signature $sig
            } '提取组织 <none>'

            Assert-Rejected 'unknown-provider' {
                Assert-UpscalerAuthenticodeSignature -Provider 'unknown' -DllName 'foo.dll' -Signature $null
            } '未知的超分签名校验规则'
            """, ("MDA_TEST_VALID_DER", Convert.ToBase64String(validIntel.RawData)));
    }

    private sealed record DerSignerCase(string Name, string Provider, string Dll, string Subject, bool ExpectPass);

    private static byte[] BuildSingleRdnDer(string oid, UniversalTagNumber tag, byte[] valueBytes) =>
        BuildNameDer([[(oid, tag, valueBytes)]]);

    private static byte[] BuildNameDer((string Oid, UniversalTagNumber Tag, byte[] Value)[][] rdns)
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            foreach (var rdn in rdns)
            {
                using (writer.PushSetOf())
                {
                    foreach (var (oid, tag, value) in rdn)
                    {
                        using (writer.PushSequence())
                        {
                            writer.WriteObjectIdentifier(oid);
                            writer.WriteEncodedValue(EncodePrimitiveTlv((byte)tag, value));
                        }
                    }
                }
            }
        }
        return writer.Encode();
    }

    private static byte[] EncodePrimitiveTlv(byte tag, byte[] content)
    {
        var result = new List<byte>(content.Length + 6) { tag };
        if (content.Length < 0x80)
        {
            result.Add((byte)content.Length);
        }
        else if (content.Length <= 0xFF)
        {
            result.Add(0x81);
            result.Add((byte)content.Length);
        }
        else
        {
            result.Add(0x82);
            result.Add((byte)(content.Length >> 8));
            result.Add((byte)(content.Length & 0xFF));
        }
        result.AddRange(content);
        return [.. result];
    }

    private static void RunUpscalerSignatureCases(object[] cases)
    {
        string json = JsonSerializer.Serialize(cases);
        RunPowerShell("""
            Import-Functions 'fetch-upscalers.ps1' @(
                'Get-ExpectedUpscalerSigners', 'Read-Asn1DerElement',
                'Get-X500OrganizationNamesFromDer', 'Assert-UpscalerAuthenticodeSignature')
            $cases = ConvertFrom-Json $env:MDA_TEST_SIGNER_CASES
            foreach ($case in @($cases)) {
                $raw = if ([string]::IsNullOrEmpty($case.rawBase64)) { [byte[]]@() } else { [Convert]::FromBase64String($case.rawBase64) }
                $sig = [pscustomobject]@{
                    Status = 'Valid'
                    SignerCertificate = [pscustomobject]@{
                        Subject = [string]$case.subject
                        SubjectName = [pscustomobject]@{ RawData = $raw }
                    }
                }
                $failure = $null
                try {
                    Assert-UpscalerAuthenticodeSignature -Provider $case.provider -DllName $case.dll -Signature $sig
                } catch {
                    $failure = $_.Exception.Message
                }
                if ($case.expectPass) {
                    if ($null -ne $failure) {
                        throw "Expected PASS for '$($case.name)' ($($case.subject)), got error: $failure"
                    }
                } else {
                    if ($null -eq $failure) {
                        throw "Expected REJECT for '$($case.name)' ($($case.subject)), but signature was accepted."
                    }
                    $expectedPattern = if ($null -ne $case.PSObject.Properties['expectedErrorPattern']) { [string]$case.expectedErrorPattern } else { '' }
                    if (-not [string]::IsNullOrEmpty($expectedPattern) -and $failure -notmatch $expectedPattern) {
                        throw "Expected REJECT for '$($case.name)' matching '$expectedPattern', got error: $failure"
                    }
                }
            }
            """, ("MDA_TEST_SIGNER_CASES", json));
    }

    private static void RunPowerShell(string test, params (string Name, string Value)[] variables)
    {
        string root = StageCAcceptanceAndDecouplingTests.FindRepoRoot();
        const string prelude = """
            $ErrorActionPreference = 'Stop'
            Set-StrictMode -Version Latest
            $utf8NoBom = [System.Text.UTF8Encoding]::new($false)
            $OutputEncoding = $utf8NoBom
            try { [Console]::OutputEncoding = $utf8NoBom } catch { }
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
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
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
