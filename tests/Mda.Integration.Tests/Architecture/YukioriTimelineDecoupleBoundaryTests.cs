// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace Mda.Integration.Tests.Architecture;

public sealed class YukioriTimelineDecoupleBoundaryTests
{
    private static string ApplicationRoot =>
        Path.Combine(StageCAcceptanceAndDecouplingTests.FindRepoRoot(), "src", "Yukiori.Application");

    [Fact]
    public void C07_LightParentsRuntimeFileDoesNotDeclareOrReferenceSceneProjectSession()
    {
        string lightParentsCode = StripCommentsAndStrings(File.ReadAllText(Path.Combine(ApplicationRoot, "SceneAnimationSession.LightParents.cs")));
        AssertNoIdentifier(lightParentsCode, "SceneAnimationSession.LightParents.cs", "SceneProjectSession");

        string projectLightingCode = StripCommentsAndStrings(File.ReadAllText(Path.Combine(ApplicationRoot, "SceneProjectSession.Lighting.cs")));
        AssertHasIdentifier(projectLightingCode, "SceneProjectSession.Lighting.cs", "SceneProjectSession");
        AssertHasIdentifier(projectLightingCode, "SceneProjectSession.Lighting.cs", "ResolveLightParentTransform");
    }

    [Fact]
    public void C09_VmdSceneTracksAndSnapshotHaveNoMotionEditingReverseDependencies()
    {
        foreach (string relative in new[] { "VmdSceneTracks.cs", "VmdMotionSnapshot.cs" })
        {
            string code = StripCommentsAndStrings(File.ReadAllText(Path.Combine(ApplicationRoot, relative)));
            AssertNoIdentifier(code, relative, "MotionEditor", "SceneTrackEditor", "MotionEditing");
        }
    }

    [Fact]
    public void C10_OfflineFrameRunnerCoreDoesNotReferenceSceneProjectSession()
    {
        string runnerCode = StripCommentsAndStrings(File.ReadAllText(Path.Combine(ApplicationRoot, "OfflineFrameRunner.cs")));
        AssertNoIdentifier(runnerCode, "OfflineFrameRunner.cs", "SceneProjectSession", "RunProjectAsync");

        string bridgeCode = StripCommentsAndStrings(File.ReadAllText(Path.Combine(ApplicationRoot, "OfflineProjectFrameRunner.cs")));
        AssertHasIdentifier(bridgeCode, "OfflineProjectFrameRunner.cs", "OfflineFrameRunner");
        AssertHasIdentifier(bridgeCode, "OfflineProjectFrameRunner.cs", "RunProjectAsync");
        AssertHasIdentifier(bridgeCode, "OfflineProjectFrameRunner.cs", "SceneProjectSession");
    }

    [Fact]
    public void C11_SceneMotionDetachmentLivesInNeutralRuntimeFileWithoutEditorTypes()
    {
        string detachmentPath = Path.Combine(ApplicationRoot, "SceneMotionDetachment.cs");
        Assert.True(File.Exists(detachmentPath), "Expected standalone src/Yukiori.Application/SceneMotionDetachment.cs.");
        string detachmentCode = StripCommentsAndStrings(File.ReadAllText(detachmentPath));

        Assert.Matches(@"\bnamespace\s+Yukiori\.Application\s*;", detachmentCode);
        AssertHasIdentifier(detachmentCode, "SceneMotionDetachment.cs", "SceneMotionDetachment");
        AssertHasIdentifier(detachmentCode, "SceneMotionDetachment.cs", "SceneDetachedOutsideParent");
        AssertHasIdentifier(detachmentCode, "SceneMotionDetachment.cs", "SceneDetachedMatrixConverter");
        AssertNoIdentifier(detachmentCode, "SceneMotionDetachment.cs",
            "SceneProjectSession", "SceneCompositionEditor", "EditableSceneObject", "SceneModelReplacementPlan");

        string replacementCode = StripCommentsAndStrings(File.ReadAllText(Path.Combine(ApplicationRoot, "SceneModelReplacement.cs")));
        Assert.DoesNotMatch(@"\bclass\s+SceneMotionDetachment\b", replacementCode);
        Assert.DoesNotMatch(@"\brecord\s+SceneDetachedOutsideParent\b", replacementCode);
        Assert.DoesNotMatch(@"\bclass\s+SceneDetachedMatrixConverter\b", replacementCode);
    }

    private static void AssertNoIdentifier(string code, string file, params string[] forbidden)
    {
        foreach (string identifier in forbidden)
            Assert.False(
                Regex.IsMatch(code, $@"\b{Regex.Escape(identifier)}\b"),
                $"Forbidden identifier '{identifier}' found in {file}.");
    }

    private static void AssertHasIdentifier(string code, string file, string required)
    {
        Assert.True(
            Regex.IsMatch(code, $@"\b{Regex.Escape(required)}\b"),
            $"Expected identifier '{required}' in {file}.");
    }

    private static string StripCommentsAndStrings(string source)
    {
        var output = new StringBuilder(source.Length);
        int i = 0;
        while (i < source.Length)
        {
            char c = source[i];
            char next = i + 1 < source.Length ? source[i + 1] : '\0';

            if (c == '/' && next == '/')
            {
                i += 2;
                while (i < source.Length && source[i] != '\n') i++;
                continue;
            }
            if (c == '/' && next == '*')
            {
                i += 2;
                while (i + 1 < source.Length && !(source[i] == '*' && source[i + 1] == '/')) i++;
                i = Math.Min(i + 2, source.Length);
                output.Append(' ');
                continue;
            }
            if (c == '@' && next == '"')
            {
                i += 2;
                while (i < source.Length)
                {
                    if (source[i] == '"')
                    {
                        if (i + 1 < source.Length && source[i + 1] == '"') { i += 2; continue; }
                        i++;
                        break;
                    }
                    i++;
                }
                output.Append(' ');
                continue;
            }
            if (c == '"')
            {
                i++;
                while (i < source.Length)
                {
                    if (source[i] == '\\') { i += 2; continue; }
                    if (source[i] == '"') { i++; break; }
                    i++;
                }
                output.Append(' ');
                continue;
            }
            if (c == '\'')
            {
                i++;
                while (i < source.Length)
                {
                    if (source[i] == '\\') { i += 2; continue; }
                    if (source[i] == '\'') { i++; break; }
                    i++;
                }
                output.Append(' ');
                continue;
            }

            output.Append(c);
            i++;
        }
        return output.ToString();
    }
}
