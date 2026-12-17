// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text.Json;
using Xunit;
using Yukiori.Application.Formats;

namespace Yukiori.Application.Tests;

public sealed class ProjectVersionEnvelopeTests
{
    [Fact]
    public void CurrentDefaults_MatchStoreConstantsAndPassDefaultMatrices()
    {
        Assert.Equal(PmaProjectStore.Version, ProjectVersionEnvelope.CurrentPackageVersion);
        Assert.Equal(SceneAnimationProjectStore.Version, ProjectVersionEnvelope.MinAnimationDocumentVersion);
        Assert.Equal(SceneAnimationProjectStore.DefaultRigidBackendVersion, ProjectVersionEnvelope.CurrentAnimationDocumentVersion);
        Assert.Equal(10, ProjectVersionEnvelope.CurrentSceneLayoutVersion);
        Assert.Equal(1, ProjectVersionEnvelope.CurrentEditorLayoutVersion);

        ProjectVersionEnvelope headlessPma = ProjectVersionEnvelope.CurrentPmaDefault(includeEditorLayout: false);
        ProjectVersionCompatibilityReport headlessReport = headlessPma.Evaluate(ProjectVersionCompatibilityMatrix.CurrentPmaPackage);
        Assert.True(headlessReport.IsCompatible);
        Assert.False(headlessReport.RequiresUpgrade);
        Assert.False(headlessReport.HasForwardAdditiveDimensions);
        Assert.Equal(VersionCompatibilityOutcome.ExactMatch, headlessReport.Package.Outcome);
        Assert.Equal(VersionCompatibilityOutcome.ExactMatch, headlessReport.AnimationDocument.Outcome);
        Assert.Equal(VersionCompatibilityOutcome.ExactMatch, headlessReport.SceneLayout.Outcome);
        Assert.Equal(VersionCompatibilityOutcome.AbsentOptional, headlessReport.EditorLayout.Outcome);

        ProjectVersionEnvelope fullPma = ProjectVersionEnvelope.CurrentPmaDefault(includeEditorLayout: true);
        ProjectVersionCompatibilityReport fullReport = fullPma.Evaluate(ProjectVersionCompatibilityMatrix.CurrentPmaPackage);
        Assert.True(fullReport.IsCompatible);
        Assert.All(fullReport.Dimensions, d => Assert.Equal(VersionCompatibilityOutcome.ExactMatch, d.Outcome));

        ProjectVersionEnvelope staticScene = ProjectVersionEnvelope.CurrentStaticSceneDefault();
        ProjectVersionCompatibilityReport staticReport = staticScene.Evaluate(ProjectVersionCompatibilityMatrix.CurrentStaticScene);
        Assert.True(staticReport.IsCompatible);
        Assert.Equal(VersionCompatibilityOutcome.AbsentOptional, staticReport.Package.Outcome);
        Assert.Equal(VersionCompatibilityOutcome.AbsentOptional, staticReport.AnimationDocument.Outcome);
        Assert.Equal(VersionCompatibilityOutcome.ExactMatch, staticReport.SceneLayout.Outcome);
        Assert.Equal(VersionCompatibilityOutcome.AbsentOptional, staticReport.EditorLayout.Outcome);
    }

