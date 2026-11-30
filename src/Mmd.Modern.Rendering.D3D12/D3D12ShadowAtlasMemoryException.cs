namespace Mmd.Modern.Rendering.D3D12;

/// <summary>A new native light shadow atlas exceeds the remaining local DXGI memory budget.</summary>
public sealed class D3D12ShadowAtlasMemoryException : NotSupportedException
{
    internal D3D12ShadowAtlasMemoryException(ulong requiredBytes, ulong availableBytes)
        : base($"The new light shadow atlas requires {requiredBytes / (1024d * 1024):F1} MiB of GPU memory. "
            + $"{availableBytes / (1024d * 1024):F1} MiB is available. Turn off shadow casting on some lights and retry.")
    {
        RequiredBytes = requiredBytes;
        AvailableBytes = availableBytes;
    }

    public ulong RequiredBytes { get; }
    public ulong AvailableBytes { get; }
}
