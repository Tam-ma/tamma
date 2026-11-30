import { Routes, Route } from 'react-router';
import Layout from './components/Layout';
import MarkdownPage from './components/MarkdownPage';
import HomePage from './components/HomePage';
import WorkflowsPage from './components/WorkflowsPage';
import WorkflowDetailPage from './components/WorkflowDetailPage';
import WorkflowMapPage from './components/WorkflowMapPage';

export default function App() {
  return (
    <Routes>
      {/* Immersive, full-bleed subway/transit map view — rendered OUTSIDE the
          wiki <Layout> chrome (no sidebar/header) so the page is only the
          diagram + the floating popup. */}
      <Route path="workflows/:slug/map" element={<WorkflowMapPage />} />

      <Route element={<Layout />}>
        <Route index element={<HomePage />} />
        <Route path="contributing" element={<MarkdownPage path="contributing.md" />} />
        <Route path="workflows" element={<WorkflowsPage />} />
        <Route path="workflows/:slug" element={<WorkflowDetailPage />} />
        <Route path="*" element={<MarkdownPage />} />
      </Route>
    </Routes>
  );
}
