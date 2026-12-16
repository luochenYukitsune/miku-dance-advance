// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mda.App;
using Mda.App.Controls;
using Yukiori.Application;
using Yukiori.Formats;
using Yukiori.ViewOutput;
using Yukiori.ViewOutput.D3D12;
using Xunit;

namespace Mda.Integration.Tests;

[Collection(QualityLoadingCollection.Name)]
public sealed class EditorLegacyEmissionWindowTests : IAsyncDisposable
{
    private readonly HeadlessUnitTestSession session = HeadlessTestHost.Start(QualityLoadingAppBuilder.BuildAvaloniaApp);
    private readonly string directory = MdaWorkRoot.Path("settings/legacy-emission/" + Guid.NewGuid().ToString("N"));
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ApplyPreservesOverflowEmission(bool editOtherProperties) => WithMaterialDialog(async (workspace, id, dialog, result) =>
    {
        var green = Named<EditorNumericUpDown>(dialog, "MaterialEmissionGBox");
        Assert.True(green.IsEffectivelyVisible && green.IsEffectivelyEnabled);
        Assert.Equal(150m, green.Value);
        if (editOtherProperties)
        {
            green.Text = "25";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(25m, dialog.ViewModel.SelectedMaterial!.EmissionG);
            Click(Named<Button>(dialog, "MaterialOutlineQuarterButton"));
        }

        Assert.Equal(new Vector3(1e30f, 150f, 3f), ReadEmission(workspace.MaterialBindings[id]));
        var draft = await Apply(dialog, result);
        var expected = new Vector3(1e30f, editOtherProperties ? 25f : 150f, 3f);
        Assert.Equal(expected, ReadEmission(draft.MaterialProfile!));
        if (editOtherProperties)
            Assert.Equal(.25f, Assert.Single(draft.MaterialProfile!.OutlineWidths).Scale);
        else
            Assert.Empty(draft.MaterialProfile!.OutlineWidths);
        workspace.ApplyModelProperties(draft);
        Assert.Equal(expected, ReadEmission(workspace.MaterialBindings[id]));
    });

    [Theory]
    [InlineData("R", 0)]
    [InlineData("G", 1)]
    [InlineData("B", 2)]
    public Task ExplicitReplacementEditsOnlyTheChosenChannel(string channel, int component)
        => WithMaterialDialog(async (workspace, id, dialog, result) =>
        {
            var readOnly = Named<TextBlock>(dialog, $"LegacyEmission{channel}Text");
            var replacement = Named<Button>(dialog, $"ReplaceLegacyEmission{channel}Button");
            var input = Named<EditorNumericUpDown>(dialog, $"MaterialEmission{channel}Box");
            Assert.True(readOnly.IsEffectivelyVisible);
            Assert.Equal("1E+30", readOnly.Text);
            Assert.False(input.IsEffectivelyVisible);

            Click(replacement);
            Assert.False(readOnly.IsEffectivelyVisible);
            Assert.False(replacement.IsEffectivelyVisible);
            Assert.True(input.IsEffectivelyVisible && input.IsEffectivelyEnabled);
            Assert.Equal(0m, input.Value);
            Assert.Equal((decimal)D3D12MaterialBindingProfileRow.MaxUiEmissionComponent, input.Maximum);

            input.Text = "not a number";
            Dispatcher.UIThread.RunJobs();
            Click(dialog.FindControl<Button>("ApplyModelPropertiesButton")!);
            Assert.True(dialog.IsVisible);
            Assert.True(dialog.ViewModel.HasValidationMessage);

            input.Text = "42";
            Dispatcher.UIThread.RunJobs();
            var expected = new Vector3(1e30f) { [component] = 42f };
            Assert.Equal(new Vector3(1e30f), ReadEmission(workspace.MaterialBindings[id]));
            var draft = await Apply(dialog, result);
            Assert.Equal(expected, ReadEmission(draft.MaterialProfile!));
            workspace.ApplyModelProperties(draft);
            Assert.Equal(expected, ReadEmission(workspace.MaterialBindings[id]));
        }, new Vector3(1e30f));

    private Task WithMaterialDialog(
        Func<EditorProjectWorkspace, Guid, EditorModelPropertiesWindow, Task<EditorModelPropertiesDraft?>, Task> test,
        Vector3? savedEmission = null)
        => session.Dispatch(async () =>
        {
            EditorLocalization.SetLanguage(EditorLocalization.CurrentLanguage);
            Directory.CreateDirectory(directory);
            using var workspace = new EditorProjectWorkspace { PackageCacheDirectory = Path.Combine(directory, "cache") };
            var model = EditorRecoveryPmaIntegrationTests.Model();
            string path = Path.Combine(directory, "legacy-emission.pmx");
            File.WriteAllBytes(path, PmxWriter.ToBytes(model));
            Guid id = workspace.AddModel(path, EditorProjectWorkspace.CreateModelAsset(model, path, Token), ModelRole.Character);
            var layout = D3D12MaterialBindingLayout.Capture(workspace.Session!.Objects.Single().Source);
            var row = D3D12MaterialBindingProfileRow.Create(0, ViewCharacterMaterialRole.Body, explicitRole: false,
                emissionColor: savedEmission ?? new Vector3(1e30f, 150f, 3f));
            var profile = new D3D12MaterialBindingProfile("legacy-emission", "Legacy emission", layout.Fingerprint, [row], layout.Version);
            workspace.MaterialBindings[id] = D3D12MaterialBindingProfileJson.Decode(D3D12MaterialBindingProfileJson.Encode(profile));

            var owner = new Window();
            var dialog = new EditorModelPropertiesWindow(workspace, id, initialTabIndex: 1);
            owner.Show();
            var result = dialog.ShowDialog<EditorModelPropertiesDraft?>(owner);
            try
            {
                Dispatcher.UIThread.RunJobs();
                await test(workspace, id, dialog, result);
            }
            finally
            {
                if (dialog.IsVisible) dialog.Close();
                owner.Close();
                Dispatcher.UIThread.RunJobs();
            }
            return true;
        }, Token).WaitAsync(TimeSpan.FromSeconds(30), Token);

    private static Vector3? ReadEmission(D3D12MaterialBindingProfile profile) => Assert.Single(profile.Materials).EmissionColor;

    private static async Task<EditorModelPropertiesDraft> Apply(EditorModelPropertiesWindow dialog, Task<EditorModelPropertiesDraft?> result)
    {
        Click(dialog.FindControl<Button>("ApplyModelPropertiesButton")!);
        Assert.False(dialog.IsVisible, dialog.ViewModel.ValidationMessage);
        return Assert.IsType<EditorModelPropertiesDraft>(await result.WaitAsync(TimeSpan.FromSeconds(5), Token));
    }

    private static T Named<T>(Window window, string name) where T : Control
        => Assert.Single(window.GetVisualDescendants().OfType<T>(), control => control.Name == name);

    private static void Click(Button button)
    {
        Assert.True(button.IsEffectivelyVisible && button.IsEffectivelyEnabled);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    public async ValueTask DisposeAsync()
    {
        try { await Task.Run(session.Dispose).ConfigureAwait(false); }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }
}
