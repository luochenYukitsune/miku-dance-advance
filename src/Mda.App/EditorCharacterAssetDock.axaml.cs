// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Yukiori.Formats;
using static Mda.App.EditorLocalization;

namespace Mda.App;

public partial class EditorCharacterAssetDock : UserControl
{
    private enum Property { Visibility, Panel, Mass, Spring, Alpha, DiffuseTexture, Weights }
    private sealed record TextureChoice(int Index, string Path)
    {
        public override string ToString() => $"{Index + 1}. {Path}";
    }

    private bool applying;
    private int selectionVersion;

    public static readonly StyledProperty<EditorModelItem?> CharacterProperty =
        AvaloniaProperty.Register<EditorCharacterAssetDock, EditorModelItem?>(nameof(Character));

    public EditorModelItem? Character
    {
        get => GetValue(CharacterProperty);
        set => SetValue(CharacterProperty, value);
    }

    public EditorCharacterAssetDock()
    {
        InitializeComponent();
        IsVisible = false;
        Field.SelectedIndex = 0;
        Field.SelectionChanged += (_, _) => Populate(0);
        Element.SelectionChanged += (_, _) => ReadValue();
        VertexNumber.TextChanging += (_, _) => ReadVertex();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != CharacterProperty) return;
        var previous = change.GetOldValue<EditorModelItem?>();
        IsVisible = EditorProjectWorkspace.IsEditableCharacter(Character);
        if (previous?.ObjectId != Character?.ObjectId) VertexNumber.Text = "1";
        Populate(previous?.ObjectId == Character?.ObjectId ? Element.SelectedIndex : 0);
    }

    private Property SelectedProperty => (Property)Field.SelectedIndex;

    private void Populate(int preferredIndex)
    {
        IEnumerable<string> names = !IsVisible || Character?.PmxModel is not { } model ? [] : SelectedProperty switch
        {
            Property.Visibility => model.Bones.Select(b => b.Name),
            Property.Panel => model.Morphs.Select(m => m.Name),
            Property.Mass => model.RigidBodies.Select(r => r.Name),
            Property.Spring => model.Joints.Select(j => j.Name),
            Property.Alpha or Property.DiffuseTexture => model.Materials.Select(m => m.Name),
            _ => []
        };
        if (SelectedProperty == Property.Weights && Character is { } actor)
        {
            var bones = actor.PmxModel.Bones.Select((bone, i) => $"{i + 1}. {bone.Name}").ToArray();
            PrimaryBone.ItemsSource = bones;
            SecondaryBone.ItemsSource = new[] { Text("Mda.Text.CharEdit.Single") }.Concat(bones).ToArray();
        }
        var labels = names.Select((name, index) => $"{index + 1}. {name}").ToArray();
        Element.ItemsSource = labels;
        Element.SelectedIndex = labels.Length == 0 ? -1 : Math.Clamp(preferredIndex, 0, labels.Length - 1);
        ReadValue();
    }

    private void ReadValue()
    {
        selectionVersion++;
        Feedback.Text = "";
        int index = Element.SelectedIndex;
        Weights.IsVisible = SelectedProperty == Property.Weights && Character?.PmxModel.Vertices.Count > 0;
        Empty.IsVisible = index < 0 && !Weights.IsVisible;
        Element.IsVisible = index >= 0;
        ApplyEdit.IsEnabled = !applying && index >= 0;
        Alpha.IsVisible = index >= 0 && SelectedProperty == Property.Alpha;
        DiffuseTexture.IsVisible = index >= 0 && SelectedProperty == Property.DiffuseTexture;
        BoneVisible.IsVisible = index >= 0 && SelectedProperty == Property.Visibility;
        MorphPanel.IsVisible = index >= 0 && SelectedProperty == Property.Panel;
        Mass.IsVisible = index >= 0 && SelectedProperty == Property.Mass;
        Spring.IsVisible = index >= 0 && SelectedProperty == Property.Spring;
        if (Weights.IsVisible) ReadVertex();
        if (index < 0 || Character?.PmxModel is not { } model) return;
        switch (SelectedProperty)
        {
            case Property.Alpha:
                Alpha.Text = model.Materials[index].Diffuse.W.ToString("R", CultureInfo.CurrentCulture);
                break;
            case Property.DiffuseTexture:
                var choices = model.Textures.Select((path, slot) => new TextureChoice(slot, path))
                    .Where(slot => !string.IsNullOrWhiteSpace(slot.Path)).ToArray();
                DiffuseTexture.ItemsSource = choices;
                DiffuseTexture.SelectedItem = choices.FirstOrDefault(slot => slot.Index == model.Materials[index].TextureIndex);
                break;
            case Property.Visibility:
                BoneVisible.IsChecked = model.Bones[index].Flags.HasFlag(PmxBoneFlags.Visible);
                break;
            case Property.Panel:
                MorphPanel.SelectedIndex = model.Morphs[index].ControlPanel;
                break;
            case Property.Mass:
                Mass.Text = model.RigidBodies[index].Mass.ToString("R", CultureInfo.CurrentCulture);
                break;
            case Property.Spring:
                var spring = model.Joints[index].SpringTranslationFactor;
                SpringX.Text = spring.X.ToString("R", CultureInfo.CurrentCulture);
                SpringY.Text = spring.Y.ToString("R", CultureInfo.CurrentCulture);
                SpringZ.Text = spring.Z.ToString("R", CultureInfo.CurrentCulture);
                break;
        }
    }

    // Read a single vertex by number instead of allocating one control item per model vertex.
    private int VertexIndex => int.TryParse(VertexNumber.Text, NumberStyles.None, CultureInfo.CurrentCulture, out int n)
        && n > 0 && n <= Character?.PmxModel.Vertices.Count ? n - 1 : -1;

    private void ReadVertex()
    {
        if (SelectedProperty != Property.Weights) return;
        int index = VertexIndex;
        var vertex = index < 0 ? null : Character!.PmxModel.Vertices[index];
        bool editable = EditorProjectWorkspace.SupportsVertexWeights(vertex);
        Feedback.Text = vertex is not null && !editable ? Text("Mda.Text.CharEdit.WeightType") : "";
        PrimaryBone.IsEnabled = SecondaryBone.IsEnabled = PrimaryWeight.IsEnabled = editable;
        ApplyEdit.IsEnabled = editable && !applying;
        PrimaryBone.SelectedIndex = editable ? vertex!.BoneIndices[0] : -1;
        SecondaryBone.SelectedIndex = editable ? vertex!.BoneIndices[1] + 1 : -1;
        PrimaryWeight.Text = editable ? vertex!.BoneWeights[0].ToString("R", CultureInfo.CurrentCulture) : "";
    }

    private static float Number(TextBox box) =>
        float.TryParse(box.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out float value)
            && float.IsFinite(value) && value >= 0 ? value : throw new FormatException(Text("Mda.Text.CharEdit.Number"));

    private async void Apply(object? sender, RoutedEventArgs args)
    {
        int index = SelectedProperty == Property.Weights ? VertexIndex : Element.SelectedIndex;
        if (applying || index < 0 || Character is not { } item || DataContext is not EditorShellViewModel { CanEditWorkspace: true } shell
            || shell.Browser.SelectedModel != item) return;
        try
        {
            applying = true;
            ApplyEdit.IsEnabled = false;
            shell.StopPlayback();
            var workspace = shell.Workspace;
            int version = selectionVersion;
            bool IsCurrent() => version == selectionVersion && ReferenceEquals(DataContext, shell)
                && shell.CanEditWorkspace && shell.Browser.SelectedModel == item;
            bool changed = SelectedProperty switch
            {
                Property.Weights => workspace.SetVertexWeights(item, index, PrimaryBone.SelectedIndex,
                    SecondaryBone.SelectedIndex - 1, Number(PrimaryWeight)),
                Property.Alpha => await workspace.SetMaterialAlphaAsync(item, index, Number(Alpha), IsCurrent, CancellationToken.None),
                Property.DiffuseTexture => await workspace.SetDiffuseTextureAsync(item, index,
                    (DiffuseTexture.SelectedItem as TextureChoice)?.Index ?? -1, IsCurrent, CancellationToken.None),
                Property.Visibility => workspace.SetBoneVisibility(item, index, BoneVisible.IsChecked == true),
                Property.Panel => workspace.SetMorphPanel(item, index, checked((byte)MorphPanel.SelectedIndex)),
                Property.Mass => workspace.SetRigidBodyMass(item, index, Number(Mass)),
                Property.Spring => workspace.SetJointSpring(item, index, new(Number(SpringX), Number(SpringY), Number(SpringZ))),
                _ => false
            };
            Feedback.Text = changed ? Text("Mda.Text.CharEdit.Applied") : Text("Mda.Text.CharEdit.Unchanged");
        }
        catch (Exception error) { Feedback.Text = error.Message; }
        finally
        {
            applying = false;
            ApplyEdit.IsEnabled = SelectedProperty == Property.Weights ? PrimaryWeight.IsEnabled : Element.SelectedIndex >= 0;
        }
    }

    private async void Export(object? sender, RoutedEventArgs args)
    {
        if (Character is not { } item || TopLevel.GetTopLevel(this) is not EditorWindow window) return;
        try { await window.ExportCharacterAsync(item); }
        catch (Exception error) { Feedback.Text = error.Message; }
    }
}
