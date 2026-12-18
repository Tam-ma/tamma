---
variables: workItemJson, contextFindings, conventions
enableTools: false
maxTokens: 8192
version: 5
---
Write the test plan for the work item below: what testing covers, which risks matter most, how each risk is tested, where, and when testing starts and ends. This is the strategy above the test cases, not the cases themselves; name no test files and write no test code.

[work_item]
{{workItemJson}}
[/work_item]

[context_findings]
{{contextFindings}}
[/context_findings]

[conventions]
{{conventions}}
[/conventions]

`[context_findings]` holds the accepted acceptance criteria and findings, when they exist.

Rank the risks: the one most likely to cause harm if it is not tested comes first. Give each risk area at least one strategy line that says what will be tested, how, and the coverage it reaches. When acceptance criteria are given, every criterion must be tested by at least one line: list the criterion ids a line tests in its `acceptanceCriteriaRefs`. A line can also test a risk that no criterion names; leave its `acceptanceCriteriaRefs` empty.

Reply with one JSON object of this shape (the values are illustrative):
```json
{
  "scope": "CSV export of reports: the export endpoint, the CSV writer and the download headers. The report screen itself is out of scope.",
  "riskAreas": [
    { "name": "encoding", "rank": 1, "rationale": "Customer names contain non-ASCII characters and a wrong encoding corrupts every export." },
    { "name": "column order", "rank": 2, "rationale": "Users compare exports with the screen; a reordered column is read as wrong data." }
  ],
  "strategyLines": [
    {
      "description": "Integration test: export a report with non-ASCII names and read it back as UTF-8",
      "coverageTarget": "every writer path that emits text",
      "riskAreaRef": "encoding",
      "acceptanceCriteriaRefs": ["AC-2"]
    },
    {
      "description": "Integration test: export a 12-column report and compare the header row with the screen order",
      "coverageTarget": "the column-ordering branch for visible and hidden columns",
      "riskAreaRef": "column order",
      "acceptanceCriteriaRefs": ["AC-1"]
    },
    {
      "description": "Property test: random cell values never break the CSV quoting",
      "coverageTarget": "the quoting and escaping functions",
      "riskAreaRef": "encoding",
      "acceptanceCriteriaRefs": []
    }
  ],
  "environments": ["ci"],
  "entryCriteria": ["the export endpoint is merged behind its feature flag"],
  "exitCriteria": ["every strategy line passes on two consecutive CI runs"]
}
```
Field rules, which the reply is validated against:
- `scope` is required: say what the plan covers and what it leaves out.
- There is at least one risk area. Each has a unique, non-empty `name`, a `rationale`, and a `rank`; the ranks are 1, 2, 3 and so on, with no gaps and no ties.
- There is at least one strategy line. Each line's `riskAreaRef` is the `name` of a declared risk area, and each line states a non-empty `coverageTarget`.
- `acceptanceCriteriaRefs` holds criterion ids from the accepted acceptance criteria. When criteria are given, a line may cite only ids that exist, and every criterion id must be cited by at least one line.
- `environments` lists where the tests run.
- `entryCriteria` and `exitCriteria` each hold at least one non-empty entry.

You are done when every acceptance criterion id in `[context_findings]` is cited by at least one strategy line, every risk area has a line with a coverage target, and the ranks run 1, 2, 3 with no gaps or ties.