    [Theory]
    [InlineData(ProjectVersionDimension.Package)]
    [InlineData(ProjectVersionDimension.AnimationDocument)]
    [InlineData(ProjectVersionDimension.SceneLayout)]
    [InlineData(ProjectVersionDimension.EditorLayout)]
    public void SingleDimensionUpgradeOrDowngrade_IsEvaluatedIndependentlyWithoutCrossDimensionInterference(
        ProjectVersionDimension targetDimension)
    {
        var matrix = new ProjectVersionCompatibilityMatrix(
            package: new(ProjectVersionDimension.Package, 2, 5, 6, required: true, allowForwardAdditive: true, legacyUpgradeBoundaryVersion: 4),
            animationDocument: new(ProjectVersionDimension.AnimationDocument, 2, 5, 6, required: true, allowForwardAdditive: true, legacyUpgradeBoundaryVersion: 4),
            sceneLayout: new(ProjectVersionDimension.SceneLayout, 2, 5, 6, required: true, allowForwardAdditive: true, legacyUpgradeBoundaryVersion: 4),
            editorLayout: new(ProjectVersionDimension.EditorLayout, 2, 5, 6, required: false, allowForwardAdditive: true, legacyUpgradeBoundaryVersion: 4));

        var baseline = new ProjectVersionEnvelope
        {
            PackageVersion = ProjectLayerVersion.Exact(5),
            AnimationDocumentVersion = ProjectLayerVersion.Exact(5),
            SceneLayoutVersion = ProjectLayerVersion.Exact(5),
            EditorLayoutVersion = ProjectLayerVersion.Exact(5),
        };

        // 1) Downgrade below minimum supported -> UnsupportedTooOld only on targetDimension.
        AssertOnlyTargetOutcome(
            matrix.Evaluate(baseline.WithVersion(targetDimension, ProjectLayerVersion.Exact(1))),
            targetDimension, VersionCompatibilityOutcome.UnsupportedTooOld, expectedCompatible: false);

        // 2) Downgrade below legacy upgrade boundary -> BackwardCompatibleRequiresUpgrade only on targetDimension.
        ProjectVersionCompatibilityReport legacyReport = matrix.Evaluate(
            baseline.WithVersion(targetDimension, ProjectLayerVersion.Exact(3)));
        AssertOnlyTargetOutcome(legacyReport, targetDimension,
            VersionCompatibilityOutcome.BackwardCompatibleRequiresUpgrade, expectedCompatible: true);
        Assert.True(legacyReport.RequiresUpgrade);

        // 3) Downgrade within native backward-compatible window -> BackwardCompatible only on targetDimension.
        ProjectVersionCompatibilityReport compatOldReport = matrix.Evaluate(
            baseline.WithVersion(targetDimension, ProjectLayerVersion.Exact(4)));
        AssertOnlyTargetOutcome(compatOldReport, targetDimension,
            VersionCompatibilityOutcome.BackwardCompatible, expectedCompatible: true);
        Assert.False(compatOldReport.RequiresUpgrade);

        // 4) Upgrade above max with additive MinimumReaderVersion <= max -> ForwardCompatibleAdditive only on targetDimension.
        ProjectVersionCompatibilityReport forwardAdditiveReport = matrix.Evaluate(
            baseline.WithVersion(targetDimension, ProjectLayerVersion.Additive(8, 6)));
        AssertOnlyTargetOutcome(forwardAdditiveReport, targetDimension,
            VersionCompatibilityOutcome.ForwardCompatibleAdditive, expectedCompatible: true);
        Assert.True(forwardAdditiveReport.HasForwardAdditiveDimensions);

        // 5) Upgrade above max with breaking MinimumReaderVersion > max -> UnsupportedTooNew only on targetDimension.
        AssertOnlyTargetOutcome(
            matrix.Evaluate(baseline.WithVersion(targetDimension, ProjectLayerVersion.Additive(8, 7))),
            targetDimension, VersionCompatibilityOutcome.UnsupportedTooNew, expectedCompatible: false);
    }

