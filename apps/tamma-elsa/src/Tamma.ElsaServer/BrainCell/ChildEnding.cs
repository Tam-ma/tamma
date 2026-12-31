using Tamma.Activities.BrainCell;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// What a child brought, for the run above it: the cell's own record of the child, weighed against the receipt that reports it. Every run that
/// starts another flow asks here. The record always holds. A receipt that does not count takes away one thing only: the good result.
/// </summary>
/// <param name="Result">The outcome the child's flow named; without one <c>completed</c>, <c>escalated</c> or <c>halted</c>.</param>
/// <param name="Usable">It may be used as a good result: the child completed, and the receipt counts.</param>
/// <param name="NotTaken">The child completed, but nobody took what it brought. Only a question or a person's stop still comes of it.</param>
/// <param name="EndedByPerson">A person's own choice ended the child.</param>
/// <param name="PersonAnswered">A person answered somewhere in it.</param>
public sealed record ChildEnding(string Result, bool Usable, bool NotTaken, bool EndedByPerson, bool PersonAnswered)
{
    public static ChildEnding Of(DesktopChildResult child, bool counts)
    {
        var completed = child.Outcome == CatalogFlowPolicy.OutcomeCompleted;
        return new ChildEnding(child.FlowOutcome ?? child.Outcome, Usable: completed && counts, NotTaken: completed && !counts,
            child.EndedByPerson, child.EndedByPerson || child.AnsweredByPerson);
    }
}
