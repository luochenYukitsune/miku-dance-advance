// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Application.Commands;
using Yukiori.Plugins.Contracts;

namespace Mda.App.Commands;

/// <summary>
/// Host command handler for the <c>scene.*</c> domain:
/// workspace snapshot queries, project settings updates, selection updates, and workspace Undo/Redo/New.
/// </summary>
public sealed class SceneCommandHandler : IHostCommandDomainHandler
{
    public const string SnapshotCommand = "scene.snapshot";
    public const string SettingsUpdateCommand = "scene.settings.update";
    public const string SelectionSetCommand = "scene.selection.set";
    public const string UndoCommand = "scene.undo";
    public const string RedoCommand = "scene.redo";
    public const string NewCommand = "scene.new";

    public IReadOnlyList<HostCommandRegistration> GetRegistrations() =>
    [
        new(SnapshotCommand, CommandDomainScopes.SceneRead, HandleSnapshotAsync),
        new(SettingsUpdateCommand, CommandDomainScopes.SceneWrite, HandleSettingsUpdateAsync) { PayloadType = typeof(SettingsUpdatePayload) },
        new(SelectionSetCommand, CommandDomainScopes.SceneWrite, HandleSelectionSetAsync) { PayloadType = typeof(SelectionPayload) },
        new(UndoCommand, CommandDomainScopes.SceneWrite, HandleUndoAsync),
        new(RedoCommand, CommandDomainScopes.SceneWrite, HandleRedoAsync),
        new(NewCommand, CommandDomainScopes.SceneWrite, HandleNewAsync)
    ];

    private static async ValueTask<CommandTargetOutcome> HandleSnapshotAsync(
        CommandExecutionContext context,
        HostCommandExecution execution,
        CancellationToken cancellationToken)
    {
        HostCommandJson.EnsureEmptyObject(context.CanonicalPayloadJson);
        Guid expectedDocId = execution.RequireExpectedDocumentGuid();
        CommandHostSceneSnapshot captured = await execution.Host.CaptureSceneSnapshotAsync(
            expectedDocId,
            cancellationToken).ConfigureAwait(false);
        WorkspaceSnapshot snapshot = captured.Snapshot;
        CommandHostHistoryState history = captured.History;
        string resultJson = HostCommandJson.Serialize(new
        {
            documentId = snapshot.DocumentId,
            hasProject = snapshot.HasProject,
            isDirty = snapshot.IsDirty,
            engineMode = snapshot.EngineMode,
            modelCount = snapshot.Scene.Models.Count,
            nativeLightCount = snapshot.Scene.NativeLights.Count,
            lightGroupCount = snapshot.Scene.LightGroups.Count,
            canUndo = history.CanUndo,
            canRedo = history.CanRedo,
            settings = new
            {
                width = snapshot.Settings.Width,
                height = snapshot.Settings.Height,
                fpsNumerator = snapshot.Settings.FpsNumerator,
                fpsDenominator = snapshot.Settings.FpsDenominator,
                physicsBackend = snapshot.Settings.PhysicsBackend,
                sharedPhysicsWorld = snapshot.Settings.SharedPhysicsWorld,
                coupledSoftBodies = snapshot.Settings.CoupledSoftBodies,
                gravity = HostCommandJson.ToArray(snapshot.Settings.Gravity),
                groundEnabled = snapshot.Settings.GroundEnabled,
                selfShadowEnabled = snapshot.Settings.SelfShadowEnabled,
                groundShadowEnabled = snapshot.Settings.GroundShadowEnabled,
                outlineEnabled = snapshot.Settings.OutlineEnabled,
                backgroundColor = HostCommandJson.ToArray(snapshot.Settings.BackgroundColor)
            },
            selection = new
            {
                selectedObjectId = snapshot.Selection.SelectedObjectId,
                selectedBoneIndices = snapshot.Selection.SelectedBoneIndices,
                selectedMorphIndex = snapshot.Selection.SelectedMorphIndex,
                selectedMaterialIndex = snapshot.Selection.SelectedMaterialIndex,
                selectedLightIds = snapshot.Selection.SelectedLightIds,
                selectedLightGroupIds = snapshot.Selection.SelectedLightGroupIds,
                activeInspectorPage = snapshot.Selection.ActiveInspectorPage
            },
            playback = new
            {
                currentFrame = snapshot.Playback.CurrentFrame,
                durationFrames = snapshot.Playback.DurationFrames,
                isPlaying = snapshot.Playback.IsPlaying
            }
        });

        return new CommandTargetOutcome(resultJson, AdvancesRevision: false, EmitEvent: false);
    }

