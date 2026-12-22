# Reply fields

`reply-fields.v1.json` lists the fields and values the engine reads from the reply of each role and action. Tam-ma/flows
checks its prompts against it. The file is written by the test `ReplyFieldsFile` (run it with `TAMMA_UPDATE_REPLY_FIELDS=1`),
which finds the rules by asking the readers.

**Extra fields are allowed.** Every reader ignores a field it does not know, at any level. A checker must not report them.

`cells["role/action"]`:

- `shapes`: the reply must match any one of these. Empty: no fields are read.
- `text`: the whole reply is also used as text.
- `askFor`: field names the prompt should ask for.

`shapes[name].fields[path]`. A path is `a.b` for a field, `a[]` for an item of a list, `[]` for an item of a reply that is a
list. Two paths through the same list mean the same item.

- `type`: `string`, `integer`, `number`, `boolean`, `uuid`, `object` or `array`.
- `required`: the reply is refused without the field, when the object it belongs to is there.
  - `when`: `{"other.path": ["value"]}`. Only required when that field has one of these values; `"*"` is any content that is
    not empty. Values are written as text, also for a boolean (`"true"`), and compared without case. When
    only that path goes through a list, one item with the value is enough.
  - `orElse`: `["other.path"]`. Not required when one of these fields is there instead.
- `values`: the allowed values. `ignoresCase` says whether case matters.
- `otherwise`: a value that is not listed is read as this one instead of being refused.
- `id`: the name of something in the reply or the request, or a reference to it.
- `refused`: any text here makes the reader refuse the reply.

So a field is missing when `required` is true, its `when` (if any) holds, and neither it nor a field in `orElse` is there:

```
required && (!when || value(when.path) in when.values) && !has(path) && !orElse.some(has)
```

`orchestrator/decide-acceptance` is read by the API's Orchestrator (`OrchestratorOutcomeParser`), not by a workflow: either its
own decision (`acceptance-self`) or a handover to a role (`acceptance-handover`). Only a complete reply is used: every required
field, with values spelled exactly as listed. Anything else becomes an escalation to a person, and so does a decision that
fills `notes`, `reason` or `detail` where its kind does not need it. `orchestrator/summarize-conversation` replies in plain
text, so it is not listed.

The blocker types also ignore `_`, `-` and spaces. Results of agent runs are not in this file: see
`runner/github-actions/result.schema.json`.
