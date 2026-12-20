// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Yukiori.PluginFixture.PrivateDependency;
using Yukiori.Plugins.Contracts;

namespace Yukiori.PluginFixture;

/// <summary>A real CPU-only plugin used by the loader's integration tests.</summary>
public class CommandPlugin : IMdaPlugin
{
    private readonly string _directory;

    public CommandPlugin()
    {
        _directory = Path.GetDirectoryName(GetType().Assembly.Location)
            ?? throw new InvalidOperationException("The fixture must be loaded from its plugin directory.");
        Mark("constructed.txt", GetType().Name);
    }

    protected string PluginDirectory => _directory;

    public virtual ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var requiredMarker = Path.Combine(_directory, "require-start-marker.txt");
        if (File.Exists(requiredMarker))
        {
            var dependencyMarker = File.ReadAllText(requiredMarker);
            if (!File.Exists(dependencyMarker))
                throw new InvalidOperationException("The dependency has not started before its consumer.");
            Mark("dependency-observed.txt", File.ReadAllText(dependencyMarker));
        }

        // Calling a type from the private assembly is intentional. Merely resolving the
        // plugin's entry type would not prove private dependency resolution works.
        Mark("started.txt", PrivateMessage.Format(context.PluginId));
        context.RegisterExtension(PluginCapabilities.EditorCommands, "probe", new FixtureCommand(context.PluginId));
        return ValueTask.CompletedTask;
    }

    public virtual ValueTask StopAsync(CancellationToken cancellationToken)
    {
        Mark("stopped.txt", GetType().Name);
        return ValueTask.CompletedTask;
    }

    public virtual ValueTask DisposeAsync()
    {
        Mark("disposed.txt", GetType().Name);
        return ValueTask.CompletedTask;
    }

    protected void Mark(string fileName, string contents) => File.WriteAllText(_directory + "." + fileName, contents);

    private sealed class FixtureCommand(string pluginId) : IPluginCommand
    {
        public LocalizedText Title { get; } = LocalizedText.From("CPU fixture probe");

        public LocalizedText? Description { get; } = LocalizedText.From(
            "Reports private dependency resolution and collectible load context identity.");

        public ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(context);
            cancellationToken.ThrowIfCancellationRequested();
            var pluginContext = AssemblyLoadContext.GetLoadContext(typeof(CommandPlugin).Assembly);
            var message = $"{PrivateMessage.Format(pluginId)}|collectible={pluginContext?.IsCollectible}"
                + $"|privateSameContext={ReferenceEquals(pluginContext, PrivateMessage.LoadContext)}";
            return ValueTask.FromResult(new PluginCommandResult(message));
        }
    }
}

public sealed class FailingStartPlugin : CommandPlugin
{
    public override async ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        await base.StartAsync(context, cancellationToken).ConfigureAwait(false);
        throw new InvalidOperationException("intentional-start-failure");
    }
}

public sealed class FailingStopPlugin : CommandPlugin
{
    public override async ValueTask StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        throw new InvalidOperationException("intentional-stop-failure");
    }
}

public sealed class CapabilityProbePlugin : CommandPlugin
{
    public override ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        context.Log.Write(PluginLogLevel.Info, $"Starting capability probe for {context.PluginId}");
        context.RegisterExtension(PluginCapabilities.EditorCommands, "capability-probe", new ProbeCommand(context.Services));
        return ValueTask.CompletedTask;
    }

    private sealed class ProbeCommand(IPluginServiceRegistry services) : IPluginCommand
    {
        public LocalizedText Title { get; } = LocalizedText.From("Capability Probe");
        public LocalizedText? Description { get; } = LocalizedText.From("Probes scoped service access.");

        public async ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var action = context.TargetMetadata is not null && context.TargetMetadata.TryGetValue("action", out var value)
                ? value
                : "summary";
            switch (action)
            {
                case "get-settings":
                    _ = services.GetService<IPluginSettingsStorage>();
                    return new PluginCommandResult("settings-ok");
                case "get-events":
                    _ = services.GetService<IPluginEventBus>();
                    return new PluginCommandResult("events-ok");
                case "try-settings":
                    var hasSettings = services.TryGetService<IPluginSettingsStorage>(out var s);
                    return new PluginCommandResult($"try-settings={hasSettings}:{s is not null}");
                case "try-events":
                    var hasEvents = services.TryGetService<IPluginEventBus>(out var e);
                    return new PluginCommandResult($"try-events={hasEvents}:{e is not null}");
                case "write-settings":
                    var store = services.GetService<IPluginSettingsStorage>();
                    await store.WriteRawJsonAsync("{\"ok\":true}", cancellationToken).ConfigureAwait(false);
                    var readBack = await store.ReadRawJsonAsync(cancellationToken).ConfigureAwait(false);
                    return new PluginCommandResult(readBack ?? "<null>");
                default:
                    return new PluginCommandResult(
                        $"cmd={services.IsCapabilityGranted(PluginCapabilities.EditorCommands)}|settings={services.IsCapabilityGranted(PluginCapabilities.StorageSettings)}|events={services.IsCapabilityGranted(PluginCapabilities.EditorEvents)}");
            }
        }
    }
}

