# GitHub integration

Tamma SaaS is coming soon. The backend uses a GitHub App to connect repositories. Coding agents run in GitHub Actions using the team’s own AI keys. See the [pull request workflow](Workflow-Pull-Request).

## Issue comments

When a request is unclear, the [Single Issue Cycle](Workflow-Single-Issue-Cycle) asks clarifying questions on the issue and waits. A reply on the issue resumes the wait right away only if GitHub delivers issue comment events to Tamma.

**One-time setting:** in the GitHub App's settings, under "Subscribe to events", tick **Issue comment**. This setting lives in the App's settings on GitHub, not in this repository. Without it, replies on the issue don't resume the wait. If a reply doesn't resume the wait and the wait times out, re-queueing the issue reads the replies posted since the questions, including that one.

Only the issue author, the repository owner, or someone with write access can answer. See [Who may answer](Workflow-Clarifying-Questions#who-may-answer).
