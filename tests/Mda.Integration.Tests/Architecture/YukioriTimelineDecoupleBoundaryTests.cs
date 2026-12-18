// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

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
        var lightParentsScan = CSharpBoundaryScanner.ParseFile(Path.Combine(ApplicationRoot, "SceneAnimationSession.LightParents.cs"));
        CSharpBoundaryScanner.AssertNoForbiddenIdentifiers("SceneAnimationSession.LightParents.cs", lightParentsScan, ["SceneProjectSession"]);

        var projectLightingScan = CSharpBoundaryScanner.ParseFile(Path.Combine(ApplicationRoot, "SceneProjectSession.Lighting.cs"));
        CSharpBoundaryScanner.AssertHasIdentifier("SceneProjectSession.Lighting.cs", projectLightingScan, "SceneProjectSession");
        CSharpBoundaryScanner.AssertHasIdentifier("SceneProjectSession.Lighting.cs", projectLightingScan, "ResolveLightParentTransform");
    }

    [Fact]
    public void C09_VmdSceneTracksAndSnapshotHaveNoMotionEditingReverseDependencies()
    {
        foreach (string relative in new[] { "VmdSceneTracks.cs", "VmdMotionSnapshot.cs" })
        {
            var scan = CSharpBoundaryScanner.ParseFile(Path.Combine(ApplicationRoot, relative));
            CSharpBoundaryScanner.AssertNoForbiddenIdentifiers(relative, scan, ["MotionEditor", "SceneTrackEditor", "MotionEditing"]);
            CSharpBoundaryScanner.AssertNoForbiddenNamespaces(relative, scan, ["Yukiori.Application.MotionEditing"]);
        }
    }

    [Fact]
    public void C10_OfflineFrameRunnerCoreDoesNotReferenceSceneProjectSession()
    {
        var runnerScan = CSharpBoundaryScanner.ParseFile(Path.Combine(ApplicationRoot, "OfflineFrameRunner.cs"));
        CSharpBoundaryScanner.AssertNoForbiddenIdentifiers("OfflineFrameRunner.cs", runnerScan, ["SceneProjectSession", "RunProjectAsync"]);

        var bridgeScan = CSharpBoundaryScanner.ParseFile(Path.Combine(ApplicationRoot, "OfflineProjectFrameRunner.cs"));
        CSharpBoundaryScanner.AssertHasIdentifier("OfflineProjectFrameRunner.cs", bridgeScan, "OfflineFrameRunner");
        CSharpBoundaryScanner.AssertHasIdentifier("OfflineProjectFrameRunner.cs", bridgeScan, "RunProjectAsync");
        CSharpBoundaryScanner.AssertHasIdentifier("OfflineProjectFrameRunner.cs", bridgeScan, "SceneProjectSession");
    }

    [Fact]
    public void C11_SceneMotionDetachmentLivesInNeutralRuntimeFileWithoutEditorTypes()
    {
        string detachmentPath = Path.Combine(ApplicationRoot, "SceneMotionDetachment.cs");
        Assert.True(File.Exists(detachmentPath), "Expected standalone src/Yukiori.Application/SceneMotionDetachment.cs.");
        var detachmentScan = CSharpBoundaryScanner.ParseFile(detachmentPath);

        Assert.Matches(@"\bnamespace\s+Yukiori\.Application\s*;", detachmentScan.StrippedCode);
        CSharpBoundaryScanner.AssertHasIdentifier("SceneMotionDetachment.cs", detachmentScan, "SceneMotionDetachment");
        CSharpBoundaryScanner.AssertHasIdentifier("SceneMotionDetachment.cs", detachmentScan, "SceneDetachedOutsideParent");
        CSharpBoundaryScanner.AssertHasIdentifier("SceneMotionDetachment.cs", detachmentScan, "SceneDetachedMatrixConverter");
        CSharpBoundaryScanner.AssertNoForbiddenIdentifiers("SceneMotionDetachment.cs", detachmentScan,
            ["SceneProjectSession", "SceneCompositionEditor", "EditableSceneObject", "SceneModelReplacementPlan"]);

        var replacementScan = CSharpBoundaryScanner.ParseFile(Path.Combine(ApplicationRoot, "SceneModelReplacement.cs"));
        Assert.DoesNotContain("SceneMotionDetachment", replacementScan.DeclaredTopLevelTypes);
        Assert.DoesNotContain("SceneDetachedOutsideParent", replacementScan.DeclaredTopLevelTypes);
        Assert.DoesNotContain("SceneDetachedMatrixConverter", replacementScan.DeclaredTopLevelTypes);
    }
}
