# Wiki sources

These Markdown files are the source of [wiki.tamma.dev](https://wiki.tamma.dev). The site app is `apps/wiki-site`.

## Layout

| Folder | Wiki | Route |
|--------|------|-------|
| `saas/` | The hosted backend (C# Elsa workflows, API, tenancy) | `/saas/...` |
| `desktop/` | Tamma Desktop and the brain cell | `/desktop/...` |
| top level | Shared pages: `Home`, `Roadmap`, `Contributing` | `/`, `/roadmap`, `/contributing` |

Inside a wiki, `Workflow-X.md` is served at `/<wiki>/workflows/x` and `Epics/Epic-N-X.md` at `/<wiki>/epics/n-x`. Each wiki's `Workflows.md` is the workflow inventory; the site renders it as the workflow list and map.

URLs from before the split (`/architecture`, `/workflows/merge`, `/epics/...`) redirect to the SaaS wiki. `/workflows/testing` and `/workflows/triage` redirect to `testing-pipeline` and `issue-triage`.

## Publishing

Only pages listed in `apps/wiki-site/src/public-pages.ts` are published. Add a page there after it has been reviewed.

```bash
pnpm --filter @tamma/wiki-site build   # sync content, check links, build
pnpm --filter @tamma/wiki-site test
```

The build fails when a published page links to a page that does not exist, or when a published workflow page has no parsed graph.

## Writing workflow pages

Check every claim against the C# source. Use plain English and short sentences. Reference code as `path:line`; a bare line number points into the page's own source file. Say who starts the workflow ("No in-repo caller" when nothing does) and list known gaps. Never put secrets or tenant data in a page.
