# How work documents are reviewed

The backend represents a plan, review, or test specification as a typed document. Elsa runs the [document workflow](Workflow-Document-Lifecycle) to produce a draft, check its contents, and send it for review.

A reviewer can accept the draft or request changes. The workflow can pause while it waits for a decision. The document records the issue it belongs to so later steps can use the accepted version.
