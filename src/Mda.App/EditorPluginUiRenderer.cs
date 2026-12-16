// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Globalization;
using System.Numerics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Mda.App.Controls;
using Yukiori.Application;
using Yukiori.Plugins.Contracts;

namespace Mda.App;

/// <summary>
/// Unified declarative UI renderer for all 19 <see cref="PluginUiNode"/> primitives and
/// <see cref="StyleParameterDescriptor"/> parameter blocks. Theme-reactive via DynamicResource
/// tokens and language-reactive via <see cref="EditorLocalization.Observe{T}"/>.
/// </summary>
internal static class EditorPluginUiRenderer
{
    internal static Control BuildPanel(
        IPluginPanelDefinition panel,
        PluginPanelContext context,
        EditorProjectWorkspace? workspace,
        Func<PluginUiActionEvent, Task> onAction,
        Action<Exception>? onError = null)
    {
        ArgumentNullException.ThrowIfNull(panel);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(onAction);

        PluginUiNode rootNode = panel.BuildContent(context);
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        var updaters = new List<Action<string>>();
        var ctx = new RenderContext(
            workspace,
            context.Language,
            values,
            updaters,
            (nodeId, actionId, value) => DispatchActionAsync(onAction, nodeId, actionId, value, onError),
            null);
        var control = RenderNode(rootNode, ctx);
        AttachLocalizationObserver(control, updaters);
        return control;
    }

