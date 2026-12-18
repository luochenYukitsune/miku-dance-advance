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
        "Yukiori.Application.Commands"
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
        "Commands/CommandProtocolVersion.cs",
        "Commands/ProjectRevisionState.cs",
        "Commands/UnifiedCommandCoordinator.cs",
        "EditableSceneObjectRuntimeMapping.cs",
        "EngineShowcaseController.cs",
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
        "Formats/SceneProjectSession.Pma.cs",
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
        ("CharacterAnimationController.SharedPhysics.cs", "ScenePmmGroundOutsideParent"),
        ("CharacterFrozenAttachmentReprojector.cs", "ScenePmmGroundOutsideParent"),
        ("RuntimeSceneObject.cs", "ModelRole"),
        ("SceneAnimationSession.CameraParent.cs", "PmmCameraPose"),
        ("SceneAnimationSession.CameraParent.cs", "ScenePmmCameraParent"),
        ("SceneAnimationSession.RenderInputs.cs", "ModelPurpose"),
        ("SceneAnimationSession.RenderInputs.cs", "OfflineExportModelPose"),
        ("SceneAnimationSession.SharedPhysics.cs", "ScenePmmGroundOutsideParent"),
        ("SceneAnimationSession.cs", "ModelPurpose"),
        ("SceneModelShadingPolicy.cs", "ModelPurpose"),
        ("SceneModelShadingPolicy.cs", "ModelRole"),
        ("VpdMotionAdapter.cs", "PmmMotionAdapter"),

        // Runtime -> low-level step parameter structs declared in SceneAnimationSession.Realtime.cs
        ("CharacterAnimationController.cs", "RealtimeAdvance"),
        ("CharacterAnimationController.cs", "RealtimeBoundary"),
        ("CharacterPhysicsPlayback.cs", "RealtimeAdvance"),
        ("PlaybackStepPlan.cs", "RealtimeAdvance"),
        ("SceneAnimationSession.cs", "RealtimeBoundary"),

        // Runtime -> intentional Wave-1 backward-compatible EditableSceneObject/SceneCompositionEditor overloads
        // (runtime paths are separately guarded to be 100% editor-free)
        ("SceneAnimationSession.CoupledSoftBodies.cs", "EditableSceneObject"),
        ("SceneAnimationSession.cs", "EditableSceneObject"),
        ("SceneModelShadingPolicy.cs", "EditableSceneObject"),
        ("ValidatedSceneLayout.cs", "EditableSceneObject"),
        ("ValidatedSceneLayout.cs", "SceneCompositionEditor"),

        // Realtime -> shared ModelRole enum (zero editor/project controller types)
        ("RealtimeRosterActor.cs", "ModelRole"),
        ("SceneAnimationSession.ActorClocks.cs", "ModelRole"),

        // Timeline -> shared PMM / offline-export value records and PMM path/name resolvers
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
        ("SceneAnimationSession.PmmControls.cs", "ScenePmmControlSample"),
        ("SceneAnimationSession.PmmControls.cs", "ScenePmmGroundOutsideParent")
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

        // Verify #137 Commands/*, #138 CharacterFrozenAttachmentReprojector.cs, and C12 ProjectPhysicsSettings.cs coverage.
        string[] commandFiles = actualFiles.Where(f => f.StartsWith("Commands/", StringComparison.OrdinalIgnoreCase)).ToArray();
        Assert.NotEmpty(commandFiles);
        foreach (string commandFile in commandFiles)
            Assert.Equal(LogicalModule.Editing, seen[commandFile]);
        Assert.Equal(LogicalModule.Runtime, seen["CharacterFrozenAttachmentReprojector.cs"]);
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

        // Single-owner top-level types define each module's exclusive type vocabulary.
        var exclusiveTypesByModule = Enum.GetValues<LogicalModule>()
            .ToDictionary(m => m, _ => new SortedSet<string>(StringComparer.Ordinal));
        foreach (var (typeName, ownerModules) in typeToModules)
        {
            if (ownerModules.Count == 1)
                exclusiveTypesByModule[ownerModules.Single()].Add(typeName);
        }

        var violations = new List<string>();
        var observedAllowlistHits = new HashSet<(string SourceFile, string TargetType)>();
        var observedNamespaceAllowlistHits = new HashSet<(string SourceFile, string NamespaceName)>();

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
                        || ns.Equals("Yukiori.Application.Commands", StringComparison.Ordinal);
                    if (!zeroExceptionNamespace && FrozenCompatNamespaceAllowlist.Contains(nsEdge))
                    {
                        observedNamespaceAllowlistHits.Add(nsEdge);
                        continue;
                    }

                    violations.Add($"{sourceModule}/{file} -> forbidden namespace {ns}");
                }
            }

            foreach (LogicalModule targetModule in ForbiddenTargets(sourceModule))
            {
                foreach (string targetType in scan.FindForbiddenIdentifiers(exclusiveTypesByModule[targetModule]))
                {
                    bool zeroExceptionEdge =
                        (sourceModule == LogicalModule.Timeline && targetModule == LogicalModule.Realtime)
                        || (sourceModule == LogicalModule.Realtime && targetModule == LogicalModule.Timeline)
                        || (sourceModule == LogicalModule.Projects && targetModule == LogicalModule.Realtime);

                    var edge = (file, targetType);
                    if (!zeroExceptionEdge && FrozenCompatAllowlist.Contains(edge))
                    {
                        observedAllowlistHits.Add(edge);
                        continue;
                    }

                    violations.Add($"{sourceModule}/{file} -> {targetModule}.{targetType}");
                }
            }
        }

        Assert.True(violations.Count == 0,
            $"3E 5-module DAG violation(s):\n  {string.Join("\n  ", violations)}");

        var staleAllowlist = FrozenCompatAllowlist
            .Except(observedAllowlistHits)
            .OrderBy(e => e.SourceFile, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.TargetType, StringComparer.Ordinal)
            .Select(e => $"{e.SourceFile} -> {e.TargetType}")
            .ToArray();
        Assert.True(staleAllowlist.Length == 0,
            $"Stale FrozenCompatAllowlist entry(s) should be removed:\n  {string.Join("\n  ", staleAllowlist)}");

        var staleNamespaceAllowlist = FrozenCompatNamespaceAllowlist
            .Except(observedNamespaceAllowlistHits)
            .OrderBy(e => e.SourceFile, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.NamespaceName, StringComparer.Ordinal)
            .Select(e => $"{e.SourceFile} -> {e.NamespaceName}")
            .ToArray();
        Assert.True(staleNamespaceAllowlist.Length == 0,
            $"Stale FrozenCompatNamespaceAllowlist entry(s) should be removed:\n  {string.Join("\n  ", staleNamespaceAllowlist)}");
    }

    [Fact]
    public void C12_ProjectPhysicsSettingsAndRuntimeProviderAreDecoupled()
    {
        string repoRoot = StageCAcceptanceAndDecouplingTests.FindRepoRoot();
        string appDir = Path.Combine(repoRoot, "src", "Yukiori.Application");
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
            CSharpBoundaryScanner.AssertNoForbiddenNamespaces($"Timeline/{file}", scan, ["Yukiori.Application.Commands"]);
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
