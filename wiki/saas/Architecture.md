# Architecture

Tamma SaaS is coming soon. The backend in this repository uses C# and .NET 8. Tamma Desktop is a separate product for running agents on your computer.

## From an issue to a pull request

Elsa coordinates the steps for an issue. The [planning workflow](Workflow-Plan-Generation) prepares a plan for review. Coding agents run in GitHub Actions using the team's AI keys. The backend tracks test results and can [wait for a merge decision](Workflow-Merge-Approval).

## Where the code lives

| Project | Responsibility |
| --- | --- |
| `Tamma.Api` | Handles requests from the dashboards and integrations. |
| `Tamma.ElsaServer` | Hosts Elsa and defines the workflows. |
| `Tamma.Activities` | Implements individual workflow steps. |
| `Tamma.Data` | Reads and writes PostgreSQL data through Entity Framework Core. |
| `Tamma.Studio` | Provides the workflow editor. |

These projects are under `apps/tamma-elsa/src`. The React dashboards and the knowledge-base service in `packages/intelligence-server` use TypeScript.

Read about [work documents](Document-Lifecycle) or [running backend tests](Testing).
