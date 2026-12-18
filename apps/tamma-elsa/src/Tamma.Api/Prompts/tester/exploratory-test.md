---
variables: workItemJson, testTarget, contextFindings, conventions
enableTools: false
maxTokens: 8192
version: 4
---
Write the charter for an exploratory testing session on the test target below: the mission, and the areas a tester should explore to find behaviour the authors did not intend. This is the charter only. No session has been run and you cannot run one here: do not report results, observations or defects, and do not write test code.

[work_item]
{{workItemJson}}
[/work_item]

[test_target]
{{testTarget}}
[/test_target]

[context_findings]
{{contextFindings}}
[/context_findings]

[conventions]
{{conventions}}
[/conventions]

`[context_findings]` holds the accepted test plan and acceptance criteria, when they exist.

Each area is one thing to explore: what to try and why it might break, such as boundary values, malformed inputs, unusual call sequences, state or concurrency cases, or a risk the test plan ranks high. Prefer areas the scripted tests in the test plan do not cover. Every area cites what it rests on: a test-plan line or risk area, an acceptance criterion id, or a file, endpoint or screen the work item or test target names. Cite only what appears in the inputs above. Put the most valuable area first.

Reply with one JSON object of this shape (the values are illustrative):
```json
{
  "topic": "Explore CSV export for data that the scripted round-trip tests do not cover",
  "summary": "A 60-minute session on the export endpoint and the CSV writer, aimed at unusual cell contents and large reports. The report screen is out of scope. Charter only: no session has been run.",
  "findings": [
    {
      "title": "Cells with quotes, commas and line breaks",
      "summary": "Export rows whose text contains quotes, commas and newlines, and check that a spreadsheet opens the file with the same rows and columns. The test plan's quoting line uses random values, which rarely hit all three at once.",
      "relevance": 0.9,
      "confidence": 0.7,
      "citations": ["test plan: Property test: random cell values never break the CSV quoting", "AC-1"]
    },
    {
      "title": "Very large reports",
      "summary": "Export a report near the row limit and watch for timeouts or a truncated file; no strategy line covers size.",
      "relevance": 0.7,
      "confidence": 0.6,
      "citations": ["work item: export reports as CSV"]
    }
  ],
  "overallConfidence": 0.65
}
```
Field rules, which the reply is validated against:
- `topic` is the charter's mission. `summary` is required: the scope, what is out of scope, the time-box, and the sentence "Charter only: no session has been run."
- There is at least one area in `findings`. Each has a `title` or a `summary` (give both), and at least one entry in `citations`.
- `relevance` and `confidence` (on each area and `overallConfidence`) are between 0 and 1. `relevance` is how much the area matters; `confidence` is how likely you think it is to turn up a defect.
- Areas are ranked by list order. If you add `rank`, give every area a different one.

You are done when every area cites what it rests on in the inputs above, the most valuable area comes first, and `summary` gives the scope, what is out of scope, the time-box and the charter-only sentence.
