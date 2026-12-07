# Shell reader

Tamma reads each shell command the runner's agent wants to run, so that `ls` and `rm -rf ~` are not graded as the same action. SaaS uses the same reader as Tamma Desktop: Desktop builds it (`tamma-shell-reader`, from its `tamma-decide` crate) and publishes it with each release. SaaS pins one release (port of tamma-desktop #584). There is one reader for both products, and a Desktop fix to it reaches SaaS when the pin is bumped.

## The pin

`apps/tamma-elsa/shell-reader.lock` holds the pinned version and, for each platform, the release asset's URL, its SHA-256, and the SHA-256 of the `tamma-shell-reader` binary inside it.

- **linux-x64** is the production platform: the API image is built on `ubuntu-latest` with no other platform. **linux-arm64** is optional.
- **Grammar.** Each line of the lock is empty, a `#` comment, or `key=value` with no spaces (key `[a-z0-9._-]+`, value `[A-Za-z0-9.:/_+-]*`). The fetch script refuses any other line. The API reads the same grammar and treats a lock that breaks it as pinned with no hash, so it fails closed.
- **Image build.** `apps/tamma-elsa/scripts/fetch-shell-reader.sh` downloads the asset into `/opt/tamma/shell-reader/`, over HTTPS only. The build fails when either SHA-256 differs from the lock, when the archive's `tamma-shell-reader` is not a plain file, or when the URL is not exactly `https://github.com/Tam-ma/tamma-desktop/releases/download/<tag>/<file>.tar.gz`.
- **CI.** The `deploy-env-check` workflow runs the same script and `ci/test-shell-reader-lock.sh` on every pull request.
- **API start.** The lock is embedded in the API. The API checks the binary's SHA-256 against it before every start of the reader.

While no version is pinned, nothing is fetched and the API has no reader. A shell call is then graded as one action (`tool:shell_execute`), as before the reader.

## The protocol (`tamma-shell-reader/1`)

The API runs `tamma-shell-reader serve` as one long-lived process. The first shell call starts it; that call's budget starts once the ready line arrives.

- **Lines.** It reads one JSON object per line on stdin and answers one per line on stdout, in order.
- **Ready line.** At start it writes `{"ready":true,"protocol":1,"reader":"<version>"}`.
- **Environment.** It gets only `PATH` and `LANG`, so no secret of the API reaches it.
- **Read request.** `{"op":"read","id","tool":"Bash","command","context":{cwd,run_root,scratch_root,home_dir}}`.
- **Read answer.** `{"id","action_id","level":0-101,"parts":[…],"routing_kind"}`. `parts` holds Desktop's part decisions: program, subcommand, action, level, reason, what raised it, and the opaque cause (`unmodeled_shape`, `dynamic_evaluation` or `unknown_value_picks`). They are names only.
- **Error answer.** `{"id","error":"<code>"}`.

The `context` comes from the runner (1.23.0+). With each tool approval the hook sends the call's working folder, the workspace, the runner's temp folder and `HOME`, absolute folders only. The reader runs on the server and never sees the runner's disk. Any fact it can't establish takes Desktop's strictest value.

## How a reading grades the call

`ShellReadingGate` applies a reading in these steps:

1. **A policy refusal stands.** A shell call the tenant's policy turns off, limits to roles, or can't read is refused as before; the reading changes nothing.
2. **An ordinary command at or below the shell's level** (`shell.run`, below 101) stays the shell call, decided as before the reader. My call, for this first version: a reading only raises a call, and the tenant's shell setting stays the floor.
3. **Everything else becomes an effect.** That covers a reading above the shell's level, a reader that failed, and any of the reader's own actions, even at or below the shell's level:
   - `shell.opaque`, also used for Desktop's `unknown` and for every failure;
   - `shell.invalid`;
   - `shell.oversize`;
   - `fs.read.outside`;
   - `secret.read`, for Desktop's `fs.read.secrets`;
   - `shell.run`, for any other id, with Desktop's id recorded beside it.
4. **Its level** is the highest of the shell's level for the tenant, that action's level for the tenant, and the reading's level. Desktop's 101 is a person's at every dial, 100 included. A policy refusal of that action stands.
5. **A person's answer.** As an effect, a person's yes covers one call (a single-use grant) and is never remembered. A grant or a remembered answer for the shell never covers it.
6. **Break-glass** (a never-loaded policy run on shipped defaults) does not skip the reading. The decision keeps its break-glass state and is graded the same way.

## Failing closed

Once a reader is pinned, every failure makes the call `shell.opaque` at 101, a person's at every dial. The failures, with the code each records:

| Code | When |
|---|---|
| `missing` | the binary is not there |
| `hash_mismatch` | its SHA-256 is not the lock's |
| `lock_incomplete` | the lock has no binary hash for this platform, or a line breaks the lock's grammar |
| `start_failed`, `bad_start`, `start_timeout` | the process did not start, or gave no ready line within 3 s |
| `busy`, `timeout` | the reading took more than 100 ms, queueing included (`busy`: the wait used the budget, so nothing was sent and the process stays) |
| `exited`, `bad_answer` | the process stopped, or its answer is not the contract's |
| `reader_error` | the reader refused the command |

After a timeout or a bad answer the process is stopped, because its late answer would answer the next request. The next reading starts a fresh process. After a failed start, no new start is tried for 30 s, so a broken binary fails each call at once instead of slowly. A command over 256 KB is `shell.oversize` without being sent.

## Recorded

The runner channel's received event for each tool approval carries `reading`: the action, the level, the routing kind, the failure, and for each part the program, subcommand, action, level, the reader's reason (only when it is a plain name), what raised it and the opaque cause. It never carries the command.

## The commands Tamma can't read

`GET /api/actions/unread-shell?days=7` lists, for the caller's tenant, the shell commands the reader did not fully read in the last 1 to 30 days (7 by default). It is the SaaS form of Desktop's `scripts/unread-shell.py` (#584). Any member of the tenant can read it.

A shell decision is listed when:

- the reading, or any part of it, is `unknown`, `shell.invalid`, `shell.oversize`, `shell.opaque` or `shell.run`;
- a part is one of the reader's placeholders (`<unread>`, `<invalid>`, `<size>`, `<dynamic>`, `<grammar_rejected>`); or
- the reader failed (listed as `(the reader failed: <code>)`).

Decisions are grouped by shape: each part's program and subcommand, and for a listed part `=action(cause)`, where the cause is the opaque cause, else what raised the part, else the reader's reason. The records hold no command text, so the list shows names only.

The answer has `shellDecisions` (every read shell call in the window), `watched` (listed calls per action), `shapes` (action, shape, count, last seen) and `scanned`. The window is applied in the query, and the list reads at most the window's 10,000 most recent runner messages; `truncated` is true when the window held more. The route has the `ConfigRead` rate limit.

## What comes next

- The Orchestrator's model mapping an unclear reading to named actions (Desktop #587). The reader's `judge_prompt` and `judge_reply` operations keep the judging in Desktop's code.
- The server's own tool loop (`shell_execute` in the engine) still grades a shell call as one action: the reader runs in the API image only.
