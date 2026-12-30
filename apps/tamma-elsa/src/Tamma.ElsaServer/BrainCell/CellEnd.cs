using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Once a cell has begun to end, it is gone within a fixed time, so that Docker can start it again.
///
/// <para>Docker restarts a container only after its process has ended. A process that hangs on its way
/// out answers nothing and is never restarted. Saved runs are not touched: the next start continues
/// them, as after a kill. How long a cell takes to notice that something is wrong is not limited here.</para>
/// </summary>
public sealed class CellEnd(Action<int> end, TextWriter errors)
{
    /// <summary>Longer than the 30 seconds .NET gives the services to stop.</summary>
    public static readonly TimeSpan StopLimit = TimeSpan.FromSeconds(45);
    /// <summary>Time to write down an unhandled error.</summary>
    public static readonly TimeSpan ErrorLimit = TimeSpan.FromSeconds(5);

    /// <summary>What a .NET process that aborts returns.</summary>
    public const int AbortedExitCode = 134;

    public CellEnd() : this(EndNow, Console.Error) { }

    public void Watch(IHostApplicationLifetime lifetime)
    {
        lifetime.ApplicationStopping.Register(() => Stopping(StopLimit));
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Unhandled(e.ExceptionObject, ErrorLimit);
    }

    /// <summary>An orderly stop. A process that ends in time takes this thread with it.</summary>
    public void Stopping(TimeSpan limit) => EndAfter(limit, 1);

    /// <summary>An error nobody handled: it is written down without its messages, which can hold data of a run, and the process ends.</summary>
    public void Unhandled(object error, TimeSpan limit)
    {
        EndAfter(limit, AbortedExitCode);
        try { errors.WriteLine(Describe(error)); }
        catch (Exception) { /* The end matters more than the text. */ }
        end(AbortedExitCode);
    }

    private const int MaxErrors = 16;

    /// <summary>The types and the methods of the error and of the errors inside it. Never a message: any of them can quote data.</summary>
    private static string Describe(object error)
    {
        var text = new StringBuilder("Unhandled exception.");
        if (error is not Exception first) return text.Append(' ').Append(error.GetType()).ToString();
        var open = new Queue<Exception>([first]);
        for (var n = 0; n < MaxErrors && open.TryDequeue(out var e); n++)
        {
            text.AppendLine().Append(n == 0 ? string.Empty : "Inside it: ").Append(e.GetType());
            foreach (var frame in new StackTrace(e, fNeedFileInfo: false).GetFrames())
                if (frame.GetMethod() is { } method) text.AppendLine().Append("   at ").Append(method.DeclaringType).Append('.').Append(method.Name);
            foreach (var inner in e is AggregateException all ? all.InnerExceptions : e.InnerException is { } one ? [one] : Enumerable.Empty<Exception>())
                open.Enqueue(inner);
        }
        return text.ToString();
    }

    /// <summary>On its own thread: a busy or blocked thread pool must not hold this up.</summary>
    private void EndAfter(TimeSpan limit, int exitCode)
        => new Thread(() =>
        {
            Thread.Sleep(limit);
            end(exitCode);
        }) { IsBackground = true, Name = "cell end" }.Start();

    /// <summary>Without exit handlers, which can block. A process cannot always kill itself with a signal when it is the first in its container.</summary>
    private static void EndNow(int exitCode)
    {
        if (OperatingSystem.IsWindows()) Environment.Exit(exitCode);
        else ExitNow(exitCode);
    }

    [DllImport("libc", EntryPoint = "_exit")]
    private static extern void ExitNow(int exitCode);
}
