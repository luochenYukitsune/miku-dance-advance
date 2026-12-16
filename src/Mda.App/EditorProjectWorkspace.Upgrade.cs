// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Security.Cryptography;
using Yukiori.Application;

namespace Mda.App;

public sealed partial class EditorProjectWorkspace
{
    private static void WriteSnapshot(string path, PmaSaveSnapshot snapshot, CancellationToken token, bool release)
    {
        if (release) snapshot.SaveAndDispose(path, token);
        else snapshot.Save(path, token);
    }

    private void RequireCopyDestination(string destination)
    {
        if (StringComparer.OrdinalIgnoreCase.Equals(destination, UpgradeSourcePath))
            throw new IOException(EditorLocalization.Text("Mda.Text.Project.UpgradeNewFile"));
    }

    private void RequirePendingUpgrade(SnapshotOrigin origin)
    {
        if (origin.DocumentId != documentId || !pendingUpgrade)
            throw new InvalidOperationException(EditorLocalization.Text("Mda.Text.Project.StaleUpgrade"));
    }

    // Only an active legacy import needs this second publication boundary. A detached
    // snapshot retains its ordinary Save contract, including after closing the document.
    private void SaveUpgradeCopy(string destination, PmaSaveSnapshot snapshot, SnapshotOrigin origin,
        CancellationToken token, bool release, bool adopt)
    {
        token.ThrowIfCancellationRequested();
        PmaUpgradeSource? source;
        lock (dirtySync)
        {
            RequirePendingUpgrade(origin);
            source = package?.UpgradeSource;
        }
        if (File.Exists(destination) || Directory.Exists(destination))
            throw new IOException(EditorLocalization.Text("Mda.Text.Project.UpgradeNewFile"));

        string stage = Path.Combine(Path.GetDirectoryName(destination)!, "." + Guid.NewGuid().ToString("N") + snapshot.FileExtension);
        bool staged = false;
        try
        {
            try
            {
                WriteSnapshot(stage, snapshot, token, release);
                staged = true;
            }
            catch (PmaSaveCommittedException error)
            {
                staged = true;
                // The store committed only our private copy. Do not signal user-visible success.
                throw new IOException(EditorLocalization.Text("Mda.Text.Project.UpgradeStageFailed"), error);
            }
            token.ThrowIfCancellationRequested();
            // Recovery metadata is never opened as a file. Only a validated package owns a digest.
            using var original = source is null ? null : File.OpenRead(source.Path);
            if (source is not null && Convert.ToHexStringLower(SHA256.HashData(original!)) != source.Sha256)
                throw new IOException(EditorLocalization.Text("Mda.Text.Project.UpgradeSourceChanged"));

            // Serialize only the final move and adoption with close and competing first saves.
            lock (dirtySync)
            {
                token.ThrowIfCancellationRequested();
                RequirePendingUpgrade(origin);
                File.Move(stage, destination, overwrite: false);
                staged = false;
                if (adopt) AdoptDestination(destination, origin);
            }
        }
        catch (Exception error) when (staged)
        {
            try { File.Delete(stage); }
            catch (Exception cleanup) { error.Data["UpgradeStageCleanupError"] = cleanup; }
            throw;
        }
        if (adopt) NotifySaved(origin.DocumentId, destination);
    }
}
