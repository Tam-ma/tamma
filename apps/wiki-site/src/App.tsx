import { Routes, Route, Navigate, useLocation } from 'react-router';
import Layout from './components/Layout';
import MarkdownPage from './components/MarkdownPage';
import HomePage from './components/HomePage';
import WorkflowsPage from './components/WorkflowsPage';
import WorkflowDetailPage from './components/WorkflowDetailPage';
import WorkflowMapPage from './components/WorkflowMapPage';
import { legacyRedirect, wikis } from './public-pages';

/** Markdown pages, plus redirects for URLs from before the SaaS/Desktop split. */
function ContentPage() {
  const { pathname, search, hash } = useLocation();
  const moved = legacyRedirect(pathname);
  if (moved) return <Navigate to={moved + search + hash} replace />;
  return <MarkdownPage />;
}

export default function App() {
  return (
    <Routes>
      {/* Immersive, full-bleed subway/transit map view — rendered OUTSIDE the
          wiki <Layout> chrome (no sidebar/header) so the page is only the
          diagram + the floating popup. */}
      {wikis.map((wiki) => (
        <Route key={wiki} path={`${wiki}/workflows/:slug/map`} element={<WorkflowMapPage />} />
      ))}

      <Route element={<Layout />}>
        <Route index element={<HomePage />} />
        <Route path="contributing" element={<MarkdownPage path="contributing.md" />} />
        {wikis.map((wiki) => (
          <Route key={wiki} path={`${wiki}/workflows`} element={<WorkflowsPage />} />
        ))}
        {wikis.map((wiki) => (
          <Route key={wiki} path={`${wiki}/workflows/:slug`} element={<WorkflowDetailPage />} />
        ))}
        <Route path="*" element={<ContentPage />} />
      </Route>
    </Routes>
  );
}
