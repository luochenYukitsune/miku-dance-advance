// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.ViewOutput;

namespace Mda.App;

/// <summary>Editor presentation adapters over the existing surface renderer. Scope validation remains
/// owned by the same preflight/encoder used by preview and export.</summary>
internal static class EditorD3D9SurfaceAdapters
{
    internal static ViewRenderRequest ValidateRequest(IClassicCompatPreflight inputs,
        ViewRenderRequest request, Vector4 background, ClassicCompatSurfaceIsolation isolation)
        => inputs.Scope == ClassicCompatSurfaceScope.ConfiguredEmm
            ? inputs.ValidateEmmRequest(request, background) : inputs.ValidateRequest(request, background, isolation);

    internal static void ValidateFrame(IClassicCompatPreflight inputs, PreviewFrame frame,
        ViewRenderRequest request, Vector4 background, ClassicCompatSurfaceIsolation isolation)
    {
        if (inputs.Scope == ClassicCompatSurfaceScope.ConfiguredEmm) inputs.ValidateEmmFrame(frame, request, background);
        else inputs.ValidateFrame(frame, request, background, isolation);
    }

    internal sealed class Preview(IRealtimeViewRenderer renderer, IClassicCompatPreflight inputs,
        ViewRenderRequest request, ClassicCompatSurfaceIsolation isolation) : IEditorViewportRenderer
    {
        private ViewRenderRequest current = request;
        private long presents;
        private int resizes;
        public string AdapterName => "D3D9 compatibility (adapter name unavailable)";
        // HAL includes the native software vertex-processing fallback; this is not an observed adapter identity.
        public bool IsWarp => false;
        public EditorViewportPresentationStatistics Statistics => new(presents, 0, resizes, 0, current.Width, current.Height, 1, null);
        public IReadOnlyList<SceneObjectRenderRequest> SceneInputRequests => inputs.SceneInputRequests;
        public ViewRendererCapabilities Capabilities => renderer.Capabilities;
        public async ValueTask PresentAsync(PreviewFrame frame, CancellationToken cancellationToken = default)
        { await renderer.PresentAsync(frame, cancellationToken).ConfigureAwait(false); presents++; }
        public async ValueTask ResizeAsync(int width, int height, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var next = ValidateRequest(inputs, current with { Width = width, Height = height }, Vector4.One, isolation);
            // Once admitted, complete native Reset and both adapters' dimensions together.
            await renderer.ResizeAsync(width, height, CancellationToken.None).ConfigureAwait(false);
            current = next; resizes++;
            cancellationToken.ThrowIfCancellationRequested();
        }
        public ValueTask UpdateQualityAsync(ViewQualityOptions quality, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _ = ValidateRequest(inputs, current with { Quality = quality }, Vector4.One, isolation);
            if (quality != current.EffectiveQuality)
                throw new NotSupportedException("Changing this experimental preview's quality requires recreating its renderer.");
            return ValueTask.CompletedTask;
        }
        public ValueTask DisposeAsync() => renderer.DisposeAsync();
    }

    internal sealed class Capture(IViewRenderer renderer, IClassicCompatPreflight inputs,
        ViewRenderRequest request, Vector4 background, ClassicCompatSurfaceIsolation isolation) : IViewRenderer,
        IViewSceneInputRequests, IViewSceneInputPreflight, IViewRenderingStylePreflight
    {
        public ViewRendererCapabilities Capabilities => renderer.Capabilities;
        public IReadOnlyList<SceneObjectRenderRequest> SceneInputRequests => inputs.SceneInputRequests;
        public ValueTask<FrameBufferLease> CaptureAsync(OfflineFrame frame, CancellationToken cancellationToken = default)
            => renderer.CaptureAsync(frame, cancellationToken);
        public void ValidateSceneInputs(PreviewFrame frame) => ValidateFrame(inputs, frame, request, background, isolation);
        public void ValidateRenderingStyles(OriginalFrameScene scene, IReadOnlyList<SceneRenderingStyleBinding> bindings)
            => inputs.ValidateSceneStyles(scene, bindings, request.EffectiveQuality);
        public ValueTask DisposeAsync() => renderer.DisposeAsync();
    }
}
