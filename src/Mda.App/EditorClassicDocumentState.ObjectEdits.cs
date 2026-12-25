// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Application;
using Yukiori.Formats;
using Yukiori.ViewOutput;

namespace Mda.App;

internal sealed partial class EditorClassicDocumentState
{
    private EditorClassicDocumentState(SceneProjectEdit edit, IClassicCompatPreparedProject? preparedProject,
        IClassicCompatAccessoryAssets? accessoryAssets, IClassicCompatEffectsPreparation? effects,
        EditorClassicToonPackage? toons)
    {
        PreparedProject = preparedProject;
        Effects = effects ?? preparedProject?.Effects;
        AccessoryAssets = accessoryAssets ?? preparedProject?.AccessoryAssets;
        Toons = toons;
        var authored = edit.Motions.ToDictionary(value => value.ObjectId, value => value.Model);
        models = edit.Composition.Objects.ToDictionary(value => value.Id,
            value => new ModelIdentity(value.SourcePath, value.Source, authored.GetValueOrDefault(value.Id)));
        accessories = edit.Accessories.ToDictionary(value => value.ObjectId,
            value => new AccessoryIdentity(value.Asset.Index, value.Asset.Path, value.Asset.Sha256,
                value.Asset.Source, value.Asset.Document, value.Asset.SourceSnapshot));
        // Restored unchanged models retain original EMM identities while their actual sources name
        // package-private files. New/replaced sources were explicitly supplied to the engine below.
        ValidateBindings(originalModelPaths: false);
        ValidateAccessoryAssets(edit.Accessories);
    }

    // PMX content changed in place. The exact source, material slots and toon images still belong
    // to this instance. Rebind its model identity without discovering FX next to an extracted PMX.
    internal EditorClassicDocumentState WithEditedCharacter(SceneProjectEdit edit)
        => new(edit, PreparedProject, AccessoryAssets, Effects, Toons);

    internal EditorClassicDocumentState PrepareMaterialReload(SceneProjectEdit edit,
        EditorClassicToonResources? toonResources, IClassicCompatAccessoryAssets? accessoryAssets,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(edit);
        token.ThrowIfCancellationRequested();
        var toons = Toons is not null || toonResources is not null
            ? EditorClassicToonPackage.Capture(edit, toonResources, Toons, token)
            : null;
        return new(edit, PreparedProject, accessoryAssets ?? AccessoryAssets, Effects, toons);
    }

    /// <summary>Examines only this transaction's detached immutable inputs. A content-only edit keeps
    /// the existing metadata without IO; changed model sources require explicit engine preparation.</summary>
    internal EditorClassicDocumentState PrepareModelEdit(SceneProjectEdit edit,
        EditorClassicRenderEngine engine, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(edit); token.ThrowIfCancellationRequested();
        var authored = edit.Motions.ToDictionary(value => value.ObjectId, value => value.Model);
        var changed = new HashSet<Guid>();
        foreach (var item in edit.Composition.Objects)
            if (!models.TryGetValue(item.Id, out var old) || item.SourcePath != old.ActualSourcePath ||
                !ReferenceEquals(item.Source, old.Source) || !ReferenceEquals(authored.GetValueOrDefault(item.Id), old.Model))
                changed.Add(item.Id);
        // This increment owns model-set edits only. Existing frozen accessory data may be borrowed
        // unchanged; a new accessory needs its separate original-asset preparation transaction.
        if (edit.Accessories.Count != accessories.Count || edit.Accessories.Any(value =>
                !accessories.TryGetValue(value.ObjectId, out var old) || value.Asset.Index != old.StoredId ||
                value.Asset.Path != old.ActualSourcePath || value.Asset.Sha256 != old.Sha256 ||
                !ReferenceEquals(value.Asset.Source, old.Source) || !ReferenceEquals(value.Asset.Document, old.Document) ||
                !ReferenceEquals(value.Asset.SourceSnapshot, old.OriginalSource)))
            throw new NotSupportedException("Classic model edits must retain every prepared accessory unchanged.");
        if (changed.Count == 0 && edit.Composition.Objects.Count == models.Count) return this;
        if (Effects is null || EmmImportPlan is null)
            throw new NotSupportedException("Classic model edits require explicitly frozen effect assignments.");
        var previous = EmmImportPlan.LiveObjects.ToDictionary(value => value.ObjectId);
        int nextOrder = previous.Values.Select(value => value.RenderOrder).DefaultIfEmpty(-1).Max();
        var bindings = new List<EmmObjectBinding>();
        foreach (var item in edit.Composition.Objects)
        {
            var old = previous.GetValueOrDefault(item.Id);
            // Keep the authored order of every surviving instance. Added objects append after all
            // old model/accessory slots; no Guid or existing draw slot is regenerated.
            int order = old?.RenderOrder ?? checked(++nextOrder);
            bindings.Add(new(item.Id, true, changed.Contains(item.Id) ? item.SourcePath : old!.SourcePath, order));
        }
        bindings.AddRange(edit.Accessories.Select(value => previous[value.ObjectId]));
        var toons = engine.PrepareToons(edit, Toons, token);
        var materialCounts = edit.Composition.Objects.ToDictionary(value => value.Id,
            value => authored.GetValueOrDefault(value.Id)?.Materials.Count ?? value.Source.Surface.Snapshot.Materials.Count);
        foreach (var value in edit.Accessories)
            materialCounts.Add(value.ObjectId, value.Asset.Document?.Materials.Count
                ?? throw new InvalidDataException("Classic model edit validation requires each accessory's original X material table."));
        var effects = engine.PrepareObjectEdit(Effects, bindings, changed, materialCounts, token);
        var nextPrepared = PreparedProject is not null
            ? PreparedProject.WithEffects(effects, AccessoryAssets)
            : engine.CompatFactory.CreatePreparedProject(effects, AccessoryAssets);
        return new(edit, nextPrepared, AccessoryAssets, effects, toons);
    }
}
