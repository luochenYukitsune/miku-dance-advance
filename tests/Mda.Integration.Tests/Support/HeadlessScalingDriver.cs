// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Xunit;

namespace Mda.Integration.Tests;

internal static class HeadlessScalingDriver
{
    internal static void SetRenderScaling(Window window, double scale)
    {
        var impl = window.PlatformImpl ?? throw new InvalidOperationException("Window PlatformImpl is unavailable.");
        var field = impl.GetType().GetField("<RenderScaling>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"RenderScaling backing field not found on {impl.GetType().FullName}.");
        field.SetValue(impl, scale);
        var scalingChanged = impl.GetType()
            .GetProperty("ScalingChanged", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?.GetValue(impl) as Action<double>
            ?? impl.GetType()
                .GetField("<ScalingChanged>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.GetValue(impl) as Action<double>;
        Assert.NotNull(scalingChanged);
        scalingChanged.Invoke(scale);
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }
}
