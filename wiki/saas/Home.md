# Tamma SaaS wiki

The hosted Tamma backend: a C#/.NET 8 Elsa server and the `Tamma.Api` minimal API on PostgreSQL. It moves an issue from triage through planning, code, CI, human review, merge and deployment.

- [Workflows](Workflows): every Elsa workflow, who starts it, and its known gaps.
- [Architecture](Architecture): how the parts fit together.
- [How work documents are reviewed](Document-Lifecycle): the produce, review and accept model behind plans, tasks and other documents.
- [Orchestrator Agent](Orchestrator-Agent): the tenant's agent that accepts work, answers escalations and guidance, and hands over when its model changes.
- [Runner channel](Runner-Channel): the live WebSocket between a run in the customer's GitHub Actions and the tenant's Orchestrator.
- [Shell reader](Shell-Reader): Desktop's shell command reader, pinned in SaaS, that grades each shell command the runner's agent runs.
- [GitHub integration](GitHub-Integration) and [other Git platforms](Multi-Git-Platform).
- [Security](Security) and [Testing](Testing).
- [Epics](Epics): the planning history.

Tamma Desktop is documented in the [Desktop wiki](../desktop/Home).
