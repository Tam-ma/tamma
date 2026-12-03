namespace Tamma.Activities.LlmCall.Models;

/// <summary>project-setup — <c>GET /api/v1/git/{owner}/{repo}/project-setup/scan</c>.</summary>
public sealed class ProjectScanApiResponse
{
    public bool Success { get; set; }
    public string? DefaultBranch { get; set; }
    public List<string>? RootFiles { get; set; }
    public bool ConfigExists { get; set; }
    public string? CurrentTemplate { get; set; }
    public List<string>? CurrentEnvironments { get; set; }
    public string? RunnerState { get; set; }
    public string? FailureCode { get; set; }
    public string? FailureReason { get; set; }
}

/// <summary>project-setup — the body of <c>POST .../project-setup/bootstrap</c>.</summary>
public sealed record ProjectBootstrapApiRequest(string TemplateKey, string Conventions, IReadOnlyList<string> Environments);

/// <summary>project-setup — <c>POST /api/v1/git/{owner}/{repo}/project-setup/bootstrap</c>.</summary>
public sealed class ProjectBootstrapApiResponse
{
    public bool Success { get; set; }

    /// <summary><c>opened</c>, <c>unchanged</c> or <c>failed</c>.</summary>
    public string? Outcome { get; set; }

    public string? Branch { get; set; }
    public int PullRequestNumber { get; set; }
    public string? PullRequestUrl { get; set; }
    public List<string>? Files { get; set; }
    public List<string>? KeptFiles { get; set; }
    public string? FailureCode { get; set; }
    public string? FailureReason { get; set; }
}
