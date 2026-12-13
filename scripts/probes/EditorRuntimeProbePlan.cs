using Mmd.Modern.App;
using Mmd.Modern.ViewOutput;

/// <summary>Both probes consume the view host's successfully initialized quality IDs, not native SDK values.</summary>
internal sealed record EditorRuntimeProbePlan(ViewXeSsQuality[] XeSs, ViewDlssQuality[] Dlss)
{
    public static EditorRuntimeProbePlan Create(EditorPreviewCapabilities snapshot, int width, int height, IEnumerable<string> required)
    {
        if (snapshot.DeviceUnavailableReason is not null || string.IsNullOrWhiteSpace(snapshot.AdapterName))
            throw new InvalidOperationException($"D3D12 device unavailable: {snapshot.DeviceUnavailableReason ?? "missing adapter"}");
        if (snapshot.QueryWidth != width || snapshot.QueryHeight != height)
            throw new InvalidOperationException($"Expected {width}x{height} capabilities, got {snapshot.QueryWidth}x{snapshot.QueryHeight}.");
        foreach (string provider in required)
        {
            bool available = provider.ToLowerInvariant() switch
            {
                "fsr" => snapshot.FsrAvailable,
                "xess" => snapshot.XeSsAvailable,
                "dlss" => snapshot.DlssAvailable,
                _ => throw new ArgumentException($"Unknown required provider {provider}")
            };
            if (!available) throw new InvalidOperationException($"Required {provider} failed device initialization.");
        }
        return new(
            Select(snapshot.XeSs, ViewXeSsQuality.Quality, ViewXeSsQuality.NativeAa),
            Select(snapshot.Dlss, ViewDlssQuality.Quality, ViewDlssQuality.NativeAa));
    }

    private static T[] Select<T>(ViewTemporalUpscalerProbeResult? result, T preferred, T nativeAa) where T : struct, Enum
    {
        if (result?.SupportedQualities is not { } ids || result.Available != (ids.Count > 0))
            throw new InvalidOperationException($"Missing or inconsistent {typeof(T).Name} initialization results.");
        if (!result.Available) return [];
        foreach (int id in ids)
            if (!Enum.IsDefined(typeof(T), id))
                throw new InvalidOperationException($"Unknown {typeof(T).Name} ID {id}.");
        T primary = ids.Contains(Convert.ToInt32(preferred)) ? preferred : (T)Enum.ToObject(typeof(T), ids[0]);
        return !primary.Equals(nativeAa) && ids.Contains(Convert.ToInt32(nativeAa)) ? [primary, nativeAa] : [primary];
    }
}
