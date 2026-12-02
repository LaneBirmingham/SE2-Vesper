using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using Xunit.Sdk;

[assembly: Vesper.TestGuards.NoUnobservedTasks]

namespace Vesper.TestGuards;

/// <summary>
/// Inside the game every unobserved faulted task is fatal: VRage's crash handler hooks
/// <see cref="TaskScheduler.UnobservedTaskException"/> and rethrows the fault on the main thread, whatever SetObserved
/// says. So here one fails the run too. The runtime reports such a task when its finalizer runs, so after every test
/// the garbage collector and the finalizers are run, and any task reported since the last check fails that test (with
/// tests running side by side, possibly a neighbour's: the run fails either way). Linked into every test project
/// whose code runs inside the game.
/// </summary>
[AttributeUsage(AttributeTargets.Assembly | AttributeTargets.Class | AttributeTargets.Method)]
public sealed class NoUnobservedTasksAttribute : BeforeAfterTestAttribute
{
    static readonly ConcurrentQueue<Exception> Seen = new();

    [ModuleInitializer]
    internal static void Watch() => TaskScheduler.UnobservedTaskException += (_, e) => Seen.Enqueue(e.Exception);

    /// <summary>Runs the finalizers and returns what was reported unobserved since the last call.</summary>
    public static List<Exception> Collect()
    {
        for (var i = 0; i < 2; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        var found = new List<Exception>();
        while (Seen.TryDequeue(out var e)) found.Add(e);
        return found;
    }

    public override void After(MethodInfo methodUnderTest)
    {
        var found = Collect();
        if (found.Count > 0)
            throw new XunitException($"{found.Count} faulted task(s) went unobserved (fatal in the game), by the time " +
                                     $"{methodUnderTest.DeclaringType?.Name}.{methodUnderTest.Name} ended:\n" +
                                     string.Join("\n---\n", found.Select(e => e.ToString())));
    }
}
