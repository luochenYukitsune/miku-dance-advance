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
            primary.Data[Key(NextIndex(primary))] = cleanup;
        }
    }

    private static string Key(int index)
    {
        const string name = "Physics.CleanupException";
        return index == 0 ? name : name + "." + index;
    }

    private static int NextIndex(Exception error)
    {
        int index = 0;
        while (error.Data.Contains(Key(index))) index++;
        return index;
    }

    // Nested owners finish closing before their siblings. Follow only our numbered records.
    internal static IEnumerable<Exception> InDisposalOrder(Exception first)
    {
        var seen = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<Exception>();
        pending.Push(first);
        while (pending.TryPop(out var error))
        {
            if (!seen.Add(error)) continue;
            yield return error;
            for (int i = NextIndex(error) - 1; i >= 0; i--)
                if (error.Data[Key(i)] is Exception cleanup) pending.Push(cleanup);
        }
    }
}
