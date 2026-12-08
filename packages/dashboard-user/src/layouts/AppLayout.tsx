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

import { Link, Outlet } from 'react-router-dom';
import { useAuth } from '../hooks/useAuth';
import { ProviderHealthControl } from '../components/provider-health/ProviderHealthControl';

import type { JSX, ReactNode } from 'react';

export function AppLayout({ children }: { children?: ReactNode }): JSX.Element {
  const { user, logout } = useAuth();

  return (
    <div className="min-h-screen flex bg-gray-50">
      <aside className="w-56 bg-white border-r border-gray-200 p-4">
        <div className="font-bold text-gray-900 mb-6">Tamma</div>
        <nav className="flex flex-col gap-1 text-sm">
          <Link to="/" className="px-2 py-1.5 rounded hover:bg-gray-100">
            Dashboard
          </Link>
          {/* Story 39-19 — Orchestrator Chat & Task View (pinned in ROUTE_PATHS). */}
          <Link to="/chat" className="px-2 py-1.5 rounded hover:bg-gray-100">
            Chat
          </Link>
          <Link to="/tasks" className="px-2 py-1.5 rounded hover:bg-gray-100">
            Tasks
          </Link>
          <Link to="/task-graph" className="px-2 py-1.5 rounded hover:bg-gray-100">
            Task graph
          </Link>
          <Link to="/alerts" className="px-2 py-1.5 rounded hover:bg-gray-100">
            Alerts
          </Link>
          <Link to="/logs" className="px-2 py-1.5 rounded hover:bg-gray-100">
            Logs
          </Link>
          <Link to="/settings/platforms" className="px-2 py-1.5 rounded hover:bg-gray-100">
            Platforms
          </Link>
          {/* Story 46-3 — tenant model settings (route pinned in ROUTE_PATHS). */}
          <Link to="/settings/models" className="px-2 py-1.5 rounded hover:bg-gray-100">
            Models
          </Link>
          <Link to="/settings/billing" className="px-2 py-1.5 rounded hover:bg-gray-100">
            Billing
          </Link>
          {/* Issue #438 — account settings (routes pinned in ROUTE_PATHS). */}
          <Link to="/settings/organization" className="px-2 py-1.5 rounded hover:bg-gray-100">
            Organization
          </Link>
          <Link to="/settings/profile" className="px-2 py-1.5 rounded hover:bg-gray-100">
            Profile
          </Link>
          <Link to="/settings/api-keys" className="px-2 py-1.5 rounded hover:bg-gray-100">
            API keys
          </Link>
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
