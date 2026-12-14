using System.Runtime.ExceptionServices;

namespace Yukiori.Physics;

/// <summary>Keep the original exception and stack when unwinding a failed ownership transfer.</summary>
internal static class PhysicsCleanup
{
    // Explicit close has no earlier failure. Try every owner, then report the first error.
    internal static void DisposeAll(params ReadOnlySpan<IDisposable?> owners)
    {
        Exception? first = null;
        foreach (var owner in owners)
        {
            if (first is not null) DisposeAfterFailure(owner, first);
            else
            {
                try { owner?.Dispose(); }
                catch (Exception error) { first = error; }
            }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }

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