    [Fact]
    public void CurrentPmaMatrix_AllowsAdditiveForwardEditorLayoutWhileRejectingNewerCoreSchemas()
    {
        ProjectVersionEnvelope baseline = ProjectVersionEnvelope.CurrentPmaDefault(includeEditorLayout: true);

        // EditorLayout allows additive forward compatibility when MinimumReaderVersion <= 1.
        ProjectVersionEnvelope additiveEditor = baseline with
        {
            EditorLayoutVersion = ProjectLayerVersion.Additive(3, 1),
        };
        ProjectVersionCompatibilityReport additiveReport = additiveEditor.Evaluate();
        Assert.True(additiveReport.IsCompatible);
        Assert.True(additiveReport.HasForwardAdditiveDimensions);
        Assert.Equal(VersionCompatibilityOutcome.ForwardCompatibleAdditive, additiveReport.EditorLayout.Outcome);
        Assert.Equal(VersionCompatibilityOutcome.ExactMatch, additiveReport.Package.Outcome);
        Assert.Equal(VersionCompatibilityOutcome.ExactMatch, additiveReport.AnimationDocument.Outcome);
        Assert.Equal(VersionCompatibilityOutcome.ExactMatch, additiveReport.SceneLayout.Outcome);

        // Breaking EditorLayout (MinimumReaderVersion > 1) is rejected while other dimensions stay ExactMatch.
        ProjectVersionCompatibilityReport breakingEditorReport = (baseline with
        {
            EditorLayoutVersion = ProjectLayerVersion.Additive(3, 2),
        }).Evaluate();
        Assert.False(breakingEditorReport.IsCompatible);
        Assert.Equal(VersionCompatibilityOutcome.UnsupportedTooNew, breakingEditorReport.EditorLayout.Outcome);
        Assert.Single(breakingEditorReport.IncompatibleDimensions);

        // Core dimensions (Package, AnimationDocument, SceneLayout) forbid forward reads even with low MinimumReaderVersion.
        foreach (ProjectVersionDimension coreDimension in new[]
        {
            ProjectVersionDimension.Package,
            ProjectVersionDimension.AnimationDocument,
            ProjectVersionDimension.SceneLayout,
        })
        {
            int nextVersion = ProjectVersionCompatibilityMatrix.CurrentPmaPackage.GetSupport(coreDimension).MaxSupportedVersion + 1;
            ProjectVersionEnvelope bumped = baseline.WithVersion(coreDimension, ProjectLayerVersion.Additive(nextVersion, 1));
            ProjectVersionCompatibilityReport report = bumped.Evaluate();
            Assert.False(report.IsCompatible);
            Assert.Equal(VersionCompatibilityOutcome.UnsupportedTooNew, report.GetDimension(coreDimension).Outcome);
            var ex = Assert.Throws<ProjectVersionIncompatibleException>(() => report.ThrowIfIncompatible());
            Assert.Same(report, ex.Report);
        }
    }

