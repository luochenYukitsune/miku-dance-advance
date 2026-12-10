using Mmd.Modern.Formats;
using Mmd.Modern.ViewOutput;

namespace Mmd.Modern.App;

internal sealed partial class EditorClassicRenderEngine
{
    internal IClassicCompatEffectsPreparation PrepareObjectEdit(IClassicCompatEffectsPreparation previous,
        IReadOnlyList<EmmObjectBinding> bindings, IReadOnlySet<Guid> changed,
        IReadOnlyDictionary<Guid, int> materialCounts, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); runtime.ValidateFiles();
        var nativePaths = new ClassicCompatNativePaths(runtime.NativeLibraryPath, runtime.D3dxLibraryPath, runtime.CompilerLibraryPath);
        var result = previous.PrepareObjectEdit(bindings, changed, nativePaths, null, materialCounts, token);
        token.ThrowIfCancellationRequested();
        if (result.Preparation is { } prepared) return prepared;
        var error = new InvalidDataException("Classic model edit could not prepare all new effect dependencies.");
        error.Data["ClassicEffectDiagnostics"] = result.Diagnostics;
        throw error;
    }
}
