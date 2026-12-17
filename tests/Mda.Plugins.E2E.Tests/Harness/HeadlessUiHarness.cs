// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mda.App;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;
using Xunit;

namespace Mda.Plugins.E2E.Tests.Harness;

public static class E2EAppBuilder
{
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<global::Mda.App.App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

public static class HeadlessUiHarness
{
    private static readonly object ActiveWindowsGate = new();
    private static readonly List<WeakReference<EditorWindow>> ActiveWindows = [];

    // Avalonia 11.3.22 StartNew publishes a session before its worker task is assigned.
    // Construct the pinned session with its real unstarted worker, then start the worker.
    public static HeadlessUnitTestSession StartSession(
        Func<AppBuilder>? build = null,
        AvaloniaTestIsolationLevel isolation = AvaloniaTestIsolationLevel.PerTest)
    {
        var builder = (build ?? E2EAppBuilder.BuildAvaloniaApp)();
        var shutdown = new CancellationTokenSource();
        var queue = new BlockingCollection<(Action Action, ExecutionContext? Context)>();
        var worker = new Task(() =>
        {
            try
            {
                foreach (var (action, context) in queue.GetConsumingEnumerable(shutdown.Token))
                {
                    if (context is null) action();
                    else ExecutionContext.Run(context, static state => ((Action)state!)(), action);
                }
            }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
        });
        var session = CreateSession(builder, shutdown, queue, worker, isolation == AvaloniaTestIsolationLevel.PerTest);
        worker.Start(TaskScheduler.Default);
        return session;
    }

    public static ValueTask DisposeSessionAsync(HeadlessUnitTestSession session)
        => new(Task.Run(session.Dispose));

    public static EditorPreferences CreateIsolatedPreferences(
        string recoveryDirectory,
        string language = "zh-CN",
        int themeIndex = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(recoveryDirectory);
        Directory.CreateDirectory(recoveryDirectory);
        return new EditorPreferences
        {
            AutoSaveEnabled = false,
            RecoveryDirectory = recoveryDirectory,
            Language = language,
            ThemeIndex = themeIndex
        };
    }

    public static (EditorWindow Window, EditorShellViewModel Shell, EditorViewportHost Viewport) CreateIsolatedEditor(
        bool show = true,
        EditorPreferences? preferences = null,
        string? recoveryDirectory = null,
        bool disablePhysics = true)
    {
        EditorPreferences? effectivePreferences = preferences;
        if (effectivePreferences is null && !string.IsNullOrWhiteSpace(recoveryDirectory))
            effectivePreferences = CreateIsolatedPreferences(recoveryDirectory);

        var window = new EditorWindow(persistPreferences: false, effectivePreferences);
        var viewport = window.FindControl<EditorViewportHost>("SceneViewport")
            ?? throw new InvalidOperationException("SceneViewport not found in EditorWindow.");
        viewport.IsVisible = false;
        viewport.IsSuspended = true;
        var shell = new EditorShellViewModel();
        if (disablePhysics)
            shell.Workspace.PhysicsProviderFactory = static () => new NoPhysicsProvider();
        if (!string.IsNullOrWhiteSpace(recoveryDirectory))
            shell.Workspace.PackageCacheDirectory = Path.Combine(recoveryDirectory, "package-cache");
        window.DataContext = shell;
        TrackWindow(window);
        if (show)
        {
            window.Show();
            PumpUi();
        }
        return (window, shell, viewport);
    }

    public static IWorkspaceService CreateScopedWorkspaceService(
        EditorProjectWorkspace workspace,
        params string[] capabilities)
        => CreateScopedWorkspaceService(workspace, "e2e.plugin", capabilities);

    public static IWorkspaceService CreateScopedWorkspaceService(
        EditorProjectWorkspace workspace,
        IEnumerable<string> capabilities)
        => CreateScopedWorkspaceService(workspace, "e2e.plugin", capabilities);

    public static IWorkspaceService CreateScopedWorkspaceService(
        EditorProjectWorkspace workspace,
        string pluginId,
        IEnumerable<string> capabilities)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        ArgumentNullException.ThrowIfNull(capabilities);
        var capSet = new HashSet<string>(capabilities, StringComparer.Ordinal);
        var scope = new PluginServiceScope(pluginId, new PluginHostInfo(new Version(0, 2, 0), 3, "en"), capSet);
        return workspace.CreateScopedWorkspaceService(scope);
    }

    public static void CloseEditor(EditorWindow window)
    {
        foreach (var dialog in window.OwnedWindows.ToArray())
            dialog.Close();
        window.Close();
        PumpUi();
        if (window.IsVisible)
            PumpUi();
        UntrackWindow(window);
    }

