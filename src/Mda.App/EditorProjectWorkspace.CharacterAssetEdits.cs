// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Application;
using Yukiori.Formats;
using Yukiori.Formats.Pmx.Editing;

namespace Mda.App;

public sealed partial class EditorProjectWorkspace
{
    internal Action<Guid, PmxModel, PmxModel>? RebindCharacterDrafts { get; set; }

    private void RebindDrafts(Guid actorId, PmxModel original, PmxModel edited, bool undoing)
    {
        if (!ReferenceEquals(original, edited))
            RebindCharacterDrafts?.Invoke(actorId, undoing ? edited : original, undoing ? original : edited);
    }

    internal static bool IsEditableCharacter(EditorModelItem? item) =>
        item is { Role: ModelRole.Character } &&
        Path.GetExtension(item.SourcePath).Equals(".pmx", StringComparison.OrdinalIgnoreCase);

    internal bool SetBoneVisibility(EditorModelItem item, int index, bool visible) =>
        EditCharacter(item, model => model.Bones[index].Flags.HasFlag(PmxBoneFlags.Visible) == visible
            ? null : new PmxBoneEditPatch { BoneChanges = [new() { BoneIndex = index, Visible = visible }] });

    internal bool SetMorphPanel(EditorModelItem item, int index, byte panel) =>
        EditCharacter(item, model => model.Morphs[index].ControlPanel == panel
            ? null : new PmxMorphEditPatch { UpdatedMorphs = [new() { MorphIndex = index, ControlPanel = panel }] });

    internal bool SetRigidBodyMass(EditorModelItem item, int index, float mass) =>
        EditCharacter(item, model => model.RigidBodies[index].Mass == mass
            ? null : new PmxPhysicsEditPatch { RigidBodyChanges = [new() { RigidBodyIndex = index, Mass = mass }] });

    internal bool SetJointSpring(EditorModelItem item, int index, Vector3 spring) =>
        EditCharacter(item, model => model.Joints[index].SpringTranslationFactor == spring
            ? null : new PmxPhysicsEditPatch { JointChanges = [new() { JointIndex = index, SpringTranslationFactor = spring }] });

    internal Task<bool> SetMaterialAlphaAsync(EditorModelItem item, int index, float alpha,
        Func<bool> targetIsCurrent, CancellationToken token)
    {
        RequireCurrentCharacter(item);
        RequireUnitValue(alpha, nameof(alpha));
        return item.PmxModel.Materials[index].Diffuse.W == alpha ? Task.FromResult(false)
            : ApplyMaterialAsync(item, new() { MaterialIndex = index, Alpha = alpha }, targetIsCurrent, token);
    }

    internal Task<bool> SetDiffuseTextureAsync(EditorModelItem item, int index, int slot,
        Func<bool> targetIsCurrent, CancellationToken token)
    {
        RequireCurrentCharacter(item);
        var model = item.PmxModel;
        if ((uint)slot >= (uint)model.Textures.Count || string.IsNullOrWhiteSpace(model.Textures[slot]))
            throw new ArgumentException(EditorLocalization.Text("Mda.Text.CharEdit.SelectTexture"));
        return model.Materials[index].TextureIndex == slot ? Task.FromResult(false)
            : ApplyMaterialAsync(item, new() { MaterialIndex = index, TextureSlot = PmxTextureSlotChange.UseIndex(slot) },
                targetIsCurrent, token);
    }

    private async Task<bool> ApplyMaterialAsync(EditorModelItem item, PmxMaterialPropertyChange change,
        Func<bool> targetIsCurrent, CancellationToken token)
    {
        RequireNoActivePluginTransaction();
        await materialReloader.ApplyCharacterMaterialAsync(item.ObjectId, change, () =>
        {
            RequireCurrentCharacter(item);
            return targetIsCurrent();
        }, token);
        return true;
    }

    private static void RequireUnitValue(float value, string name)
    {
        if (!float.IsFinite(value) || value is < 0 or > 1)
            throw new ArgumentOutOfRangeException(name, EditorLocalization.Text("Mda.Text.CharEdit.Unit"));
    }

