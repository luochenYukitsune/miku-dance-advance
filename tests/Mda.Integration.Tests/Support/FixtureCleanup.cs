using System.Runtime.ExceptionServices;
using Xunit;

namespace Mda.Integration.Tests;

/// <summary>A failed wait does not transfer ownership of the operation to its waiter.</summary>
internal sealed class FixtureCleanup
{
    private readonly object sync = new();
    private readonly List<Exception> secondary = [];
    private readonly List<string> trace = [];
    private ExceptionDispatchInfo? first;

    internal void Record(string phase, Exception error)
    {
        lock (sync)
        {
            if (first is null)
            {
                first = ExceptionDispatchInfo.Capture(error);
                error.Data["FixtureCleanupErrors"] = secondary;
            }
            else if (!ReferenceEquals(error, first.SourceException))
                secondary.Add(error);
            trace.Add($"{phase}={error.GetType().Name}");
        }
    }

    internal void Attempt(string phase, Action action)
    {
        try
        {
            action();
            lock (sync) trace.Add($"{phase}=done");
        }
        catch (Exception error) { Record(phase, error); }
    }

    internal async Task ObserveAsync(string phase, Task? operation)
    {
        if (operation is null) return;
        try { await operation; }
        catch (Exception error) { Record(phase, error); }
        lock (sync) trace.Add($"{phase}={operation.Status}");
    }

    internal async Task FinishAsync(Task? owner, Func<Task> release)
    {
        async Task RetireAsync()
        {
            await ObserveAsync("owner", owner);
            try
            {
                await release();
                lock (sync) trace.Add("release=done");
            }
            catch (Exception error) { Record("release", error); }
        }

        Task retirement = RetireAsync();
        // Only a failed wait gets cleanup grace. A late success cannot change the verdict.
        ExceptionDispatchInfo? failure;
        lock (sync) failure = first;
        if (!retirement.IsCompleted && failure is not null)
        {
            try { await retirement.WaitAsync(TimeSpan.FromSeconds(1), CancellationToken.None); }
            catch (TimeoutException error)
            {
                Record("cleanup still pending", error);
                failure.SourceException.Data["FixtureRetirement"] = retirement;
            }
        }
        else await retirement;

        string details;
        lock (sync)
        {
            if (first is null) return;
            failure = first;
            details = string.Join(", ", trace);
        }
        Attempt("diagnostics", () => TestContext.Current.TestOutputHelper?.WriteLine(details));
        failure.Throw();
    }
}
