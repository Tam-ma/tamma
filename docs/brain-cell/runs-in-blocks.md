# Runs in the form `blocks.v1`, for whoever runs the server

A run in this form stands in tables of its own and is no workflow instance. Elsa Studio doesn't show it. The form is switched off (`piece` 0) until it is switched on in the settings of a cell.

## The tables

A Desktop cell in which the form is switched on makes them when it starts, once, in the schema `Elsa` of the pool's database. If they are there, nothing is changed. With `piece` 0 a cell makes none and only looks whether another one has made them. It publishes and withdraws nothing in them and says nothing about which flow can be started; what its own index withdraws counts for it all the same.

| Table | What stands in it |
|---|---|
| `tamma_brain_block_runs` | one row for each run: person, computer, flow, version, hash, number, block, end, counters, reports, state |
| `tamma_brain_block_run_notes` | one row for each run: the person and a hash over the whole record |
| `tamma_brain_block_run_ends` | the end of a run that was damaged when its person ended it |
| `tamma_brain_block_flows` | the definition of each version |
| `tamma_brain_block_flow_marks` | the hash of each version and whether it is withdrawn |
| `tamma_brain_block_flow_withdrawn` | the versions that are withdrawn |
| `tamma_brain_block_flow_openings` | whether each flow can be started, since when, and which index said so |
| `tamma_brain_block_erased` | for an hour after an account was deleted: a hash of the person and the moment |

A backup needs all eight. The view `tamma_brain_open_block_runs` has the id of each run whose record has no end. It can't play the reports of a run, so it doesn't see every open one; see below.

No run is removed by time. It goes only when its person's account is deleted. An engine that doesn't know the tables leaves them as they are, so the way back to it and forward again loses no run.

## An account is deleted

The runs of the person, their notes and their separate ends go in one write, and the row in `tamma_brain_block_erased` is written with it, also if there was no run and if the answer is `seat_erase_not_complete`. For 60 minutes from then on:

- a start for this person is answered with 503 and nothing is stored, at every cell. A message from before may take that long to arrive. Whoever makes the same account anew within the hour waits for the rest of it.
- `write-note` is refused for a run of this person (`account_deleted`). That also counts after a deletion that was not complete: put the note right after the hour, or before deleting the account again.

Deleting it again counts the 60 minutes anew. Every start and every deletion takes away the rows that are older, whoever they are of; on a server that nobody uses the last ones stay until then.

A deletion waits up to five seconds for starts of the same person that are being saved. If they take longer, nothing in blocks is deleted, no row is written, and the answer is `seat_erase_not_complete`: ask again. A start that comes while a deletion is running gets 503. Starts of other people wait for neither.

## Switching it on

Raising the piece needs no step of its own for the tables: the cell makes them when it starts with it. Whether its role may do that can be asked before, with the form still switched off: `may_make_tables` in the answer below. If it is `false`, let the role make tables in the schema `Elsa` first.

## Switching it off

Once a run in this form was begun in production, the cell's piece (`TAMMA_BRAIN_CELL_BLOCKS_PIECE`) is never lowered: an open run would be answered with `not_built_yet` and wait until it is turned up again. Nothing is lost by that and its person can still end it, but nobody can work on it. To stop new runs, use the gateway's switch or the switch of the flow in the index; runs that are there go on then.

## Before a deploy or a move

Count the open runs here **and** those of the other form (`/workflows/open` lists only the others):

- `GET /internal/brain/v1/health?open_runs=1` has `blocks`: `piece`, `tables` (`ready`, `absent` or `unclear`), `open_runs` and `unclear_flows`. `open_runs` is `null` if nobody can tell. That is not zero.
- If the cell doesn't know the tables to be there, it looks for this question, also with `piece` 0. `absent` with `open_runs` 0 is only said when that look has just found none. Then there is also `may_make_tables`: whether the cell's role may make them, or `null` if that can't be told.
- Without `?open_runs=1` nobody counts, because the plain question is asked again and again, and there is no `open_runs` in the answer. **A missing `open_runs` means "not asked", never zero.**
- After `null`, ask a few more times: after a restart the count goes on where it stopped. **If it stays `null`, the move or deploy stops.** It is never treated as zero.
- A cell counts once at a time. Whoever asks meanwhile gets the result of the count that is running, so the number can be up to three seconds old. **First close the way for new runs, then wait five seconds, then ask**; otherwise the count may have begun before the last run did.

**A move or a deploy reads `open_runs`, not the view alone.** A damaged run can say in its record that it has ended although its note, its reports or its definition don't agree. Its person still has it in the list and can still end it, so `open_runs` and `blocks check` count it. The view `tamma_brain_open_block_runs` only sees that there is an end and leaves it out. The view is good for a look into a database without a cell, such as a backup that was read back; there 0 means "none without an end" and not "none open".

`open_runs` looks into each run. A cell remembers which ones it has found whole and over, by the hashes of record, note and definition as they are stored now, and looks again if one of them changes. After a start with many ended runs the first answer may therefore be `null`. The database still hashes every record for each count, so the time keeps growing slowly with the number of runs.

## The log

Each message leaves one line: run id, message, number, result, flow, version, block, and the end or the code of the refusal. The state is never in it.

## What a new version may not exceed

