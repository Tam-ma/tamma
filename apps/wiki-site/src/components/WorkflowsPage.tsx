import { useEffect, useState } from 'react';
import { Link, useLocation } from 'react-router';
import { pageRoute, wikiOf, wikiTitles, type Wiki } from '../public-pages';

interface ManifestEntry {
  path: string;
  title: string;
  section: string;
  wiki: Wiki | null;
}

const intro: Record<Wiki, string> = {
  saas: 'The Elsa workflows of the hosted backend: how an issue is triaged, planned, built, tested, reviewed and merged, plus the tenant and platform jobs.',
  desktop: 'The Elsa workflows of the brain cell. The cell hands Tamma Desktop one step at a time; the computer runs it and posts a receipt.',
};

const overview: Record<Wiki, { text: string; label: string; to: string }> = {
  saas: { text: 'Elsa coordinates the steps and can pause a workflow while it waits for a decision.', label: 'View Architecture', to: '/saas/architecture' },
  desktop: { text: 'The brain cell model explains who decides the next step and what the computer sends back.', label: 'View the brain cell model', to: '/desktop/brain-cell-model' },
};

interface WorkflowCard {
  name: string;
  slug: string;
  description: string;
  icon: string;
}

interface DatasetWorkflow {
  id: string;
  inventoryId?: string;
  name: string;
  description: string;
  wikiPage?: string | null;
}

export default function WorkflowsPage() {
  const wiki = wikiOf(useLocation().pathname) ?? 'saas';
  const [workflows, setWorkflows] = useState<WorkflowCard[]>([]);
  const [loading, setLoading] = useState(true);

  useEffect(() => {
    document.title = `${wikiTitles[wiki]} Workflows \u2014 Tamma Docs`;
    Promise.all([
      fetch('/content/manifest.json').then(async (r) => r.json() as Promise<ManifestEntry[]>),
      fetch('/workflows.json')
        .then(async (r) => (r.ok ? ((await r.json()) as { workflows: DatasetWorkflow[] }) : null))
        .catch(() => null),
    ])
      .then(([data, dataset]) => {
        // Index generated metadata by wiki slug for richer descriptions.
        const descByRoute = new Map<string, string>();
        for (const w of dataset?.workflows ?? []) {
          if (w.wikiPage && w.description) descByRoute.set(pageRoute(w.wikiPage), w.description);
        }

        const workflowEntries = data.filter((e) => e.section === 'Workflows' && e.wiki === wiki);
        const cards: WorkflowCard[] = workflowEntries.map((entry) => {
          const name = entry.title.replace(/^Workflow:\s*/, '');
          return {
            name,
            slug: entry.path,
            description: descByRoute.get(entry.path) || name,
            icon: 'M13 10V3L4 14h7v7l9-11h-7z',
          };
        });

        // Sort alphabetically
        cards.sort((a, b) => a.name.localeCompare(b.name));
        setWorkflows(cards);
        setLoading(false);
      })
      .catch(() => setLoading(false));
  }, [wiki]);

  if (loading) {
    return (
      <div className="space-y-6">
        <div className="animate-pulse">
          <div className="h-8 bg-zinc-800/50 rounded w-48 mb-2" />
          <div className="h-4 bg-zinc-800/30 rounded w-96 mb-8" />
          <div className="grid grid-cols-1 sm:grid-cols-2 gap-4">
            {Array.from({ length: 6 }).map((_, i) => (
              <div key={i} className="h-32 bg-zinc-900/50 rounded-xl border border-zinc-800" />
            ))}
          </div>
        </div>
      </div>
    );
  }

  return (
    <div className="space-y-10">
      {/* Header */}
      <div>
        <div className="flex items-center gap-2 text-sm text-zinc-500 mb-4">
          <Link to="/" className="hover:text-zinc-300 transition-colors">Home</Link>
          <svg className="w-3.5 h-3.5" fill="none" viewBox="0 0 24 24" stroke="currentColor" strokeWidth={2}>
            <path strokeLinecap="round" strokeLinejoin="round" d="M9 5l7 7-7 7" />
          </svg>
          <Link to={`/${wiki}`} className="hover:text-zinc-300 transition-colors">{wikiTitles[wiki]}</Link>
          <svg className="w-3.5 h-3.5" fill="none" viewBox="0 0 24 24" stroke="currentColor" strokeWidth={2}>
            <path strokeLinecap="round" strokeLinejoin="round" d="M9 5l7 7-7 7" />
          </svg>
          <span className="text-zinc-400">Workflows</span>
        </div>
        <h1 className="text-3xl font-bold text-white tracking-tight">{wikiTitles[wiki]} workflows</h1>
        <p className="mt-2 text-zinc-400 text-[15px] leading-relaxed max-w-2xl">
          {intro[wiki]}
        </p>
      </div>

      {/* Workflow grid */}
      <div className="grid grid-cols-1 sm:grid-cols-2 gap-3">
        {workflows.map((workflow) => (
          <Link
            key={workflow.slug}
            to={workflow.slug}
            className="group block bg-zinc-900/50 border border-zinc-800 rounded-xl p-5 hover:border-zinc-700 hover:bg-zinc-900/80 transition-all"
          >
            <div className="flex items-start gap-3.5">
              <div className="w-9 h-9 rounded-lg bg-blue-500/10 border border-blue-500/20 flex items-center justify-center shrink-0 mt-0.5">
                <svg className="w-4.5 h-4.5 text-blue-400" fill="none" viewBox="0 0 24 24" stroke="currentColor" strokeWidth={1.5}>
                  <path strokeLinecap="round" strokeLinejoin="round" d={workflow.icon} />
                </svg>
              </div>
              <div className="min-w-0">
                <h3 className="text-[15px] font-medium text-zinc-200 group-hover:text-white transition-colors mb-1.5">
                  {workflow.name}
                </h3>
                <p className="text-[13px] text-zinc-500 leading-relaxed line-clamp-2">
                  {workflow.description}
                </p>
              </div>
            </div>
          </Link>
        ))}
      </div>

      {/* Architecture note */}
      <div className="bg-zinc-900/30 border border-zinc-800/60 rounded-xl p-5">
        <h3 className="text-sm font-medium text-zinc-300 mb-2">How these workflows run</h3>
        <p className="text-[13px] text-zinc-500 leading-relaxed">
          {overview[wiki].text}
        </p>
        <Link
          to={overview[wiki].to}
          className="inline-flex items-center gap-1.5 mt-3 text-[13px] text-blue-400 hover:text-blue-300 transition-colors"
        >
          {overview[wiki].label}
          <svg className="w-3.5 h-3.5" fill="none" viewBox="0 0 24 24" stroke="currentColor" strokeWidth={2}>
            <path strokeLinecap="round" strokeLinejoin="round" d="M9 5l7 7-7 7" />
          </svg>
        </Link>
      </div>
    </div>
  );
}
