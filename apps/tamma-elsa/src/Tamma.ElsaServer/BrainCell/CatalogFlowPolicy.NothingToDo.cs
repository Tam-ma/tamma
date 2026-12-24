using Tamma.Activities.BrainCell;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>A commit stage that had nothing to commit: the receipt's <c>action_outcome</c> is <c>nothing_to_do</c> (engine 24).</summary>
public static partial class CatalogFlowPolicy
{
    private static readonly IReadOnlyList<string> s_commitOutcomes = new[] { DesktopActionOutcomes.NothingToDo };

    /// <summary>The stage makes a commit, as its <c>call</c> or in <c>after</c>.</summary>
    private static bool Commits(CatalogStageSpec stage) => CallsOf(stage).Any(c => c is { Type: CatalogCalls.GitAction, Key: "commit" });

    /// <summary>
    /// The stage is a commit and nothing else, so <c>nothing_to_do</c> can only be about that. With <c>for_each</c> each target has its own
    /// status, and a stage that declares a result of that name keeps it.
    /// </summary>
    private static bool TakesNothingToDo(CatalogStageSpec stage)
        => stage is { Call: not null, ForEach: null } && Commits(stage) && stage.Result?.Contains(CatalogRouteKeys.NothingToDo, StringComparer.Ordinal) != true;

    /// <summary>The engine fires this key on the stage, and not a result, a choice or a child's outcome of that name.</summary>
    internal static bool FiresItself(CatalogStageSpec stage, string key)
        => CatalogRouteKeys.IsReserved(key) || (key == CatalogRouteKeys.NothingToDo && TakesNothingToDo(stage));

    /// <summary>
    /// Its own route, else a failure like any other. It never counts as done: on its route the stage has no result, so a step
    /// that needs the commit is not told that there is one.
    /// </summary>
    private static CatalogFlowState NothingToCommit(CatalogFlowState state, CatalogStageSpec stage, bool mayRetry)
    {
        const string reason = DesktopActionOutcomes.ReasonNothingToCommit;
        var message = $"Stage '{stage.StageId}' had nothing to commit.";
        if (RouteFor(stage, CatalogRouteKeys.NothingToDo) is null) return FailOrRetry(state, stage, reason, message, mayRetry);
        // Nothing happened, so a spent budget has nothing of this stage to undo either.
        return RouteBudget(Take(state with { StagesWithResult = state.StagesWithResult.Where(s => s != stage.StageId).ToList() }, stage,
            new Cause(CatalogRouteKeys.NothingToDo, reason, message, CanUndo: false)), null);
    }
}
