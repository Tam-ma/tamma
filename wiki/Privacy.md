# Privacy

> Draft pending legal review. Items in `{{BRACES}}` are owner decisions still to be made.

The privacy policy is at **[tamma.dev/privacy](https://tamma.dev/privacy)**. It is the single policy for Tamma Desktop, Tamma AI, desktop.tamma.dev, tamma.dev and this wiki. The terms are at [tamma.dev/terms](https://tamma.dev/terms) and the sub-processor list at [tamma.dev/subprocessors](https://tamma.dev/subprocessors).

Tamma SaaS (the hosted service for teams) is not offered yet. It will get its own terms and privacy notice before it opens.

## In short

- **Controller:** Hamza Labs, {{CONTROLLER_ADDRESS}}. Privacy contact: {{PRIVACY_EMAIL}}.
- **Your code stays on your computer.** Tamma Desktop calls AI providers directly from your machine, with your own accounts and keys. There is no Tamma AI key.
- **Tamma AI** (optional) receives only:
  - the request title, summary and labels;
  - pass/fail results;
  - fingerprints and sizes;
  - short step labels and failure reasons;
  - the list of configured tools and models;
  - the autonomy setting;
  - the device name.

  It never receives code.
- **No tracking.** No analytics, advertising or tracking cookies, and no mailing list. Fonts are self-hosted.
- **No sale or sharing** of personal information. Global Privacy Control is honoured.
- **16+ only.**

## Retention schedule

| Data | Where | Kept for |
|---|---|---|
| Account, devices, plan | desktop.tamma.dev (Cloudflare D1) | Until the account is deleted (deletion is immediate) |
| Sign-in links, sessions, device codes | desktop.tamma.dev | Until expiry (minutes to 30 days), then deleted by the hourly cron |
| Deletion jobs (opaque ids only) | desktop.tamma.dev | Until the off-site clean-up (Tamma AI, Stripe) succeeds |
| Database recovery copies | Cloudflare D1 Time Travel | Up to 30 days |
| Tamma AI run data | Tamma AI Lite / cells | 48 hours |
| Relay messages | Relay | At most 24 hours (receipts up to 7 days) |
| Service logs | Cloudflare, Tamma AI servers | {{LOG_RETENTION}} |
| Billing and invoices | Stripe | {{BILLING_RETENTION}} (tax law) |

## Your rights, self-service

On [desktop.tamma.dev/account](https://desktop.tamma.dev/account):

- **Download my data:** a JSON export of everything desktop.tamma.dev holds about you.
- **Delete my account:** this immediately deletes your account, email, name, sign-in methods, sessions, devices and plan, and signs you out. It also revokes your devices on Tamma AI, erases what Tamma AI holds for your seat, and deletes your Stripe customer (which cancels any subscription). If Tamma AI or Stripe is briefly unavailable, the step is retried automatically.

## Privacy requests

For anything you can't do yourself (access, correction, deletion, portability, objection), email **{{PRIVACY_EMAIL}}**.

How we handle a request:

1. **Log it** in the private request register: date received, request type and a reference. Store no copy of the person's data in the register.
2. **Verify the person.** Usually we reply from the email on the account. Ask for nothing more than needed. For an authorised agent, ask for proof of authority.
3. **Answer within one month** (GDPR) or **45 days** (California). If the request is complex, tell the person before the deadline that it will take up to two more months (GDPR) or 45 more days (California), and why.
4. **Act on it:**
   - access/portability: send the JSON export, plus anything held elsewhere (e.g. Stripe invoices on request);
   - deletion: run "Delete my account" on the person's behalf and confirm the erasure job finished;
   - correction: fix the record.
5. **Close the entry** with the date and outcome. Keep the register entry for 3 years as proof of compliance, with no personal data beyond the reference.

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

<!-- LEGAL REVIEW: confirm notification thresholds and the lead authority once the controller's establishment is fixed. -->
