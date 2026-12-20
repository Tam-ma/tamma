using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Tamma.FlowRunner;

/// <summary>
/// Breakpoints and stepping. Before a step (an activity) runs, the runner asks
/// <see cref="BeforeStepAsync"/>: when the step id is a breakpoint, or stepping is on, it writes
/// <c>stage.paused</c> and waits for a control line on stdin:
/// <list type="bullet">
///   <item><c>resume</c>: run on to the next breakpoint;</item>
///   <item><c>step</c>: run this step and pause before the next one;</item>
///   <item><c>abort</c>: stop here, the paused step does not run (<c>run.finished</c> with status <c>aborted</c>);</item>
///   <item><c>breakpoints [id …]</c>: replace the breakpoints (none clears them) and stay paused.</item>
/// </list>
/// Unknown lines get an <c>control.rejected</c> event; the run stays paused. When stdin ends
/// while paused, the run is aborted.
/// </summary>
public sealed class RunControl
{
    private readonly ChannelReader<string>? _commands;
    private readonly object _gate = new();
    private HashSet<string> _breakpoints;
    private bool _stepping;

    public RunControl(IEnumerable<string> breakpoints, bool step, ChannelReader<string>? commands)
    {
        _breakpoints = new HashSet<string>(breakpoints, StringComparer.Ordinal);
        _stepping = step;
        _commands = commands;
    }

    /// <summary>No pauses and no stdin: for tests and replays.</summary>
    public static RunControl None { get; } = new(Array.Empty<string>(), step: false, commands: null);

    public bool Aborted { get; private set; }

    public IReadOnlyCollection<string> Breakpoints
    {
        get { lock (_gate) return _breakpoints.ToList(); }
    }

    /// <summary>Reads stdin lines into a channel on a background thread (only when control is needed).</summary>
    public static ChannelReader<string> ReadLines(TextReader input)
    {
        var channel = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        var thread = new Thread(() =>
        {
            try
            {
                while (input.ReadLine() is { } line)
                    channel.Writer.TryWrite(line);
            }
            finally
            {
                channel.Writer.TryComplete();
            }
        }) { IsBackground = true, Name = "flow-runner-stdin" };
        thread.Start();
        return channel.Reader;
    }

    /// <summary>
    /// Applies an <c>abort</c> that arrived while running. Other lines wait for the next pause, so
    /// a piped script (<c>resume</c>, <c>step</c>, …) is read one line per pause, in order.
    /// </summary>
    public void Poll(EventSink sink)
    {
        if (_commands is null) return;
        while (_commands.TryPeek(out var line) && line.Trim() == "abort" && _commands.TryRead(out line))
            Apply(line, sink, paused: false);
    }

    /// <summary>
    /// Pauses before <paramref name="stepId"/> when it is a breakpoint or stepping is on. Throws
    /// <see cref="RunAbortedException"/> once the run is aborted, so no further step runs.
    /// </summary>
    public async Task BeforeStepAsync(string stepId, string stepType, EventSink sink, CancellationToken ct)
    {
        Poll(sink);
        if (!Aborted) await PauseAsync(stepId, stepType, sink, ct).ConfigureAwait(false);
        if (Aborted) throw new RunAbortedException();
    }

    private async Task PauseAsync(string stepId, string stepType, EventSink sink, CancellationToken ct)
    {
        bool pause;
        lock (_gate) pause = _stepping || _breakpoints.Contains(stepId);
        if (!pause) return;

        sink.Emit("stage.paused", new JsonObject
        {
            ["activity_id"] = stepId,
            ["activity_type"] = stepType,
            ["reason"] = _breakpoints.Contains(stepId) ? "breakpoint" : "step",
            ["breakpoints"] = new JsonArray(Breakpoints.OrderBy(b => b, StringComparer.Ordinal).Select(b => (JsonNode)b).ToArray()),
        });
        if (_commands is null)
        {
            Abort(sink, "no control input");
            return;
        }
        while (true)
        {
            string line;
            try
            {
                if (!await _commands.WaitToReadAsync(ct).ConfigureAwait(false) || !_commands.TryRead(out line!))
                {
                    if (_commands.Completion.IsCompleted) { Abort(sink, "control input ended"); return; }
                    continue;
                }
            }
            catch (ChannelClosedException)
            {
                Abort(sink, "control input ended");
                return;
            }
            if (Apply(line, sink, paused: true)) return;
        }
    }

    /// <summary>Applies one control line; true when the run should continue.</summary>
    private bool Apply(string line, EventSink sink, bool paused)
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return false;
        switch (parts[0])
        {
            case "resume":
                lock (_gate) _stepping = false;
                Accepted(sink, line);
                return true;
            case "step":
                lock (_gate) _stepping = true;
                Accepted(sink, line);
                return true;
            case "abort":
                Accepted(sink, line);
                Abort(sink, "abort requested");
                return true;
            case "breakpoints":
                lock (_gate) _breakpoints = new HashSet<string>(parts.Skip(1), StringComparer.Ordinal);
                Accepted(sink, line);
                return false;
            default:
                sink.Emit("control.rejected", new JsonObject
                {
                    ["line"] = line,
                    ["reason"] = "expected resume | step | abort | breakpoints [id …]",
                    ["paused"] = paused,
                });
                return false;
        }
    }

    private static void Accepted(EventSink sink, string line)
        => sink.Emit("control.accepted", new JsonObject { ["line"] = line });

    private void Abort(EventSink sink, string reason)
    {
        if (Aborted) return;
        Aborted = true;
        lock (_gate)
        {
            _stepping = false;
            _breakpoints.Clear();
        }
        sink.Emit("control.aborting", new JsonObject { ["reason"] = reason });
    }
}

/// <summary>Stops the flow before its next step: the person aborted the run.</summary>
public sealed class RunAbortedException() : Exception("the run was aborted");
