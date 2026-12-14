namespace Yukiori.Physics;

/// <summary>Keep the original exception and stack when unwinding a failed ownership transfer.</summary>
internal static class PhysicsCleanup
{
    internal static void DisposeAfterFailure(IDisposable? owner, Exception primary)
    {
        try { owner?.Dispose(); }
        catch (Exception cleanup)
        {
            const string key = "Physics.CleanupException";
            string available = key;
            for (int i = 1; primary.Data.Contains(available); i++) available = key + "." + i;
            primary.Data[available] = cleanup;
        }
    }
}
