# Privacy requests and data breaches (operator runbook)

Internal procedure behind the public [Privacy](../../wiki/Privacy.md) page. Items in `{{BRACES}}` are owner decisions still to be made.

## Privacy requests

For anything you can't do yourself (access, correction, deletion, portability, objection), email **{{PRIVACY_EMAIL}}**.

How we handle a request:

1. **Log it** in the private request register: date received, request type and a reference. Store no copy of the person's data in the register.
2. **Acknowledge it within 10 business days** (required in California for requests to know, delete or correct). Say how we will verify them and when to expect an answer.
3. **Verify the person.** Usually we reply from the email on the account. Ask for nothing more than needed. For an authorised agent, ask for proof of authority.
4. **Answer within one month** (GDPR) or **45 days** (California). If the request is complex, tell the person before the deadline that it will take up to two more months (GDPR) or 45 more days (California), and why.
5. **Act on it.** An admin (listed in `ADMIN_EMAILS` on desktop.tamma.dev) uses the operator endpoints described in that repo's `docs/DEPLOY.md`. Call them from the browser console while signed in on `/admin`; the CSRF token is the page's hidden `csrf_token` field, sent as the `x-csrf-token` header (DEPLOY.md has the snippet):
   - access/portability: `POST /api/v1/admin/privacy/export` with the person's email gives the same JSON as their own "Download my data". Add anything held elsewhere, for example Stripe invoices on request;
   - deletion: `POST /api/v1/admin/privacy/delete` with the email typed twice does the same as their own "Delete my account". Then check that no `ERASURE.JOB.STUCK` log appears for it;
   - correction: there is no endpoint. Fix the row with `wrangler d1 execute` and note it in the register.
6. **Close the entry** with the date and outcome. We keep register entries for 3 years on purpose, longer than the 24 months California requires, as proof of compliance. They hold no personal data beyond the reference.

Requests are free. If we refuse a request, say why and tell the person they can complain to a data protection authority.

## Data breach runbook (72 hours)

A personal data breach is any security incident that leads to personal data being lost, changed, disclosed or accessed without permission. Examples are a leaked database dump, a leaked token, or a mis-sent email.

**Hour 0: contain.**
- Stop the leak: revoke keys and tokens, rotate secrets, take the affected endpoint offline, delete public copies (artifacts, gists, buckets).
- Keep evidence: logs, timestamps, what was exposed. Do not delete logs you need for the investigation.
- Open a private incident record. Start the clock from the moment we became **aware**.

**Within 24 hours: assess.**
- What data is involved? Which people, and roughly how many? Which countries?
- Is there a risk to people's rights and freedoms? Consider:
  - Is the data sensitive?
  - Is it encrypted?
  - Who got it?
  - Can it be used for fraud or phishing?
- Decide on notification and write the reasons in the incident record. Every breach is recorded, even ones we don't notify.

**Within 72 hours: notify the authority** (unless the breach is unlikely to result in any risk).
- Lead authority: {{SUPERVISORY_AUTHORITY}}. For UK users: the ICO (ico.org.uk).
- Include:
  - the nature of the breach, the categories and approximate numbers of people and records;
  - the contact point ({{PRIVACY_EMAIL}});
  - the likely consequences;
  - the measures taken or proposed.
- If not everything is known yet, notify anyway and send the rest in phases.

**Without undue delay: tell the people affected** if there is a **high** risk to them. Use plain language and say:
- what happened;
- what data was involved;
- what we did;
- what they should do (for example, change a password or watch for phishing);
- who to contact.

California: if unencrypted personal information as defined in Cal. Civ. Code §1798.82 was acquired, notify affected California residents in the most expedient time possible. If more than 500 residents are affected, also notify the California Attorney General.

**Afterwards:**
- Write a short post-mortem: cause, fix, and what changes so it doesn't happen again.
- Update this runbook if the process didn't work.