These rules are looked at when a version is published. One that is published already goes on as it is.

- **Its title** has at most 256 characters and no control character (a new line, a tab).
- **Its biggest message:** a `start` or a `report` has at most 32,768 bytes, as the app sends it and written plainly.
- **Its biggest answer with a block** has at most 786,432 bytes, as the cell writes it: the block, the parts, settings and texts it uses, the whole state, its ends and its counters.

The sizes are worked out from what the flow declares, with the longest value of each input and field and the longest ids, version and number there are. There is no limit on how many inputs or fields a flow has. The refusal names the flow, the block and both sizes. An app may send at most 262,144 bytes in one message. A cell takes 1,024 bytes more for a `start` and a `report`, because the gateway adds who asks and what they may.

**How many versions there are:** at most 4,096 are stored in this form, all flows together, and the withdrawn ones count too. One more is refused when a cell takes it from the signed store: the log says so with the number, the version is in `unclear_flows`, and its flow gets no new run until it is put right, because an older version never takes the place of a newer one. Runs that are there and the other flows go on. A withdrawal is never refused, and `withdrawn_versions` in the list of flows names only versions that are stored, so it is never longer. Where more are stored already, only new versions are refused.

## A flow that can be started from now on

When a flow gets its first version in this form, or its switch is turned on again, new runs of it begin five minutes later; until then a start is answered with 503 and the list shows the version with `available: false`. The moment is kept once for all cells, by the database's clock. A next version has no such pause, and runs that are there are answered as always. The pause has to be longer than a start can be under way, so with the form switched on `TAMMA_BRAIN_CELL_MAX_SKEW_SECONDS` may be at most 30, which is the default, and a cell gives up a start after 60 seconds.

## A run in the other form while the tables can't be used

Both forms use the same kind of run id, so the other form's start asks the tables whether a run in blocks has it.

- There are no tables: the id is free. The cell asks anew for each start, because another cell may have made them.
- The tables are there and can't be read within two seconds: the start is answered with 503 `instance_unavailable` and begins nothing. The app sends the same again.

The same id is kept to one form within a tenant: if two tenants begin with one id in the two forms at the same moment, both runs are there, and each person reaches only their own.

## The list of flows while the tables can't be used

An app that asks for this form gets `blocks_v1_workflows` and `withdrawn_versions` together. With the form switched on, both are left out while the tables can't be read or aren't there, and never sent empty: the gateway then answers that app with 503. With the form switched off, and for an app that doesn't ask, the list is as always.

## Something is damaged

The signed flow store says what is published, and the tables follow it at every look. If something contradicts itself, a cell never guesses: the run is answered with 500 and no code, and a flow gets no new run. A stored `form_version` that isn't a text counts as damaged too. If something goes wrong on the way, for example the database can't be reached, that is no damaged run: the answer is 503 `instance_unavailable`, and the same message can be sent again. Both are in the log; the flow is in `unclear_flows` too. If only the tables and the store differ, a start is answered with 503 until the next look at the store has brought them together. Damage in one flow stops new runs of that flow only, also if it is the moment since when it can be started.

A cell whose flows are all in this form is ready as long as one version of them can run. One that is withdrawn doesn't count, wherever that stands: in the index, on its mark or in the list.

```
dotnet Tamma.ElsaServer.dll blocks check
dotnet Tamma.ElsaServer.dll blocks write-mark <flow> <version> <flow file>
dotnet Tamma.ElsaServer.dll blocks write-note <run id>
```

They use the cell's own connection string, make no tables, and say ids, versions and codes only. The exit code is 0 if all is well or it was written, 1 if something is damaged or the write was refused, and 2 if the tables can't be used or the command isn't known.

- **A definition is lost.** Nothing to do: the next look at the store puts back exactly the same one. A run on it goes on then.
- **A mark is lost or wrong.** `write-mark` with the published flow file. It is refused if the definition in the table has another content than the file (`other_content`), if it is lost (`definition_lost`), or if a whole run on this version says otherwise (`a_run_says_otherwise`). If the mark or the list says that the version is withdrawn, it is withdrawn afterwards in both: no repair takes a withdrawal back.
- **A record is damaged.** Put the record right from the backup, then `write-note`. It is refused unless the run is whole after it (`record_lost`, `record_damaged`). If the person ended the run meanwhile, it stays ended. The note that is there is a witness, and nothing is written against it:
  - `note_names_another_person`: the note is another person's than the record.
  - `note_proves_another_end`: the note was written about this very record with another end, for example a cancelled one.
  - `note_proves_another_version`: the note was written about this very record on another version, with the same end or another one.
  - `too_much_to_compare`: there are so many versions and ends, and the record is so big, that not all of them could be tried. A deletion of an account waits meanwhile, so the comparison ends after a fixed amount of work. Whether the note proves something isn't known, and it stays.
  - `account_being_deleted`, `account_deleted`: see above. `record_changed`: somebody changed the record meanwhile, so ask again.

  There is no way to force it. Put the record right as the note says, then it is written. If the note is lost, or its hash fits no such record, it proves nothing: then **the backup has to prove whose the run is and how it ended** before you write the note.
- **An account can't be deleted completely.** The answer is `seat_erase_not_complete`, and the log names each run id of which nobody can tell whose it is. Put these runs right, then delete the account again.
