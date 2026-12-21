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
it had none and the links had to work in dark.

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

## Keep doing

Read a linked record through the same code as the answer that cites it, so the rules can't drift.

## Open

The dark theme turns the colour scales around for every page. Eight pages were looked at in dark,
most of them with little data.