    internal static bool SupportsVertexWeights(PmxVertex? vertex) =>
        vertex?.WeightType is PmxVertexWeightType.Bdef1 or PmxVertexWeightType.Bdef2;

    internal bool SetVertexWeights(EditorModelItem item, int vertexIndex, int primary, int secondary, float weight)
    {
        RequireCurrentCharacter(item);
        var vertex = item.PmxModel.Vertices[vertexIndex];
        if (!SupportsVertexWeights(vertex))
            throw new NotSupportedException(EditorLocalization.Text("Mda.Text.CharEdit.WeightType"));
        RequireUnitValue(weight, nameof(weight));
        if (secondary < -1 || (weight < 1 && secondary == -1) || primary == secondary)
            throw new ArgumentException(EditorLocalization.Text("Mda.Text.CharEdit.OtherBone"));

        bool single = secondary == -1;
        var change = new PmxVertexWeightChange
        {
            VertexIndex = vertexIndex,
            WeightType = single ? PmxVertexWeightType.Bdef1 : PmxVertexWeightType.Bdef2,
            BoneIndices = [primary, secondary, -1, -1],
            BoneWeights = [weight, 1 - weight, 0, 0]
        };
        var patch = new PmxWeightRepairPatch
        {
            RepairAllVertices = false,
            InvalidBonePolicy = PmxInvalidBonePolicy.Reject,
            VertexWeightEdits = [change]
        };
        var result = patch.ApplyWithSummary(item.PmxModel);
        if (result.Summary.ModifiedVertices == 0) return false;
        CommitCharacterEdit(item, result.Model);
        return true;
    }

    private void RequireCurrentCharacter(EditorModelItem item)
    {
        if (!IsEditableCharacter(item) || Session is not { } session ||
            !session.Objects.Any(obj => obj.Id == item.ObjectId && obj.SourcePath == item.SourcePath) ||
            session.GetModelPurpose(item.ObjectId).Role != ModelRole.Character ||
            !Motions.Any(actor => actor.ObjectId == item.ObjectId && ReferenceEquals(actor.Model, item.PmxModel)))
            throw new InvalidOperationException(EditorLocalization.Text("Mda.Text.CharEdit.Stale"));
    }

    // Only for edits preserving rest geometry, material bindings, indices and motion names.
    // Session.Edit rebuilds the animated preview and owns both history snapshots.
    private bool EditCharacter(EditorModelItem item, Func<PmxModel, IPmxStructurePatch?> change)
    {
        RequireCurrentCharacter(item);
        if (change(item.PmxModel) is not { } patch) return false;
        CommitCharacterEdit(item, patch.Apply(item.PmxModel));
        return true;
    }

    private void CommitCharacterEdit(EditorModelItem item, PmxModel edited)
    {
        var actorId = item.ObjectId;
        var original = item.PmxModel;
        void Rebind(bool undoing) => RebindDrafts(actorId, original, edited, undoing);

        Edit(candidate =>
        {
            int index = candidate.Motions.FindIndex(actor => actor.ObjectId == actorId);
            candidate.Motions[index] = candidate.Motions[index] with { Model = edited };
        }, () => Rebind(undoing: false), preservePoseDrafts: true, poseDraftHistory: Rebind, inPlaceCharacterEdit: true);
    }

    internal Task<PmxCharacterExportResult> ExportCharacterAsync(EditorModelItem item, string destination,
        CancellationToken token)
    {
        RequireCurrentCharacter(item);
        var options = new PmxCharacterExportOptions
        {
            SourceModelDirectory = Path.GetDirectoryName(item.SourcePath),
            ProtectedSourcePaths = Session!.Objects.Select(obj => obj.SourcePath).ToArray(),
            MaterialTexturesOnly = true,
            CopyDependencies = true,
            FailOnMissingDependencies = true
        };
        return Task.Run(() => PmxCharacterAssetExporter.Export(item.PmxModel, destination, options, token), token);
    }
}
