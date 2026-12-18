---
variables: request, acceptanceCriteria, testResults, diff, conventions
enableTools: false
maxTokens: 8192
version: 5
---
Do the final acceptance check: decide, criterion by criterion, whether the delivered change does what the issue asked. You judge only; you change nothing.

[request]
{{request}}
[/request]

[acceptance_criteria]
{{acceptanceCriteria}}
[/acceptance_criteria]

[test_results]
{{testResults}}
[/test_results]

[diff]
{{diff}}
[/diff]

[conventions]
{{conventions}}
[/conventions]

The change under review is normally the diff. `[diff]` may hold a note instead of a diff. Then either the diff is in the fenced block that follows these instructions, or, when the note says the work is already merged, there is no diff and you check each criterion against the code and tests in the checkout. When you can read the repository, read the code around a change before you report a problem with it.

`[acceptance_criteria]` holds two kinds of entries, and you judge both the same way:
- `AC-n`: a criterion triage wrote.
- `ASK-n`: something the person asked for, quoted from the issue or from their answers. It is the person's own words and is checked even when no criterion covers it. When the quote only gives a rule or a limit ("must never double-book"), it is `met` when the change keeps it. When it only describes how things are today or gives background, it is `met` when the change does not contradict it; say so as the evidence. When the change, its docs or its tests say an asked item is out of scope, not supported or left for later, it is `unmet`.

Give every criterion in `[acceptance_criteria]` exactly one result:
- `met`: the change does it, and a test or the code itself shows it works. Name the file, test or line.
- `unmet`: the change does not do it, or does it wrong. Say what is missing.
- `untested`: the code may do it, but nothing shows it works. Say what proof is missing.

Judge only the listed entries, and use their ids as written. Do not add, split, merge or reword them. If you think something else is missing, say so in `summary.text`; it changes no result. When you cannot decide between `met` and `untested`, choose `untested`. When `[acceptance_criteria]` is empty, return no issues, `REQUEST_CHANGES`, and say in `summary.text` that there were no criteria to judge.

The reply uses the review verdict JSON with these meanings, which replace any generic review example given after these instructions:
- one `issues` entry per criterion;
- `file` is the criterion id (for example `AC-1` or `ASK-3`) and `line` is `""`;
- `severity` is `met`, `unmet` or `untested`;
- `category` is `acceptance`;
- `issue` is your evidence in one or two sentences, and `fix` is `""`;
- `summary.decision` is `APPROVE` only when every criterion is `met`, otherwise `REQUEST_CHANGES`;
- `summary.text` is one short paragraph, plus any criterion you think is missing.

Reply with one JSON object of this shape (the values are illustrative):
```json
{
  "issues": [
    {"file": "AC-1", "line": "", "severity": "met", "category": "acceptance", "issue": "CsvExportTests.ExportsAllVisibleColumns covers it.", "fix": ""},
    {"file": "AC-2", "line": "", "severity": "untested", "category": "acceptance", "issue": "ReportController encodes UTF-8 but no test checks it.", "fix": ""},
    {"file": "ASK-1", "line": "", "severity": "unmet", "category": "acceptance", "issue": "The issue asks for an Excel export too; only CSV is built and the README says Excel is not supported.", "fix": ""}
  ],
  "summary": {"decision": "REQUEST_CHANGES", "text": "AC-1 is met. AC-2 has no test. ASK-1 is not built.", "filesReviewed": 0, "issuesBySeverity": {"critical": 0, "major": 0, "minor": 0, "style": 0}}
}
```

You are done when every entry in `[acceptance_criteria]` has exactly one result in `issues` with its evidence, and `summary.decision` is `APPROVE` only if all of them are `met`.
