// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Reflection;
using System.Text.RegularExpressions;
using Mda.Integration.Tests.Architecture;
using Yukiori.Application;
using Yukiori.Physics;
using Yukiori.Physics.Runtime;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class YukioriThreeEBoundaryTests
{
    private enum LogicalModule
    {
        Runtime,
        Timeline,
        Realtime,
        Editing,
        Projects
    }

    private static readonly string[] ForbiddenEditorAndProjectTypes =
    [
        "EditableSceneObject",
        "SceneCompositionEditor",
        "SceneProjectSession",
        "SceneLightingEditor",
        "MotionEditor",
        "SceneTrackEditor",
        "PmmTrackEditor",
        "SceneOutsideParentHistory",
        "SceneModelReplacement",
        "SceneOrphanRestoration",
        "OfflineProjectFrameRunner",
        "PmaProjectStore",
        "PmcProjectStore",
        "SceneProjectStore",
        "SceneAnimationProjectStore",
        "ProjectSettings",
        "ProjectPhysicsSettings",
        "IProjectPhysicsBackendProvider",
        "ProjectSettingsBackendProvider",
        "UnifiedCommandCoordinator",
        "CommandEnvelope",
        "CommandEventStream",
        "CommandIdempotencyLedger",
        "ProjectRevisionState",
        "CanonicalJsonHasher",
        "CommandProtocolVersion"
    ];

    private static readonly string[] ForbiddenLowerLayerNamespaces =
    [
        "Yukiori.Application.MotionEditing",
        "Yukiori.Application.Commands",
        "Yukiori.Application.Mcp"
    ];

    private static readonly string[] RuntimeFiles =
    [
        "CharacterAnimationController.CoupledSoftBodies.cs",
        "CharacterAnimationController.cs",
        "CharacterAnimationController.Initialization.cs",
        "CharacterAnimationController.Interactive.cs",
        "CharacterAnimationController.SharedPhysics.cs",
        "CharacterAnimationController.SoftBodies.cs",
        "CharacterDiagnosticsAggregator.cs",
        "CharacterFrozenAttachmentReprojector.cs",
        "CharacterMarkerTracker.cs",
        "CharacterMorphChannels.cs",
        "CharacterMorphPreparationCache.cs",
        "CharacterMotionMixer.cs",
        "CharacterPhysicsPlayback.cs",
        "InteractionDiagnostics.cs",
        "InteractionThreadSampler.cs",
        "MmdBoneMotionAdapter.cs",
        "MmdIkMotionAdapter.cs",
        "MmdModelVisibilityTrack.cs",
        "MmdMorphMotionAdapter.cs",
        "ModelTexturePath.cs",
        "PlaybackStepPlan.cs",
        "PmxCharacterLoader.cs",
        "PmxCharacterPhysicsAdapter.cs",
        "PmxCharacterRigAdapter.cs",
        "PmxCoupledSoftBodyPlayback.cs",
        "PmxExtendedMorphAdapter.cs",
        "PmxImpulseMorphAdapter.cs",
        "PmxMaterialMorphAdapter.cs",
        "PmxMorphAdapter.cs",
        "PmxMorphWeights.cs",
        "PmxSoftBodyAdapter.cs",
        "PmxSoftBodyPlayback.cs",
        "PoseEvaluationMetrics.cs",
        "ProjectSceneAssembler.cs",
        "RuntimeSceneControlTracks.cs",
        "RuntimeSceneObject.cs",
        "SceneAnimationSession.CameraParent.cs",
        "SceneAnimationSession.ControllerPreparation.cs",
        "SceneAnimationSession.CoupledSoftBodies.cs",
        "SceneAnimationSession.cs",
        "SceneAnimationSession.Initialization.cs",
        "SceneAnimationSession.Lighting.cs",
        "SceneAnimationSession.LightParents.cs",
        "SceneAnimationSession.RenderInputs.cs",
        "SceneAnimationSession.SharedBoundary.cs",
        "SceneAnimationSession.SharedPhysics.cs",
        "SceneModelShadingPolicy.cs",
        "SceneMotionAsset.cs",
        "SceneMotionDetachment.cs",
        "SceneObjectMaterialInputs.cs",
        "SceneOutsideParentBinding.cs",
        "SceneRenderInputs.cs",
        "ValidatedSceneLayout.cs",
        "VpdMotionAdapter.cs",
        "XAccessoryAdapter.cs"
    ];

    private static readonly string[] TimelineFiles =
    [
        "OfflineFrameFailureContext.cs",
        "OfflineFramePlan.cs",
        "OfflineFrameRunner.cs",
        "PmmAccessoryPlayback.cs",
        "PmmAccessorySampleInputs.cs",
        "PmmAccessoryScene.cs",
        "PmmAccessorySourceSnapshot.cs",
        "PmmDrawOrderPolicy.cs",
        "PmmDrawPlan.cs",
        "PmmGravityNoise.cs",
        "PmmMotionAdapter.cs",
        "PmmOriginalSelfShadowAdapter.cs",
        "PmmPhysicsControlTracks.cs",
        "PmmPhysicsSettings.cs",
        "PmmProjectPlayback.CoupledSoftBodies.cs",
        "PmmProjectPlayback.cs",
        "PmmProjectPlayback.DrawOrder.cs",
        "PmmProjectPlayback.SharedPhysics.cs",
        "PmmProjectPlayback.SoftBodies.cs",
        "PmmSceneTracks.cs",
        "SceneAnimationSession.PmmControls.cs",
        "SceneAnimationSession.SceneTracks.cs",
        "SceneMediaClock.cs",
        "VmdMotionSnapshot.cs",
        "VmdSceneTracks.cs"
    ];

    private static readonly string[] RealtimeFiles =
    [
        "RealtimeRosterActor.cs",
        "RealtimeRosterSession.cs",
        "SceneAnimationSession.ActorClocks.cs",
        "SceneAnimationSession.Realtime.cs",
        "SceneAnimationSession.Roster.cs",
        "SharedReplaySession.cs"
    ];

    private static readonly string[] EditingFiles =
    [
        "BoneEditingBasis.cs",
        "Commands/CanonicalJsonHasher.cs",
        "Commands/CommandEnvelope.cs",
        "Commands/CommandEventStream.cs",
        "Commands/CommandIdempotencyLedger.cs",
        "Commands/CommandIpcServer.cs",
        "Commands/CommandNdjsonFraming.cs",
        "Commands/CommandProtocolVersion.cs",
        "Commands/CommandTransportProtocol.cs",
        "Commands/CommandTransportSecurity.cs",
        "Commands/ICommandTransportChannel.cs",
        "Commands/ProjectRevisionState.cs",
        "Commands/UnifiedCommandCoordinator.cs",
        "Commands/YukioriCommandClient.cs",
        "Commands/YukioriCommandClientExtensions.cs",
        "EditableSceneObjectRuntimeMapping.cs",
        "EngineShowcaseController.cs",
        "Mcp/McpAuthorizationPolicy.cs",
        "Mcp/McpConfirmationTokenStore.cs",
        "Mcp/McpError.cs",
        "Mcp/McpJsonRpcDispatcher.cs",
        "Mcp/McpNdjsonTransport.cs",
        "Mcp/McpSession.cs",
        "Mcp/McpToolCatalog.cs",
        "MotionEditing/MotionEditor.cs",
        "MotionEditing/PmmTrackEditor.cs",
        "MotionEditing/PmmTrackEditorRecords.cs",
        "MotionEditing/PmmTrackEditorSampling.cs",
        "MotionEditing/SceneTrackEditor.cs",
        "OfflineProjectFrameRunner.cs",
        "RealtimeRosterSession.EditableCompat.cs",
        "SceneAnimationSession.InteractivePose.cs",
        "SceneCompositionEditor.cs",
        "SceneCompositionEditor.MaterialSource.cs",
        "SceneLightingEditor.cs",
        "SceneLightingPreset.cs",
        "SceneModelReplacement.cs",
        "SceneOrphanRestoration.cs",
        "SceneOutsideParentHistory.cs",
        "ScenePmmControls.Accessories.cs",
        "ScenePmmControls.CameraParentEditing.cs",
        "ScenePmmControls.cs",
        "ScenePmmControls.ModelReplacement.cs",
        "SceneProjectSession.Accessories.cs",
        "SceneProjectSession.AuthoredContent.cs",
        "SceneProjectSession.CameraParent.cs",
        "SceneProjectSession.cs",
        "SceneProjectSession.InteractivePose.cs",
        "SceneProjectSession.Lighting.cs",
        "SceneProjectSession.ModelMetadata.cs",
        "SceneProjectSession.OutsideParents.cs",
        "SceneProjectSession.PmmControls.cs",
        "SceneProjectSession.PosePreview.cs",
        "SceneProjectSession.PosePreviewRequest.cs",
        "SceneProjectSession.RenderingStyles.cs",
        "SceneProjectSession.ScrubSeek.cs",
        "SceneRenderingStyles.cs",
        "SharedReplaySession.EditableCompat.cs"
    ];

    private static readonly string[] ProjectFiles =
    [
        "AssetCatalog/AssetCatalogContracts.cs",
        "AssetCatalog/AssetCatalogFileSystem.cs",
        "AssetCatalog/AssetCatalogQueryEngine.cs",
        "AssetCatalog/AssetCatalogSnapshotStore.cs",
        "AssetCatalog/AssetDependencyGraph.cs",
        "AssetCatalog/AssetMetadataExtractor.cs",
        "AssetCatalog/IAssetCatalogSource.cs",
        "AssetCatalog/LocalAssetCatalogEngine.cs",
        "AssetCatalog/LocalFileSystemCatalogSource.cs",
        "AssetCatalog/ManagedAssetVault.cs",
        "AssetContentHasher.cs",
        "AssetPathSafety.cs",
        "Assets/AssetChangeDetector.cs",
        "Assets/AssetRelocationPlanner.cs",
        "Assets/ExternalAssetManifest.cs",
        "Formats/PmaAccessoryPersistenceCapture.cs",
        "Formats/PmaAdditionalResources.cs",
        "Formats/PmaContentSelection.cs",
        "Formats/PmaContracts.cs",
        "Formats/PmaPackageReadContext.cs",
        "Formats/PmaPluginExtensionCodecs.cs",
        "Formats/PmaPmmCompatibility.cs",
        "Formats/PmaProjectStore.Aliases.cs",
        "Formats/PmaProjectStore.Conversion.cs",
        "Formats/PmaProjectStore.cs",
        "Formats/PmaProjectStore.TextureIdentity.cs",
        "Formats/PmaSaveCommittedException.cs",
        "Formats/PmaSaveSnapshot.cs",
        "Formats/PmcProjectStore.cs",
        "Formats/ProjectVersionEnvelope.cs",
        "Formats/SaveConcurrencyGuard.cs",
        "Formats/SceneProjectSession.Pma.cs",
        "History/HistoryCasObjectStore.cs",
        "History/HistoryManifestAndIndexCodec.cs",
        "History/HistoryStoreFileSystem.cs",
        "History/ProjectHistoryContracts.cs",
        "History/ProjectHistoryDiffAndMerge.cs",
        "History/ProjectHistoryStore.cs",
        "MissingModelDependencyException.cs",
        "Rights/PmaSharePackageExporter.cs",
        "Rights/SceneProjectRightsInspector.cs",
        "PluginAssetInterchangeConverters.cs",
        "PmmAssetPathResolver.cs",
        "PmmEditedMotionExporter.cs",
        "PmmModelRoleSelection.cs",
        "PmmNameResolver.cs",
        "PmmProjectImport.cs",
        "PmmProjectReader.cs",
        "PmmSceneMotionExporter.cs",
        "PmmSessionExporter.cs",
        "PortableModelAssets.cs",
        "ProjectPhysicsSettings.cs",
        "ProjectSettings.cs",
        "SceneAnimationProjectStore.cs",
        "SceneProjectRenderSnapshot.cs",
        "SceneProjectStore.cs",
        "VpdPoseExporter.cs"
    ];

    private static readonly string[] RealtimeIdentifiers =
    [
        "RealtimeRosterSession",
        "RealtimeRosterActor",
        "SharedReplaySession",
        "JoinGuest",
        "LeaveGuest",
        "JoinRosterActor",
        "LeaveRosterActor",
        "EnableSharedActorClocks",
        "SetActorClock",
        "SetPairedActorClock",
        "SetActorLoop",
        "ClearActorClock"
    ];

    private static readonly string[] TimelineIdentifiers =
    [
        "BindSceneMotion",
        "VmdMotionSnapshot",
        "VmdSceneTracks",
        "SceneMediaClock",
        "PmmProjectPlayback",
        "PmmSceneTracks",
        "PmmPhysicsControlTracks",
        "PmmPhysicsSettings",
        "PmmGravityNoise",
        "PmmMotionAdapter",
        "PmmAccessoryPlayback",
        "PmmAccessorySampleInputs",
        "PmmAccessoryScene",
        "PmmAccessorySourceSnapshot",
        "PmmDrawOrderPolicy",
        "PmmDrawPlan",
        "PmmOriginalSelfShadowAdapter",
        "OfflineFrameFailureContext",
        "OfflineFramePlan",
        "OfflineFrameRunner"
    ];

    // Exact frozen allowlist of known Wave-1 backward-compatibility shims and shared value-DTO references
    // inside the single Yukiori.Application assembly prior to physical package extraction.
    // Any NEW cross-layer reference fails immediately, and any STALE entry removed by future cleanup also fails
    // so this allowlist can only shrink monotonically.
    private static readonly HashSet<(string SourceFile, string NamespaceName)> FrozenCompatNamespaceAllowlist =
    [
        // Both PMM accessory timeline files import Yukiori.Application.MotionEditing solely for PmmAccessoryPose/PmmTrackSampling.
        ("PmmAccessorySampleInputs.cs", "Yukiori.Application.MotionEditing"),
        ("PmmAccessoryScene.cs", "Yukiori.Application.MotionEditing")
    ];

    private static readonly HashSet<(string SourceFile, string TargetType)> FrozenCompatAllowlist =
    [
        // Runtime -> shared value DTOs currently declared in upper files
        ("RuntimeSceneObject.cs", "ModelRole"),
        ("SceneAnimationSession.RenderInputs.cs", "ModelPurpose"),
        ("SceneAnimationSession.RenderInputs.cs", "OfflineExportModelPose"),
        ("SceneAnimationSession.cs", "ModelPurpose"),
        ("SceneModelShadingPolicy.cs", "ModelPurpose"),
        ("SceneModelShadingPolicy.cs", "ModelRole"),

        // Runtime -> intentional Wave-1 backward-compatible EditableSceneObject/SceneCompositionEditor/PMM-control overloads
        // (runtime paths are separately guarded to be 100% editor-free)
        ("SceneAnimationSession.CoupledSoftBodies.cs", "EditableSceneObject"),
        ("SceneAnimationSession.cs", "EditableSceneObject"),
        ("SceneAnimationSession.cs", "ScenePmmControlState"),
        ("SceneModelShadingPolicy.cs", "EditableSceneObject"),
        ("ValidatedSceneLayout.cs", "EditableSceneObject"),
        ("ValidatedSceneLayout.cs", "SceneCompositionEditor"),

        // Realtime -> shared ModelRole enum (zero editor/project controller types)
        ("RealtimeRosterActor.cs", "ModelRole"),
        ("SceneAnimationSession.ActorClocks.cs", "ModelRole"),

        // Timeline -> shared PMM / offline-export value records and PMM path/name/control helpers
        ("OfflineFrameRunner.cs", "OfflineExportModelPose"),
        ("OfflineFrameRunner.cs", "SceneProjectAccessoryFrame"),
        ("OfflineFrameRunner.cs", "SceneProjectDrawItem"),
        ("OfflineFrameRunner.cs", "SceneRenderingStyleBinding"),
        ("PmmAccessoryPlayback.cs", "PmmAssetPathResolver"),
        ("PmmAccessoryPlayback.cs", "PmmAssetResolutionStatus"),
        ("PmmAccessoryPlayback.cs", "PmmImportOptions"),
        ("PmmAccessorySampleInputs.cs", "PmmAccessoryPose"),
        ("PmmAccessoryScene.cs", "PmmAccessoryPose"),
        ("PmmAccessoryScene.cs", "PmmTrackSampling"),
        ("PmmMotionAdapter.cs", "PmmNameResolver"),
        ("PmmProjectPlayback.cs", "PmmAssetPathResolver"),
        ("PmmProjectPlayback.cs", "PmmProjectImportPlan"),
        ("PmmProjectPlayback.cs", "PreparedPmmModel"),
        ("PmmProjectPlayback.cs", "ScenePmmControlState"),
        ("SceneAnimationSession.PmmControls.cs", "ScenePmmControlSample"),
        ("SceneAnimationSession.PmmControls.cs", "ScenePmmControlState")
    ];

    private static IReadOnlyDictionary<LogicalModule, string[]> ModuleManifest =>
        new Dictionary<LogicalModule, string[]>
        {
            [LogicalModule.Runtime] = RuntimeFiles,
            [LogicalModule.Timeline] = TimelineFiles,
            [LogicalModule.Realtime] = RealtimeFiles,
            [LogicalModule.Editing] = EditingFiles,
            [LogicalModule.Projects] = ProjectFiles
        };

    [Fact]
    public void FiveModuleManifestCoversEveryApplicationSourceFileWithZeroUnclassifiedOrDuplicateEntries()
    {
        string appDir = ApplicationSourceDir();
        string[] actualFiles = Directory
            .GetFiles(appDir, "*.cs", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(appDir, path).Replace('\\', '/'))
            .Where(path => !IsBuildOutputSubdir(path))
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var seen = new Dictionary<string, LogicalModule>(StringComparer.OrdinalIgnoreCase);
        var duplicates = new List<string>();
        foreach (var (module, files) in ModuleManifest)
        {
            foreach (string file in files)
            {
                if (!seen.TryAdd(file, module))
                    duplicates.Add($"{file} ({seen[file]} vs {module})");
            }
        }

        Assert.Empty(duplicates);

        var actualSet = new HashSet<string>(actualFiles, StringComparer.OrdinalIgnoreCase);
        var manifestSet = new HashSet<string>(seen.Keys, StringComparer.OrdinalIgnoreCase);

        string[] unclassified = actualSet.Except(manifestSet, StringComparer.OrdinalIgnoreCase)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        string[] stale = manifestSet.Except(actualSet, StringComparer.OrdinalIgnoreCase)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        Assert.True(unclassified.Length == 0,
            $"Unclassified src/Yukiori.Application file(s) missing from 5-module DAG manifest: {string.Join(", ", unclassified)}");
        Assert.True(stale.Length == 0,
            $"Stale src/Yukiori.Application file(s) listed in 5-module DAG manifest: {string.Join(", ", stale)}");

        // Verify #137 Commands/*, 5D PR1 Mcp/*, #138 CharacterFrozenAttachmentReprojector.cs, and C12 ProjectPhysicsSettings.cs coverage.
        string[] commandFiles = actualFiles.Where(f => f.StartsWith("Commands/", StringComparison.OrdinalIgnoreCase)).ToArray();
        Assert.NotEmpty(commandFiles);
        foreach (string commandFile in commandFiles)
            Assert.Equal(LogicalModule.Editing, seen[commandFile]);
        string[] mcpFiles = actualFiles.Where(f => f.StartsWith("Mcp/", StringComparison.OrdinalIgnoreCase)).ToArray();
        Assert.NotEmpty(mcpFiles);
        foreach (string mcpFile in mcpFiles)
            Assert.Equal(LogicalModule.Editing, seen[mcpFile]);
        Assert.Equal(LogicalModule.Runtime, seen["CharacterFrozenAttachmentReprojector.cs"]);
        Assert.Equal(LogicalModule.Runtime, seen["VpdMotionAdapter.cs"]);
        Assert.Equal(LogicalModule.Runtime, seen["MmdBoneMotionAdapter.cs"]);
        Assert.Equal(LogicalModule.Timeline, seen["PmmMotionAdapter.cs"]);
        Assert.Equal(LogicalModule.Projects, seen["ProjectPhysicsSettings.cs"]);
    }

    [Fact]
    public void FiveModuleDagEnforcesStrictDependencyDirectionsAcrossAllApplicationFiles()
    {
        string appDir = ApplicationSourceDir();
        var fileToModule = new Dictionary<string, LogicalModule>(StringComparer.OrdinalIgnoreCase);
        var scans = new Dictionary<string, CSharpFileScan>(StringComparer.OrdinalIgnoreCase);
        var typeToModules = new Dictionary<string, HashSet<LogicalModule>>(StringComparer.Ordinal);

        foreach (var (module, files) in ModuleManifest)
        {
            foreach (string file in files)
            {
                fileToModule[file] = module;
                var scan = CSharpBoundaryScanner.ParseFile(Path.Combine(appDir, file.Replace('/', Path.DirectorySeparatorChar)));
                scans[file] = scan;
                foreach (string declaredType in scan.DeclaredTopLevelTypes)
                {
                    if (!typeToModules.TryGetValue(declaredType, out var ownerModules))
                        typeToModules[declaredType] = ownerModules = [];
                    ownerModules.Add(module);
                }
            }
        }

        var result = EvaluateFiveModuleDag(fileToModule, scans, typeToModules, FrozenCompatAllowlist, FrozenCompatNamespaceAllowlist);

        // Self-check: cross-module partial anchor types must NEVER be dropped from forbidden maps.
        Assert.Contains("SceneProjectSession", result.ForbiddenTypesBySource[LogicalModule.Runtime].Keys);
        Assert.Contains("RealtimeRosterSession", result.ForbiddenTypesBySource[LogicalModule.Runtime].Keys);
        Assert.Contains("SharedReplaySession", result.ForbiddenTypesBySource[LogicalModule.Runtime].Keys);
        Assert.Contains("OfflineFrameRunner", result.ForbiddenTypesBySource[LogicalModule.Runtime].Keys);
        Assert.Contains("ScenePmmControlState", result.ForbiddenTypesBySource[LogicalModule.Runtime].Keys);
        Assert.DoesNotContain("SceneAnimationSession", result.ForbiddenTypesBySource[LogicalModule.Runtime].Keys);

        Assert.Contains("SceneProjectSession", result.ForbiddenTypesBySource[LogicalModule.Timeline].Keys);
        Assert.Contains("RealtimeRosterSession", result.ForbiddenTypesBySource[LogicalModule.Timeline].Keys);
        Assert.Contains("SharedReplaySession", result.ForbiddenTypesBySource[LogicalModule.Timeline].Keys);
        Assert.DoesNotContain("OfflineFrameRunner", result.ForbiddenTypesBySource[LogicalModule.Timeline].Keys);

        Assert.Contains("SceneProjectSession", result.ForbiddenTypesBySource[LogicalModule.Realtime].Keys);
        Assert.Contains("OfflineFrameRunner", result.ForbiddenTypesBySource[LogicalModule.Realtime].Keys);
        Assert.DoesNotContain("RealtimeRosterSession", result.ForbiddenTypesBySource[LogicalModule.Realtime].Keys);

        Assert.Contains("RealtimeRosterSession", result.ForbiddenTypesBySource[LogicalModule.Projects].Keys);
        Assert.Contains("SharedReplaySession", result.ForbiddenTypesBySource[LogicalModule.Projects].Keys);
        Assert.DoesNotContain("SceneProjectSession", result.ForbiddenTypesBySource[LogicalModule.Projects].Keys);
        Assert.DoesNotContain("SceneAnimationSession", result.ForbiddenTypesBySource[LogicalModule.Projects].Keys);
        Assert.Empty(result.ForbiddenTypesBySource[LogicalModule.Editing]);

        Assert.True(result.Violations.Count == 0,
            $"3E 5-module DAG violation(s):\n  {string.Join("\n  ", result.Violations)}");

        var staleAllowlist = FrozenCompatAllowlist
            .Except(result.ObservedAllowlistHits)
            .OrderBy(e => e.SourceFile, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.TargetType, StringComparer.Ordinal)
            .Select(e => $"{e.SourceFile} -> {e.TargetType}")
            .ToArray();
        Assert.True(staleAllowlist.Length == 0,
            $"Stale FrozenCompatAllowlist entry(s) should be removed:\n  {string.Join("\n  ", staleAllowlist)}");

        var staleNamespaceAllowlist = FrozenCompatNamespaceAllowlist
            .Except(result.ObservedNamespaceAllowlistHits)
            .OrderBy(e => e.SourceFile, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.NamespaceName, StringComparer.Ordinal)
            .Select(e => $"{e.SourceFile} -> {e.NamespaceName}")
            .ToArray();
        Assert.True(staleNamespaceAllowlist.Length == 0,
            $"Stale FrozenCompatNamespaceAllowlist entry(s) should be removed:\n  {string.Join("\n  ", staleNamespaceAllowlist)}");
    }

    [Theory]
    [InlineData("VpdMotionAdapter")]
    [InlineData("MmdBoneMotionAdapter")]
    public void RuntimeBoneInterpolationCannotCallTheTimelineAdapter(string runtimeType)
    {
        string file = runtimeType + ".cs";
        var result = EvaluateSyntheticDag(
        [
            ("PmmMotionAdapter.cs", LogicalModule.Timeline,
                "public static class PmmMotionAdapter { public static byte[] ConvertBoneInterpolation(byte[] bytes) => bytes; }"),
            (file, LogicalModule.Runtime,
                $"public static class {runtimeType} {{ public static byte[] Linear => PmmMotionAdapter.ConvertBoneInterpolation([]); }}")
        ], FrozenCompatAllowlist, FrozenCompatNamespaceAllowlist);

        Assert.Contains($"Runtime/{file} -> Timeline.PmmMotionAdapter", result.Violations);
    }

    [Fact]
    public void RuntimeCameraCannotCallTimelinePoseEvenWithTheCompatibilityOverload()
    {
        var result = EvaluateSyntheticDag(
        [
            ("PmmSceneTracks.cs", LogicalModule.Timeline,
                "public record struct PmmCameraPose { public int CreateCamera() => 1; }"),
            ("SceneAnimationSession.SceneTracks.cs", LogicalModule.Timeline,
                "public partial class SceneAnimationSession { public int ResolveCameraParentTransform(PmmCameraPose pose) => 0; }"),
            ("SceneAnimationSession.CameraParent.cs", LogicalModule.Runtime,
                "public partial class SceneAnimationSession { public int Camera => new PmmCameraPose().CreateCamera(); }")
        ], FrozenCompatAllowlist, FrozenCompatNamespaceAllowlist);

        Assert.Contains("Runtime/SceneAnimationSession.CameraParent.cs -> Timeline.PmmCameraPose", result.Violations);
    }

    [Fact]
    public void FiveModuleDagGuard_RejectsCrossModulePartialReverseReferencesAndAllowsDownwardBasePartials()
    {
        var files = new (string File, LogicalModule Module, string Source)[]
        {
            ("SceneAnimationSession.cs", LogicalModule.Runtime, "namespace Yukiori.Application; public sealed partial class SceneAnimationSession { }"),
            ("SceneAnimationSession.Timeline.cs", LogicalModule.Timeline, "namespace Yukiori.Application; public sealed partial class SceneAnimationSession { }"),
            ("SceneAnimationSession.Realtime.cs", LogicalModule.Realtime, "namespace Yukiori.Application; public sealed partial class SceneAnimationSession { }"),
            ("SceneAnimationSession.Editing.cs", LogicalModule.Editing, "namespace Yukiori.Application; public sealed partial class SceneAnimationSession { }"),

            ("OfflineFrameRunner.cs", LogicalModule.Timeline, "namespace Yukiori.Application; public static partial class OfflineFrameRunner { }"),
            ("OfflineProjectFrameRunner.cs", LogicalModule.Editing, "namespace Yukiori.Application; public static partial class OfflineFrameRunner { }"),

            ("RealtimeRosterSession.cs", LogicalModule.Realtime, "namespace Yukiori.Application; public sealed partial class RealtimeRosterSession { }"),
            ("RealtimeRosterSession.EditableCompat.cs", LogicalModule.Editing, "namespace Yukiori.Application; public sealed partial class RealtimeRosterSession { }"),
            ("SharedReplaySession.cs", LogicalModule.Realtime, "namespace Yukiori.Application; public sealed partial class SharedReplaySession { }"),
            ("SharedReplaySession.EditableCompat.cs", LogicalModule.Editing, "namespace Yukiori.Application; public sealed partial class SharedReplaySession { }"),

            ("SceneProjectSession.cs", LogicalModule.Editing, "namespace Yukiori.Application; public sealed partial class SceneProjectSession { }"),
            ("Formats/SceneProjectSession.Pma.cs", LogicalModule.Projects, "namespace Yukiori.Application; public sealed partial class SceneProjectSession { }"),

            // Negative controls: legal downward references to Runtime-anchored partial and permitted peers.
            ("CleanRuntime.cs", LogicalModule.Runtime, "namespace Yukiori.Application; internal sealed class CleanRuntime { SceneAnimationSession? s; }"),
            ("CleanProjects.cs", LogicalModule.Projects, "namespace Yukiori.Application; internal sealed class CleanProjects { SceneAnimationSession? s; SceneProjectSession? p; void Run() => _ = typeof(OfflineFrameRunner); }"),
            ("CleanEditing.cs", LogicalModule.Editing, "namespace Yukiori.Application; internal sealed class CleanEditing { SceneAnimationSession? a; RealtimeRosterSession? r; SharedReplaySession? sr; SceneProjectSession? p; void Run() => _ = typeof(OfflineFrameRunner); }"),

            // Positive violation cases: forbidden reverse references to cross-module partial anchor types and realtime hooks.
            ("LeakyRuntime.cs", LogicalModule.Runtime, "namespace Yukiori.Application; internal sealed class LeakyRuntime { SceneProjectSession? p; RealtimeRosterSession? r; SharedReplaySession? sr; void Run() => _ = typeof(OfflineFrameRunner); }"),
            ("LeakyTimeline.cs", LogicalModule.Timeline, "namespace Yukiori.Application; internal sealed class LeakyTimeline { SceneProjectSession? p; SharedReplaySession? sr; }"),
            ("LeakyRealtime.cs", LogicalModule.Realtime, "namespace Yukiori.Application; internal sealed class LeakyRealtime { SceneProjectSession? p; void Run() => _ = typeof(OfflineFrameRunner); }"),
            ("LeakyProjects.cs", LogicalModule.Projects, "namespace Yukiori.Application; internal sealed class LeakyProjects { RealtimeRosterSession? r; SharedReplaySession? sr; void Run() { JoinGuest(); JoinRosterActor(); } }")
        };

        var fileToModule = new Dictionary<string, LogicalModule>(StringComparer.OrdinalIgnoreCase);
        var scans = new Dictionary<string, CSharpFileScan>(StringComparer.OrdinalIgnoreCase);
        var typeToModules = new Dictionary<string, HashSet<LogicalModule>>(StringComparer.Ordinal);
        foreach (var (file, module, source) in files)
        {
            fileToModule[file] = module;
            var scan = CSharpBoundaryScanner.Parse(source);
            scans[file] = scan;
            foreach (string declaredType in scan.DeclaredTopLevelTypes)
            {
                if (!typeToModules.TryGetValue(declaredType, out var ownerModules))
                    typeToModules[declaredType] = ownerModules = [];
                ownerModules.Add(module);
            }
        }

        // Zero-exception edges (Timeline->Realtime, Realtime->Timeline, Projects->Realtime) must reject even if allowlisted.
        var attemptedBypassAllowlist = new HashSet<(string SourceFile, string TargetType)>
        {
            ("LeakyTimeline.cs", "SharedReplaySession"),
            ("LeakyRealtime.cs", "OfflineFrameRunner"),
            ("LeakyProjects.cs", "RealtimeRosterSession")
        };

        var result = EvaluateFiveModuleDag(
            fileToModule,
            scans,
            typeToModules,
            attemptedBypassAllowlist,
            new HashSet<(string SourceFile, string NamespaceName)>());

        // Clean files produce zero violations.
        Assert.DoesNotContain(result.Violations, v => v.Contains("CleanRuntime.cs", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Violations, v => v.Contains("CleanProjects.cs", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Violations, v => v.Contains("CleanEditing.cs", StringComparison.Ordinal));

        // All forbidden cross-module partial reverse references are caught, including zero-exception bypass attempts.
        Assert.Contains("Runtime/LeakyRuntime.cs -> Editing+Projects.SceneProjectSession", result.Violations);
        Assert.Contains("Runtime/LeakyRuntime.cs -> Realtime.RealtimeRosterSession", result.Violations);
        Assert.Contains("Runtime/LeakyRuntime.cs -> Realtime.SharedReplaySession", result.Violations);
        Assert.Contains("Runtime/LeakyRuntime.cs -> Timeline.OfflineFrameRunner", result.Violations);

        Assert.Contains("Timeline/LeakyTimeline.cs -> Editing+Projects.SceneProjectSession", result.Violations);
        Assert.Contains("Timeline/LeakyTimeline.cs -> Realtime.SharedReplaySession", result.Violations);

        Assert.Contains("Realtime/LeakyRealtime.cs -> Editing+Projects.SceneProjectSession", result.Violations);
        Assert.Contains("Realtime/LeakyRealtime.cs -> Timeline.OfflineFrameRunner", result.Violations);

        Assert.Contains("Projects/LeakyProjects.cs -> Realtime.RealtimeRosterSession", result.Violations);
        Assert.Contains("Projects/LeakyProjects.cs -> Realtime.SharedReplaySession", result.Violations);
        Assert.Contains("Projects/LeakyProjects.cs -> Realtime.JoinGuest", result.Violations);
        Assert.Contains("Projects/LeakyProjects.cs -> Realtime.JoinRosterActor", result.Violations);
        Assert.Equal(12, result.Violations.Count);
    }

    [Fact]
    public void FiveModuleDagGuard_RejectsCrossModulePartialMemberReferencesAcrossMethodsFieldsPropertiesEventsDelegatesAndNestedTypes()
    {
        var files = new (string File, LogicalModule Module, string Source)[]
        {
            ("Session.cs", LogicalModule.Runtime, """
                namespace Yukiori.Application;
                public sealed partial class Session
                {
                    private sealed record RuntimeRow(TimelineNested? BadNested = null);
                    internal int RuntimeCount;
                    internal void RuntimeBaseMethod() { }
                    partial void PartialHookToTimeline();

                    internal void LeakyRuntimeCaller(Session other)
                    {
                        TimelineMethod();
                        _ = timelineField;
                        timelineField = 1;
                        _ = TimelineProp;
                        TimelineProp = 2;
                        TimelineEvent += Handle;
                        System.Action del = TimelineMethod;
                        _ = del;
                        _ = nameof(timelineField);
                        _ = other.timelineField;
                        PartialHookToTimeline();
                        _ = RealtimeFlag;
                        RealtimeMethod();
                    }

                    private void Handle() { }
                }
                """),
            ("CleanRuntimeNegativeControl.cs", LogicalModule.Runtime, """
                namespace Yukiori.Application;
                public sealed partial class Session
                {
                    private sealed record LocalRow(int TimelineProp = 0);

                    // Isolated negative controls using real Timeline member names in shadowed / named-arg / unrelated-with positions.
                    internal void CleanRuntimeShadowAndInit(int timelineField, System.Collections.Generic.List<int> list)
                    {
                        _ = timelineField;
                        _ = list.Count;
                        var x = new LocalRow(TimelineProp: 1) with { TimelineProp = 2 };
                        _ = x;
                    }
                }
                """),
            ("Session.Timeline.cs", LogicalModule.Timeline, """
                namespace Yukiori.Application;
                public sealed partial class Session
                {
                    private sealed record TimelineNested(int Value);
                    private int timelineField;
                    private int TimelineProp { get; set; }
                    private event System.Action? TimelineEvent;
                    partial void PartialHookToTimeline() { }
                    private void TimelineMethod()
                    {
                        // Legal downward reference to Runtime member
                        RuntimeBaseMethod();
                        _ = RuntimeCount;
                        // Forbidden peer reference to Realtime partial member
                        if (RealtimeFlag) RealtimeMethod();
                    }
                }
                """),
            ("Session.Realtime.cs", LogicalModule.Realtime, """
                namespace Yukiori.Application;
                public sealed partial class Session
                {
                    public bool RealtimeInitProp { get; init; }
                    private bool RealtimeFlag => RuntimeCount > 0;
                    private void RealtimeMethod()
                    {
                        // Legal downward reference to Runtime member
                        RuntimeBaseMethod();
                        // Forbidden peer references to Timeline partial members
                        TimelineMethod();
                        timelineField = 3;
                        _ = this.TimelineProp;
                        TimelineEvent?.Invoke();
                    }
                }
                """),
            ("ExternalRealtimeCaller.cs", LogicalModule.Realtime, """
                namespace Yukiori.Application;
                internal sealed class ExternalRealtimeCaller
                {
                    internal void CallTimelineMember(Session session)
                    {
                        session.TimelineMethod();
                    }
                }
                """),
            ("ExternalTimelineCaller.cs", LogicalModule.Timeline, """
                namespace Yukiori.Application;
                internal sealed class ExternalTimelineCaller
                {
                    internal Session CreateWithRealtimeInit() => new Session() { RealtimeInitProp = true };
                }
                """),
            ("CleanEditingCaller.cs", LogicalModule.Editing, """
                namespace Yukiori.Application;
                public sealed partial class Session
                {
                    internal void EditingAllowedCaller()
                    {
                        RuntimeBaseMethod();
                        TimelineMethod();
                        RealtimeMethod();
                        _ = TimelineProp;
                        _ = RealtimeFlag;
                    }
                }
                """)
        };

        var fileToModule = new Dictionary<string, LogicalModule>(StringComparer.OrdinalIgnoreCase);
        var scans = new Dictionary<string, CSharpFileScan>(StringComparer.OrdinalIgnoreCase);
        var typeToModules = new Dictionary<string, HashSet<LogicalModule>>(StringComparer.Ordinal);
        foreach (var (file, module, source) in files)
        {
            fileToModule[file] = module;
            var scan = CSharpBoundaryScanner.Parse(source);
            scans[file] = scan;
            foreach (string declaredType in scan.DeclaredTopLevelTypes)
            {
                if (!typeToModules.TryGetValue(declaredType, out var ownerModules))
                    typeToModules[declaredType] = ownerModules = [];
                ownerModules.Add(module);
            }
        }

        var result = EvaluateFiveModuleDag(
            fileToModule,
            scans,
            typeToModules,
            new HashSet<(string SourceFile, string TargetType)>(),
            new HashSet<(string SourceFile, string NamespaceName)>());

        // Editing partial calling Runtime/Timeline/Realtime and isolated Runtime negative control produce zero violations.
        Assert.DoesNotContain(result.Violations, v => v.Contains("CleanEditingCaller.cs", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Violations, v => v.Contains("CleanRuntimeNegativeControl.cs", StringComparison.Ordinal));

        // Runtime -> Timeline partial members (method, field, property, event, nested type, partial hook) + Runtime -> Realtime
        Assert.Contains("Runtime/Session.cs -> Timeline.Session.TimelineMethod", result.Violations);
        Assert.Contains("Runtime/Session.cs -> Timeline.Session.timelineField", result.Violations);
        Assert.Contains("Runtime/Session.cs -> Timeline.Session.TimelineProp", result.Violations);
        Assert.Contains("Runtime/Session.cs -> Timeline.Session.TimelineEvent", result.Violations);
        Assert.Contains("Runtime/Session.cs -> Timeline.Session.TimelineNested", result.Violations);
        Assert.Contains("Runtime/Session.cs -> Timeline.Session.PartialHookToTimeline", result.Violations);
        Assert.Contains("Runtime/Session.cs -> Realtime.Session.RealtimeFlag", result.Violations);
        Assert.Contains("Runtime/Session.cs -> Realtime.Session.RealtimeMethod", result.Violations);

        // Timeline <-> Realtime peer partial member violations
        Assert.Contains("Timeline/Session.Timeline.cs -> Realtime.Session.RealtimeFlag", result.Violations);
        Assert.Contains("Timeline/Session.Timeline.cs -> Realtime.Session.RealtimeMethod", result.Violations);
        Assert.Contains("Realtime/Session.Realtime.cs -> Timeline.Session.TimelineMethod", result.Violations);
        Assert.Contains("Realtime/Session.Realtime.cs -> Timeline.Session.timelineField", result.Violations);
        Assert.Contains("Realtime/Session.Realtime.cs -> Timeline.Session.TimelineProp", result.Violations);
        Assert.Contains("Realtime/Session.Realtime.cs -> Timeline.Session.TimelineEvent", result.Violations);

        // External file in Realtime calling Timeline-owned member on Session instance,
        // and external file in Timeline initializing Realtime-owned init property on Session.
        Assert.Contains("Realtime/ExternalRealtimeCaller.cs -> Timeline.Session.TimelineMethod", result.Violations);
        Assert.Contains("Timeline/ExternalTimelineCaller.cs -> Realtime.Session.RealtimeInitProp", result.Violations);
        Assert.Equal(16, result.Violations.Count);
    }

    [Fact]
    public void B1_B3_B4_FiveModuleDagGuard_BlocksGenericFieldInitSwitchShadowingAndNullForgivingAliasPropertyWithBypasses()
    {
        var files = new (string File, LogicalModule Module, string Source)[]
        {
            ("Session.cs", LogicalModule.Runtime, """
                namespace Yukiori.Application;
                public sealed partial record Session
                {
                    private readonly System.Collections.Generic.Dictionary<string, int> map =
                        new System.Collections.Generic.Dictionary<string, int>(TimelineComparer);
                    private readonly object nestedHolder =
                        new System.Collections.Generic.Dictionary<string, TimelineNested>();

                    internal int EvalSwitchAndShadow(int mode, Session? other)
                    {
                        var v = mode switch { 0 => 1, TimelineConst => 2, _ => 3 };
                        _ = TimelineProp;
                        if (false) { int TimelineProp = 0; _ = TimelineProp; }
                        other!.TimelineMethod();
                        _ = this with { RealtimeInitProp = true };
                        _ = other with { RealtimePeerWithProp = true };
                        return v;
                    }
                }
                """),
            ("CleanRuntimeNegativeControl.cs", LogicalModule.Runtime, """
                namespace Yukiori.Application;
                public sealed partial record Session
                {
                    private sealed record LocalRow(int TimelineProp = 0);
                    internal void CleanShadowAndUnrelatedWith(int TimelineProp, System.Collections.Generic.List<int> list)
                    {
                        _ = TimelineProp;
                        _ = list.Count;
                        var row = new LocalRow(TimelineProp: 1) with { TimelineProp = 2 };
                        _ = row;
                    }
                }
                """),
            ("Session.Timeline.cs", LogicalModule.Timeline, """
                namespace Yukiori.Application;
                public sealed partial record Session
                {
                    private sealed record TimelineNested(int Value);
                    private const int TimelineConst = 7;
                    private static readonly System.Collections.Generic.IEqualityComparer<string> TimelineComparer = System.StringComparer.Ordinal;
                    private int TimelineProp { get; set; }
                    public static void TimelineStaticMethod() { }
                    public void TimelineMethod() { }
                }
                """),
            ("Session.Realtime.cs", LogicalModule.Realtime, """
                namespace Yukiori.Application;
                public sealed partial record Session
                {
                    public bool RealtimeInitProp { get; init; }
                    public bool RealtimePeerWithProp { get; init; }
                }
                """),
            ("ExternalRealtimeBypass.cs", LogicalModule.Realtime, """
                using static Yukiori.Application.Session;
                using S = Yukiori.Application.Session;
                namespace Yukiori.Application;
                internal sealed class ExternalRealtimeBypass
                {
                    private Session? Current { get; }
                    private Session? ExprCurrent => Current;
                    internal void Run(S? aliasSession)
                    {
                        TimelineStaticMethod();
                        S.TimelineStaticMethod();
                        aliasSession!.TimelineMethod();
                        Current.TimelineMethod();
                        ExprCurrent!.TimelineMethod();
                        var q = new Yukiori.Application.Session();
                        q.TimelineMethod();
                    }
                }
                """),
            ("ExternalTimelineWithBypass.cs", LogicalModule.Timeline, """
                namespace Yukiori.Application;
                internal sealed class ExternalTimelineWithBypass
                {
                    private Session? Current { get; }
                    internal Session Mutate() => Current! with { RealtimeInitProp = true };
                }
                """)
        };

        var result = EvaluateSyntheticDag(files);

        Assert.DoesNotContain(result.Violations, v => v.Contains("CleanRuntimeNegativeControl.cs", StringComparison.Ordinal));
        Assert.Contains("Runtime/Session.cs -> Timeline.Session.TimelineComparer", result.Violations);
        Assert.Contains("Runtime/Session.cs -> Timeline.Session.TimelineNested", result.Violations);
        Assert.Contains("Runtime/Session.cs -> Timeline.Session.TimelineConst", result.Violations);
        Assert.Contains("Runtime/Session.cs -> Timeline.Session.TimelineProp", result.Violations);
        Assert.Contains("Runtime/Session.cs -> Timeline.Session.TimelineMethod", result.Violations);
        Assert.Contains("Runtime/Session.cs -> Realtime.Session.RealtimeInitProp", result.Violations);
        Assert.Contains("Runtime/Session.cs -> Realtime.Session.RealtimePeerWithProp", result.Violations);
        Assert.Contains("Realtime/ExternalRealtimeBypass.cs -> Timeline.Session.TimelineStaticMethod", result.Violations);
        Assert.Contains("Realtime/ExternalRealtimeBypass.cs -> Timeline.Session.TimelineMethod", result.Violations);
        Assert.Contains("Timeline/ExternalTimelineWithBypass.cs -> Realtime.Session.RealtimeInitProp", result.Violations);
        Assert.Equal(10, result.Violations.Count);
    }

    [Fact]
    public void AcpR2_FiveModuleDagGuard_BlocksParenthesizedLambdaLeakSwitchTuplePatternsChainedWithAndMultiDeclPatterns()
    {
        var files = new (string File, LogicalModule Module, string Source)[]
        {
            ("Session.cs", LogicalModule.Runtime, """
                namespace Yukiori.Application;
                public sealed partial record Session
                {
                    public Session(System.Func<int, int> fn) { }
                    public Session() : this(x => x + 1) { }

                    internal int BypassAttempts(int mode, int left, int right, Session? other)
                    {
                        System.Action<int> a = (TimelineMethod) => { _ = TimelineMethod; };
                        TimelineMethod();

                        System.Func<int, int, int> b = (int x, int TimelineProp) => x + TimelineProp;
                        _ = TimelineProp;

                        int p = mode switch { (TimelineConst) => 2, _ => 3 };
                        int q = (left, right) switch { (TimelineConstA, TimelineConstB) => 1, _ => 2 };

                        _ = this with { } with { RealtimeChainedWithProp = true };
                        _ = new Session { } with { RealtimeObjInitWithProp = true };
                        _ = new Session()! with { RealtimeNewBangWithProp = true };
                        _ = a;
                        _ = b;
                        _ = other;
                        return p + q;
                    }
                }
                """),
            ("CleanRuntimeNegativeControl.cs", LogicalModule.Runtime, """
                namespace Yukiori.Application;
                public sealed partial record Session
                {
                    internal int CleanControl(int mode)
                    {
                        System.Action<int> blockLambda = (TimelineMethod) => { _ = TimelineMethod; };
                        System.Func<int, int, int> armLambda = mode switch
                        {
                            0 => (TimelineConst, TimelineProp) => TimelineConst + TimelineProp,
                            _ => (TimelineConstA, TimelineConstB) => TimelineConstA + TimelineConstB
                        };
                        using (var TimelineMethodLocal = System.IO.Stream.Null)
                            Invoke(() => { _ = TimelineMethodLocal; }, TimelineMethodLocal);
                        _ = blockLambda;
                        return armLambda(mode, 1);
                    }

                    private static void Invoke(System.Action action, object? arg) { _ = action; _ = arg; }
                }
                """),
            ("Session.Timeline.cs", LogicalModule.Timeline, """
                namespace Yukiori.Application;
                public sealed partial record Session
                {
                    public Session(string tag) : this(x => x + 1) { }
                    private const int TimelineConst = 1;
                    private const int TimelineConstA = 2;
                    private const int TimelineConstB = 3;
                    private int TimelineProp { get; set; }
                    public void TimelineMethod() { }
                    public void TimelineAfterCtorMethod() { }
                    public bool TimelineWhenPred() => true;
                }
                """),
            ("Session.Realtime.cs", LogicalModule.Realtime, """
                namespace Yukiori.Application;
                public sealed partial record Session
                {
                    public bool RealtimeChainedWithProp { get; init; }
                    public bool RealtimeObjInitWithProp { get; init; }
                    public bool RealtimeNewBangWithProp { get; init; }
                }
                """),
            ("ExternalRealtimeEdgeBypass.cs", LogicalModule.Realtime, """
                namespace Yukiori.Application;
                internal sealed class ExternalRealtimeEdgeBypass
                {
                    private Session? first, second;
                    internal int Run(object? raw)
                    {
                        _ = first;
                        second!.TimelineMethod();
                        switch (raw)
                        {
                            case Session caseSession:
                                caseSession.TimelineAfterCtorMethod();
                                break;
                        }
                        return raw switch
                        {
                            Session whenSession when whenSession.TimelineWhenPred() => 1,
                            _ => 0
                        };
                    }
                }
                """),
            ("ExternalTimelineChainedWithBypass.cs", LogicalModule.Timeline, """
                namespace Yukiori.Application;
                internal sealed class ExternalTimelineChainedWithBypass
                {
                    private Session? Current { get; }
                    internal Session MutateA() => Current with { } with { RealtimeChainedWithProp = true };
                    internal Session MutateB() => new Session { } with { RealtimeObjInitWithProp = true };
                    internal Session MutateC() => new Session()! with { RealtimeNewBangWithProp = true };
                }
                """)
        };

        var result = EvaluateSyntheticDag(files);

        Assert.DoesNotContain(result.Violations, v => v.Contains("CleanRuntimeNegativeControl.cs", StringComparison.Ordinal));
        Assert.Contains("Runtime/Session.cs -> Timeline.Session.TimelineMethod", result.Violations);
        Assert.Contains("Runtime/Session.cs -> Timeline.Session.TimelineProp", result.Violations);
        Assert.Contains("Runtime/Session.cs -> Timeline.Session.TimelineConst", result.Violations);
        Assert.Contains("Runtime/Session.cs -> Timeline.Session.TimelineConstA", result.Violations);
        Assert.Contains("Runtime/Session.cs -> Timeline.Session.TimelineConstB", result.Violations);
        Assert.Contains("Runtime/Session.cs -> Realtime.Session.RealtimeChainedWithProp", result.Violations);
        Assert.Contains("Runtime/Session.cs -> Realtime.Session.RealtimeObjInitWithProp", result.Violations);
        Assert.Contains("Runtime/Session.cs -> Realtime.Session.RealtimeNewBangWithProp", result.Violations);
        Assert.Contains("Realtime/ExternalRealtimeEdgeBypass.cs -> Timeline.Session.TimelineMethod", result.Violations);
        Assert.Contains("Realtime/ExternalRealtimeEdgeBypass.cs -> Timeline.Session.TimelineAfterCtorMethod", result.Violations);
        Assert.Contains("Realtime/ExternalRealtimeEdgeBypass.cs -> Timeline.Session.TimelineWhenPred", result.Violations);
        Assert.Contains("Timeline/ExternalTimelineChainedWithBypass.cs -> Realtime.Session.RealtimeChainedWithProp", result.Violations);
        Assert.Contains("Timeline/ExternalTimelineChainedWithBypass.cs -> Realtime.Session.RealtimeObjInitWithProp", result.Violations);
        Assert.Contains("Timeline/ExternalTimelineChainedWithBypass.cs -> Realtime.Session.RealtimeNewBangWithProp", result.Violations);
        Assert.Equal(14, result.Violations.Count);
    }

    [Fact]
    public void AcpR3_FiveModuleDagGuard_BlocksExprLambdaCrossCommaGlobalAndIsAndPatternsAndPreservesGenericCommaControls()
    {
        var files = new (string File, LogicalModule Module, string Source)[]
        {
            ("Session.cs", LogicalModule.Runtime, """
                namespace Yukiori.Application;
                public sealed partial record Session
                {
                    internal System.Func<int, int> CrossCommaBypassAttempts(int mode)
                    {
                        System.Func<int, int> f = mode switch
                        {
                            0 => (TimelineConstAcrossArm) => TimelineConstAcrossArm + 1,
                            (TimelineConstAcrossArm) => _ => 0,
                            1 => (TimelineBodyAcrossArm) => TimelineBodyAcrossArm + 2,
                            2 => _ => TimelineBodyAcrossArm,
                            _ => _ => 0
                        };

                        Invoke((TimelineMethod) => TimelineMethod + 1, TimelineMethod());
                        Invoke((TimelineCompareProp) => TimelineCompareProp < mode, TimelineCompareProp > 0);
                        return f;
                    }

                    private static void Invoke(System.Func<int, int> fn, object? arg) { _ = fn; _ = arg; }
                    private static void Invoke(System.Func<int, bool> fn, bool arg) { _ = fn; _ = arg; }
                }
                """),
            ("CleanRuntimeNegativeControl.cs", LogicalModule.Runtime, """
                namespace Yukiori.Application;
                public sealed partial record Session
                {
                    private sealed class LocalBox
                    {
                        public int Value { get; init; }
                        public void Use(object? s) { _ = s; }
                    }

                    internal void CleanGenericCommaAndObjInitControls(int mode)
                    {
                        System.Func<int, string> g = TimelineProp => Combine<int, string>(TimelineProp);
                        System.Func<int, int, int> arm = mode switch
                        {
                            0 => Make<int, string>() ?? (TimelineConstAcrossArm, TimelineBodyAcrossArm) => TimelineConstAcrossArm + TimelineBodyAcrossArm,
                            _ => (_, _) => 0
                        };
                        using (var TimelineMethod = System.IO.Stream.Null)
                            new LocalBox { Value = 1 }.Use(TimelineMethod);
                        _ = g;
                        _ = arm;
                    }

                    private static string Combine<T1, T2>(int v) => v.ToString();
                    private static System.Func<int, int, int>? Make<T1, T2>() => null;
                }
                """),
            ("Session.Timeline.cs", LogicalModule.Timeline, """
                namespace Yukiori.Application;
                public sealed partial record Session
                {
                    private const int TimelineConstAcrossArm = 1;
                    private int TimelineBodyAcrossArm { get; set; }
                    private int TimelineProp { get; set; }
                    private int TimelineCompareProp { get; set; }
                    public int TimelineMethod() => 0;
                    public void TimelineViaGlobalCase() { }
                    public void TimelineViaIsAndPattern() { }
                }
                """),
            ("ExternalRealtimeGlobalAndIsAndBypass.cs", LogicalModule.Realtime, """
                namespace Yukiori.Application;
                internal sealed class ExternalRealtimeGlobalAndIsAndBypass
                {
                    internal void Run(object? raw)
                    {
                        switch (raw)
                        {
                            case global::Yukiori.Application.Session globalSession:
                                globalSession.TimelineViaGlobalCase();
                                break;
                        }

                        if (raw is Session andSession and not null)
                            andSession.TimelineViaIsAndPattern();
                    }
                }
                """)
        };

        var result = EvaluateSyntheticDag(files);

        Assert.DoesNotContain(result.Violations, v => v.Contains("CleanRuntimeNegativeControl.cs", StringComparison.Ordinal));
        Assert.Contains("Runtime/Session.cs -> Timeline.Session.TimelineConstAcrossArm", result.Violations);
        Assert.Contains("Runtime/Session.cs -> Timeline.Session.TimelineBodyAcrossArm", result.Violations);
        Assert.Contains("Runtime/Session.cs -> Timeline.Session.TimelineMethod", result.Violations);
        Assert.Contains("Runtime/Session.cs -> Timeline.Session.TimelineCompareProp", result.Violations);
        Assert.Contains("Realtime/ExternalRealtimeGlobalAndIsAndBypass.cs -> Timeline.Session.TimelineViaGlobalCase", result.Violations);
        Assert.Contains("Realtime/ExternalRealtimeGlobalAndIsAndBypass.cs -> Timeline.Session.TimelineViaIsAndPattern", result.Violations);
        Assert.Equal(6, result.Violations.Count);
    }

    [Fact]
    public void AcpR4_FiveModuleDagGuard_BlocksGenericComparisonBypassPathsAndExternalCaseSwitchAndPatterns()
    {
        var files = new (string File, LogicalModule Module, string Source)[]
        {
            ("Session.cs", LogicalModule.Runtime, """
                namespace Yukiori.Application;
                public sealed partial record Session
                {
                    internal bool GenericComparisonBypassAttempts(int mode, int a, int b, int[] arr, int idx, int where, int when)
                    {
                        // Path A: trailing comma before `> (Const) => true` relational switch arm.
                        bool pathA = mode switch
                        {
                            0 => a < b,
                            > (TimelineConstPathA) => true,
                            _ => false
                        };

                        // Path B: single-element parenthesized expressions and array indexers in comparisons.
                        Invoke((TimelinePathBParenRhs) => TimelinePathBParenRhs < (mode), TimelinePathBParenRhs > (0));
                        Invoke((TimelinePathBParenLhs) => TimelinePathBParenLhs < mode, (TimelinePathBParenLhs) > (0));
                        Invoke((TimelinePathBIndexer) => TimelinePathBIndexer < arr[idx], TimelinePathBIndexer > (0));

                        // Path C: top-level `>>` shift and contextual keyword variables (`where`/`when`).
                        Invoke((TimelinePathCRightShift) => TimelinePathCRightShift < mode, TimelinePathCRightShift >> 1);
                        Invoke((TimelinePathCWhereVar) => TimelinePathCWhereVar < mode, TimelinePathCWhereVar > where);
                        Invoke((TimelinePathCWhenVar) => TimelinePathCWhenVar < mode, TimelinePathCWhenVar > when);

                        return pathA;
                    }

                    private static void Invoke(System.Func<int, bool> fn, bool arg) { _ = fn; _ = arg; }
                    private static void Invoke(System.Func<int, bool> fn, int arg) { _ = fn; _ = arg; }
                }
                """),
            ("CleanRuntimeNegativeControl.cs", LogicalModule.Runtime, """
                namespace Yukiori.Application;
                public sealed partial record Session
                {
                    internal void CleanGenericTypeControls()
                    {
                        System.Func<int, string> gUnbound =
                            TimelineConstPathA => FormatType(typeof(System.Collections.Generic.Dictionary<,>), TimelineConstPathA);
                        System.Func<int, string> gTupleRank =
                            TimelinePathBParenRhs => Combine<(int, string), int[,]>(TimelinePathBParenRhs);
                        System.Func<int, string> gNested =
                            TimelinePathCRightShift => Combine<int, System.Collections.Generic.Dictionary<string, int>>(TimelinePathCRightShift);
                        System.Func<object, bool> gPatternAnd =
                            TimelinePathCWhereVar => TimelinePathCWhereVar is System.Collections.Generic.Dictionary<int, string> and not null && Check(TimelinePathCWhereVar);

                        _ = gUnbound;
                        _ = gTupleRank;
                        _ = gNested;
                        _ = gPatternAnd;
                    }

                    private static string FormatType(System.Type t, int v) => t.Name + v;
                    private static string Combine<T1, T2>(int v) => v.ToString();
                    private static bool Check(object o) => o is not null;
                }
                """),
            ("Session.Timeline.cs", LogicalModule.Timeline, """
                namespace Yukiori.Application;
                public sealed partial record Session
                {
                    private const int TimelineConstPathA = 10;
                    private int TimelinePathBParenRhs { get; set; }
                    private int TimelinePathBParenLhs { get; set; }
                    private int TimelinePathBIndexer { get; set; }
                    private int TimelinePathCRightShift { get; set; }
                    private int TimelinePathCWhereVar { get; set; }
                    private int TimelinePathCWhenVar { get; set; }
                    public void TimelineViaCaseAndPattern() { }
                    public int TimelineViaSwitchArmAndPattern() => 1;
                    public void TimelineViaParenIsAndPattern() { }
                }
                """),
            ("ExternalRealtimeAndPatternBypass.cs", LogicalModule.Realtime, """
                namespace Yukiori.Application;
                internal sealed class ExternalRealtimeAndPatternBypass
                {
                    internal int Run(object? raw)
                    {
                        switch (raw)
                        {
                            case Session caseAndSession and not null:
                                caseAndSession.TimelineViaCaseAndPattern();
                                break;
                        }

                        int armValue = raw switch
                        {
                            Session armAndSession and not null => armAndSession.TimelineViaSwitchArmAndPattern(),
                            _ => 0
                        };

                        if (raw is (Session parenAndSession and not null))
                            parenAndSession.TimelineViaParenIsAndPattern();

                        return armValue;
                    }
                }
                """)
        };

        var result = EvaluateSyntheticDag(files);

        Assert.DoesNotContain(result.Violations, v => v.Contains("CleanRuntimeNegativeControl.cs", StringComparison.Ordinal));
        Assert.Contains("Runtime/Session.cs -> Timeline.Session.TimelineConstPathA", result.Violations);
        Assert.Contains("Runtime/Session.cs -> Timeline.Session.TimelinePathBParenRhs", result.Violations);
        Assert.Contains("Runtime/Session.cs -> Timeline.Session.TimelinePathBParenLhs", result.Violations);
        Assert.Contains("Runtime/Session.cs -> Timeline.Session.TimelinePathBIndexer", result.Violations);
        Assert.Contains("Runtime/Session.cs -> Timeline.Session.TimelinePathCRightShift", result.Violations);
        Assert.Contains("Runtime/Session.cs -> Timeline.Session.TimelinePathCWhereVar", result.Violations);
        Assert.Contains("Runtime/Session.cs -> Timeline.Session.TimelinePathCWhenVar", result.Violations);
        Assert.Contains("Realtime/ExternalRealtimeAndPatternBypass.cs -> Timeline.Session.TimelineViaCaseAndPattern", result.Violations);
        Assert.Contains("Realtime/ExternalRealtimeAndPatternBypass.cs -> Timeline.Session.TimelineViaSwitchArmAndPattern", result.Violations);
        Assert.Contains("Realtime/ExternalRealtimeAndPatternBypass.cs -> Timeline.Session.TimelineViaParenIsAndPattern", result.Violations);
        Assert.Equal(10, result.Violations.Count);
    }

    [Fact]
    public void AcpR5_FiveModuleDagGuard_BlocksMultiplicationNullConditionalPredefinedDotAndNegatedRelationalPatterns()
    {
        var files = new (string File, LogicalModule Module, string Source)[]
        {
            ("Session.cs", LogicalModule.Runtime, """
                namespace Yukiori.Application;
                public sealed partial record Session
                {
                    private sealed class ValueHolder
                    {
                        public int Value { get; init; }
                    }

                    internal bool AcpR5BypassAttempts(int mode, int a, int b, ValueHolder? holder)
                    {
                        Invoke((TimelineMulRhs) => TimelineMulRhs < a * b, TimelineMulRhs > (0));
                        Invoke((TimelineMulLhs) => TimelineMulLhs < a, TimelineMulLhs * b > (0));
                        Invoke((TimelineNullCond) => TimelineNullCond < holder?.Value, TimelineNullCond > (0));
                        Invoke((TimelinePredefinedMember) => TimelinePredefinedMember < int.MaxValue, TimelinePredefinedMember > (0));

                        bool negRel = mode switch
                        {
                            0 => a < b,
                            not > (TimelineConstNegRel) => true,
                            _ => false
                        };

                        return negRel;
                    }

                    private static void Invoke(System.Func<int, bool> fn, bool arg) { _ = fn; _ = arg; }
                }
                """),
            ("CleanRuntimeNegativeControl.cs", LogicalModule.Runtime, """
                namespace Yukiori.Application;
                public sealed partial record Session
                {
                    private sealed class Outer<TOuter>
                    {
                        public sealed class Inner<TInner> { }
                    }

                    internal unsafe void CleanAcpR5GenericTypeControls()
                    {
                        System.Func<int, string> gNestedQualified =
                            TimelineMulRhs => Combine<Outer<int>.Inner<string>, int>(TimelineMulRhs);
                        System.Func<int, string> gGlobalArrayNullable =
                            TimelineMulLhs => Combine<global::System.Collections.Generic.Dictionary<string, int?>[]?, int>(TimelineMulLhs);
                        System.Func<int, string> gPointerNamedTuple =
                            TimelineNullCond => Combine<(int* Ptr, int? Opt, int[] Arr), int>(TimelineNullCond);
                        System.Func<int, string> gUnbound =
                            TimelineConstNegRel => FormatType(typeof(System.Collections.Generic.Dictionary<,>), TimelineConstNegRel);

                        _ = gNestedQualified;
                        _ = gGlobalArrayNullable;
                        _ = gPointerNamedTuple;
                        _ = gUnbound;
                    }

                    private static string FormatType(System.Type t, int v) => t.Name + v;
                    private static string Combine<T1, T2>(int v) => v.ToString();
                }
                """),
            ("Session.Timeline.cs", LogicalModule.Timeline, """
                namespace Yukiori.Application;
                public sealed partial record Session
                {
                    private int TimelineMulRhs { get; set; }
                    private int TimelineMulLhs { get; set; }
                    private int TimelineNullCond { get; set; }
                    private int TimelinePredefinedMember { get; set; }
                    private const int TimelineConstNegRel = 10;
                }
                """)
        };

        var result = EvaluateSyntheticDag(files);

        Assert.DoesNotContain(result.Violations, v => v.Contains("CleanRuntimeNegativeControl.cs", StringComparison.Ordinal));
        Assert.Contains("Runtime/Session.cs -> Timeline.Session.TimelineMulRhs", result.Violations);
        Assert.Contains("Runtime/Session.cs -> Timeline.Session.TimelineMulLhs", result.Violations);
        Assert.Contains("Runtime/Session.cs -> Timeline.Session.TimelineNullCond", result.Violations);
        Assert.Contains("Runtime/Session.cs -> Timeline.Session.TimelinePredefinedMember", result.Violations);
        Assert.Contains("Runtime/Session.cs -> Timeline.Session.TimelineConstNegRel", result.Violations);
        Assert.Equal(5, result.Violations.Count);
    }

    [Fact]
    public void B2_FiveModuleDagGuard_BlocksCrossModuleSameNameOverloadsAndNestedPartialTypes()
    {
        var files = new (string File, LogicalModule Module, string Source)[]
        {
            ("Session.cs", LogicalModule.Runtime, """
                namespace Yukiori.Application;
                public sealed partial class Session
                {
                    internal void Apply(int x) { }
                    internal void CallTimelineOverload() => Apply("from-runtime");
                    private partial class Inner
                    {
                        internal void RunInner() => TimelineInnerOnly();
                    }
                }
                """),
            ("Session.Timeline.cs", LogicalModule.Timeline, """
                namespace Yukiori.Application;
                public sealed partial class Session
                {
                    internal void Apply(string tag) { }
                    internal void Step(int frame) => Step(1.5f);
                    private partial class Inner
                    {
                        internal void TimelineInnerOnly() { }
                    }
                }
                """),
            ("Session.Realtime.cs", LogicalModule.Realtime, """
                namespace Yukiori.Application;
                public sealed partial class Session
                {
                    internal void Step(float dt) => Step(1);
                }
                """)
        };

        var result = EvaluateSyntheticDag(files);

        // 1. Cross-module same-name overloads and nested partial split must be flagged as conflicts.
        Assert.Contains(result.Violations, v => v.Contains("Session.Apply", StringComparison.Ordinal) && v.Contains("Runtime+Timeline", StringComparison.Ordinal));
        Assert.Contains(result.Violations, v => v.Contains("Session.Step", StringComparison.Ordinal) && v.Contains("Timeline+Realtime", StringComparison.Ordinal));
        Assert.Contains(result.Violations, v => v.Contains("Session.Inner", StringComparison.Ordinal) && v.Contains("Runtime+Timeline", StringComparison.Ordinal));

        // 2. Calls across overloads and inside nested partial must also be blocked.
        Assert.Contains("Runtime/Session.cs -> Timeline.Session.Apply", result.Violations);
        Assert.Contains("Timeline/Session.Timeline.cs -> Realtime.Session.Step", result.Violations);
        Assert.Contains("Realtime/Session.Realtime.cs -> Timeline.Session.Step", result.Violations);
        Assert.Contains("Runtime/Session.cs -> Timeline.Session.Inner.TimelineInnerOnly", result.Violations);
    }

    [Fact]
    public void B5_FiveModuleDagGuard_BlocksAllowlistedCrossForbiddenPartialEscalation()
    {
        var files = new (string File, LogicalModule Module, string Source)[]
        {
            ("OfflineRunner.cs", LogicalModule.Timeline, """
                namespace Yukiori.Application;
                public static partial class OfflineRunner
                {
                    public static void TimelineOnlyAction() { }
                }
                """),
            ("OfflineRunner.Editing.cs", LogicalModule.Editing, """
                namespace Yukiori.Application;
                public static partial class OfflineRunner
                {
                    public static void EditingOnlyAction() { }
                }
                """),
            ("CrossControlState.cs", LogicalModule.Editing, """
                namespace Yukiori.Application;
                public sealed partial class CrossControlState
                {
                    public static void EditingControlAction() { }
                }
                """),
            ("CrossControlState.Projects.cs", LogicalModule.Projects, """
                namespace Yukiori.Application;
                public sealed partial class CrossControlState
                {
                    public static void ProjectsOnlyAction() { }
                }
                """),
            // Allowlisted for Timeline-anchored OfflineRunner: calling TimelineOnlyAction is covered by allowlist,
            // but escalating to EditingOnlyAction must be blocked.
            ("CompatRuntimeRunner.cs", LogicalModule.Runtime, """
                namespace Yukiori.Application;
                internal sealed class CompatRuntimeRunner
                {
                    internal void Run()
                    {
                        OfflineRunner.TimelineOnlyAction();
                        OfflineRunner.EditingOnlyAction();
                    }
                }
                """),
            // Allowlisted for CrossControlState spanning {Editing, Projects}: escalating to ProjectsOnlyAction must be blocked.
            ("CompatTimelineControl.cs", LogicalModule.Timeline, """
                namespace Yukiori.Application;
                internal sealed class CompatTimelineControl
                {
                    internal void Run() => CrossControlState.ProjectsOnlyAction();
                }
                """),
            // Allowlisted type-only reference without member access should not trigger spurious member violation.
            ("CompatRuntimeTypeOnly.cs", LogicalModule.Runtime, """
                namespace Yukiori.Application;
                internal sealed class CompatRuntimeTypeOnly
                {
                    internal CrossControlState? PassThrough(object? raw) => raw as CrossControlState;
                }
                """)
        };

        var allowlist = new HashSet<(string SourceFile, string TargetType)>
        {
            ("CompatRuntimeRunner.cs", "OfflineRunner"),
            ("CompatTimelineControl.cs", "CrossControlState"),
            ("CompatRuntimeTypeOnly.cs", "CrossControlState")
        };

        var result = EvaluateSyntheticDag(files, allowlist);

        Assert.DoesNotContain(result.Violations, v => v.Contains("CompatRuntimeTypeOnly.cs", StringComparison.Ordinal));
        Assert.DoesNotContain("Runtime/CompatRuntimeRunner.cs -> Timeline.OfflineRunner.TimelineOnlyAction", result.Violations);
        Assert.Contains("Runtime/CompatRuntimeRunner.cs -> Editing.OfflineRunner.EditingOnlyAction", result.Violations);
        Assert.Contains("Timeline/CompatTimelineControl.cs -> Projects.CrossControlState.ProjectsOnlyAction", result.Violations);
    }

    private static DagEvaluationResult EvaluateSyntheticDag(
        (string File, LogicalModule Module, string Source)[] files,
        IReadOnlySet<(string SourceFile, string TargetType)>? compatAllowlist = null,
        IReadOnlySet<(string SourceFile, string NamespaceName)>? compatNamespaceAllowlist = null)
    {
        var fileToModule = new Dictionary<string, LogicalModule>(StringComparer.OrdinalIgnoreCase);
        var scans = new Dictionary<string, CSharpFileScan>(StringComparer.OrdinalIgnoreCase);
        var typeToModules = new Dictionary<string, HashSet<LogicalModule>>(StringComparer.Ordinal);
        foreach (var (file, module, source) in files)
        {
            fileToModule[file] = module;
            var scan = CSharpBoundaryScanner.Parse(source);
            scans[file] = scan;
            foreach (string declaredType in scan.DeclaredTopLevelTypes)
            {
                if (!typeToModules.TryGetValue(declaredType, out var ownerModules))
                    typeToModules[declaredType] = ownerModules = [];
                ownerModules.Add(module);
            }
        }

        return EvaluateFiveModuleDag(
            fileToModule,
            scans,
            typeToModules,
            compatAllowlist ?? new HashSet<(string SourceFile, string TargetType)>(),
            compatNamespaceAllowlist ?? new HashSet<(string SourceFile, string NamespaceName)>());
    }

    [Fact]
    public void C12_ProjectPhysicsSettingsAndRuntimeProviderAreDecoupled()
    {
        string repoRoot = StageCAcceptanceAndDecouplingTests.FindRepoRoot();
        string appDir = ApplicationSourceDir();
        string physicsRuntimeDir = Path.Combine(repoRoot, "src", "Yukiori.Physics.Runtime");

        // 1. ProjectPhysicsSettings.cs owns only pure physics policy types without editor/project-provider coupling.
        string physicsSettingsPath = Path.Combine(appDir, "ProjectPhysicsSettings.cs");
        Assert.True(File.Exists(physicsSettingsPath), "Expected standalone src/Yukiori.Application/ProjectPhysicsSettings.cs.");
        var physicsSettingsScan = CSharpBoundaryScanner.ParseFile(physicsSettingsPath);
        Assert.Contains("ProjectPhysicsBackend", physicsSettingsScan.DeclaredTopLevelTypes);
        Assert.Contains("ProjectPhysicsSettings", physicsSettingsScan.DeclaredTopLevelTypes);
        CSharpBoundaryScanner.AssertNoForbiddenIdentifiers("ProjectPhysicsSettings.cs", physicsSettingsScan,
            ["EditableSceneObject", "IProjectPhysicsBackendProvider", "ProjectSettingsBackendProvider",
             "ProjectSettings", "SceneProjectSession", "SceneCompositionEditor", "OfflineFramePlan"]);

        // 2. ProjectSettings.cs no longer declares ProjectPhysicsBackend or ProjectPhysicsSettings.
        var projectSettingsScan = CSharpBoundaryScanner.ParseFile(Path.Combine(appDir, "ProjectSettings.cs"));
        Assert.DoesNotContain("ProjectPhysicsBackend", projectSettingsScan.DeclaredTopLevelTypes);
        Assert.DoesNotContain("ProjectPhysicsSettings", projectSettingsScan.DeclaredTopLevelTypes);
        Assert.Contains("ProjectSettings", projectSettingsScan.DeclaredTopLevelTypes);
        Assert.Contains("IProjectPhysicsBackendProvider", projectSettingsScan.DeclaredTopLevelTypes);
        Assert.Contains("ProjectSettingsBackendProvider", projectSettingsScan.DeclaredTopLevelTypes);

        // 3. CharacterPhysicsProvider.cs remains 100% independent of Yukiori.Application and project types.
        var characterProviderScan = CSharpBoundaryScanner.ParseFile(Path.Combine(physicsRuntimeDir, "CharacterPhysicsProvider.cs"));
        CSharpBoundaryScanner.AssertNoForbiddenNamespaces("CharacterPhysicsProvider.cs", characterProviderScan, ["Yukiori.Application"]);
        CSharpBoundaryScanner.AssertNoForbiddenIdentifiers("CharacterPhysicsProvider.cs", characterProviderScan,
            ["ProjectPhysicsSettings", "ProjectPhysicsBackend", "IProjectPhysicsBackendProvider",
             "ProjectSettingsBackendProvider", "EditableSceneObject", "ProjectSettings"]);

        // 4. ProjectPhysicsRuntime.cs holds pure policy resolution without IProjectPhysicsBackendProvider/EditableSceneObject.
        var runtimeCoreScan = CSharpBoundaryScanner.ParseFile(Path.Combine(physicsRuntimeDir, "ProjectPhysicsRuntime.cs"));
        Assert.Contains("ProjectPhysicsRuntime", runtimeCoreScan.DeclaredTopLevelTypes);
        Assert.Contains("ProjectPhysicsCapabilityException", runtimeCoreScan.DeclaredTopLevelTypes);
        CSharpBoundaryScanner.AssertHasIdentifier("ProjectPhysicsRuntime.cs", runtimeCoreScan, "ResolveProvider");
        CSharpBoundaryScanner.AssertNoForbiddenIdentifiers("ProjectPhysicsRuntime.cs", runtimeCoreScan,
            ["IProjectPhysicsBackendProvider", "ProjectSettingsBackendProvider", "EditableSceneObject",
             "CreateProjectProvider", "SceneProjectSession", "ProjectSettings"]);

        // 5. ProjectPhysicsRuntime.ProjectProvider.cs isolates the project-provider adapter and delegates resolution.
        string projectProviderPath = Path.Combine(physicsRuntimeDir, "ProjectPhysicsRuntime.ProjectProvider.cs");
        Assert.True(File.Exists(projectProviderPath), "Expected src/Yukiori.Physics.Runtime/ProjectPhysicsRuntime.ProjectProvider.cs.");
        var projectProviderScan = CSharpBoundaryScanner.ParseFile(projectProviderPath);
        CSharpBoundaryScanner.AssertHasIdentifier("ProjectPhysicsRuntime.ProjectProvider.cs", projectProviderScan, "CreateProjectProvider");
        CSharpBoundaryScanner.AssertHasIdentifier("ProjectPhysicsRuntime.ProjectProvider.cs", projectProviderScan, "ResolveProvider");
        CSharpBoundaryScanner.AssertNoForbiddenIdentifiers("ProjectPhysicsRuntime.ProjectProvider.cs", projectProviderScan,
            ["MmdBepuPhysicsBackend", "BulletCharacterPhysicsBackend", "BepuCharacterPhysicsBackend", "EditableSceneObject"]);

        // 6. Reflection guard: all public C12 types and methods retain exact namespaces and signatures.
        Assert.Equal("Yukiori.Application", typeof(ProjectPhysicsBackend).Namespace);
        Assert.Equal("Yukiori.Application", typeof(ProjectPhysicsSettings).Namespace);
        Assert.Equal("Yukiori.Application", typeof(ProjectSettings).Namespace);
        Assert.Equal("Yukiori.Application", typeof(IProjectPhysicsBackendProvider).Namespace);
        Assert.Equal("Yukiori.Application", typeof(ProjectSettingsBackendProvider).Namespace);
        Assert.Equal("Yukiori.Physics.Runtime", typeof(ProjectPhysicsRuntime).Namespace);
        Assert.Equal("Yukiori.Physics.Runtime", typeof(ProjectPhysicsCapabilityException).Namespace);

        var resolveProvider = typeof(ProjectPhysicsRuntime).GetMethod(
            nameof(ProjectPhysicsRuntime.ResolveProvider),
            BindingFlags.Public | BindingFlags.Static,
            [typeof(ProjectPhysicsSettings)]);
        Assert.NotNull(resolveProvider);
        Assert.Equal(typeof(CharacterPhysicsProvider), resolveProvider!.ReturnType);

        var createProjectProvider = typeof(ProjectPhysicsRuntime).GetMethod(
            nameof(ProjectPhysicsRuntime.CreateProjectProvider),
            BindingFlags.Public | BindingFlags.Static,
            [typeof(int)]);
        Assert.NotNull(createProjectProvider);
        Assert.Equal(typeof(IProjectPhysicsBackendProvider), createProjectProvider!.ReturnType);

        var createRigidFromSettings = typeof(ProjectPhysicsRuntime).GetMethod(
            nameof(ProjectPhysicsRuntime.CreateRigid),
            BindingFlags.Public | BindingFlags.Static,
            [typeof(ProjectPhysicsSettings)]);
        Assert.NotNull(createRigidFromSettings);
        Assert.Equal(typeof(ICharacterPhysicsMutableBackend), createRigidFromSettings!.ReturnType);

        var createRigidFromBackend = typeof(ProjectPhysicsRuntime).GetMethod(
            nameof(ProjectPhysicsRuntime.CreateRigid),
            BindingFlags.Public | BindingFlags.Static,
            [typeof(ProjectPhysicsBackend), typeof(Vector3?), typeof(float?), typeof(bool)]);
        Assert.NotNull(createRigidFromBackend);
        Assert.Equal(typeof(ICharacterPhysicsMutableBackend), createRigidFromBackend!.ReturnType);
    }

    [Fact]
    public void RealtimeRosterCoreHasNoEditorTypeReferences()
    {
        string appDir = ApplicationSourceDir();
        string[] coreFiles =
        [
            "RealtimeRosterSession.cs",
            "SharedReplaySession.cs",
            "RuntimeSceneObject.cs",
            "RealtimeRosterActor.cs",
            "SceneAnimationSession.Roster.cs"
        ];

        foreach (string file in coreFiles)
        {
            var scan = CSharpBoundaryScanner.ParseFile(Path.Combine(appDir, file));
            CSharpBoundaryScanner.AssertNoForbiddenIdentifiers(file, scan, ForbiddenEditorAndProjectTypes);
            CSharpBoundaryScanner.AssertNoForbiddenNamespaces(file, scan, ForbiddenLowerLayerNamespaces);
        }

        // ValidatedSceneLayout.CreateRuntime and ValidateRuntimeComposition must stay free of editor types.
        var layoutScan = CSharpBoundaryScanner.ParseFile(Path.Combine(appDir, "ValidatedSceneLayout.cs"));
        string createRuntimeBlock = CSharpBoundaryScanner.ExtractMethodBlock(layoutScan.StrippedCode, "CreateRuntime");
        string validateCompositionBlock = CSharpBoundaryScanner.ExtractMethodBlock(layoutScan.StrippedCode, "ValidateRuntimeComposition");
        CSharpBoundaryScanner.AssertNoForbiddenIdentifiers("ValidatedSceneLayout.CreateRuntime", createRuntimeBlock, ForbiddenEditorAndProjectTypes);
        CSharpBoundaryScanner.AssertNoForbiddenIdentifiers("ValidatedSceneLayout.ValidateRuntimeComposition", validateCompositionBlock, ForbiddenEditorAndProjectTypes);
    }

    [Fact]
    public void TimelineAndRealtimeDriversDoNotReferenceEachOther()
    {
        string appDir = ApplicationSourceDir();

        foreach (string file in TimelineFiles)
        {
            var scan = CSharpBoundaryScanner.ParseFile(Path.Combine(appDir, file));
            CSharpBoundaryScanner.AssertNoForbiddenIdentifiers($"Timeline/{file}", scan, RealtimeIdentifiers);
            CSharpBoundaryScanner.AssertNoForbiddenNamespaces($"Timeline/{file}", scan, ["Yukiori.Application.Commands", "Yukiori.Application.Mcp"]);
        }

        foreach (string file in RealtimeFiles)
        {
            var scan = CSharpBoundaryScanner.ParseFile(Path.Combine(appDir, file));
            CSharpBoundaryScanner.AssertNoForbiddenIdentifiers($"Realtime/{file}", scan, TimelineIdentifiers);
            CSharpBoundaryScanner.AssertNoForbiddenNamespaces($"Realtime/{file}", scan, ForbiddenLowerLayerNamespaces);
        }
    }

    [Fact]
    public void RuntimeShadingPolicyDoesNotReferenceSceneLightingEditor()
    {
        var scan = CSharpBoundaryScanner.ParseFile(Path.Combine(ApplicationSourceDir(), "SceneModelShadingPolicy.cs"));
        CSharpBoundaryScanner.AssertNoForbiddenIdentifiers("SceneModelShadingPolicy.cs", scan, ["SceneLightingEditor"]);
    }

    [Fact]
    public void RealtimeActorPublicSurfaceExposesNoEditorTypes()
    {
        Type[] forbidden = [typeof(EditableSceneObject), typeof(SceneCompositionEditor), typeof(SceneLightingEditor), typeof(SceneProjectSession)];
        var actorType = typeof(RealtimeRosterActor);

        foreach (var ctor in actorType.GetConstructors(BindingFlags.Public | BindingFlags.Instance))
            foreach (var p in ctor.GetParameters())
                Assert.DoesNotContain(p.ParameterType, forbidden);

        foreach (var prop in actorType.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
            Assert.DoesNotContain(prop.PropertyType, forbidden);

        foreach (var method in actorType.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
        {
            Assert.DoesNotContain(method.ReturnType, forbidden);
            foreach (var p in method.GetParameters())
                Assert.DoesNotContain(p.ParameterType, forbidden);
        }

        // RealtimeRosterSession and SharedReplaySession must expose direct neutral entry points accepting RealtimeRosterActor.
        var sessionType = typeof(RealtimeRosterSession);
        Assert.Contains(sessionType.GetConstructors(BindingFlags.Public | BindingFlags.Instance),
            c => c.GetParameters() is [var first, ..] && first.ParameterType == typeof(RealtimeRosterActor));
        Assert.Contains(sessionType.GetMethods(BindingFlags.Public | BindingFlags.Instance),
            m => m.Name == nameof(RealtimeRosterSession.Join)
                && m.GetParameters() is [_, var second, ..]
                && second.ParameterType == typeof(RealtimeRosterActor));

        var replayType = typeof(SharedReplaySession);
        Assert.Contains(replayType.GetConstructors(BindingFlags.Public | BindingFlags.Instance),
            c => c.GetParameters() is [var first, var second, ..]
                && first.ParameterType == typeof(RealtimeRosterActor)
                && second.ParameterType == typeof(RealtimeRosterActor));
        Assert.Contains(replayType.GetConstructors(BindingFlags.Public | BindingFlags.Instance),
            c => c.GetParameters() is [var first, ..]
                && first.ParameterType == typeof(IEnumerable<RealtimeRosterActor>));
    }

    [Fact]
    public void SharedReplayCoreHasZeroEditableSceneObjectOccurrences()
    {
        string path = Path.Combine(ApplicationSourceDir(), "SharedReplaySession.cs");
        string raw = File.ReadAllText(path);
        Assert.DoesNotContain("EditableSceneObject", raw, StringComparison.Ordinal);
        var scan = CSharpBoundaryScanner.Parse(raw);
        CSharpBoundaryScanner.AssertNoForbiddenIdentifiers("SharedReplaySession.cs", scan, ForbiddenEditorAndProjectTypes);
    }

    [Fact]
    public void C08_SceneAnimationSessionHasNoUndoRedoHistoryState()
    {
        string appDir = ApplicationSourceDir();
        string[] forbiddenHistoryIdentifiers =
        [
            "outsideUndo",
            "outsideRedo",
            "CanUndoOutsideParent",
            "CanRedoOutsideParent",
            "UndoOutsideParent",
            "RedoOutsideParent",
            "SceneOutsideParentHistory"
        ];

        string[] runtimeSessionFiles = Directory
            .GetFiles(appDir, "SceneAnimationSession*.cs", SearchOption.TopDirectoryOnly)
            .Select(Path.GetFileName)
            .Where(name => name is not null)
            .Select(name => name!)
            .Append("SceneOutsideParentBinding.cs")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        Assert.NotEmpty(runtimeSessionFiles);

        foreach (string file in runtimeSessionFiles)
        {
            var scan = CSharpBoundaryScanner.ParseFile(Path.Combine(appDir, file));
            CSharpBoundaryScanner.AssertNoForbiddenIdentifiers(file, scan, forbiddenHistoryIdentifiers);
        }

        // Duplicate SamePreservedWorld helper must stay unified on SceneAnimationSession.SameWorldTransform.
        var projectOutsideScan = CSharpBoundaryScanner.ParseFile(Path.Combine(appDir, "SceneProjectSession.OutsideParents.cs"));
        CSharpBoundaryScanner.AssertNoForbiddenIdentifiers("SceneProjectSession.OutsideParents.cs", projectOutsideScan, ["SamePreservedWorld"]);
        CSharpBoundaryScanner.AssertHasIdentifier("SceneProjectSession.OutsideParents.cs", projectOutsideScan, "SameWorldTransform");

        // Standalone editing collaborator must exist outside SceneAnimationSession.
        string historyPath = Path.Combine(appDir, "SceneOutsideParentHistory.cs");
        Assert.True(File.Exists(historyPath), "Expected standalone src/Yukiori.Application/SceneOutsideParentHistory.cs.");
        var historyScan = CSharpBoundaryScanner.ParseFile(historyPath);
        Assert.Contains("SceneOutsideParentHistory", historyScan.DeclaredTopLevelTypes);

        // Reflection guard: SceneAnimationSession carries no Undo/Redo members or history stacks.
        const BindingFlags AllMembers = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        var undoRedoToken = new Regex(@"(?:^|[a-z0-9_])(?:Undo|Redo)(?:$|[A-Z0-9_])|^(?:undo|redo)(?:$|[A-Z0-9_])", RegexOptions.CultureInvariant);
        var sessionType = typeof(SceneAnimationSession);

        foreach (var field in sessionType.GetFields(AllMembers))
        {
            Assert.False(undoRedoToken.IsMatch(field.Name), $"C08 violation: unexpected Undo/Redo field '{field.Name}' on SceneAnimationSession.");
            Assert.NotEqual(typeof(SceneOutsideParentHistory), field.FieldType);
            Assert.NotEqual(typeof(Stack<SceneOutsideParentBinding[]>), field.FieldType);
        }

        foreach (var property in sessionType.GetProperties(AllMembers))
        {
            Assert.False(undoRedoToken.IsMatch(property.Name), $"C08 violation: unexpected Undo/Redo property '{property.Name}' on SceneAnimationSession.");
            Assert.NotEqual(typeof(SceneOutsideParentHistory), property.PropertyType);
            Assert.NotEqual(typeof(Stack<SceneOutsideParentBinding[]>), property.PropertyType);
        }

        foreach (var method in sessionType.GetMethods(AllMembers))
            Assert.False(undoRedoToken.IsMatch(method.Name), $"C08 violation: unexpected Undo/Redo method '{method.Name}' on SceneAnimationSession.");

        // Pure runtime internal hooks used by SceneOutsideParentHistory remain non-public and editor-free.
        var generation = sessionType.GetProperty("ModelBindingGeneration", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(generation);
        Assert.Equal(typeof(int), generation!.PropertyType);
        Assert.Null(sessionType.GetProperty("ModelBindingGeneration", BindingFlags.Public | BindingFlags.Instance));

        var replace = sessionType.GetMethod("ReplaceOutsideParents", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(replace);
        Assert.Null(sessionType.GetMethod("ReplaceOutsideParents", BindingFlags.Public | BindingFlags.Instance));

        var historyType = typeof(SceneOutsideParentHistory);
        Assert.NotNull(historyType.GetProperty(nameof(SceneOutsideParentHistory.CanUndo), BindingFlags.Public | BindingFlags.Instance));
        Assert.NotNull(historyType.GetProperty(nameof(SceneOutsideParentHistory.CanRedo), BindingFlags.Public | BindingFlags.Instance));
        Assert.NotNull(historyType.GetMethod(nameof(SceneOutsideParentHistory.SetOutsideParent), BindingFlags.Public | BindingFlags.Instance));
        Assert.NotNull(historyType.GetMethod(nameof(SceneOutsideParentHistory.RemoveOutsideParent), BindingFlags.Public | BindingFlags.Instance));
        Assert.NotNull(historyType.GetMethod(nameof(SceneOutsideParentHistory.Undo), BindingFlags.Public | BindingFlags.Instance));
        Assert.NotNull(historyType.GetMethod(nameof(SceneOutsideParentHistory.Redo), BindingFlags.Public | BindingFlags.Instance));
    }

    private sealed record DagEvaluationResult(
        IReadOnlyDictionary<LogicalModule, IReadOnlyDictionary<string, IReadOnlyList<LogicalModule>>> ForbiddenTypesBySource,
        IReadOnlyList<string> Violations,
        IReadOnlySet<(string SourceFile, string TargetType)> ObservedAllowlistHits,
        IReadOnlySet<(string SourceFile, string NamespaceName)> ObservedNamespaceAllowlistHits);

    private static DagEvaluationResult EvaluateFiveModuleDag(
        IReadOnlyDictionary<string, LogicalModule> fileToModule,
        IReadOnlyDictionary<string, CSharpFileScan> scans,
        IReadOnlyDictionary<string, HashSet<LogicalModule>> typeToModules,
        IReadOnlySet<(string SourceFile, string TargetType)> compatAllowlist,
        IReadOnlySet<(string SourceFile, string NamespaceName)> compatNamespaceAllowlist)
    {
        // For every top-level type (including cross-module partial types), resolve its minimal (lowest-layer)
        // owning module(s) under the strict DAG order. A type is forbidden for sourceModule whenever every
        // minimal owner lies inside ForbiddenTargets(sourceModule).
        // Examples:
        // - SceneAnimationSession ({Runtime, Timeline, Realtime, Editing}) -> minimal {Runtime}: allowed downward everywhere.
        // - OfflineFrameRunner ({Timeline, Editing}) -> minimal {Timeline}: forbidden in Runtime and Realtime.
        // - RealtimeRosterSession / SharedReplaySession ({Realtime, Editing}) -> minimal {Realtime}: forbidden in Runtime, Timeline, and Projects.
        // - SceneProjectSession / ScenePmmControlState ({Editing, Projects}) -> minimal {Editing, Projects}: forbidden in Runtime, Timeline, and Realtime.
        var forbiddenTypesBySource = new Dictionary<LogicalModule, IReadOnlyDictionary<string, IReadOnlyList<LogicalModule>>>();
        foreach (LogicalModule sourceModule in Enum.GetValues<LogicalModule>())
        {
            var forbiddenSet = ForbiddenTargets(sourceModule).ToHashSet();
            var forbiddenForSource = new SortedDictionary<string, IReadOnlyList<LogicalModule>>(StringComparer.Ordinal);
            foreach (var (typeName, ownerModules) in typeToModules)
            {
                var minimalOwners = ResolveMinimalOwners(ownerModules);
                if (minimalOwners.Count > 0 && minimalOwners.All(forbiddenSet.Contains))
                    forbiddenForSource[typeName] = minimalOwners;
            }
            forbiddenTypesBySource[sourceModule] = forbiddenForSource;
        }

        // Build cross-module partial member ownership map (zero-allowlist enforcement).
        // Include both top-level partial types and recursively discovered nested partial types (e.g. `Outer.Inner`).
        var partialTypeToModules = new Dictionary<string, HashSet<LogicalModule>>(StringComparer.Ordinal);
        foreach (var (typeName, ownerModules) in typeToModules)
            partialTypeToModules[typeName] = new HashSet<LogicalModule>(ownerModules);
        foreach (var (file, scan) in scans)
        {
            LogicalModule ownerModule = fileToModule[file];
            foreach (var partial in scan.PartialTypes)
            {
                if (!partialTypeToModules.TryGetValue(partial.TypeName, out var ownerModules))
                    partialTypeToModules[partial.TypeName] = ownerModules = [];
                ownerModules.Add(ownerModule);
            }
        }

        // For every partial type spanning >= 2 logical modules, collect every member's
        // implementing modules (excluding body-less `partial` method signatures).
        var partialMemberOwners = new Dictionary<(string TypeName, string MemberName), (HashSet<LogicalModule> Modules, bool IsStaticOrNestedType)>();
        foreach (var (file, scan) in scans)
        {
            LogicalModule ownerModule = fileToModule[file];
            foreach (var partial in scan.PartialTypes)
            {
                if (!partialTypeToModules.TryGetValue(partial.TypeName, out var owningTypeModules) || owningTypeModules.Count < 2)
                    continue;
                foreach (var member in partial.DeclaredMembers)
                {
                    if (member.IsPartialSignatureOnly) continue;
                    var key = (partial.TypeName, member.Name);
                    bool staticOrNested = member.IsStatic || member.Kind == PartialMemberKind.NestedType;
                    if (!partialMemberOwners.TryGetValue(key, out var entry))
                        partialMemberOwners[key] = ([ownerModule], staticOrNested);
                    else
                    {
                        entry.Modules.Add(ownerModule);
                        if (staticOrNested && !entry.IsStaticOrNestedType)
                            partialMemberOwners[key] = (entry.Modules, true);
                    }
                }
            }
        }

        var violations = new List<string>();
        var observedAllowlistHits = new HashSet<(string SourceFile, string TargetType)>();
        var observedNamespaceAllowlistHits = new HashSet<(string SourceFile, string NamespaceName)>();

        // Cross-module partial types must never declare the same non-signature member name (overloads or nested partials)
        // in multiple logical modules, preventing silent escape through ResolveMinimalOwners aggregation.
        foreach (var ((typeName, memberName), (ownerModules, _)) in partialMemberOwners
            .OrderBy(kv => kv.Key.TypeName, StringComparer.Ordinal)
            .ThenBy(kv => kv.Key.MemberName, StringComparer.Ordinal))
        {
            if (ownerModules.Count > 1)
            {
                string modulesLabel = string.Join("+", ownerModules.OrderBy(m => m));
                violations.Add($"Cross-module partial member conflict: {typeName}.{memberName} is declared in multiple modules ({modulesLabel})");
            }
        }

        var forbiddenPartialMembersBySource = new Dictionary<LogicalModule, Dictionary<string, Dictionary<string, (IReadOnlyList<LogicalModule> ForbiddenOwners, bool IsStaticOrNestedType)>>>();
        foreach (LogicalModule sourceModule in Enum.GetValues<LogicalModule>())
        {
            var forbiddenSet = ForbiddenTargets(sourceModule).ToHashSet();
            var byType = new Dictionary<string, Dictionary<string, (IReadOnlyList<LogicalModule>, bool)>>(StringComparer.Ordinal);
            foreach (var ((typeName, memberName), (ownerModules, isStaticOrNested)) in partialMemberOwners)
            {
                var forbiddenOwners = ownerModules.Where(forbiddenSet.Contains).OrderBy(m => m).ToArray();
                if (forbiddenOwners.Length > 0)
                {
                    if (!byType.TryGetValue(typeName, out var members))
                        byType[typeName] = members = new Dictionary<string, (IReadOnlyList<LogicalModule>, bool)>(StringComparer.Ordinal);
                    members[memberName] = (forbiddenOwners, isStaticOrNested);
                }
            }
            forbiddenPartialMembersBySource[sourceModule] = byType;
        }

        foreach (var (file, scan) in scans.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            LogicalModule sourceModule = fileToModule[file];

            // Lower layers (Runtime / Timeline / Realtime) must never reference upper namespaces.
            if (sourceModule is LogicalModule.Runtime or LogicalModule.Timeline or LogicalModule.Realtime)
            {
                var badNamespaces = scan.FindForbiddenNamespaceReferences(ForbiddenLowerLayerNamespaces);
                foreach (string ns in badNamespaces)
                {
                    var nsEdge = (file, ns);
                    bool zeroExceptionNamespace =
                        sourceModule is LogicalModule.Runtime or LogicalModule.Realtime
                        || ns.Equals("Yukiori.Application.Commands", StringComparison.Ordinal)
                        || ns.Equals("Yukiori.Application.Mcp", StringComparison.Ordinal);
                    if (!zeroExceptionNamespace && compatNamespaceAllowlist.Contains(nsEdge))
                    {
                        observedNamespaceAllowlistHits.Add(nsEdge);
                        continue;
                    }

                    violations.Add($"{sourceModule}/{file} -> forbidden namespace {ns}");
                }
            }

            var forbiddenTypes = forbiddenTypesBySource[sourceModule];
            foreach (string targetType in scan.FindForbiddenIdentifiers(forbiddenTypes.Keys))
            {
                var minimalOwners = forbiddenTypes[targetType];
                bool zeroExceptionEdge = minimalOwners.Any(targetModule => IsZeroExceptionEdge(sourceModule, targetModule));

                var edge = (file, targetType);
                if (!zeroExceptionEdge && compatAllowlist.Contains(edge))
                {
                    observedAllowlistHits.Add(edge);
                    continue;
                }

                string targetLabel = string.Join("+", minimalOwners);
                violations.Add($"{sourceModule}/{file} -> {targetLabel}.{targetType}");
            }

            // Cross-module partial class internal member references (strictly zero-allowlist).
            var forbiddenPartialMembers = forbiddenPartialMembersBySource[sourceModule];
            var recordedPartialViolations = new HashSet<string>(StringComparer.Ordinal);
            foreach (var partial in scan.PartialTypes)
            {
                if (!forbiddenPartialMembers.TryGetValue(partial.TypeName, out var forbiddenMembers))
                    continue;

                foreach (var (memberName, (forbiddenOwners, isStaticOrNested)) in forbiddenMembers.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                {
                    bool hit = partial.DirectMemberReferences.Contains(memberName)
                        || partial.SameTypeInstanceReferences.Contains(memberName)
                        || (isStaticOrNested && partial.NestedTypeStaticReferences.Contains(memberName))
                        || partial.DeclaredMembers.Any(d => d.IsPartialSignatureOnly && d.Name.Equals(memberName, StringComparison.Ordinal));
                    if (!hit) continue;

                    string targetLabel = string.Join("+", forbiddenOwners);
                    string violation = $"{sourceModule}/{file} -> {targetLabel}.{partial.TypeName}.{memberName}";
                    if (recordedPartialViolations.Add(violation))
                        violations.Add(violation);
                }
            }

            foreach (var (typeName, accessedMembers) in scan.ExternalTypeMemberAccesses.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                if (!forbiddenPartialMembers.TryGetValue(typeName, out var forbiddenMembers))
                    continue;

                bool isForbiddenTopLevel = forbiddenTypes.TryGetValue(typeName, out var typeMinimalOwners);
                bool isAllowlisted = isForbiddenTopLevel && observedAllowlistHits.Contains((file, typeName));

                foreach (string memberName in accessedMembers.OrderBy(m => m, StringComparer.Ordinal))
                {
                    if (!forbiddenMembers.TryGetValue(memberName, out var ownerInfo))
                        continue;

                    // Guard cross-module partial member escalation even when the target type appears in forbiddenTypes:
                    // - If NOT allowlisted, top-level already flagged `typeMinimalOwners`; skip only when all forbidden
                    //   member owners are already covered by `typeMinimalOwners`.
                    // - If allowlisted, only a single minimal owner module may be covered by that compat entry; never
                    //   allow silent escalation into higher/peer partial partitions or multi-partition forbidden partials.
                    if (isForbiddenTopLevel)
                    {
                        bool coveredByMinimalOwners = ownerInfo.ForbiddenOwners.All(typeMinimalOwners!.Contains);
                        if (!isAllowlisted && coveredByMinimalOwners)
                            continue;
                        if (isAllowlisted && typeMinimalOwners!.Count == 1 && coveredByMinimalOwners)
                            continue;
                    }

                    string targetLabel = string.Join("+", ownerInfo.ForbiddenOwners);
                    string violation = $"{sourceModule}/{file} -> {targetLabel}.{typeName}.{memberName}";
                    if (recordedPartialViolations.Add(violation))
                        violations.Add(violation);
                }
            }

            // Projects -> Realtime is strictly zero-exception, including method-level realtime hooks on SceneAnimationSession.
            if (sourceModule == LogicalModule.Projects)
            {
                var extraRealtimeHooks = RealtimeIdentifiers.Where(id => !forbiddenTypes.ContainsKey(id));
                foreach (string hook in scan.FindForbiddenIdentifiers(extraRealtimeHooks))
                    violations.Add($"{sourceModule}/{file} -> {LogicalModule.Realtime}.{hook}");
            }
        }

        return new DagEvaluationResult(
            forbiddenTypesBySource,
            violations,
            observedAllowlistHits,
            observedNamespaceAllowlistHits);
    }

    private static bool IsStrictlyLowerLayer(LogicalModule lower, LogicalModule upper)
        => ForbiddenTargets(lower).Contains(upper) && !ForbiddenTargets(upper).Contains(lower);

    private static IReadOnlyList<LogicalModule> ResolveMinimalOwners(IReadOnlySet<LogicalModule> ownerModules)
        => ownerModules
            .Where(candidate => !ownerModules.Any(other => other != candidate && IsStrictlyLowerLayer(other, candidate)))
            .OrderBy(m => m)
            .ToArray();

    private static bool IsZeroExceptionEdge(LogicalModule sourceModule, LogicalModule targetModule)
        => (sourceModule == LogicalModule.Timeline && targetModule == LogicalModule.Realtime)
            || (sourceModule == LogicalModule.Realtime && targetModule == LogicalModule.Timeline)
            || (sourceModule == LogicalModule.Projects && targetModule == LogicalModule.Realtime);

    private static bool IsBuildOutputSubdir(string relativePath)
    {
        int slash = relativePath.IndexOf('/');
        if (slash <= 0) return false;
        string firstSegment = relativePath[..slash];
        return firstSegment.Equals("obj", StringComparison.OrdinalIgnoreCase)
            || firstSegment.Equals("bin", StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<LogicalModule> ForbiddenTargets(LogicalModule source) => source switch
    {
        LogicalModule.Runtime => [LogicalModule.Timeline, LogicalModule.Realtime, LogicalModule.Editing, LogicalModule.Projects],
        LogicalModule.Timeline => [LogicalModule.Realtime, LogicalModule.Editing, LogicalModule.Projects],
        LogicalModule.Realtime => [LogicalModule.Timeline, LogicalModule.Editing, LogicalModule.Projects],
        LogicalModule.Projects => [LogicalModule.Realtime],
        LogicalModule.Editing => [],
        _ => throw new ArgumentOutOfRangeException(nameof(source))
    };

    private static string ApplicationSourceDir()
        => Path.Combine(StageCAcceptanceAndDecouplingTests.FindRepoRoot(), "src", "Yukiori.Application");
}
