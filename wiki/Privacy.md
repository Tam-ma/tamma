# Privacy

> Draft pending legal review. Items in `{{BRACES}}` are owner decisions still to be made.

The privacy policy is at **[tamma.dev/privacy](https://tamma.dev/privacy)**. It is the single policy for Tamma Desktop, Tamma AI, desktop.tamma.dev, tamma.dev and this wiki. The terms are at [tamma.dev/terms](https://tamma.dev/terms) and the sub-processor list at [tamma.dev/subprocessors](https://tamma.dev/subprocessors).

Tamma SaaS (the hosted service for teams) is not offered yet. It will get its own terms and privacy notice before it opens.

## In short

- **Controller:** Hamza Labs, {{CONTROLLER_ADDRESS}}. Privacy contact: {{PRIVACY_EMAIL}}.
- **Your code stays on your computer.** Tamma Desktop calls AI providers directly from your machine, with your own accounts and keys. There is no Tamma AI key.
- **Tamma AI** (optional) receives only:
  - your request: what you type or paste (first 256 characters as the title, up to 4,000 more as the summary, plus labels). Before sending, the app replaces recognisable credentials (such as API keys and tokens) with `[REDACTED]`, always replaces your own home folder with `~`, and removes other people's user names from home-folder paths it recognises. A scheduled Tamma AI run sends its stored request again each time it starts;
  - pass/fail results of tests, lint and review;
  - the type, SHA-256 fingerprint and size of what each step produced;
  - short step labels and reason codes from a fixed list;
  - random identifiers: the device id, its signing public key and fingerprint, request and run ids, and the playbook name;
  - the exact time of each request (replay protection);
  - the app version;
  - the device name (`Tamma Desktop` unless renamed from the command line).

  Tamma AI never reads your code or files. It never receives your repository, files, diffs, the output of your AI tools or your computer's name. Anything you type or paste into a request, including file paths, is sent with it after the clean-up described above.
- **Phone relay (Saqr, optional):** messages are end-to-end encrypted; the relay can't read them. It sees random routing ids (computer, devices, commands, messages), key fingerprints, message sizes, timing and type, and connection times. If abuse limits are on, it uses the IP address only as their key; it doesn't log or store it. If phone notifications are set up, it also holds an opaque wake code and a push endpoint reference. Offline messages are kept at most 24 hours; receipts up to 24 hours (expiry/refusal receipts at most 7 days); the paired-device list while you use the relay; unpaired device ids move to a revocation list (newest 256 per computer). Runs on Cloudflare.
- **Other services the app contacts directly** (not our sub-processors):
  - GitHub Releases, for update checks and downloads (on request or from the tray menu; sees your IP address and standard request details such as the updater's version);
  - the Agent Client Protocol registry (`cdn.agentclientprotocol.com`), for the public agent catalog, when Settings opens and at most every 6 hours (sees your IP address). The app only shows install commands; it doesn't download agents;
  - issue trackers and Git hosts you connect (GitHub, GitLab, Codeberg, Linear) and AI provider sign-in pages, with your own credentials;
  - TypeSafe (`api.typesafe.ai`), only if you turn on experimental Fast decisions with your own key. Off by default; needs your consent and your own key. It receives only abstract fields from fixed lists, never code, commands, paths, issue text or messages; "Check key" (usable before consent) sends only the key. Under your own agreement with TypeSafe and its terms.
- **Network addresses:** Cloudflare and Hetzner see your IP address to deliver traffic and limit abuse. It isn't stored with your account. The phone relay doesn't log it.
- **No tracking.** No analytics, advertising or tracking cookies, and no mailing list. Fonts are self-hosted.
- **No sale or sharing** of personal information. Global Privacy Control is honoured.
- **16+ only.**

## Retention schedule

| Data | Where | Kept for |
|---|---|---|
| Account, devices, plan | desktop.tamma.dev (Cloudflare D1) | Until the account is deleted (deletion is immediate) |
| Sign-in links, sessions, device codes | desktop.tamma.dev | Until expiry (minutes to 30 days), then deleted by the hourly cron within about 25 hours. A sign-in link's row holds the email until then |
| Deletion jobs (opaque ids only) | desktop.tamma.dev | Until the off-site clean-up (Tamma AI, Stripe) succeeds. Retried hourly, then daily after about 7 days, and flagged to an operator if it keeps failing |
| Database recovery copies | Cloudflare D1 Time Travel | Up to 30 days |
| Encrypted nightly backups of the Hetzner stores (Elsa cell databases, gateway Redis) | Cloudflare R2 (EU jurisdiction), encrypted on the server before upload | About 30 days after each backup. Used to recover from a failure and to test restores. After any restore, every seat erasure made since the backup is replayed before traffic reopens (from the erasure log below) |
| Erasure log (opaque tenant and seat ids plus the erase time; no name or email) | Cloudflare Workers KV (global network; KV has no EU-only setting) | 30 days (KV TTL), matching the backup window, so a restore can replay the erasures |
| Tamma AI run data | Tamma AI Lite / cells | Deleted within 48 hours of the run's last activity (Lite: DO alarm; cells: 30-minute sweep), and never more than 7 days after the run starts. A run that waits for your answer is kept until you answer or cancel it. Both limits then count from your answer; a cancelled run is deleted by the usual limits. Copies in encrypted backups expire with the backup |
| Tamma AI account records (device ids and public keys, revoked-device records, tenant-to-cell pins) | Tamma AI gateway (Redis) / Lite | No fixed expiry by design (live account data). Erased on account deletion; revoked-device records are kept until then so a revoked key can't come back. Copies in encrypted backups expire with the backup, and erasures are replayed after any restore |
| Relay messages | Relay | At most 24 hours (receipts up to 7 days) |
| Service logs | Tamma AI servers (Hetzner) | About 30 days (journald `MaxRetentionSec=30day`, Docker log rotation plus a daily age clean-up, old syslog/auth.log removed). desktop.tamma.dev, Tamma AI Lite, the relay and the websites keep no per-request logs (Workers invocation logs off). Cloudflare and Hetzner (including its load balancer) keep their own network and security logs under their own retention |
| Billing and invoices | Stripe | {{BILLING_RETENTION}} (tax law) |

## Your rights, self-service

On [desktop.tamma.dev/account](https://desktop.tamma.dev/account):

- **Download my data:** a JSON export of everything desktop.tamma.dev holds about you.
- **Delete my account:** this immediately deletes your account, email, name, sign-in methods, sessions, devices and plan, and signs you out. It also revokes your devices on Tamma AI and erases its device records, and deletes your Stripe customer (which cancels any subscription). Tamma AI run data is erased as part of the deletion, and anything left is deleted automatically within 48 hours; copies in encrypted backups are deleted when the backups expire, about 30 days after each backup is taken. If we ever restore the Tamma AI servers from a backup, every account deletion made since that backup is repeated before the service is used again; for this, a record of each deletion (random ids and the time only) is kept for 30 days. If Tamma AI or Stripe is briefly unavailable, the step is retried automatically.

## Privacy requests

For anything you can't do yourself (access, correction, deletion, portability, objection), email **{{PRIVACY_EMAIL}}**. We acknowledge requests within 10 business days and answer within one month (GDPR) or 45 days (California); if a request is complex we tell you before the deadline that it will take longer, and why. We verify your identity by replying from the email on your account and ask for nothing more than needed. Requests are free. If we refuse a request, we say why, and you can complain to a data protection authority.

## Data breaches

If a breach puts your personal data at risk, we notify the data protection authority within 72 hours of becoming aware of it, and tell you directly, without undue delay, if the risk to you is high.