public sealed class InvalidServiceExtensionPlugin : CommandPlugin
{
    public override ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Attempting to call RegisterExtension for a service-only capability must fail.
        context.RegisterExtension(PluginCapabilities.StorageSettings, "bad", new object());
        return ValueTask.CompletedTask;
    }
}

public sealed class LeakingSubscriptionPlugin : CommandPlugin
{
    public override ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var bus = context.Services.GetService<IPluginEventBus>();
        var markerPath = Path.Combine(PluginDirectory, "events.log");
        // Intentionally do NOT store or dispose the subscription handle to verify host auto-cleanup on DisableAsync.
        _ = bus.Subscribe<SelectionChangedEvent>(evt =>
        {
            File.AppendAllText(markerPath, $"{evt.Selection.CurrentFrame}\n");
        });
        context.RegisterExtension(PluginCapabilities.EditorCommands, "leak-probe", new NoopCommand());
        return ValueTask.CompletedTask;
    }

    private sealed class NoopCommand : IPluginCommand
    {
        public LocalizedText Title { get; } = LocalizedText.From("Noop");
        public LocalizedText? Description => null;
        public ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new PluginCommandResult("ok"));
    }
}

public sealed class FullServicesProbePlugin : CommandPlugin
{
    public override ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        context.RegisterExtension(PluginCapabilities.EditorCommands, "services-probe", new ServicesProbeCommand(context.Services));
        return ValueTask.CompletedTask;
    }

    private sealed class ServicesProbeCommand(IPluginServiceRegistry services) : IPluginCommand
    {
        public LocalizedText Title { get; } = LocalizedText.From("Services Probe");
        public LocalizedText? Description => null;

        public async ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string mode = context.TargetMetadata is not null && context.TargetMetadata.TryGetValue("mode", out var val) ? val : "all";
            if (mode == "missing-workspace")
            {
                _ = services.GetService<IWorkspaceService>();
                return new PluginCommandResult("unexpected");
            }

            var ws = services.GetService<IWorkspaceService>();
            var ui = services.GetService<IEditorUiService>();
            var bus = services.GetService<IPluginEventBus>();
            var settings = services.GetService<IPluginSettingsStorage>();
            var project = services.GetService<IPluginProjectStorage>();

            await settings.WriteRawJsonAsync("""{"theme":"dark","gain":1.5}""", cancellationToken).ConfigureAwait(false);
            var readSettings = await settings.ReadRawJsonAsync(cancellationToken).ConfigureAwait(false);
            bool allCaps = PluginCapabilities.All.All(services.IsCapabilityGranted);
            return new PluginCommandResult(
                $"ws={ws is not null}|ui={ui is not null}|bus={bus is not null}|settings={settings is not null}|project={project is not null}|allCaps={allCaps}|json={readSettings}");
        }
    }
}