    private static async ValueTask<CommandTargetOutcome> HandleSettingsUpdateAsync(
        CommandExecutionContext context,
        HostCommandExecution execution,
        CancellationToken cancellationToken)
    {
        SettingsUpdatePayload payload = HostCommandJson.Deserialize<SettingsUpdatePayload>(context.CanonicalPayloadJson);
        if (payload.Width.HasValue && payload.Width.Value <= 0)
            throw HostCommandJson.RejectInvalidPayload("Field 'width' must be positive.");
        if (payload.Height.HasValue && payload.Height.Value <= 0)
            throw HostCommandJson.RejectInvalidPayload("Field 'height' must be positive.");
        if (payload.FpsNumerator.HasValue && payload.FpsNumerator.Value <= 0)
            throw HostCommandJson.RejectInvalidPayload("Field 'fpsNumerator' must be positive.");
        if (payload.FpsDenominator.HasValue && payload.FpsDenominator.Value <= 0)
            throw HostCommandJson.RejectInvalidPayload("Field 'fpsDenominator' must be positive.");
        if (payload.PhysicsBackend.HasValue && !Enum.IsDefined(payload.PhysicsBackend.Value))
            throw HostCommandJson.RejectInvalidPayload($"Field 'physicsBackend' has unsupported value '{payload.PhysicsBackend.Value}'.");

        Vector3? gravity = payload.Gravity is null ? null : HostCommandJson.RequireVector3(payload.Gravity, "gravity");
        Vector4? backgroundColor = null;
        if (payload.BackgroundColor is not null)
        {
            Vector4 color = HostCommandJson.RequireVector4(payload.BackgroundColor, "backgroundColor");
            if (color.X is < 0f or > 1f || color.Y is < 0f or > 1f || color.Z is < 0f or > 1f || color.W is < 0f or > 1f)
                throw HostCommandJson.RejectInvalidPayload("Field 'backgroundColor' components must be within [0, 1].");
            backgroundColor = color;
        }

        if (!payload.Width.HasValue
            && !payload.Height.HasValue
            && !payload.FpsNumerator.HasValue
            && !payload.FpsDenominator.HasValue
            && !payload.PhysicsBackend.HasValue
            && !payload.SharedPhysicsWorld.HasValue
            && !payload.CoupledSoftBodies.HasValue
            && gravity is null
            && !payload.GroundEnabled.HasValue
            && !payload.SelfShadowEnabled.HasValue
            && !payload.GroundShadowEnabled.HasValue
            && !payload.OutlineEnabled.HasValue
            && backgroundColor is null)
        {
            throw HostCommandJson.RejectInvalidPayload("At least one project setting property must be provided.");
        }

        var update = new ProjectSettingsUpdate(
            Width: payload.Width,
            Height: payload.Height,
            FpsNumerator: payload.FpsNumerator,
            FpsDenominator: payload.FpsDenominator,
            PhysicsBackend: payload.PhysicsBackend,
            SharedPhysicsWorld: payload.SharedPhysicsWorld,
            CoupledSoftBodies: payload.CoupledSoftBodies,
            Gravity: gravity,
            GroundEnabled: payload.GroundEnabled,
            SelfShadowEnabled: payload.SelfShadowEnabled,
            GroundShadowEnabled: payload.GroundShadowEnabled,
            OutlineEnabled: payload.OutlineEnabled,
            BackgroundColor: backgroundColor);

        ProjectSettingsSnapshot updated = await execution.ExecuteWorkspaceEditAsync(
            context.Envelope.CallerId,
            CommandDomainScopes.SceneSettingsCapabilities,
            $"Command: {SettingsUpdateCommand}",
            tx =>
            {
                tx.UpdateProjectSettings(update);
                return ValueTask.FromResult(tx.Snapshot.Settings);
            },
            cancellationToken).ConfigureAwait(false);

        return new CommandTargetOutcome(HostCommandJson.Serialize(new
        {
            width = updated.Width,
            height = updated.Height,
            fpsNumerator = updated.FpsNumerator,
            fpsDenominator = updated.FpsDenominator,
            physicsBackend = updated.PhysicsBackend,
            sharedPhysicsWorld = updated.SharedPhysicsWorld,
            coupledSoftBodies = updated.CoupledSoftBodies,
            gravity = HostCommandJson.ToArray(updated.Gravity),
            groundEnabled = updated.GroundEnabled,
            selfShadowEnabled = updated.SelfShadowEnabled,
            groundShadowEnabled = updated.GroundShadowEnabled,
            outlineEnabled = updated.OutlineEnabled,
            backgroundColor = HostCommandJson.ToArray(updated.BackgroundColor)
        }));
    }

