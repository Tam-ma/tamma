---
schema: 1
kind: pr
pr: 787
title: Make the sources in status answers links the person can open
date: 2026-12-21
session: a09c577e-d7d9-47ce-bfcc-48ce0c136780
agent: claude-code
---

## What happened

Status answers in the SaaS chat cited their sources as plain text, mostly API addresses a member
can't open in a browser (#779). Event, document, run and work-item sources now open a dashboard
page, `/sources/{kind}/{id}`, which reads the record again with the answer's own per-person
checks. The chat links only safe web addresses. The customer dashboard got a dark theme, because
it had none and the links had to work in dark. A look at the pictures then sent it back: answers
showed codes, the source page was a dead end, and dark had near-white buttons and no mark for the
current page.

## What we learned

- Making text clickable was the small part. The addresses had to lead somewhere a plain member
  may go, and that page must repeat the access checks: a link is not a permission.
- A hidden record and a missing one must look the same, or the page tells people what exists.
- Documents were checked against the repository named in the question, not their own.
- A test that decodes an address itself does not prove the route does. ASP.NET Core leaves an
  encoded slash in a route value, so run ids with a slash were not found until review caught it.
- The answer cites decided approvals, but the inbox lists only pending ones. Check each kind of
  link against the state the record is really in.
- `Tamma.Api.Tests` starts Postgres containers for the whole project, so nothing in it runs
  without Docker. A temporary project that links the needed test files runs them.
- Turning a colour scale around breaks every place that used its dark end as a filled surface:
  `bg-gray-900` became near-white. Filled surfaces need a colour named for their job (`action`).
- A page can pass its tests and still be useless to the reader. Full-window pictures with
  realistic data found what tests did not: codes, raw seconds, white borders, no way back.

- "Read now" and "changed" are two different times. A live record's read time, shown as its last
  change, made a task untouched for weeks look fresh.
- Redact first, reword second: putting spaces in `sk_live_…` hides it from the pattern that would
  have caught it. A field's stored name can be the only sign that its value is a credential.
- Reading one item by id needs the same visibility rule as the list. The tracker checked only the
  tenant there, so any link opened items the list hid.
- Before a rule covers more reads, look for its known gaps. The list hid items from their own assignee,
  and the same rule on single items would have locked them out.
- Made-up data must have the API's real shape. The pictures showed run names where the API sent ids.

## Keep doing

Read a linked record through the same code as the answer that cites it, so the rules can't drift.

## Open

The sign-in, onboarding and invite pages and the dialogs were not photographed in dark. The tracker's subtree and
board reads, and its writes by id, still check only the tenant.
