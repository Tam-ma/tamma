# Review and approvals

Tamma SaaS is coming soon. The backend can pause a workflow for human review. During [merge approval](Workflow-Merge-Approval), the reviewer can approve, request tests, or reject the merge. The backend records the decision before continuing.

## API keys

The API checks a presented key against its stored hash. New keys use Argon2id. The implementation is in `Tamma.Api/Auth/ApiKeyHasher.cs`.

## Event history

The backend records workflow events in PostgreSQL. Developers can use the [event history](Epics/Epic-4-Event-Sourcing.md) to understand what happened during a run.