    private static async ValueTask<CommandTargetOutcome> HandleSelectionSetAsync(
        CommandExecutionContext context,
        HostCommandExecution execution,
        CancellationToken cancellationToken)
    {
        SelectionPayload payload = HostCommandJson.Deserialize<SelectionPayload>(context.CanonicalPayloadJson);
        Guid? selectedObjectId = HostCommandJson.OptionalGuid(payload.SelectedObjectId, "selectedObjectId");
        bool clearSelectedObject = payload.ClearSelectedObject ?? false;
        bool clearSelectedMorph = payload.ClearSelectedMorph ?? false;
        bool clearSelectedMaterial = payload.ClearSelectedMaterial ?? false;

        if (selectedObjectId.HasValue && clearSelectedObject)
            throw HostCommandJson.RejectInvalidPayload("Fields 'selectedObjectId' and 'clearSelectedObject=true' cannot be combined.");
        if (payload.SelectedMorphIndex.HasValue && clearSelectedMorph)
            throw HostCommandJson.RejectInvalidPayload("Fields 'selectedMorphIndex' and 'clearSelectedMorph=true' cannot be combined.");
        if (payload.SelectedMaterialIndex.HasValue && clearSelectedMaterial)
            throw HostCommandJson.RejectInvalidPayload("Fields 'selectedMaterialIndex' and 'clearSelectedMaterial=true' cannot be combined.");

        if (payload.SelectedBoneIndices is not null && payload.SelectedBoneIndices.Any(static i => i < 0))
            throw HostCommandJson.RejectInvalidPayload("Field 'selectedBoneIndices' cannot contain negative indices.");
        if (payload.SelectedMorphIndex.HasValue && payload.SelectedMorphIndex.Value < 0)
            throw HostCommandJson.RejectInvalidPayload("Field 'selectedMorphIndex' cannot be negative.");
        if (payload.SelectedMaterialIndex.HasValue && payload.SelectedMaterialIndex.Value < 0)
            throw HostCommandJson.RejectInvalidPayload("Field 'selectedMaterialIndex' cannot be negative.");
        if (payload.SelectedLightIds is not null && payload.SelectedLightIds.Any(static id => id == Guid.Empty))
            throw HostCommandJson.RejectInvalidPayload("Field 'selectedLightIds' cannot contain empty GUIDs.");
        if (payload.SelectedLightGroupIds is not null && payload.SelectedLightGroupIds.Any(static id => id == Guid.Empty))
            throw HostCommandJson.RejectInvalidPayload("Field 'selectedLightGroupIds' cannot contain empty GUIDs.");
        if (payload.ActiveInspectorPage is not null && string.IsNullOrWhiteSpace(payload.ActiveInspectorPage))
            throw HostCommandJson.RejectInvalidPayload("Field 'activeInspectorPage' cannot be whitespace when provided.");

        if (!selectedObjectId.HasValue
            && !clearSelectedObject
            && payload.SelectedBoneIndices is null
            && !payload.SelectedMorphIndex.HasValue
            && !clearSelectedMorph
            && !payload.SelectedMaterialIndex.HasValue
            && !clearSelectedMaterial
            && payload.SelectedLightIds is null
            && payload.SelectedLightGroupIds is null
            && payload.ActiveInspectorPage is null)
        {
            throw HostCommandJson.RejectInvalidPayload("At least one selection property must be provided.");
        }

        var update = new SelectionUpdate(
            SelectedObjectId: selectedObjectId,
            ClearSelectedObject: clearSelectedObject,
            SelectedBoneIndices: payload.SelectedBoneIndices,
            SelectedMorphIndex: payload.SelectedMorphIndex,
            ClearSelectedMorph: clearSelectedMorph,
            SelectedMaterialIndex: payload.SelectedMaterialIndex,
            ClearSelectedMaterial: clearSelectedMaterial,
            SelectedLightIds: payload.SelectedLightIds,
            SelectedLightGroupIds: payload.SelectedLightGroupIds,
            ActiveInspectorPage: payload.ActiveInspectorPage);

        SelectionSnapshot selection = await execution.ExecuteWorkspaceEditAsync(
            context.Envelope.CallerId,
            CommandDomainScopes.SceneSettingsCapabilities,
            $"Command: {SelectionSetCommand}",
            tx =>
            {
                tx.SetSelection(update);
                return ValueTask.FromResult(tx.Snapshot.Selection);
            },
            cancellationToken).ConfigureAwait(false);

        return new CommandTargetOutcome(HostCommandJson.Serialize(new
        {
            selectedObjectId = selection.SelectedObjectId,
            selectedBoneIndices = selection.SelectedBoneIndices,
            selectedMorphIndex = selection.SelectedMorphIndex,
            selectedMaterialIndex = selection.SelectedMaterialIndex,
            selectedLightIds = selection.SelectedLightIds,
            selectedLightGroupIds = selection.SelectedLightGroupIds,
            activeInspectorPage = selection.ActiveInspectorPage
        }));
    }

