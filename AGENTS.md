<!-- agent-trail:begin (written by `trail init --agent`; edit outside the markers) -->

## The agent trail

**MANDATORY — BEFORE CHANGING ANYTHING:** Run `trail recall "<words about your task>"` at the
start of every session, and run it again whenever your work moves into a new area. Do not edit
files or propose changes before checking the trail's lessons.

This repository keeps what coding-agent sessions learned in its trail (`.trail.toml`,
https://github.com/Hamza-Labs-Core/agent-trail). Don't read `docs/trail/current.md` whole (on a large trail that costs tens
of thousands of tokens); query it with `trail recall` instead:

```bash
trail recall                                  # what the lessons cover
trail recall "<a few words about the task>"   # the lessons that bear on it, best first
trail recall --all "<words>"                  # every event, not only the summary
```

It ranks the newest snapshot's lessons and the events since it, and prints only the best
matches with their citations (`#634` is `docs/trail/events/0634-*.md`). Run it on a
branch that's up to date with `origin/main`, and try a second phrasing: it matches words,
not meaning.

**For each pull request you merge, write its event** in that pull request, before it merges:
`docs/trail/events/NNNN-slug.md`, named for the PR's number (zero-padded). Write what only this
session knows, not what the diff shows:

```markdown
---
schema: 1
kind: pr                # pr | incident | decision | correction | release | migration
pr: 634
title: One line on what changed
date: 2026-11-04
session: <this session's id>
agent: <the agent: claude-code, codex, cursor, ...>
---

## What happened
The change, the root cause, the numbers (required).

## What we learned
The gotcha, the wrong first guess and why, what a tool or the code really does.

## Keep doing
## Stop doing
## Open
What is left, with its issue number.
```

Leave out a section with nothing in it. Something learned after the merge goes in a second
event (`NNNN-after-merge.md`) in a trail-only pull request; work with no pull request is named
`iNNNN-slug.md` (an issue) or `dYYYYMMDD-slug.md` (a day). Events are
append-only: a later fix is a `kind: correction` event with `corrects:`. Use real PR, issue and
sha numbers only; never write secrets; state decisions neutrally, without quoting anyone.

**Check before you push:** `trail check`. **Before you finish:** `trail remind` lists merged
pull requests with no event and tags with no snapshot.

**After a `vX.Y.Z` tag**, a session builds its snapshot:
`trail skeleton --tag vX.Y.Z > docs/trail/snapshots/vX.Y.Z.md`. Fold each new
event the skeleton lists into Keep doing, Stop doing, What we learned and Open, citing it
(`#634`, `i649`, `d20261104-slug`; `issue #649` names an issue without
citing it); leave `Missing events` and `Index` as printed; copy it to `docs/trail/current.md`; run
`trail check`; merge it as a trail-only pull request.

**Keep the snapshot compressed.** Its four lesson sections must fit `snapshots.budget`
(default 40000 characters); `trail check` fails while the newest snapshot is over it, and
`trail size <file>` shows each section. To compress, aim for about three quarters of the
budget:
- start with the groups `trail dupes <file>` prints and merge them;
- merge items that say the same thing, keeping a citation or two;
- generalize several specific items into the rule and its best example;
- cut each item to one or two concrete sentences;
- drop what a newer event made untrue and Open items that are done.

The events keep everything, so a dropped lesson is still found by `trail recall --all`. Work
one section at a time: `trail section <file> "<name>" > part.md`, rewrite `part.md`, then
`trail section <file> "<name>" --set part.md`. If you can run subagents, give each one a
section (or a chunk of a large one, or a batch of about 30 events for a rebuild), and give
each a character target and its own output file.

`trail` is the agent-trail CLI: `uv tool install git+https://github.com/Hamza-Labs-Core/agent-trail@v0` (or
`uvx --from git+https://github.com/Hamza-Labs-Core/agent-trail@v0 trail ...`). If `trail recall` is an unknown
command, the installed copy is too old: `uv tool install --force git+https://github.com/Hamza-Labs-Core/agent-trail@v0`.

<!-- agent-trail:end -->

## Flows

Before you design, build, change or document a flow, read [`docs/guides/flows.md`](docs/guides/flows.md): one thing per step,
one level per map, and the page shows what runs.

## Benchmark rules

Before any benchmark work (running, judging, adding tasks, reporting results), read
`docs/trail/events/d20261216-benchmark-rules.md`. It holds the owner's rules: levels, gated
runs, UI runs only for Tamma, the task types, the 5-test suite and the model sweep.

## Reviews, documentation and choices

### Reviews

- Astra (`gpt-6.3-astra`), GLM and Kimi (`opencode-go/kimi-k3.1-pro`) review every change. GLM and Kimi run through OpenCode. GLM 5.4 (`opencode-go/glm-5.4`) reviews code; GLM 5.3 (`opencode-go/glm-5.3`) reviews flows and documentation. If a change has both, each reviews its part, and together they count as the GLM review. The report names the version.
- Each reviews alone, without the other reviews and without the author's opinion. Reviewers change nothing.
- The reviewer who raises a finding says whether it is serious. Every finding of the three reviews is fixed, or answered with a reason. A serious finding stays open until a review of the final commit confirms that it is resolved.
- Before a merge: All three reviews exist for the exact commit being merged, and none has an open serious finding. A missing, broken-off or refused review counts as not passed. All checks are green. There is no fixed number of rounds. Other rules of the repository still apply.
- If the repository asks for a command at the start, in a new area or before finishing, and a reviewer has no shell, the responsible agent runs it. Every reviewer gets the same output, without review findings, the author's opinion or anything that is not allowed in a prompt.
- A free model that keeps no data may read as an extra. Its findings are only hints. The responsible agent checks them separately and keeps them out of the three reviews. It never counts as one of them.
- If a model needed for a review or for documentation is unavailable, refuses, or its limit is used up, say which model and which task are affected. Then wait, or ask the person who asked for the work. Never replace a model silently.

### Documentation

- Documentation for readers of the repository (README, docs, guides) is written with OpenCode, by default with GLM 5.3. The responsible agent supplies the facts and copies the result into the change. Kimi and the responsible agent both check it against the code.

### How OpenCode is run (for reviews and for documentation)

- OpenCode acts without asking. Run it only in a throwaway copy or worktree of the commit, without untracked files. The copy alone is no protection: for that run, also set OpenCode's permission rules to match the rules below.
- Always start it with `--standalone`, also for helper commands such as `opencode models`, and never from the home folder.
- Never let it push or merge. Its tools get no access to servers and no credentials. The key for the model stays outside its reach.
- For reviews: read-only, no edits and no shell.
- At the end, stop only the OpenCode process you started, also when it runs in the background.
- Prompts contain no secrets, keys, server addresses or customer data.

### Choices

- Keep a running list of your own taste and design choices that the task did not specify, each with the other options you considered. Give it to the person who asked for the work when it is finished.
- Leave security details out of anything public.
