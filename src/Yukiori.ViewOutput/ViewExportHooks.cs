// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Application;

namespace Yukiori.ViewOutput;

/// <summary>Neutral per-frame context supplied to <see cref="IExportFrameProcessor"/> hooks.</summary>
public sealed record ExportFrameContext(
    long FrameIndex,
    long TotalFrames,
    OfflineFrameSample Sample,
    OfflineFrame Frame,
    int Width,
    int Height,
    Memory<byte> RgbaPixels,
    string OutputDirectory);

/// <summary>Neutral offline frame processor hook executed by <see cref="ExportCoordinator"/>.</summary>
public interface IExportFrameProcessor
{
    int Order { get; }
    ValueTask ProcessFrameAsync(ExportFrameContext context, CancellationToken cancellationToken = default);
}

/// <summary>Ordered neutral frame processors and metadata attached to one <see cref="ExportCoordinator"/> run.</summary>
public sealed class ExportRunHooks
{
    public IReadOnlyList<IExportFrameProcessor> FrameProcessors { get; }
    public string OutputDirectory { get; }

    public ExportRunHooks(
        IEnumerable<IExportFrameProcessor>? frameProcessors = null,
        string outputDirectory = "")
    {
        ArgumentNullException.ThrowIfNull(outputDirectory);
        OutputDirectory = outputDirectory;

        if (frameProcessors is null)
        {
            FrameProcessors = Array.Empty<IExportFrameProcessor>();
            return;
        }

        var indexed = new List<(IExportFrameProcessor Processor, int Index)>();
        int idx = 0;
        foreach (var processor in frameProcessors)
        {
            if (processor is null)
                throw new ArgumentException("Frame processors cannot contain null entries.", nameof(frameProcessors));
            indexed.Add((processor, idx++));
        }

        indexed.Sort(static (a, b) =>
        {
            int cmp = a.Processor.Order.CompareTo(b.Processor.Order);
            return cmp != 0 ? cmp : a.Index.CompareTo(b.Index);
        });

        FrameProcessors = Array.AsReadOnly(indexed.Select(static x => x.Processor).ToArray());
    }
}
