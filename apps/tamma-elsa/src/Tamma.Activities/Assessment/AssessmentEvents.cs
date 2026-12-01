namespace Tamma.Activities.Assessment;

/// <summary>DCB event types for the assessment response wait.</summary>
public static class AssessmentEvents
{
    /// <summary>The junior has not answered within the window. The wait continues; a person is asked to follow up.</summary>
    public const string ResponseOverdue = "ASSESSMENT.RESPONSE.OVERDUE";
}