public sealed class BlockingUiCommandPlugin : CommandPlugin
{
    public override ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Mark("started.txt", context.PluginId);
        context.RegisterExtension(PluginCapabilities.EditorCommands, "blocking-probe", new BlockingCommand());
        return ValueTask.CompletedTask;
    }

    private sealed class BlockingCommand : IPluginCommand
    {
        public LocalizedText Title { get; } = LocalizedText.From("Blocking UI Probe");
        public LocalizedText? Description => null;

        public async ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(context);
            var ui = context.Ui ?? throw new InvalidOperationException("BlockingUiCommandPlugin requires IEditorUiService.");
            bool catchCancel = context.TargetMetadata is not null &&
                context.TargetMetadata.TryGetValue("catchCancel", out var flag) &&
                string.Equals(flag, "true", StringComparison.OrdinalIgnoreCase);
            try
            {
                await ui.ShowFormAsync(new PluginFormRequest(LocalizedText.From("Gate"), []), cancellationToken).ConfigureAwait(false);
                return new PluginCommandResult($"completed|canceled={cancellationToken.IsCancellationRequested}");
            }
            catch (OperationCanceledException) when (catchCancel && cancellationToken.IsCancellationRequested)
            {
                return new PluginCommandResult("canceled=True");
            }
        }
    }
}

public sealed class NativeProbePlugin : CommandPlugin
{
    [DllImport("yukiori_native_probe", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int yukiori_probe_add(int a, int b);

    private ProbeSafeHandle? _deferredSafeHandle;

    public override ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Mark("started.txt", context.PluginId);
        context.RegisterExtension(PluginCapabilities.EditorCommands, "native-add", new NativeAddCommand(this));
        return ValueTask.CompletedTask;
    }

    public override ValueTask DisposeAsync()
    {
        // Intentionally do NOT call _deferredSafeHandle.Dispose() here so tests exercising
        // finalizer-driven SafeHandle.ReleaseHandle() can verify UnmanagedLibraryTracker defers
        // NativeLibrary.Free until after plugin SafeHandles complete during ALC reclamation.
        _deferredSafeHandle = null;
        return base.DisposeAsync();
    }

    private sealed class ProbeSafeHandle(string markerPath) : SafeHandle(nint.Zero, ownsHandle: true)
    {
        public override bool IsInvalid => handle == nint.Zero;

        public void Arm() => SetHandle(new nint(1));

        protected override bool ReleaseHandle()
        {
            int sum = yukiori_probe_add(20, 22);
            File.WriteAllText(markerPath, sum.ToString(System.Globalization.CultureInfo.InvariantCulture));
            SetHandle(nint.Zero);
            return true;
        }
    }

    private sealed class NativeAddCommand(NativeProbePlugin owner) : IPluginCommand
    {
        public LocalizedText Title { get; } = LocalizedText.From("Native Probe Add");
        public LocalizedText? Description => null;

        public ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(context);
            cancellationToken.ThrowIfCancellationRequested();
            string mode = context.TargetMetadata is not null && context.TargetMetadata.TryGetValue("mode", out var rawMode)
                ? rawMode
                : "pinvoke";
            int a = context.TargetMetadata is not null &&
                context.TargetMetadata.TryGetValue("a", out var rawA) &&
                int.TryParse(rawA, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsedA)
                ? parsedA : 19;
            int b = context.TargetMetadata is not null &&
                context.TargetMetadata.TryGetValue("b", out var rawB) &&
                int.TryParse(rawB, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsedB)
                ? parsedB : 23;

            if (string.Equals(mode, "explicit-load-free", StringComparison.Ordinal))
            {
                nint lib = NativeLibrary.Load("yukiori_native_probe", typeof(NativeProbePlugin).Assembly, searchPath: null);
                try
                {
                    nint sym = NativeLibrary.GetExport(lib, "yukiori_probe_add");
                    var fn = Marshal.GetDelegateForFunctionPointer<AddDelegate>(sym);
                    int sum = fn(a, b);
                    return ValueTask.FromResult(new PluginCommandResult(sum.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                }
                finally
                {
                    NativeLibrary.Free(lib);
                }
            }

            if (string.Equals(mode, "arm-safehandle", StringComparison.Ordinal))
            {
                int sum = yukiori_probe_add(a, b);
                var marker = context.TargetMetadata is not null && context.TargetMetadata.TryGetValue("marker", out var path)
                    ? path
                    : owner.PluginDirectory + ".safehandle-released.txt";
                var safeHandle = new ProbeSafeHandle(marker);
                safeHandle.Arm();
                owner._deferredSafeHandle = safeHandle;
                return ValueTask.FromResult(new PluginCommandResult(sum.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            }

            int pinvokeSum = yukiori_probe_add(a, b);
            return ValueTask.FromResult(new PluginCommandResult(pinvokeSum.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int AddDelegate(int a, int b);
    }
}
