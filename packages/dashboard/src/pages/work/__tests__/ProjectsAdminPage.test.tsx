// @vitest-environment jsdom
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router-dom';
import { ProjectsAdminPage } from '../ProjectsAdminPage.js';
import {
  trackerApi,
  TrackerApiError,
  type ProjectResponse,
} from '../../../services/tracker/tracker-api-client.js';
import { useTrackerStore } from '../../../stores/tracker/store.js';

const PROJECT: ProjectResponse = {
  id: 'p-1',
  key: 'SHOP',
  name: 'Example shop',
  description: null,
  repositoryId: null,
  estimateScale: 'not_used',
  nextNumber: 1,
  archivedAt: null,
  createdByUserId: null,
  createdAt: '2026-11-01T00:00:00Z',
  updatedAt: '2026-11-01T00:00:00Z',
  version: 3,
  automationMode: 'off',
};

describe('ProjectsAdminPage', () => {
  beforeEach(() => useTrackerStore.getState().reset());
  afterEach(() => vi.restoreAllMocks());

  it('shows the latest version after a conflict, so the next try can succeed', async () => {
    const user = userEvent.setup();
    vi.spyOn(trackerApi, 'listProjects')
      .mockResolvedValueOnce([PROJECT])
      .mockResolvedValue([{ ...PROJECT, name: 'Renamed shop', version: 4 }]);
    const patch = vi
      .spyOn(trackerApi, 'patchProject')
      .mockRejectedValueOnce(
        new TrackerApiError(409, 'raw text', {
          error: 'raw text',
          code: 'TRACKER.CONCURRENCY_CONFLICT',
        }),
      )
      .mockResolvedValue({ ...PROJECT, version: 5 });
    render(
      <MemoryRouter>
        <ProjectsAdminPage />
      </MemoryRouter>,
    );

    await user.click(await screen.findByRole('button', { name: 'Archive' }));

    expect(await screen.findByText('Renamed shop')).toBeInTheDocument();
    expect(await screen.findByText(/The latest version is shown now/)).toBeInTheDocument();
    expect(screen.queryByText('raw text')).not.toBeInTheDocument();

    await user.click(screen.getByRole('button', { name: 'Archive' }));
    await waitFor(() => expect(patch).toHaveBeenLastCalledWith('p-1', { archived: true }, 4));
  });
});
