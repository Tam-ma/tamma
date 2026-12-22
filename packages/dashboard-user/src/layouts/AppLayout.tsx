/**
 * AppLayout — shell for authenticated routes. Sidebar + top bar + content.
 *
 * Minimal for story 18-5 shell; the full nav / org switcher / notification
 * bell land in later story-18-5 sub-tasks (see impl plan steps 5–9).
 *
 * Story 45-2 AC6 — the sidebar links ONLY to routes that exist. The former
 * /repos, /runs and /settings entries were copies of the ADMIN app's routes
 * (packages/dashboard/src/router.tsx); no such pages have ever existed here,
 * so the links are REMOVED, not routed to the 404. AppLayout.test.tsx pins
 * every sidebar target against App.tsx's ROUTE_PATHS so a copied link fails
 * CI instead of shipping.
 *
 * Renders `children` when given (the auth-aware 404 uses this to draw inside
 * the shell), otherwise the routed <Outlet />.
 */

import { Link, Outlet, useLocation } from 'react-router-dom';
import { useAuth } from '../hooks/useAuth';
import { ProviderHealthControl } from '../components/provider-health/ProviderHealthControl';

import type { JSX, ReactNode } from 'react';

/** The sidebar. `also`: other pages that belong to the entry (every path here is pinned in ROUTE_PATHS). */
const NAV: Array<{ to: string; label: string; also?: string[] }> = [
  { to: '/', label: 'Dashboard' },
  { to: '/chat', label: 'Chat', also: ['/sources'] },
  { to: '/tasks', label: 'Tasks' },
  { to: '/task-graph', label: 'Task graph' },
  { to: '/alerts', label: 'Alerts', also: ['/settings/alerts'] },
  { to: '/logs', label: 'Logs' },
  { to: '/settings/platforms', label: 'Platforms', also: ['/onboarding'] },
  { to: '/settings/models', label: 'Models' },
  { to: '/settings/billing', label: 'Billing' },
  { to: '/settings/organization', label: 'Organization' },
  { to: '/settings/profile', label: 'Profile' },
  { to: '/settings/api-keys', label: 'API keys' },
];

const isUnder = (pathname: string, page: string): boolean => pathname === page || pathname.startsWith(`${page}/`);

export function AppLayout({ children }: { children?: ReactNode }): JSX.Element {
  const { user, logout } = useAuth();
  const { pathname } = useLocation();

  return (
    <div className="min-h-screen flex bg-gray-50">
      <aside className="w-56 bg-white border-r border-gray-200 p-4">
        <div className="font-bold text-gray-900 mb-6">Tamma</div>
        <nav className="flex flex-col gap-1 text-sm">
          {NAV.map(({ to, label, also }) => {
            const current = to === '/' ? pathname === '/' : [to, ...(also ?? [])].some((p) => isUnder(pathname, p));
            return (
              <Link
                key={to}
                to={to}
                aria-current={current ? 'page' : undefined}
                className={`px-2 py-1.5 rounded border-s-2 ${
                  current
                    ? 'bg-gray-100 border-indigo-600 font-semibold text-gray-900'
                    : 'border-transparent text-gray-700 hover:bg-gray-100'
                }`}
              >
                {label}
              </Link>
            );
          })}
        </nav>
      </aside>

      <main className="flex-1 flex flex-col">
        <header className="h-12 bg-white border-b border-gray-200 flex items-center justify-end px-4 text-sm">
          {/* Port of tamma-desktop #630: one provider-health control. */}
          <ProviderHealthControl />
          <span className="text-gray-600 mr-3">{user?.email}</span>
          <button
            type="button"
            onClick={() => {
              void logout();
            }}
            className="text-gray-700 hover:text-gray-900"
          >
            Sign out
          </button>
        </header>
        <div className="flex-1 p-6">{children ?? <Outlet />}</div>
      </main>
    </div>
  );
}