    public static void PumpUi()
    {
        Dispatcher.UIThread.RunJobs(DispatcherPriority.Loaded);
        Dispatcher.UIThread.RunJobs();
        UpdateActiveWindowLayouts();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs(DispatcherPriority.Render);
        Dispatcher.UIThread.RunJobs();
        UpdateActiveWindowLayouts();
        Dispatcher.UIThread.RunJobs();
    }

    private static void UpdateActiveWindowLayouts()
    {
        var windows = new HashSet<Window>(SnapshotTrackedWindows());
        if (Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            foreach (var win in desktop.Windows)
                windows.Add(win);
        }
        foreach (var win in windows.ToArray())
        {
            foreach (var owned in win.OwnedWindows)
                windows.Add(owned);
        }
        foreach (var win in windows)
        {
            if (win.IsVisible)
                win.UpdateLayout();
        }
    }

    public static async Task<Window> WaitForOwnedDialogAsync(Window owner, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout ?? TimeSpan.FromSeconds(10));
        while (true)
        {
            cts.Token.ThrowIfCancellationRequested();
            if (owner.OwnedWindows.FirstOrDefault(static w => w.IsVisible) is { } dialog)
                return dialog;
            await Task.Delay(TimeSpan.FromMilliseconds(10), cts.Token).ConfigureAwait(true);
        }
    }

    public static T FindNamed<T>(Visual root, string name) where T : Control
    {
        for (int attempt = 0; attempt < 6; attempt++)
        {
            if (root is Layoutable layoutable)
                layoutable.UpdateLayout();
            var matches = root.GetVisualDescendants()
                .OfType<T>()
                .Where(c => string.Equals(c.Name, name, StringComparison.Ordinal))
                .ToArray();
            if (matches.Length == 1)
                return matches[0];
            if (matches.Length > 1)
                return Assert.Single(matches);
            PumpUi();
        }
        return Assert.Single(root.GetVisualDescendants().OfType<T>(), c => string.Equals(c.Name, name, StringComparison.Ordinal));
    }

    public static IReadOnlyList<T> FindAll<T>(Visual root) where T : Visual
        => root.GetVisualDescendants().OfType<T>().ToArray();

    public static void Click(Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        PumpUi();
    }

    public static void Click(MenuItem item)
    {
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        PumpUi();
    }

    public static void SetLanguage(string language)
    {
        EditorLocalization.SetLanguage(language);
        PumpUi();
    }

    public static void SetTheme(ThemeVariant variant)
    {
        ArgumentNullException.ThrowIfNull(variant);
        if (Avalonia.Application.Current is { } app)
        {
            app.RequestedThemeVariant = variant;
            if (app.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                foreach (var win in desktop.Windows)
                    ApplyThemeToWindow(win, variant);
            }
        }
        foreach (var win in SnapshotTrackedWindows())
            ApplyThemeToWindow(win, variant);
        PumpUi();
    }

    public static void SetTheme(EditorWindow window, ThemeVariant variant)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(variant);
        if (Avalonia.Application.Current is { } app)
            app.RequestedThemeVariant = variant;
        ApplyThemeToWindow(window, variant);
        PumpUi();
    }

    private static void ApplyThemeToWindow(Window window, ThemeVariant variant)
    {
        window.RequestedThemeVariant = variant;
        if (window.DataContext is EditorShellViewModel shell)
            shell.SelectedThemeIndex = variant == ThemeVariant.Light ? 1 : 0;
    }

    private static void TrackWindow(EditorWindow window)
    {
        lock (ActiveWindowsGate)
        {
            ActiveWindows.RemoveAll(static wr => !wr.TryGetTarget(out _));
            ActiveWindows.Add(new WeakReference<EditorWindow>(window));
        }
    }

    private static void UntrackWindow(EditorWindow window)
    {
        lock (ActiveWindowsGate)
        {
            ActiveWindows.RemoveAll(wr => !wr.TryGetTarget(out var target) || ReferenceEquals(target, window));
        }
    }

    private static List<EditorWindow> SnapshotTrackedWindows()
    {
        var result = new List<EditorWindow>();
        lock (ActiveWindowsGate)
        {
            for (int i = ActiveWindows.Count - 1; i >= 0; i--)
            {
                if (ActiveWindows[i].TryGetTarget(out var win))
                    result.Add(win);
                else
                    ActiveWindows.RemoveAt(i);
            }
        }
        return result;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    private static extern HeadlessUnitTestSession CreateSession(
        AppBuilder builder,
        CancellationTokenSource shutdown,
        BlockingCollection<(Action Action, ExecutionContext? Context)> queue,
        Task worker,
        bool isolated);
}