    [Fact]
    public void LegacyStaticSceneOddEvenMappingAndLegacyManifestConversion_RoundtripCleanly()
    {
        for (int legacy = SceneProjectStore.Version; legacy <= SceneProjectStore.PortableAutoGeneratedPhysicalStageVersion; legacy++)
        {
            int logical = ProjectVersionEnvelope.DecodeLegacyStaticSceneLayoutVersion(legacy, out bool isPortable);
            Assert.Equal((legacy & 1) == 0, isPortable);
            Assert.Equal((legacy + 1) / 2, logical);
            Assert.Equal(legacy, ProjectVersionEnvelope.EncodeLegacyStaticSceneLayoutVersion(logical, isPortable));
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => ProjectVersionEnvelope.DecodeLegacyStaticSceneLayoutVersion(0, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => ProjectVersionEnvelope.EncodeLegacyStaticSceneLayoutVersion(0, false));

        ProjectVersionEnvelope legacyEnvelope = ProjectVersionEnvelope.FromLegacyManifest(
            packageVersion: 1,
            minimumPackageReaderVersion: 1,
            animationDocumentVersion: SceneAnimationProjectStore.SettingsVersion,
            legacyStaticSceneVersion: SceneProjectStore.PortableLightingFalloffVersion);

        Assert.Equal(ProjectLayerVersion.Exact(1), legacyEnvelope.PackageVersion);
        Assert.Equal(ProjectLayerVersion.Exact(7), legacyEnvelope.AnimationDocumentVersion);
        Assert.Equal(ProjectLayerVersion.Exact(7), legacyEnvelope.SceneLayoutVersion);
        Assert.Null(legacyEnvelope.EditorLayoutVersion);

        ProjectVersionCompatibilityReport report = legacyEnvelope.Evaluate();
        Assert.True(report.IsCompatible);
        Assert.True(report.RequiresUpgrade);
        Assert.Equal(VersionCompatibilityOutcome.ExactMatch, report.Package.Outcome);
        Assert.Equal(VersionCompatibilityOutcome.BackwardCompatibleRequiresUpgrade, report.AnimationDocument.Outcome);
        Assert.Equal(VersionCompatibilityOutcome.BackwardCompatible, report.SceneLayout.Outcome);
        Assert.Equal(VersionCompatibilityOutcome.AbsentOptional, report.EditorLayout.Outcome);
    }

    [Fact]
    public void DecodeLegacyStaticSceneLayoutVersion_HandlesIntMaxValueBoundaryWithoutOverflow()
    {
        int maxOddLogical = ProjectVersionEnvelope.DecodeLegacyStaticSceneLayoutVersion(int.MaxValue, out bool maxOddPortable);
        Assert.False(maxOddPortable);
        Assert.Equal(1_073_741_824, maxOddLogical);
        Assert.Equal(int.MaxValue, ProjectVersionEnvelope.EncodeLegacyStaticSceneLayoutVersion(maxOddLogical, maxOddPortable));

        int maxEvenLogical = ProjectVersionEnvelope.DecodeLegacyStaticSceneLayoutVersion(int.MaxValue - 1, out bool maxEvenPortable);
        Assert.True(maxEvenPortable);
        Assert.Equal(1_073_741_823, maxEvenLogical);
        Assert.Equal(int.MaxValue - 1, ProjectVersionEnvelope.EncodeLegacyStaticSceneLayoutVersion(maxEvenLogical, maxEvenPortable));

        Assert.Throws<OverflowException>(() => ProjectVersionEnvelope.EncodeLegacyStaticSceneLayoutVersion(maxOddLogical, isPortable: true));
    }

    [Fact]
    public void MissingRequiredDimensions_AreFlaggedIndependentlyAndThrowOnValidation()
    {
        ProjectVersionEnvelope missingCore = new()
        {
            PackageVersion = null,
            AnimationDocumentVersion = ProjectLayerVersion.Exact(10),
            SceneLayoutVersion = null,
            EditorLayoutVersion = ProjectLayerVersion.Exact(1),
        };

        ProjectVersionCompatibilityReport report = missingCore.Evaluate(ProjectVersionCompatibilityMatrix.CurrentPmaPackage);
        Assert.False(report.IsCompatible);
        Assert.Equal(VersionCompatibilityOutcome.MissingRequired, report.Package.Outcome);
        Assert.Equal(VersionCompatibilityOutcome.ExactMatch, report.AnimationDocument.Outcome);
        Assert.Equal(VersionCompatibilityOutcome.MissingRequired, report.SceneLayout.Outcome);
        Assert.Equal(VersionCompatibilityOutcome.ExactMatch, report.EditorLayout.Outcome);
        Assert.Equal(2, report.IncompatibleDimensions.Count);
        Assert.Throws<ProjectVersionIncompatibleException>(() => report.ThrowIfIncompatible());
    }

    [Fact]
    public void JsonSerialization_RoundtripsCleanlyAndRejectsMalformedOrDuplicatePayloads()
    {
        ProjectVersionEnvelope original = new()
        {
            PackageVersion = ProjectLayerVersion.Additive(2, 1),
            AnimationDocumentVersion = ProjectLayerVersion.Exact(10),
            SceneLayoutVersion = ProjectLayerVersion.Exact(9),
            EditorLayoutVersion = ProjectLayerVersion.Additive(4, 1),
        };

        string json = original.SerializeToJson();
        ProjectVersionEnvelope roundtripped = ProjectVersionEnvelope.DeserializeFromJson(json);
        Assert.Equal(original, roundtripped);

        JsonElement element = original.ToJsonElement();
        Assert.Equal(original, ProjectVersionEnvelope.FromJsonElement(element));

        ProjectVersionEnvelope withoutEditor = original with { EditorLayoutVersion = null };
        Assert.DoesNotContain("editorLayoutVersion", withoutEditor.SerializeToJson(), StringComparison.Ordinal);
        Assert.Equal(withoutEditor, ProjectVersionEnvelope.DeserializeFromJson(withoutEditor.SerializeToJson()));

        // Reject empty envelope serialization and deserialization.
        Assert.Throws<InvalidOperationException>(() => new ProjectVersionEnvelope().SerializeToJson());
        Assert.Throws<InvalidDataException>(() => ProjectVersionEnvelope.DeserializeFromJson("{}"));

        // Reject unknown fields, duplicate keys, missing required subfields, invalid version bounds, non-object elements, oversized JSON.
        Assert.Throws<JsonException>(() => ProjectVersionEnvelope.DeserializeFromJson(
            """{"packageVersion":{"version":1,"minimumReaderVersion":1},"unexpected":1}"""));
        Assert.Throws<JsonException>(() => ProjectVersionEnvelope.DeserializeFromJson(
            """{"packageVersion":{"version":1,"minimumReaderVersion":1},"packageVersion":{"version":1,"minimumReaderVersion":1}}"""));
        Assert.Throws<JsonException>(() => ProjectVersionEnvelope.DeserializeFromJson(
            """{"packageVersion":{"version":1}}"""));
        Assert.Throws<InvalidDataException>(() => ProjectVersionEnvelope.DeserializeFromJson(
            """{"packageVersion":{"version":1,"minimumReaderVersion":2}}"""));
        Assert.Throws<InvalidDataException>(() => ProjectVersionEnvelope.DeserializeFromJson(
            """{"packageVersion":{"version":0,"minimumReaderVersion":0}}"""));
        Assert.Throws<InvalidDataException>(() => ProjectVersionEnvelope.FromJsonElement(JsonDocument.Parse("[1,2]").RootElement));
        Assert.Throws<InvalidDataException>(() => ProjectVersionEnvelope.DeserializeFromJson(
            new string(' ', ProjectVersionEnvelope.MaxJsonBytes + 1)));
    }

    [Fact]
    public void ConstructorInvariants_RejectInvalidVersionsAndSupportDefinitions()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ProjectLayerVersion(0, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ProjectLayerVersion(1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ProjectLayerVersion(2, 3));

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ProjectDimensionSupport(ProjectVersionDimension.Package, 0, 1, 1, true, false));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ProjectDimensionSupport(ProjectVersionDimension.Package, 3, 2, 4, true, false));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ProjectDimensionSupport(ProjectVersionDimension.Package, 1, 3, 2, true, false));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ProjectDimensionSupport(ProjectVersionDimension.Package, 2, 5, 5, true, false, legacyUpgradeBoundaryVersion: 1));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ProjectDimensionSupport(ProjectVersionDimension.Package, 2, 5, 5, true, false, legacyUpgradeBoundaryVersion: 6));

        var wrongDimensionSupport = new ProjectDimensionSupport(ProjectVersionDimension.EditorLayout, 1, 1, 1, false, true);
        Assert.Throws<ArgumentException>(() => new ProjectVersionCompatibilityMatrix(
            wrongDimensionSupport,
            ProjectVersionCompatibilityMatrix.CurrentPmaPackage.AnimationDocument,
            ProjectVersionCompatibilityMatrix.CurrentPmaPackage.SceneLayout,
            ProjectVersionCompatibilityMatrix.CurrentPmaPackage.EditorLayout));
    }

    private static void AssertOnlyTargetOutcome(ProjectVersionCompatibilityReport report,
        ProjectVersionDimension targetDimension, VersionCompatibilityOutcome expectedOutcome, bool expectedCompatible)
    {
        Assert.Equal(expectedCompatible, report.IsCompatible);
        Assert.Equal(expectedOutcome, report.GetDimension(targetDimension).Outcome);
        foreach (ProjectDimensionCompatibility item in report.Dimensions)
        {
            if (item.Dimension == targetDimension) continue;
            Assert.Equal(VersionCompatibilityOutcome.ExactMatch, item.Outcome);
            Assert.True(item.IsCompatible);
        }
    }
}
