# Git platforms

Tamma SaaS is coming soon. The backend has integrations for GitHub, GitLab, Gitea, and Forgejo. The shared interfaces and implementations live under `apps/tamma-elsa/src/Tamma.Platforms*`. Read about the [GitHub integration](GitHub-Integration).

## Webhook events

When Tamma registers a webhook on a repository, it subscribes to push, pull/merge request, issue, CI and comment events. Comment events (`issue_comment` on Gitea and Forgejo, `note` on GitLab) carry replies to Tamma's clarifying questions. See [Clarifying Questions](Workflow-Clarifying-Questions).

**One-time setting for older hooks.** Registration only creates hooks; it does not update hooks it created earlier. For a repository connected before comment events were added, either:

- edit the existing Tamma webhook and enable **Issue comments** (Gitea, Forgejo) or **Comments** (GitLab), or
- reconnect the platform.

Without it, a reply on the issue does not resume the wait right away; it is still read when the issue is re-queued.
