// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Mda.App.Controls;
using Yukiori.Application;
using Yukiori.Core;

namespace Mda.App;

internal static class EditorDialogs
{
    /// <param name="destructive">确认操作会删除内容时为 true，确认按钮显示为危险色。</param>
    public static async Task<bool> ConfirmAsync(Window owner, string title, string message, string action = "确认", bool destructive = false) =>
        await ChooseAsync(owner, title, message, ["取消", action], destructive ? -1 : 1, destructive ? 1 : -1) == 1;

    public static async Task<ModelRole?> ChooseRoleAsync(Window owner, string file)
    {
        int choice = await ChooseAsync(owner, "模型用途", System.IO.Path.GetFileName(file) + EditorLocalization.Text("\n请选择此实例的用途，用于正确应用光照与反射策略。"),
            ["取消", "角色", "场景", "道具"]);
        return choice switch { 1 => ModelRole.Character, 2 => ModelRole.Environment, 3 => ModelRole.Prop, _ => null };
    }

    /// <summary>One explicit per-instance purpose choice. No name-based classification or follow-up lighting dialog.</summary>
    public static Task<EditorModelImportOptions?> ChooseModelImportAsync(Window owner, string file, SceneLightingSnapshot lighting, bool supportsPhysicalStage)
    {
        bool lightsFull = lighting.Lights.Count == SceneLightingSnapshot.MaxLights;
        var dialog = new Window
        {
            Title = EditorLocalization.Text("Mda.Text.Context.Room.ImportTitle"), Width = 560,
            SizeToContent = SizeToContent.Height, CanResize = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            RequestedThemeVariant = owner.ActualThemeVariant,
            FontFamily = owner.FontFamily, FontSize = 14,
            UseLayoutRounding = true
        };
        if ((owner.Screens.ScreenFromWindow(owner) ?? owner.Screens.Primary) is { } screen)
        {
            var workingSize = screen.WorkingArea.Size.ToSize(screen.Scaling);
            var frame = owner.FrameSize ?? owner.ClientSize;
            dialog.MaxHeight = workingSize.Height - Math.Max(0, frame.Height - owner.ClientSize.Height);
            dialog.MaxWidth = workingSize.Width - Math.Max(0, frame.Width - owner.ClientSize.Width);
        }
        EditorDialogTheme.Apply(dialog, owner);
        List<(ModelPurpose Purpose, string Label, string Help)> choices =
        [
            (new(ModelRole.Character), "角色", "Mda.Text.Context.Room.CharacterHelp"),
            (new(ModelRole.Environment, true), "Mda.Text.Context.Room.IndoorChoice", "Mda.Text.Context.Room.IndoorImportHelp"),
            (new(ModelRole.Environment, false), "Mda.Text.Context.Room.MmdEnvironmentChoice", "Mda.Text.Context.Room.MmdEnvironmentHelp"),
            (new(ModelRole.Prop), "道具", "Mda.Text.Context.Room.PropHelp")
        ];
        if (supportsPhysicalStage)
            choices.Insert(1, (new(ModelRole.Environment, PhysicalStage: true), "Mda.Text.Context.Room.PhysicalStageChoice", "Mda.Text.Context.Room.PhysicalStageHelp"));
        int selected = -1;
        var explanation = new TextBlock
        {
            Name = "IndoorImportLightingNote", TextWrapping = TextWrapping.Wrap, LineHeight = 20,
            IsVisible = false
        };
        var apply = new Button
        {
            Name = "ImportModelPurposeButton", Content = EditorLocalization.Text("Mda.Text.Context.Room.ImportAction"),
            IsDefault = true, IsEnabled = false, MinWidth = 88, Padding = new Thickness(14, 6)
        };
        int capacity = EditorIndoorImportLighting.PhysicalStageCapacity(lighting);
        var count = new EditorNumericUpDown
        {
            Name = "PhysicalStageLightCount", Minimum = 0, Maximum = capacity, Increment = 1, FormatString = "0",
            ParsingNumberStyle = NumberStyles.Integer, Value = EditorIndoorImportLighting.DefaultPhysicalStageCount(lighting)
        };
        var intensity = new EditorNumericUpDown
        {
            Name = "PhysicalStageLightIntensity", Minimum = 0, Maximum = decimal.MaxValue, Increment = .05m, FormatString = "0.###",
            Value = (decimal)EditorIndoorImportLighting.DefaultPhysicalStageIntensity
        };
        static StackPanel LabeledInput(string label, EditorNumericUpDown input)
        {
            input.Classes.Add("editorNumber");
            AutomationProperties.SetName(input, label);
            return new StackPanel { Spacing = 4, Children = { new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap }, input } };
        }
        var autoLighting = new RadioButton
        {
            GroupName = "StageLightingMode", Content = EditorLocalization.Text("Mda.Text.Context.Room.AutomaticOverheadLights"), IsChecked = true
        };
        var manualLighting = new RadioButton
        {
            GroupName = "StageLightingMode", Content = EditorLocalization.Text("Mda.Text.Context.Room.ManualOverheadLights")
        };
        string autoHelpText = EditorLocalization.Text("Mda.Text.Context.Room.AutomaticOverheadLightsHelp");
        var autoHelp = new TextBlock
        {
            Text = autoHelpText, TextWrapping = TextWrapping.Wrap, FontSize = 12, LineHeight = 18
        };
        AutomationProperties.SetHelpText(autoLighting, autoHelpText);
        var manualFields = new Grid { ColumnDefinitions = new ColumnDefinitions("*,12,*"), IsVisible = false };
        var countField = LabeledInput(EditorLocalization.Format("Mda.Text.Context.Room.PhysicalStageLightCount", capacity), count);
        var intensityField = LabeledInput(EditorLocalization.Text("Mda.Text.Context.Room.PhysicalStageLightIntensity"), intensity);
        Grid.SetColumn(intensityField, 2);
        manualFields.Children.Add(countField);
        manualFields.Children.Add(intensityField);
        var stageLighting = new StackPanel
        {
            Spacing = 6, Margin = new Thickness(26, 0, 0, 0), IsVisible = false,
            Children =
            {
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { autoLighting, manualLighting } },
                autoHelp, manualFields
            }
        };

        void RefreshChoice()
        {
            bool indoor = selected >= 0 && choices[selected].Purpose.EnvironmentIndoor == true;
            explanation.IsVisible = indoor;
            explanation.Text = EditorLocalization.Text(lightsFull
                ? "Mda.Text.Context.Room.LightsFullHelp" : "Mda.Text.Context.Room.BasicLightHelp");
            bool physicalStage = selected >= 0 && choices[selected].Purpose.PhysicalStage;
            stageLighting.IsVisible = physicalStage;
            bool manual = manualLighting.IsChecked == true;
            manualFields.IsVisible = manual;
            autoHelp.IsVisible = !manual;
            intensityField.IsEnabled = count.Value > 0;
            apply.IsEnabled = selected >= 0 && (!physicalStage || !manual || count.IsInputValid && count.Value.HasValue
                && (count.Value == 0 || intensity.IsInputValid && intensity.Value.HasValue));
            apply.Content = EditorLocalization.Text(indoor && lightsFull
                ? "Mda.Text.Context.Room.ImportUsingLightsAction" : "Mda.Text.Context.Room.ImportAction");
        }
        manualLighting.PropertyChanged += (_, change) =>
        {
            if (change.Property == RadioButton.IsCheckedProperty) RefreshChoice();
        };
        count.ValueChanged += (_, _) => RefreshChoice();
        count.InputValidityChanged += (_, _) => RefreshChoice();
        intensity.ValueChanged += (_, _) => RefreshChoice();
        intensity.InputValidityChanged += (_, _) => RefreshChoice();
        var options = new StackPanel { Spacing = 12 };
        for (int index = 0; index < choices.Count; index++)
        {
            int choiceIndex = index;
            var choice = choices[index];
            var radio = new RadioButton
            {
                Name = "ModelImportPurpose" + index, GroupName = "ModelImportPurpose", HorizontalAlignment = HorizontalAlignment.Stretch,
                Content = new StackPanel { Spacing = 2, Children =
                {
                    new TextBlock { Text = EditorLocalization.Text(choice.Label), TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = EditorLocalization.Text(choice.Help), TextWrapping = TextWrapping.Wrap, FontSize = 12, LineHeight = 18 }
                } }
            };
            AutomationProperties.SetName(radio, EditorLocalization.Text(choice.Label));
            radio.PropertyChanged += (_, change) =>
            {
                if (change.Property != RadioButton.IsCheckedProperty || radio.IsChecked != true) return;
                selected = choiceIndex; RefreshChoice();
            };
            options.Children.Add(radio);
            if (choice.Purpose.PhysicalStage) options.Children.Add(stageLighting);
        }
        var cancel = new Button { Content = EditorLocalization.Text("取消"), IsCancel = true, MinWidth = 72, Padding = new Thickness(14, 6) };
        cancel.Click += (_, _) => dialog.Close(null);
        apply.Click += (_, _) =>
        {
            if (!apply.IsEnabled) return;
            var purpose = choices[selected].Purpose;
            int? manualCount = purpose.PhysicalStage && manualLighting.IsChecked == true ? (int)count.Value!.Value : null;
            dialog.Close(new EditorModelImportOptions(purpose, purpose.EnvironmentIndoor == true && !lightsFull,
                PhysicalStageLightCount: manualCount,
                PhysicalStageLightIntensity: manualCount > 0
                    ? (float)intensity.Value!.Value : EditorIndoorImportLighting.DefaultPhysicalStageIntensity));
        };
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0), Children = { cancel, apply }
        };
        DockPanel.SetDock(buttons, Dock.Bottom);
        var content = new StackPanel
        {
            Spacing = 16, Children =
            {
                new StackPanel { Spacing = 6, Children =
                {
                    new TextBlock { Text = System.IO.Path.GetFileName(file), TextTrimming = TextTrimming.CharacterEllipsis,
                        FontWeight = FontWeight.SemiBold },
                    new TextBlock { Text = EditorLocalization.Text("Mda.Text.Context.Room.ImportPrompt"), TextWrapping = TextWrapping.Wrap,
                        LineHeight = 20 }
                } },
                options, explanation
            }
        };
        dialog.Content = new DockPanel
        {
            Margin = new Thickness(24), Children = { buttons, new ScrollViewer { Content = content } }
        };
        dialog.Opened += (_, _) => options.Children[0].Focus();
        return dialog.ShowDialog<EditorModelImportOptions?>(owner);
    }

    /// <param name="primary">推荐操作的序号：品牌绿、回车触发。-1 表示没有推荐项（例如几个并列的用途）。</param>
    /// <param name="danger">会删除内容的操作序号，显示为危险色；-1 表示没有。</param>
    /// <param name="cancel">按 Esc 或直接关闭窗口时返回的序号，默认为 0。</param>
    public static async Task<int> ChooseAsync(Window owner, string title, string message, IReadOnlyList<string> choices,
        int primary = -1, int danger = -1, int cancel = 0)
    {
        var dialog = new Window
        {
            Title = EditorLocalization.Text(title), Width = 480, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            RequestedThemeVariant = owner.ActualThemeVariant,
            FontFamily = owner.FontFamily, FontSize = 14, UseLayoutRounding = true
        };
        EditorDialogTheme.Apply(dialog, owner);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        for (int i = 0; i < choices.Count; i++)
        {
            int result = i;
            var button = new Button { Content = EditorLocalization.Text(choices[i]), MinWidth = 72, IsCancel = i == cancel, IsDefault = i == primary };
            if (i == danger) button.Classes.Add("danger");
            button.Click += (_, _) => dialog.Close(result);
            buttons.Children.Add(button);
        }
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(24), Spacing = 24,
            Children = { new TextBlock { Text = EditorLocalization.Text(message), TextWrapping = TextWrapping.Wrap, LineHeight = 22 }, buttons }
        };
        return await dialog.ShowDialog<int?>(owner) ?? cancel;
    }

    public static Task<string?> PromptAsync(Window owner, string title, string message, string initial = "")
    {
        var dialog = new Window { Title = EditorLocalization.Text(title), Width = 500, SizeToContent = SizeToContent.Height,
            CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            RequestedThemeVariant = owner.ActualThemeVariant, FontFamily = owner.FontFamily, FontSize = 14, UseLayoutRounding = true };
        EditorDialogTheme.Apply(dialog, owner);
        var input = new TextBox { Text = initial, MaxLength = 256 };
        var cancel = new Button { Content = EditorLocalization.Text("取消"), IsCancel = true };
        var apply = new Button { Content = EditorLocalization.Text("确认"), IsDefault = true };
        cancel.Click += (_, _) => dialog.Close(null);
        apply.Click += (_, _) => dialog.Close(input.Text ?? "");
        dialog.Content = new StackPanel { Margin = new Thickness(24), Spacing = 16, Children =
        { new TextBlock { Text = EditorLocalization.Text(message), TextWrapping = TextWrapping.Wrap }, input,
            new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, apply } } } };
        dialog.Opened += (_, _) => { input.Focus(); input.SelectAll(); };
        return dialog.ShowDialog<string?>(owner);
    }
}
