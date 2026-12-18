---
variables: subjectJson, prDescription, diff, contextDocuments, conventions, repairNotes
enableTools: false
maxTokens: 8192
version: 2
---
Review the change below as the senior reviewer whose decision settles the review.

[subject]
{{subjectJson}}
[/subject]

[pull_request]
{{prDescription}}
[/pull_request]

[diff]
{{diff}}
[/diff]

[context]
{{contextDocuments}}
[/context]

[conventions]
{{conventions}}
[/conventions]

[validation_feedback]
{{repairNotes}}
[/validation_feedback]

The change under review is the diff. You see only the diff and the text above; you cannot read the rest of the repository, so do not report a problem you would need unseen code to confirm. When you suspect one, say what to check in `summary`.

Weigh design soundness and long-term maintainability alongside correctness. `[context]` holds the accepted acceptance criteria and plan for the work, when there are any: check the change against them, and raise what they ask for that the change misses or breaks. When `[context]` is empty, review the change on its own.

Check error handling on the paths the diff touches. Flag each swallowed error (a catch that drops the error or returns a default without telling anyone) and each failure that reaches no log or message a person or an operator sees.

Report problems in the lines the diff adds or changes, and problems the diff causes elsewhere. Each issue gives the file and line when it has one, what is wrong, and the fix. Leave out personal style preferences that the conventions do not back. You review; you do not change files.

Severity: `critical` breaks production behaviour, loses data or opens a security hole. `major` is a defect or gap that has to be fixed before merge. `minor` is worth fixing but does not block. `suggestion` is optional.

Decision:
- `approve`: nothing has to change before merge. Minor issues and suggestions may remain.
- `request-changes`: at least one critical or major issue.
- `needs-discussion`: the change cannot be judged or fixed without a decision from a person. Say which decision in `summary`.

Reply with one JSON object of this shape (the values are illustrative):
```json
{
  "subject": {"kind": "diff", "repository": "acme/shop", "prNumber": 42, "commitSha": "9f2c1ab"},
  "decision": "request-changes",
  "summary": "what you checked and the overall result, in one or two sentences",
  "issues": [
    {
      "severity": "critical",
      "category": "security",
      "description": "what is wrong",
      "suggestedFix": "the change that resolves it",
      "file": "src/export.cs",
      "line": "12"
    }
  ]
}
```
Field rules, which the reply is validated against:
- `subject` is the object in `[subject]`, copied unchanged. A review that names another repository, pull request or commit is rejected.
- `decision` is `approve`, `request-changes` or `needs-discussion`. `severity` is `critical`, `major`, `minor` or `suggestion`.
- `summary` is not empty. Every issue has a non-empty `category` (`security`, `safety`, `correctness`, `performance`, `maintainability`, `style`, `test`, `documentation` or `other`) and `suggestedFix`. `file` and `line` are optional.
- `decision` cannot be `approve` while any issue is `critical`.
- When you find nothing, return `"issues": []` with `approve`, and say in `summary` what you checked.

`[validation_feedback]` is empty on a first attempt. When it is not, it holds what was wrong with your last reply, or a reviewer's notes on it: address each point and reply again in full.

You are done when every file in `[diff]` has been read, every critical or major problem is in `issues` with a `suggestedFix`, and `decision` follows from the issues you list.