    internal static Control BuildForm(
        IReadOnlyList<PluginUiNode> fields,
        EditorProjectWorkspace? workspace,
        out Dictionary<string, object?> values,
        Action<string, object?>? onFieldChanged = null,
        string? language = null)
    {
        ArgumentNullException.ThrowIfNull(fields);
        values = new Dictionary<string, object?>(StringComparer.Ordinal);
        var updaters = new List<Action<string>>();
        string effectiveLang = string.IsNullOrWhiteSpace(language) ? EditorLocalization.CurrentLanguage : language;
        var ctx = new RenderContext(workspace, effectiveLang, values, updaters, null, onFieldChanged);

        var stack = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 10
        };
        foreach (var field in fields)
        {
            if (field is null) continue;
            stack.Children.Add(RenderNode(field, ctx));
        }
        AttachLocalizationObserver(stack, updaters);
        return stack;
    }

    internal static Control BuildStyleParametersEditor(
        IReadOnlyList<StyleParameterDescriptor> descriptors,
        StyleMaterialBindingData? current,
        string styleId,
        string modeId,
        EditorProjectWorkspace? workspace,
        Action<StyleMaterialBindingData> onChanged,
        bool isEnabled = true,
        string? language = null)
    {
        ArgumentNullException.ThrowIfNull(descriptors);
        ArgumentNullException.ThrowIfNull(onChanged);

        var nodes = ToPluginUiNodes(descriptors, current, workspace);
        Dictionary<string, object?>? captured = null;
        bool initializing = true;
        var root = BuildForm(
            nodes,
            workspace,
            out captured,
            (_, _) =>
            {
                if (initializing || captured is null) return;
                onChanged(BuildBindingDataFromValues(styleId, modeId, descriptors, captured, current));
            },
            language);
        initializing = false;
        root.IsEnabled = isEnabled;
        return root;
    }

    internal static IReadOnlyList<PluginUiNode> ToPluginUiNodes(
        IReadOnlyList<StyleParameterDescriptor> descriptors,
        StyleMaterialBindingData? current,
        EditorProjectWorkspace? workspace = null)
    {
        if (descriptors.Count == 0)
            return [];

        Guid? defaultObjId = workspace?.Session?.Objects.FirstOrDefault()?.Id;
        var boneNames = workspace?.Motions
            .SelectMany(static m => m.Model.Bones.Select(static b => b.Name))
            .Where(static n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.Ordinal)
            .ToArray() ?? [];

        var nodes = new List<PluginUiNode>(descriptors.Count);
        foreach (var desc in descriptors)
        {
            if (desc is null) continue;
            string nodeId = desc.Key;
            switch (desc.Kind)
            {
                case StyleParameterKind.Float:
                {
                    double val = current?.NumberValues is { } nums && nums.TryGetValue(desc.Key, out double n) && double.IsFinite(n)
                        ? n
                        : desc.DefaultNumber;
                    nodes.Add(new PluginUiSlider(nodeId, desc.DisplayName, val, desc.MinNumber, desc.MaxNumber, desc.Step, Tooltip: desc.Description));
                    break;
                }
                case StyleParameterKind.Int:
                {
                    double val = current?.NumberValues is { } nums && nums.TryGetValue(desc.Key, out double n) && double.IsFinite(n)
                        ? Math.Round(n)
                        : Math.Round(desc.DefaultNumber);
                    double step = desc.Step >= 1 && double.IsFinite(desc.Step) ? Math.Round(desc.Step) : 1;
                    nodes.Add(new PluginUiNumberBox(nodeId, desc.DisplayName, val, desc.MinNumber, desc.MaxNumber, step, 0, Tooltip: desc.Description));
                    break;
                }
                case StyleParameterKind.Bool:
                {
                    bool val = current?.BoolValues is { } bools && bools.TryGetValue(desc.Key, out bool b)
                        ? b
                        : desc.DefaultBool;
                    nodes.Add(new PluginUiToggle(nodeId, desc.DisplayName, val, Tooltip: desc.Description));
                    break;
                }
                case StyleParameterKind.Enum:
                {
                    string? selected = current?.StringValues is { } strs && strs.TryGetValue(desc.Key, out var s)
                        ? s
                        : desc.DefaultString;
                    var opts = (desc.EnumOptions ?? [])
                        .Select(static o => new PluginUiOption(o.Value, o.DisplayName))
                        .ToArray();
                    nodes.Add(new PluginUiDropdown(nodeId, desc.DisplayName, opts, selected, Tooltip: desc.Description));
                    break;
                }
                case StyleParameterKind.Color3:
                case StyleParameterKind.Color4:
                {
                    bool includeAlpha = desc.Kind == StyleParameterKind.Color4;
                    float[]? vec = current?.VectorValues is { } vecs && vecs.TryGetValue(desc.Key, out var v) ? v : desc.DefaultVector;
                    var color = new Vector4(
                        vec is { Length: > 0 } ? vec[0] : 0f,
                        vec is { Length: > 1 } ? vec[1] : 0f,
                        vec is { Length: > 2 } ? vec[2] : 0f,
                        vec is { Length: > 3 } ? vec[3] : (includeAlpha ? 1f : 1f));
                    nodes.Add(new PluginUiColorPicker(nodeId, desc.DisplayName, color, includeAlpha, Tooltip: desc.Description));
                    break;
                }
                case StyleParameterKind.Vector2:
                case StyleParameterKind.Vector3:
                case StyleParameterKind.Vector4:
                {
                    int dim = desc.Kind == StyleParameterKind.Vector2 ? 2 : desc.Kind == StyleParameterKind.Vector3 ? 3 : 4;
                    float[]? raw = current?.VectorValues is { } vecs && vecs.TryGetValue(desc.Key, out var v) ? v : desc.DefaultVector;
                    var comps = new float[dim];
                    if (raw is not null)
                        Array.Copy(raw, comps, Math.Min(dim, raw.Length));
                    double? min = double.IsFinite(desc.MinNumber) && desc.MinNumber < desc.MaxNumber ? desc.MinNumber : null;
                    double? max = double.IsFinite(desc.MaxNumber) && desc.MinNumber < desc.MaxNumber ? desc.MaxNumber : null;
                    nodes.Add(new PluginUiVectorInput(nodeId, desc.DisplayName, comps, dim, min, max, desc.Step > 0 ? desc.Step : 0.01, Tooltip: desc.Description));
                    break;
                }
                case StyleParameterKind.TextureSlot:
                {
                    int? slot = null;
                    if (current?.TextureSlots is { } slotMap && slotMap.TryGetValue(desc.Key, out int mappedSlot) && mappedSlot >= 0)
                        slot = mappedSlot;
                    else if (current is null && double.IsFinite(desc.DefaultNumber) && desc.DefaultNumber >= 0)
                        slot = (int)Math.Round(desc.DefaultNumber);
                    nodes.Add(new PluginUiTextureSlotPicker(nodeId, desc.DisplayName, defaultObjId, slot, Tooltip: desc.Description));
                    break;
                }
                case StyleParameterKind.BoneName:
                {
                    string? currentBone = current?.StringValues is { } strs && strs.TryGetValue(desc.Key, out var s)
                        ? s
                        : desc.DefaultString;
                    if (boneNames.Length > 0)
                    {
                        var opts = new List<PluginUiOption>(boneNames.Length + 1)
                        {
                            new("", new LocalizedText("（无）", new Dictionary<string, string>
                            {
                                ["zh-CN"] = "（无）",
                                ["en"] = "(None)",
                                ["ja"] = "（なし）"
                            }))
                        };
                        foreach (string bone in boneNames)
                            opts.Add(new PluginUiOption(bone, new LocalizedText(bone)));
                        nodes.Add(new PluginUiDropdown(nodeId, desc.DisplayName, opts, currentBone ?? "", Tooltip: desc.Description));
                    }
                    else
                    {
                        nodes.Add(new PluginUiTextInput(nodeId, desc.DisplayName, currentBone ?? "", Tooltip: desc.Description));
                    }
                    break;
                }
            }
        }
        return nodes;
    }

    internal static StyleMaterialBindingData BuildBindingDataFromValues(
        string styleId,
        string modeId,
        IReadOnlyList<StyleParameterDescriptor> descriptors,
        IReadOnlyDictionary<string, object?> values,
        StyleMaterialBindingData? preserveExisting = null)
    {
        Dictionary<string, int>? slots = preserveExisting?.TextureSlots is { Count: > 0 } prevSlots
            ? new Dictionary<string, int>(prevSlots, StringComparer.Ordinal)
            : null;
        Dictionary<string, double>? numbers = preserveExisting?.NumberValues is { Count: > 0 } prevNums
            ? new Dictionary<string, double>(prevNums, StringComparer.Ordinal)
            : null;
        Dictionary<string, bool>? bools = preserveExisting?.BoolValues is { Count: > 0 } prevBools
            ? new Dictionary<string, bool>(prevBools, StringComparer.Ordinal)
            : null;
        Dictionary<string, float[]>? vectors = preserveExisting?.VectorValues is { Count: > 0 } prevVecs
            ? prevVecs.ToDictionary(static p => p.Key, static p => (float[])p.Value.Clone(), StringComparer.Ordinal)
            : null;
        Dictionary<string, string>? strings = preserveExisting?.StringValues is { Count: > 0 } prevStrs
            ? new Dictionary<string, string>(prevStrs, StringComparer.Ordinal)
            : null;

        foreach (var desc in descriptors)
        {
            if (desc is null || !values.TryGetValue(desc.Key, out object? val))
                continue;
            switch (desc.Kind)
            {
                case StyleParameterKind.Float:
                {
                    numbers ??= new Dictionary<string, double>(StringComparer.Ordinal);
                    double raw = val is double d ? d : val is decimal m ? (double)m : desc.DefaultNumber;
                    var (lo, hi) = NormalizeRange(desc.MinNumber, desc.MaxNumber, false);
                    numbers[desc.Key] = Math.Clamp(raw, lo, hi);
                    break;
                }
                case StyleParameterKind.Int:
                {
                    numbers ??= new Dictionary<string, double>(StringComparer.Ordinal);
                    double raw = val is double d ? Math.Round(d) : val is int i ? i : Math.Round(desc.DefaultNumber);
                    var (lo, hi) = NormalizeRange(desc.MinNumber, desc.MaxNumber, true);
                    numbers[desc.Key] = Math.Clamp(raw, lo, hi);
                    break;
                }
                case StyleParameterKind.Bool:
                {
                    bools ??= new Dictionary<string, bool>(StringComparer.Ordinal);
                    bools[desc.Key] = val is bool b ? b : desc.DefaultBool;
                    break;
                }
                case StyleParameterKind.Enum:
                case StyleParameterKind.BoneName:
                {
                    if (val is string s && !string.IsNullOrEmpty(s))
                    {
                        strings ??= new Dictionary<string, string>(StringComparer.Ordinal);
                        strings[desc.Key] = s;
                    }
                    else
                    {
                        strings?.Remove(desc.Key);
                    }
                    break;
                }
                case StyleParameterKind.Color3:
                {
                    vectors ??= new Dictionary<string, float[]>(StringComparer.Ordinal);
                    Vector4 c = val is Vector4 v4 ? v4 : Vector4.Zero;
                    vectors[desc.Key] = [c.X, c.Y, c.Z];
                    break;
                }
                case StyleParameterKind.Color4:
                {
                    vectors ??= new Dictionary<string, float[]>(StringComparer.Ordinal);
                    Vector4 c = val is Vector4 v4 ? v4 : Vector4.UnitW;
                    vectors[desc.Key] = [c.X, c.Y, c.Z, c.W];
                    break;
                }
                case StyleParameterKind.Vector2:
                case StyleParameterKind.Vector3:
                case StyleParameterKind.Vector4:
                {
                    int dim = desc.Kind == StyleParameterKind.Vector2 ? 2 : desc.Kind == StyleParameterKind.Vector3 ? 3 : 4;
                    vectors ??= new Dictionary<string, float[]>(StringComparer.Ordinal);
                    var arr = new float[dim];
                    if (val is float[] src)
                        Array.Copy(src, arr, Math.Min(dim, src.Length));
                    vectors[desc.Key] = arr;
                    break;
                }
                case StyleParameterKind.TextureSlot:
                {
                    if (val is int idx && idx >= 0)
                    {
                        slots ??= new Dictionary<string, int>(StringComparer.Ordinal);
                        slots[desc.Key] = idx;
                    }
                    else
                    {
                        slots?.Remove(desc.Key);
                    }
                    break;
                }
            }
        }

        return new StyleMaterialBindingData(
            styleId,
            modeId,
            slots is { Count: > 0 } ? slots : null,
            numbers is { Count: > 0 } ? numbers : null,
            bools is { Count: > 0 } ? bools : null,
            vectors is { Count: > 0 } ? vectors : null,
            strings is { Count: > 0 } ? strings : null,
            preserveExisting?.BoneBinding);
    }

    private static Control RenderNode(PluginUiNode node, RenderContext ctx)
    {
        Control control = node switch
        {
            PluginUiColumn col => RenderColumn(col, ctx),
            PluginUiRow row => RenderRow(row, ctx),
            PluginUiSection section => RenderSection(section, ctx),
            PluginUiText text => RenderText(text, ctx),
            PluginUiSeparator => RenderSeparator(ctx),
            PluginUiButton button => RenderButton(button, ctx),
            PluginUiToggle toggle => RenderToggle(toggle, ctx),
            PluginUiSlider slider => RenderSlider(slider, ctx),
            PluginUiNumberBox num => RenderNumberBox(num, ctx),
            PluginUiDropdown dropdown => RenderDropdown(dropdown, ctx),
            PluginUiColorPicker color => RenderColorPicker(color, ctx),
            PluginUiVectorInput vector => RenderVectorInput(vector, ctx),
            PluginUiTextInput textInput => RenderTextInput(textInput, ctx),
            PluginUiTextureSlotPicker tex => RenderTextureSlotPicker(tex, ctx),
            PluginUiModelPicker model => RenderModelPicker(model, ctx),
            PluginUiMaterialPicker mat => RenderMaterialPicker(mat, ctx),
            PluginUiBonePicker bone => RenderBonePicker(bone, ctx),
            PluginUiList list => RenderList(list, ctx),
            PluginUiStatusCard card => RenderStatusCard(card, ctx),
            _ => throw new NotSupportedException($"Unsupported PluginUiNode type '{node.GetType().Name}'.")
        };

        if (!string.IsNullOrWhiteSpace(node.NodeId))
            control.Name = node.NodeId;
        control.IsEnabled = node.IsEnabled;
        control.IsVisible = node.IsVisible;
        if (node.Tooltip is { } tip)
        {
            ToolTip.SetTip(control, Resolve(tip, ctx.Language));
            ctx.Updaters.Add(lang => ToolTip.SetTip(control, Resolve(tip, lang)));
        }
        return control;
    }

    private static Control RenderColumn(PluginUiColumn node, RenderContext ctx)
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = double.IsFinite(node.Spacing) && node.Spacing >= 0 ? node.Spacing : 8
        };
        if (node.Children is not null)
        {
            foreach (var child in node.Children)
            {
                if (child is not null)
                    panel.Children.Add(RenderNode(child, ctx));
            }
        }
        return panel;
    }

    private static Control RenderRow(PluginUiRow node, RenderContext ctx)
    {
        var children = (node.Children ?? []).Where(static c => c is not null).ToArray();
        var grid = new Grid
        {
            ColumnSpacing = double.IsFinite(node.Spacing) && node.Spacing >= 0 ? node.Spacing : 8
        };
        for (int i = 0; i < children.Length; i++)
        {
            var childNode = children[i];
            var width = childNode is PluginUiButton or PluginUiToggle or PluginUiSeparator
                ? GridLength.Auto
                : GridLength.Star;
            grid.ColumnDefinitions.Add(new ColumnDefinition(width));
            var childControl = RenderNode(childNode, ctx);
            Grid.SetColumn(childControl, i);
            grid.Children.Add(childControl);
        }
        return grid;
    }

    private static Control RenderSection(PluginUiSection node, RenderContext ctx)
    {
        var body = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 8
        };
        if (node.Children is not null)
        {
            foreach (var child in node.Children)
            {
                if (child is not null)
                    body.Children.Add(RenderNode(child, ctx));
            }
        }

        var headerText = new TextBlock
        {
            Text = Resolve(node.Header, ctx.Language),
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };
        ctx.Updaters.Add(lang => headerText.Text = Resolve(node.Header, lang));

        if (node.IsCollapsible)
        {
            var expander = new Expander
            {
                Header = headerText,
                IsExpanded = node.IsExpanded,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Content = body
            };
            expander.Classes.Add("editorAdvanced");
            return expander;
        }

        var container = new StackPanel { Orientation = Orientation.Vertical, Spacing = 8 };
        container.Children.Add(headerText);
        container.Children.Add(body);
        var border = new Border
        {
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(10),
            BorderThickness = new Thickness(1),
            Child = container
        };
        BindResource(border, Border.BackgroundProperty, "EditorInputSurface");
        BindResource(border, Border.BorderBrushProperty, "EditorBorder");
        return border;
    }

    private static Control RenderText(PluginUiText node, RenderContext ctx)
    {
        var tb = new TextBlock
        {
            Text = Resolve(node.Text, ctx.Language),
            TextWrapping = TextWrapping.Wrap
        };
        switch (node.Style)
        {
            case PluginUiTextStyle.Heading:
                tb.FontSize = 15;
                tb.FontWeight = FontWeight.SemiBold;
                BindResource(tb, TextBlock.ForegroundProperty, "EditorText");
                break;
            case PluginUiTextStyle.Caption:
                tb.FontSize = 12;
                BindResource(tb, TextBlock.ForegroundProperty, "EditorMuted");
                break;
            case PluginUiTextStyle.Muted:
                tb.FontSize = 12;
                tb.Opacity = 0.85;
                BindResource(tb, TextBlock.ForegroundProperty, "EditorMuted");
                break;
            default:
                tb.FontSize = 13;
                BindResource(tb, TextBlock.ForegroundProperty, "EditorText");
                break;
        }
        ctx.Updaters.Add(lang => tb.Text = Resolve(node.Text, lang));
        return tb;
    }

    private static Control RenderSeparator(RenderContext ctx)
    {
        var sep = new Separator { Height = 1, Margin = new Thickness(0, 4) };
        BindResource(sep, TemplatedControl.BackgroundProperty, "EditorBorder");
        return sep;
    }

    private static Control RenderButton(PluginUiButton node, RenderContext ctx)
    {
        var btn = new Button
        {
            Content = Resolve(node.Label, ctx.Language),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        switch (node.Variant)
        {
            case PluginUiButtonVariant.Primary:
                btn.Classes.Add("primary");
                break;
            case PluginUiButtonVariant.Danger:
                btn.Classes.Add("danger");
                break;
            default:
                btn.Classes.Add("action");
                break;
        }
        ctx.Updaters.Add(lang => btn.Content = Resolve(node.Label, lang));
        btn.Click += (_, _) => ctx.EmitAction(node.NodeId, node.ActionId, null);
        return btn;
    }

    private static Control RenderToggle(PluginUiToggle node, RenderContext ctx)
    {
        ctx.SetValue(node.NodeId, node.Value);
        var labelText = new TextBlock
        {
            Text = Resolve(node.Label, ctx.Language),
            TextWrapping = TextWrapping.Wrap
        };
        var cb = new CheckBox
        {
            Content = labelText,
            IsChecked = node.Value
        };
        ctx.Updaters.Add(lang => labelText.Text = Resolve(node.Label, lang));
        cb.IsCheckedChanged += (_, _) =>
        {
            bool next = cb.IsChecked == true;
            ctx.UpdateValue(node.NodeId, next);
            ctx.EmitAction(node.NodeId, "changed", next);
        };
        return cb;
    }

    private static Control RenderSlider(PluginUiSlider node, RenderContext ctx)
    {
        var (lo, hi) = NormalizeRange(node.Min, node.Max, false);
        double step = double.IsFinite(node.Step) && node.Step > 0 ? node.Step : 0.01;
        double initial = Math.Clamp(double.IsFinite(node.Value) ? node.Value : lo, lo, hi);
        ctx.SetValue(node.NodeId, initial);

        var label = CreateFieldLabel(node.Label, ctx);
        var slider = new EditorValueSlider
        {
            Minimum = lo,
            Maximum = hi,
            Step = step,
            SmallChange = step,
            LargeChange = Math.Min(hi - lo, step * 10),
            DefaultValue = initial,
            Number = SafeDecimal(initial, 0m)
        };
        var numeric = new EditorNumericUpDown
        {
            Minimum = SafeDecimal(lo, -1000000m),
            Maximum = SafeDecimal(hi, 1000000m),
            Increment = SafeDecimal(step, 0.01m),
            FormatString = "0.###",
            Value = SafeDecimal(initial, 0m),
            MenuDefaultValue = SafeDecimal(initial, 0m)
        };
        numeric.Classes.Add("editorNumber");
        AutomationProperties.SetName(slider, label.Text ?? node.NodeId);
        AutomationProperties.SetName(numeric, label.Text ?? node.NodeId);

        bool syncing = false;
        void ApplyDecimal(decimal? value, bool fromSlider)
        {
            if (syncing || value is not { } d) return;
            syncing = true;
            try
            {
                double clamped = Math.Clamp((double)d, lo, hi);
                decimal clampedDec = SafeDecimal(clamped, 0m);
                if (fromSlider)
                {
                    if (numeric.Value != clampedDec)
                        numeric.Value = clampedDec;
                }
                else
                {
                    if (slider.Number != clampedDec)
                        slider.Number = clampedDec;
                }
                ctx.UpdateValue(node.NodeId, clamped);
                ctx.EmitAction(node.NodeId, "changed", clamped);
            }
            finally { syncing = false; }
        }

        slider.PropertyChanged += (_, args) =>
        {
            if (args.Property == EditorValueSlider.NumberProperty)
                ApplyDecimal(slider.Number, fromSlider: true);
        };
        numeric.ValueChanged += (_, args) => ApplyDecimal(args.NewValue, fromSlider: false);

        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,82"),
            ColumnSpacing = 8
        };
        row.Children.Add(slider);
        row.Children.Add(numeric);
        Grid.SetColumn(numeric, 1);

        return WrapField(label, row);
    }

    private static Control RenderNumberBox(PluginUiNumberBox node, RenderContext ctx)
    {
        bool isInt = node.Decimals <= 0;
        var (lo, hi) = NormalizeRange(node.Min, node.Max, isInt);
        double step = double.IsFinite(node.Step) && node.Step > 0 ? node.Step : (isInt ? 1 : 0.1);
        double initial = Math.Clamp(double.IsFinite(node.Value) ? node.Value : lo, lo, hi);
        if (isInt) initial = Math.Round(initial);
        ctx.SetValue(node.NodeId, initial);

        var label = CreateFieldLabel(node.Label, ctx);
        string format = node.Decimals <= 0
            ? "0"
            : "0." + new string('0', Math.Clamp(node.Decimals, 1, 8));
        var numeric = new EditorNumericUpDown
        {
            Minimum = SafeDecimal(lo, -1000000m),
            Maximum = SafeDecimal(hi, 1000000m),
            Increment = SafeDecimal(step, isInt ? 1m : 0.1m),
            FormatString = format,
            Value = SafeDecimal(initial, 0m),
            MenuDefaultValue = SafeDecimal(initial, 0m)
        };
        numeric.Classes.Add("editorNumber");
        AutomationProperties.SetName(numeric, label.Text ?? node.NodeId);
        numeric.ValueChanged += (_, args) =>
        {
            if (args.NewValue is not { } d) return;
            double v = Math.Clamp((double)d, lo, hi);
            if (isInt) v = Math.Round(v);
            ctx.UpdateValue(node.NodeId, v);
            ctx.EmitAction(node.NodeId, "changed", v);
        };
        return WrapField(label, numeric);
    }

    private static Control RenderDropdown(PluginUiDropdown node, RenderContext ctx)
    {
        var label = CreateFieldLabel(node.Label, ctx);
        var items = (node.Options ?? [])
            .Where(static o => o is not null)
            .Select(o => new LocalizedOptionItem(o.Value, o.Label, ctx.Language))
            .ToArray();
        var selected = items.FirstOrDefault(i => string.Equals(i.Value, node.SelectedValue, StringComparison.Ordinal))
            ?? items.FirstOrDefault();
        ctx.SetValue(node.NodeId, selected?.Value);

        var combo = new ComboBox
        {
            ItemsSource = items,
            SelectedItem = selected,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemTemplate = new FuncDataTemplate<LocalizedOptionItem>((item, _) =>
            {
                if (item is null) return null;
                var tb = new TextBlock { Text = item.Label, TextTrimming = TextTrimming.CharacterEllipsis };
                return tb;
            })
        };
        AutomationProperties.SetName(combo, label.Text ?? node.NodeId);
        bool suppressSelection = false;
        ctx.Updaters.Add(lang =>
        {
            suppressSelection = true;
            try
            {
                foreach (var item in items)
                    item.UpdateLanguage(lang);
                var prev = combo.SelectedItem;
                combo.ItemsSource = null;
                combo.ItemsSource = items;
                combo.SelectedItem = prev;
            }
            finally { suppressSelection = false; }
        });
        combo.SelectionChanged += (_, _) =>
        {
            if (suppressSelection) return;
            string? val = (combo.SelectedItem as LocalizedOptionItem)?.Value;
            ctx.UpdateValue(node.NodeId, val);
            ctx.EmitAction(node.NodeId, "changed", val);
        };
        return WrapField(label, combo);
    }

    private static Control RenderColorPicker(PluginUiColorPicker node, RenderContext ctx)
    {
        var initial = new Vector4(
            float.IsFinite(node.Color.X) ? node.Color.X : 0f,
            float.IsFinite(node.Color.Y) ? node.Color.Y : 0f,
            float.IsFinite(node.Color.Z) ? node.Color.Z : 0f,
            node.IncludeAlpha ? (float.IsFinite(node.Color.W) ? node.Color.W : 1f) : (float.IsFinite(node.Color.W) ? node.Color.W : 1f));
        ctx.SetValue(node.NodeId, initial);

        var label = CreateFieldLabel(node.Label, ctx);
        var swatch = new Border
        {
            Width = 26,
            Height = 26,
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center
        };
        BindResource(swatch, Border.BorderBrushProperty, "EditorBorder");

        var current = initial;
        void UpdateSwatch()
        {
            float r = Math.Max(0f, current.X);
            float g = Math.Max(0f, current.Y);
            float b = Math.Max(0f, current.Z);
            float peak = Math.Max(1f, Math.Max(r, Math.Max(g, b)));
            byte rb = (byte)Math.Clamp((int)MathF.Round((r / peak) * 255f), 0, 255);
            byte gb = (byte)Math.Clamp((int)MathF.Round((g / peak) * 255f), 0, 255);
            byte bb = (byte)Math.Clamp((int)MathF.Round((b / peak) * 255f), 0, 255);
            float a = node.IncludeAlpha ? Math.Clamp(current.W, 0f, 1f) : 1f;
            byte ab = (byte)Math.Clamp((int)MathF.Round(a * 255f), 0, 255);
            swatch.Background = new SolidColorBrush(Color.FromArgb(ab, rb, gb, bb));
        }
        UpdateSwatch();

        int channels = node.IncludeAlpha ? 4 : 3;
        var grid = new Grid { ColumnSpacing = 6 };
        grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        grid.Children.Add(swatch);
        string[] tags = ["R", "G", "B", "A"];
        float[] initVals = [current.X, current.Y, current.Z, current.W];

        for (int i = 0; i < channels; i++)
        {
            int channelIndex = i;
            grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            var num = new EditorNumericUpDown
            {
                Minimum = 0m,
                Maximum = channelIndex == 3 ? 1m : 10m,
                Increment = 0.01m,
                FormatString = "0.00",
                Value = SafeDecimal(initVals[i], 0m),
                Watermark = tags[i]
            };
            num.Classes.Add("editorNumber");
            AutomationProperties.SetName(num, $"{label.Text} {tags[i]}");
            num.ValueChanged += (_, args) =>
            {
                if (args.NewValue is not { } d) return;
                float fv = (float)d;
                current = channelIndex switch
                {
                    0 => current with { X = fv },
                    1 => current with { Y = fv },
                    2 => current with { Z = fv },
                    _ => current with { W = fv }
                };
                UpdateSwatch();
                ctx.UpdateValue(node.NodeId, current);
                ctx.EmitAction(node.NodeId, "changed", current);
            };
            Grid.SetColumn(num, i + 1);
            grid.Children.Add(num);
        }

        return WrapField(label, grid);
    }

    private static Control RenderVectorInput(PluginUiVectorInput node, RenderContext ctx)
    {
        int dim = Math.Clamp(node.Dimension, 1, 4);
        var current = new float[dim];
        if (node.Components is not null)
        {
            for (int i = 0; i < Math.Min(dim, node.Components.Length); i++)
                current[i] = float.IsFinite(node.Components[i]) ? node.Components[i] : 0f;
        }
        ctx.SetValue(node.NodeId, (float[])current.Clone());

        var label = CreateFieldLabel(node.Label, ctx);
        double lo = node.Min is { } minVal && double.IsFinite(minVal) ? minVal : -1000000d;
        double hi = node.Max is { } maxVal && double.IsFinite(maxVal) ? maxVal : 1000000d;
        if (hi < lo) (lo, hi) = (hi, lo);
        double step = double.IsFinite(node.Step) && node.Step > 0 ? node.Step : 0.01;

        var grid = new Grid { ColumnSpacing = 6 };
        string[] axes = ["X", "Y", "Z", "W"];
        for (int i = 0; i < dim; i++)
        {
            int idx = i;
            grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            var num = new EditorNumericUpDown
            {
                Minimum = SafeDecimal(lo, -1000000m),
                Maximum = SafeDecimal(hi, 1000000m),
                Increment = SafeDecimal(step, 0.01m),
                FormatString = "0.###",
                Value = SafeDecimal(current[i], 0m),
                Watermark = axes[i]
            };
            num.Classes.Add("editorNumber");
            AutomationProperties.SetName(num, $"{label.Text} {axes[i]}");
            num.ValueChanged += (_, args) =>
            {
                if (args.NewValue is not { } d) return;
                current[idx] = (float)d;
                var copy = (float[])current.Clone();
                ctx.UpdateValue(node.NodeId, copy);
                ctx.EmitAction(node.NodeId, "changed", copy);
            };
            Grid.SetColumn(num, i);
            grid.Children.Add(num);
        }
        return WrapField(label, grid);
    }

    private static Control RenderTextInput(PluginUiTextInput node, RenderContext ctx)
    {
        string initial = node.Value ?? "";
        ctx.SetValue(node.NodeId, initial);
        var label = CreateFieldLabel(node.Label, ctx);
        var tb = new TextBox
        {
            Text = initial,
            AcceptsReturn = node.IsMultiline,
            TextWrapping = node.IsMultiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
            Watermark = node.Placeholder is not null ? Resolve(node.Placeholder, ctx.Language) : null,
            MaxLength = node.MaxLength is > 0 ? node.MaxLength.Value : 0,
            VerticalContentAlignment = node.IsMultiline ? VerticalAlignment.Top : VerticalAlignment.Center
        };
        if (node.IsMultiline)
        {
            tb.MinHeight = 68;
            tb.Height = double.NaN;
        }
        else
        {
            tb.Classes.Add("editorSearch");
        }
        BindResource(tb, TemplatedControl.BackgroundProperty, "EditorInputSurface");
        BindResource(tb, TemplatedControl.BorderBrushProperty, "EditorBorder");
        BindResource(tb, TemplatedControl.ForegroundProperty, "EditorText");
        AutomationProperties.SetName(tb, label.Text ?? node.NodeId);
        if (node.Placeholder is { } placeholder)
            ctx.Updaters.Add(lang => tb.Watermark = Resolve(placeholder, lang));

        tb.TextChanged += (_, _) =>
        {
            string val = tb.Text ?? "";
            ctx.UpdateValue(node.NodeId, val);
            ctx.EmitAction(node.NodeId, "changed", val);
        };
        return WrapField(label, tb);
    }

    private static Control RenderTextureSlotPicker(PluginUiTextureSlotPicker node, RenderContext ctx)
    {
        var choices = new List<IndexChoice>
        {
            new(null, LocalizedNone(ctx.Language), isNone: true)
        };
        var model = ResolveTargetObject(ctx.Workspace, node.ObjectId);
        if (model is not null)
        {
            var textures = model.Source.Surface.Snapshot.Textures;
            for (int i = 0; i < textures.Count; i++)
            {
                string fileName = Path.GetFileName(textures[i].Name);
                string display = string.IsNullOrWhiteSpace(fileName)
                    ? $"Texture #{i}"
                    : $"{i}: {fileName} ({textures[i].Width}×{textures[i].Height})";
                choices.Add(new IndexChoice(i, display));
            }
        }
        return RenderNullableIndexPicker(node.NodeId, node.Label, choices, node.SelectedTextureIndex, ctx);
    }

    private static Control RenderModelPicker(PluginUiModelPicker node, RenderContext ctx)
    {
        var label = CreateFieldLabel(node.Label, ctx);
        var choices = new List<GuidChoice>
        {
            new(null, LocalizedNone(ctx.Language), isNone: true)
        };
        if (ctx.Workspace?.Session is { IsDisposed: false } session)
        {
            foreach (var obj in session.Objects)
                choices.Add(new GuidChoice(obj.Id, obj.Name));
        }

        var selected = node.SelectedObjectId is { } targetId
            ? choices.FirstOrDefault(c => c.Id == targetId) ?? choices[0]
            : choices[0];
        ctx.SetValue(node.NodeId, selected.Id);

        var combo = new ComboBox
        {
            ItemsSource = choices,
            SelectedItem = selected,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var clearBtn = new Button
        {
            Content = "×",
            Width = 28,
            Padding = new Thickness(0),
            IsEnabled = selected.Id.HasValue
        };
        clearBtn.Classes.Add("action");
        ToolTip.SetTip(clearBtn, EditorLocalization.Text("Mda.Text.Plugins.Picker.Clear"));
        bool suppressSelection = false;
        ctx.Updaters.Add(lang =>
        {
            suppressSelection = true;
            try
            {
                choices[0].UpdateLabel(LocalizedNone(lang));
                var prev = combo.SelectedItem;
                combo.ItemsSource = null;
                combo.ItemsSource = choices;
                combo.SelectedItem = prev;
                ToolTip.SetTip(clearBtn, EditorLocalization.Text("Mda.Text.Plugins.Picker.Clear"));
            }
            finally { suppressSelection = false; }
        });
        combo.SelectionChanged += (_, _) =>
        {
            if (suppressSelection) return;
            Guid? id = (combo.SelectedItem as GuidChoice)?.Id;
            clearBtn.IsEnabled = id.HasValue;
            ctx.UpdateValue(node.NodeId, id);
            ctx.EmitAction(node.NodeId, "changed", id);
        };
        clearBtn.Click += (_, _) => combo.SelectedItem = choices[0];

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 6 };
        row.Children.Add(combo);
        row.Children.Add(clearBtn);
        Grid.SetColumn(clearBtn, 1);
        return WrapField(label, row);
    }

    private static Control RenderMaterialPicker(PluginUiMaterialPicker node, RenderContext ctx)
    {
        var choices = new List<IndexChoice>
        {
            new(null, LocalizedNone(ctx.Language), isNone: true)
        };
        var model = ResolveTargetObject(ctx.Workspace, node.ObjectId);
        if (model is not null)
        {
            var materials = model.Source.Surface.Snapshot.Materials;
            for (int i = 0; i < materials.Count; i++)
            {
                string name = string.IsNullOrWhiteSpace(materials[i].Name) ? $"Material #{i}" : $"{i}: {materials[i].Name}";
                choices.Add(new IndexChoice(i, name));
            }
        }
        return RenderNullableIndexPicker(node.NodeId, node.Label, choices, node.SelectedMaterialIndex, ctx);
    }

    private static Control RenderBonePicker(PluginUiBonePicker node, RenderContext ctx)
    {
        var choices = new List<IndexChoice>
        {
            new(null, LocalizedNone(ctx.Language), isNone: true)
        };
        var actor = ResolveTargetActor(ctx.Workspace, node.ObjectId);
        if (actor is not null)
        {
            var bones = actor.Model.Bones;
            for (int i = 0; i < bones.Count; i++)
            {
                string name = string.IsNullOrWhiteSpace(bones[i].Name) ? $"Bone #{i}" : $"{i}: {bones[i].Name}";
                choices.Add(new IndexChoice(i, name));
            }
        }
        return RenderNullableIndexPicker(node.NodeId, node.Label, choices, node.SelectedBoneIndex, ctx);
    }

    private static Control RenderNullableIndexPicker(
        string nodeId,
        LocalizedText labelText,
        List<IndexChoice> choices,
        int? initialIndex,
        RenderContext ctx)
    {
        var label = CreateFieldLabel(labelText, ctx);
        var selected = initialIndex is { } idx
            ? choices.FirstOrDefault(c => c.Index == idx) ?? choices[0]
            : choices[0];
        ctx.SetValue(nodeId, selected.Index);

        var combo = new ComboBox
        {
            ItemsSource = choices,
            SelectedItem = selected,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var clearBtn = new Button
        {
            Content = "×",
            Width = 28,
            Padding = new Thickness(0),
            IsEnabled = selected.Index.HasValue
        };
        clearBtn.Classes.Add("action");
        ToolTip.SetTip(clearBtn, EditorLocalization.Text("Mda.Text.Plugins.Picker.Clear"));
        bool suppressSelection = false;
        ctx.Updaters.Add(lang =>
        {
            suppressSelection = true;
            try
            {
                choices[0].UpdateLabel(LocalizedNone(lang));
                var prev = combo.SelectedItem;
                combo.ItemsSource = null;
                combo.ItemsSource = choices;
                combo.SelectedItem = prev;
                ToolTip.SetTip(clearBtn, EditorLocalization.Text("Mda.Text.Plugins.Picker.Clear"));
            }
            finally { suppressSelection = false; }
        });
        combo.SelectionChanged += (_, _) =>
        {
            if (suppressSelection) return;
            int? chosen = (combo.SelectedItem as IndexChoice)?.Index;
            clearBtn.IsEnabled = chosen.HasValue;
            ctx.UpdateValue(nodeId, chosen);
            ctx.EmitAction(nodeId, "changed", chosen);
        };
        clearBtn.Click += (_, _) => combo.SelectedItem = choices[0];

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 6 };
        row.Children.Add(combo);
        row.Children.Add(clearBtn);
        Grid.SetColumn(clearBtn, 1);
        return WrapField(label, row);
    }

    private static Control RenderList(PluginUiList node, RenderContext ctx)
    {
        var items = (node.Items ?? [])
            .Where(static i => i is not null)
            .Select(i => new LocalizedListItem(i.ItemId, i.Title, i.Subtitle, ctx.Language))
            .ToArray();
        var selected = items.FirstOrDefault(i => string.Equals(i.ItemId, node.SelectedItemId, StringComparison.Ordinal));
        ctx.SetValue(node.NodeId, selected?.ItemId);

        var listBox = new ListBox
        {
            ItemsSource = items,
            SelectedItem = selected,
            MaxHeight = double.IsFinite(node.MaxHeight) && node.MaxHeight > 0 ? node.MaxHeight : 200,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            ItemTemplate = new FuncDataTemplate<LocalizedListItem>((item, _) =>
            {
                if (item is null) return null;
                var titleTb = new TextBlock
                {
                    Text = item.Title,
                    FontSize = 13,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                if (string.IsNullOrWhiteSpace(item.Subtitle))
                    return titleTb;
                var subTb = new TextBlock
                {
                    Text = item.Subtitle,
                    FontSize = 11,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                subTb.Classes.Add("caption");
                return new StackPanel { Spacing = 2, Children = { titleTb, subTb } };
            })
        };
        BindResource(listBox, TemplatedControl.BackgroundProperty, "EditorInputSurface");
        BindResource(listBox, TemplatedControl.BorderBrushProperty, "EditorBorder");

        bool suppressSelection = false;
        ctx.Updaters.Add(lang =>
        {
            suppressSelection = true;
            try
            {
                foreach (var item in items)
                    item.UpdateLanguage(lang);
                var prev = listBox.SelectedItem;
                listBox.ItemsSource = null;
                listBox.ItemsSource = items;
                listBox.SelectedItem = prev;
            }
            finally { suppressSelection = false; }
        });

        listBox.SelectionChanged += (_, _) =>
        {
            if (suppressSelection) return;
            string? id = (listBox.SelectedItem as LocalizedListItem)?.ItemId;
            ctx.UpdateValue(node.NodeId, id);
            ctx.EmitAction(node.NodeId, "selected", id);
        };

        if (node.Label is null)
            return listBox;

        var label = CreateFieldLabel(node.Label, ctx);
        return WrapField(label, listBox);
    }

    private static Control RenderStatusCard(PluginUiStatusCard node, RenderContext ctx)
    {
        var titleTb = new TextBlock
        {
            Text = Resolve(node.Title, ctx.Language),
            FontWeight = FontWeight.SemiBold,
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap
        };
        var messageTb = new TextBlock
        {
            Text = Resolve(node.Message, ctx.Language),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap
        };
        messageTb.Classes.Add("caption");

        ctx.Updaters.Add(lang =>
        {
            titleTb.Text = Resolve(node.Title, lang);
            messageTb.Text = Resolve(node.Message, lang);
        });

        string borderKey = node.Severity switch
        {
            PluginNotificationSeverity.Error => "MdaDanger",
            PluginNotificationSeverity.Warning => "MdaWarning",
            PluginNotificationSeverity.Success => "MdaAccent",
            _ => "EditorBorder"
        };

        var card = new Border
        {
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(10, 8),
            BorderThickness = new Thickness(1),
            Child = new StackPanel { Spacing = 3, Children = { titleTb, messageTb } }
        };
        BindResource(card, Border.BackgroundProperty, "EditorInputSurface");
        BindResource(card, Border.BorderBrushProperty, borderKey);
        return card;
    }

    private static TextBlock CreateFieldLabel(LocalizedText text, RenderContext ctx)
    {
        var tb = new TextBlock
        {
            Text = Resolve(text, ctx.Language),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap
        };
        BindResource(tb, TextBlock.ForegroundProperty, "EditorMuted");
        ctx.Updaters.Add(lang => tb.Text = Resolve(text, lang));
        return tb;
    }

    private static Control WrapField(TextBlock label, Control editor)
    {
        var stack = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 4
        };
        stack.Children.Add(label);
        stack.Children.Add(editor);
        return stack;
    }

    private static void BindResource(AvaloniaObject target, AvaloniaProperty property, string key)
        => target.Bind(property, new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension(key));

    private static void AttachLocalizationObserver(Control root, List<Action<string>> updaters)
    {
        if (updaters.Count == 0) return;
        EditorLocalization.Observe(root, _ =>
        {
            string lang = EditorLocalization.CurrentLanguage;
            foreach (var update in updaters)
                update(lang);
        });
    }

    private static async void DispatchActionAsync(
        Func<PluginUiActionEvent, Task> onAction,
        string nodeId,
        string actionId,
        object? value,
        Action<Exception>? onError)
    {
        try
        {
            await onAction(new PluginUiActionEvent(nodeId, actionId, value));
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            onError?.Invoke(error);
        }
    }

    private static EditableSceneObject? ResolveTargetObject(EditorProjectWorkspace? workspace, Guid? objectId)
    {
        if (workspace?.Session is not { IsDisposed: false } session || session.Objects.Count == 0)
            return null;
        if (objectId is { } id)
            return session.Objects.FirstOrDefault(o => o.Id == id) ?? session.Objects[0];
        return session.Objects[0];
    }

    private static SceneActorMotion? ResolveTargetActor(EditorProjectWorkspace? workspace, Guid? objectId)
    {
        if (workspace is null || workspace.Motions.Count == 0)
            return null;
        if (objectId is { } id)
            return workspace.Motions.FirstOrDefault(m => m.ObjectId == id) ?? workspace.Motions[0];
        return workspace.Motions[0];
    }

    private static string Resolve(LocalizedText? text, string language)
        => text?.Resolve(language) ?? "";

    private static string LocalizedNone(string language) => language switch
    {
        "en" => "(None)",
        "ja" => "（なし）",
        _ => "（无）"
    };

    private static (double Min, double Max) NormalizeRange(double min, double max, bool isInt)
    {
        double lo = double.IsFinite(min) ? min : 0;
        double hi = double.IsFinite(max) ? max : lo + (isInt ? 10 : 1);
        if (hi < lo) (lo, hi) = (hi, lo);
        if (Math.Abs(hi - lo) < 1e-9)
            hi = lo + (isInt ? 10 : 1);
        return (lo, hi);
    }

    private static decimal SafeDecimal(double value, decimal fallback)
    {
        if (!double.IsFinite(value)) return fallback;
        double clamped = Math.Clamp(value, (double)decimal.MinValue / 2, (double)decimal.MaxValue / 2);
        try { return (decimal)clamped; }
        catch { return fallback; }
    }

    private sealed class RenderContext(
        EditorProjectWorkspace? workspace,
        string language,
        Dictionary<string, object?> values,
        List<Action<string>> updaters,
        Action<string, string, object?>? emitAction,
        Action<string, object?>? onFieldChanged)
    {
        public EditorProjectWorkspace? Workspace { get; } = workspace;
        public string Language { get; } = language;
        public List<Action<string>> Updaters { get; } = updaters;

        public void SetValue(string nodeId, object? value)
        {
            if (!string.IsNullOrEmpty(nodeId))
                values[nodeId] = value;
        }

        public void UpdateValue(string nodeId, object? value)
        {
            if (!string.IsNullOrEmpty(nodeId))
            {
                values[nodeId] = value;
                onFieldChanged?.Invoke(nodeId, value);
            }
        }

        public void EmitAction(string nodeId, string actionId, object? value)
            => emitAction?.Invoke(nodeId, actionId, value);
    }

    private sealed class LocalizedOptionItem(string value, LocalizedText localized, string language)
    {
        public string Value { get; } = value;
        public string Label { get; private set; } = localized.Resolve(language);
        public void UpdateLanguage(string lang) => Label = localized.Resolve(lang);
        public override string ToString() => Label;
    }

    private sealed class LocalizedListItem(string itemId, LocalizedText title, LocalizedText? subtitle, string language)
    {
        public string ItemId { get; } = itemId;
        public string Title { get; private set; } = title.Resolve(language);
        public string? Subtitle { get; private set; } = subtitle?.Resolve(language);
        public void UpdateLanguage(string lang)
        {
            Title = title.Resolve(lang);
            Subtitle = subtitle?.Resolve(lang);
        }
    }

    private sealed class IndexChoice(int? index, string label, bool isNone = false)
    {
        public int? Index { get; } = index;
        public string Label { get; private set; } = label;
        public void UpdateLabel(string next)
        {
            if (isNone) Label = next;
        }
        public override string ToString() => Label;
    }

    private sealed class GuidChoice(Guid? id, string label, bool isNone = false)
    {
        public Guid? Id { get; } = id;
        public string Label { get; private set; } = label;
        public void UpdateLabel(string next)
        {
            if (isNone) Label = next;
        }
        public override string ToString() => Label;
    }
}