    private static async ValueTask<CommandTargetOutcome> HandleUndoAsync(
        CommandExecutionContext context,
        HostCommandExecution execution,
        CancellationToken cancellationToken)
    {
        HostCommandJson.EnsureEmptyObject(context.CanonicalPayloadJson);
        Guid expectedDocId = execution.RequireExpectedDocumentGuid();
        CommandHostHistoryStepResult step = await execution.Host.UndoAsync(expectedDocId, cancellationToken).ConfigureAwait(false);
        if (step.Applied)
            execution.MarkCommittedRedoRollback(step.HistoryToken);

        string resultJson = HostCommandJson.Serialize(new
        {
            applied = step.Applied,
            canUndo = step.CanUndo,
            canRedo = step.CanRedo
        });

        return new CommandTargetOutcome(
            resultJson,
            MutationKind: RevisionMutationKind.Undo,
            AdvancesRevision: step.Applied,
            EmitEvent: step.Applied);
    }

    private static async ValueTask<CommandTargetOutcome> HandleRedoAsync(
        CommandExecutionContext context,
        HostCommandExecution execution,
        CancellationToken cancellationToken)
    {
        HostCommandJson.EnsureEmptyObject(context.CanonicalPayloadJson);
        Guid expectedDocId = execution.RequireExpectedDocumentGuid();
        CommandHostHistoryStepResult step = await execution.Host.RedoAsync(expectedDocId, cancellationToken).ConfigureAwait(false);
        if (step.Applied)
            execution.MarkCommittedUndoStep(step.HistoryToken);

        string resultJson = HostCommandJson.Serialize(new
        {
            applied = step.Applied,
            canUndo = step.CanUndo,
            canRedo = step.CanRedo
        });

        return new CommandTargetOutcome(
            resultJson,
            MutationKind: RevisionMutationKind.Redo,
            AdvancesRevision: step.Applied,
            EmitEvent: step.Applied);
    }

    private static async ValueTask<CommandTargetOutcome> HandleNewAsync(
        CommandExecutionContext context,
        HostCommandExecution execution,
        CancellationToken cancellationToken)
    {
        HostCommandJson.EnsureEmptyObject(context.CanonicalPayloadJson);
        Guid expectedDocId = execution.RequireExpectedDocumentGuid();
        // Reject already-cancelled callers before crossing the irreversible document-reset boundary.
        cancellationToken.ThrowIfCancellationRequested();
        CommandHostHistoryState state = await execution.Host.NewProjectAsync(expectedDocId, cancellationToken).ConfigureAwait(false);
        string newDocIdString = state.DocumentId.ToString("D");

        string resultJson = HostCommandJson.Serialize(new
        {
            documentId = state.DocumentId,
            canUndo = state.CanUndo,
            canRedo = state.CanRedo
        });

        return new CommandTargetOutcome(
            resultJson,
            MutationKind: RevisionMutationKind.SwitchDocument,
            AdvancesRevision: true,
            EmitEvent: true,
            NewDocumentId: newDocIdString,
            NewDocumentInitialRevision: 0,
            IrreversibleCommit: true);
    }

    private sealed record SettingsUpdatePayload
    {
        public int? Width { get; init; }
        public int? Height { get; init; }
        public int? FpsNumerator { get; init; }
        public int? FpsDenominator { get; init; }
        public WorkspacePhysicsBackend? PhysicsBackend { get; init; }
        public bool? SharedPhysicsWorld { get; init; }
        public bool? CoupledSoftBodies { get; init; }
        public float[]? Gravity { get; init; }
        public bool? GroundEnabled { get; init; }
        public bool? SelfShadowEnabled { get; init; }
        public bool? GroundShadowEnabled { get; init; }
        public bool? OutlineEnabled { get; init; }
        public float[]? BackgroundColor { get; init; }
    }

    private sealed record SelectionPayload
    {
        public Guid? SelectedObjectId { get; init; }
        public bool? ClearSelectedObject { get; init; }
        public IReadOnlyList<int>? SelectedBoneIndices { get; init; }
        public int? SelectedMorphIndex { get; init; }
        public bool? ClearSelectedMorph { get; init; }
        public int? SelectedMaterialIndex { get; init; }
        public bool? ClearSelectedMaterial { get; init; }
        public IReadOnlyList<Guid>? SelectedLightIds { get; init; }
        public IReadOnlyList<Guid>? SelectedLightGroupIds { get; init; }
        public string? ActiveInspectorPage { get; init; }
    }
}
