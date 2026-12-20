// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using Avalonia.Threading;
using Mda.App.Updates;

namespace Mda.App;

internal sealed partial class EditorStartupApplication
{
    private StartupUpdateService updateService = new(StartupUpdateConfiguration.DefaultOptions, GetCurrentProductVersion());
    private IStartupUpdateUpgradeHandler? upgradeHandler;
    private bool explicitUpdateServiceSupplied;

    internal static void StartWithUpdates(Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop,
        StartupUpdateService updates, IStartupUpdateUpgradeHandler? upgrade = null) =>
        StartWithUpdates(new ClassicDesktopLifetimeAdapter(desktop), updates, configuration: null, upgrade);

    internal static void StartWithUpdates(IEditorStartupLifetime desktop, StartupUpdateService updates,
        EditorStartupConfiguration? configuration, IStartupUpdateUpgradeHandler? upgrade = null)
    {
        ArgumentNullException.ThrowIfNull(updates);
        Current = new EditorStartupApplication(desktop, configuration)
        {
            updateService = updates,
            upgradeHandler = upgrade,
            explicitUpdateServiceSupplied = true
        };
    }

    private static string GetCurrentProductVersion() =>
        typeof(EditorStartupApplication).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion.Split('+')[0] ?? "0.0.0";

    private async Task<bool> ReviewStartupUpdateAsync(EditorPreferences preferences)
    {
        HttpClient? ownedHttpClient = null;
        HttpClient? ownedProbeHttpClient = null;
        CancellationTokenSource? probeCts = null;
        Task<MirrorSelectionResult>? probeTask = null;
        var downloading = false;
        var userDeclinedInstall = false;
        try
        {
            StartupUpdateService activeService;
            IStartupUpdateUpgradeHandler? activeHandler;
            StartupUpdateOptions? activeOptions = null;

            if (explicitUpdateServiceSupplied)
            {
                activeService = updateService;
                activeHandler = upgradeHandler;
            }
            else if (configuration is not null || !preferences.AutoCheckUpdates)
            {
                // Controlled/test hosts and users who disabled auto-check stay offline at startup.
                return true;
            }
            else
            {
                var productionOptions = StartupUpdateConfiguration.CreateProductionOptions();
                activeOptions = productionOptions;
                ownedHttpClient = new HttpClient(new HttpsOnlyRedirectHandler(), disposeHandler: true);
                ownedProbeHttpClient = new HttpClient(new HttpsOnlyRedirectHandler(disableResponseDrain: true), disposeHandler: true);
                activeService = new StartupUpdateService(
                    productionOptions,
                    GetCurrentProductVersion(),
                    () => new GitHubReleaseUpdateMetadataSource(ownedHttpClient, productionOptions),
                    new FileStartupUpdateSkipStore(Path.Combine(EditorUserDataPaths.Current.ConfigDirectory, "skipped-update.txt")));
                activeHandler = new StartupUpdateDownloadUpgradeHandler(
                    ownedHttpClient,
                    confirmInstaller: async (verified, cancellation) =>
                    {
                        Volatile.Write(ref downloading, false);
                        var consented = await Dispatcher.UIThread.InvokeAsync(
                            () => startup.ConfirmUpdateInstallationAsync(verified.Release, cancellation));
                        if (!consented) Volatile.Write(ref userDeclinedInstall, true);
                        return consented;
                    },
                    launchInstaller: StartVerifiedInstallerAsync,
                    resolveCandidateUrls: uri => GitHubReleaseUpdateMetadataSource.ResolveReleaseDownloadCandidates(
                        uri, productionOptions.DownloadMirrorBases),
                    resolveCandidateUrlsAsync: async (uri, ct) =>
                    {
                        var fallback = GitHubReleaseUpdateMetadataSource.ResolveReleaseDownloadCandidates(
                            uri, productionOptions.DownloadMirrorBases);
                        var activeProbe = probeTask;
                        if (activeProbe is null) return fallback;
                        try
                        {
                            if (!activeProbe.IsCompleted)
                            {
                                Dispatcher.UIThread.Post(() =>
                                {
                                    if (!closed && !lifetimeExited && Volatile.Read(ref downloading))
                                        startup.SetUpdateMessage(EditorLocalization.Text("Mda.Text.Update.SelectingMirror"));
                                });
                            }

                            var ranked = await activeProbe.WaitAsync(ct).ConfigureAwait(false);
                            return ranked.OrderedCandidates.Count > 0 ? ranked.OrderedCandidates : fallback;
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception)
                        {
                            return fallback;
                        }
                    });
            }

            if (!activeService.IsConfigured) return true;
            startup.SetUpdateMessage(EditorLocalization.Text("Mda.Text.Update.Checking"));
            var result = await activeService.CheckAsync(token);
            token.ThrowIfCancellationRequested();
            if (result is not { Status: StartupUpdateStatus.Available, Release: { } release })
            {
                startup.ResetUpdateSurface();
                return true;
            }

            if (!explicitUpdateServiceSupplied && ownedProbeHttpClient is not null && activeOptions is not null
                && release.Package is { } availablePackage)
            {
                probeCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                var defaultCandidates = GitHubReleaseUpdateMetadataSource.ResolveReleaseDownloadCandidates(
                    availablePackage.Url, activeOptions.DownloadMirrorBases);
                probeTask = new StartupUpdateMirrorSelector(ownedProbeHttpClient, activeOptions)
                    .RankCandidatesAsync(defaultCandidates, availablePackage.Size, probeCts.Token);
            }

            var reviewTask = startup.ReviewUpdateAsync(release, activeHandler is not null, token);
            if (!reviewTask.IsCompleted)
            {
                ObserveSurfaceInteractiveAsync(
                    startup,
                    EditorStartupInteractiveSource.StartupUpdateReview,
                    token,
                    () => !reviewTask.IsCompleted && !closed && !lifetimeExited);
            }
            var choice = await reviewTask;
            token.ThrowIfCancellationRequested();
            if (!closed && !lifetimeExited)
                metrics.RecordFirstInteractive(EditorStartupInteractiveSource.StartupUpdateReview);
            if (choice != EditorStartupUpdateDecision.Upgrade)
                probeCts?.Cancel();
            if (choice == EditorStartupUpdateDecision.SkipVersion)
            {
                try { await activeService.SkipVersionAsync(release.Version, token); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    Trace.TraceWarning("MDA update skip could not be saved: {0}", error.GetType().Name);
                    startup.SetUpdateMessage(EditorLocalization.Text("Mda.Text.Update.SkipNotSaved"));
                }
            }
            else if (choice == EditorStartupUpdateDecision.Upgrade && activeHandler is { } handler)
            {
                startup.SetUpdateBusy(true);
                startup.SetUpdateMessage(EditorLocalization.Text("Mda.Text.Update.Upgrading"));
                Volatile.Write(ref downloading, true);
                var progress = new Progress<StartupUpdateProgress>(update =>
                {
                    if (closed || lifetimeExited || !Volatile.Read(ref downloading) || update.TotalBytes is not > 0) return;
                    void UpdateUi()
                    {
                        if (closed || lifetimeExited || !Volatile.Read(ref downloading) || update.TotalBytes is not > 0) return;
                        startup.SetUpdateMessage(FormatDownloadProgressMessage(
                            update.DownloadedBytes,
                            update.TotalBytes.Value,
                            update.SourceUri));
                    }
                    if (Dispatcher.UIThread.CheckAccess()) UpdateUi();
                    else Dispatcher.UIThread.Post(UpdateUi);
                });

                try
                {
                    // Invoked only after the user chooses Upgrade; the handler verifies the package
                    // and awaits explicit installer confirmation before Process.Start runs.
                    var applied = await handler.UpgradeAsync(release, progress, token);
                    token.ThrowIfCancellationRequested();
                    if (applied.InstallerStarted)
                    {
                        desktop.Shutdown(0);
                        return false;
                    }

                    Volatile.Write(ref downloading, false);
                    if (!closed && !lifetimeExited) startup.SetUpdateBusy(false);
                    var declined = Volatile.Read(ref userDeclinedInstall)
                        || string.Equals(applied.Message, "Installer launch was declined.", StringComparison.Ordinal);
                    if (!declined && !closed && !lifetimeExited)
                    {
                        await startup.ShowUpdateFailureAsync(release, EditorLocalization.Text("Mda.Text.Update.Failed"), token);
                        token.ThrowIfCancellationRequested();
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception error)
                {
                    Trace.TraceWarning("MDA update handoff failed: {0}", error.GetType().Name);
                    Volatile.Write(ref downloading, false);
                    if (!closed && !lifetimeExited)
                    {
                        startup.SetUpdateBusy(false);
                        await startup.ShowUpdateFailureAsync(release, EditorLocalization.Text("Mda.Text.Update.Failed"), token);
                        token.ThrowIfCancellationRequested();
                    }
                }
                finally
                {
                    Volatile.Write(ref downloading, false);
                    if (!closed && !lifetimeExited) startup.SetUpdateBusy(false);
                }
            }
            startup.ResetUpdateSurface();
            return true;
        }
        finally
        {
            if (probeCts is not null)
            {
                try { probeCts.Cancel(); }
                catch (ObjectDisposedException) { }
            }

            if (probeTask is { IsCompleted: false } runningProbe)
            {
                try { await runningProbe.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); }
                catch (Exception) { }
            }
            else if (probeTask is { IsFaulted: true })
            {
                _ = probeTask.Exception;
            }

            probeCts?.Dispose();
            ownedProbeHttpClient?.Dispose();
            ownedHttpClient?.Dispose();
        }
    }

    internal static string FormatDownloadProgressMessage(long downloadedBytes, long totalBytes, Uri? sourceUri)
    {
        int percent = (int)Math.Clamp(downloadedBytes * 100L / totalBytes, 0, 100);
        double receivedMb = downloadedBytes / (1024d * 1024d);
        double totalMb = totalBytes / (1024d * 1024d);
        var receivedText = receivedMb.ToString("0.0", CultureInfo.CurrentCulture);
        var totalText = totalMb.ToString("0.0", CultureInfo.CurrentCulture);
        return sourceUri is { IsAbsoluteUri: true, Host.Length: > 0 }
            ? EditorLocalization.Format("Mda.Text.Update.DownloadingFrom", percent, receivedText, totalText, sourceUri.Host)
            : EditorLocalization.Format("Mda.Text.Update.Downloading", percent, receivedText, totalText);
    }

    private static Task<bool> StartVerifiedInstallerAsync(VerifiedStartupUpdateInstaller verified, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var process = Process.Start(new ProcessStartInfo(verified.Path) { UseShellExecute = true });
        return Task.FromResult(process is not null);
    }
}
