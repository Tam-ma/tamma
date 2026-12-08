/**
 * Port of tamma-desktop #630: one provider-health control in the top bar. A
 * green check with no number when every provider can take work; otherwise a
 * warning with the count. Its list shows each provider with its own icon.
 */

import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, waitFor, fireEvent, cleanup } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { ProviderHealthControl } from './ProviderHealthControl';
import type { ProviderHealthRow } from '../../api/providerHealth';

const fetchProviderHealth = vi.fn<() => Promise<ProviderHealthRow[]>>();
vi.mock('../../api/providerHealth', async (importOriginal) => ({
  ...(await importOriginal<typeof import('../../api/providerHealth')>()),
  fetchProviderHealth: () => fetchProviderHealth(),
}));

function row(providerKey: string, extra: Partial<ProviderHealthRow> = {}): ProviderHealthRow {
  return {
    providerKey,
    state: 'Closed',
    failureCount: 0,
    lastSuccess: null,
    lastFailure: null,
    circuitOpenUntil: null,
    problem: null,
    ...extra,
  };
}

function renderControl(): void {
  render(
    <MemoryRouter>
      <ProviderHealthControl />
    </MemoryRouter>,
  );
}

afterEach(() => {
  cleanup();
  fetchProviderHealth.mockReset();
});

describe('ProviderHealthControl', () => {
  it('shows a check and no number when every provider can take work', async () => {
    fetchProviderHealth.mockResolvedValue([row('anthropic'), row('openai')]);
    renderControl();
    const button = await screen.findByRole('button', { name: /every provider can take work/i });
    expect(button.textContent).toBe('✓');
    expect(screen.queryByTestId('provider-health-count')).toBeNull();
  });

  it('counts the providers that cannot take work and lists each with its problem', async () => {
    fetchProviderHealth.mockResolvedValue([
      row('anthropic', { problem: { kind: 'out_of_usage', fallback: 'openai', until: null, since: '2026-12-07T10:00:00Z' } }),
      row('google', { state: 'Open', circuitOpenUntil: '2026-12-07T10:05:00Z' }),
      row('openai'),
      row('zai', { problem: { kind: 'needs_key', fallback: null, until: null, since: '2026-12-07T10:00:00Z' } }),
    ]);
    renderControl();
    const button = await screen.findByRole('button', { name: /3 providers can't take work/i });
    expect(screen.getByTestId('provider-health-count').textContent).toBe('3');

    fireEvent.click(button);
    const dialog = screen.getByRole('dialog', { name: 'Provider health' });
    expect(dialog.textContent).toContain('Out of usage; work moved to openai');
    expect(dialog.textContent).toContain('Key refused');
    expect(dialog.textContent).toContain('Not responding until');
    expect(dialog.textContent).toContain('Ready');
    expect(screen.getByRole('link', { name: 'Provider settings' }).getAttribute('href')).toBe('/settings/models');
  });

  it('closes on Escape and gives focus back to the control', async () => {
    fetchProviderHealth.mockResolvedValue([row('anthropic')]);
    renderControl();
    const button = await screen.findByRole('button', { name: /provider health/i });
    fireEvent.click(button);
    expect(screen.getByRole('dialog')).toBeTruthy();
    fireEvent.keyDown(document, { key: 'Escape' });
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(document.activeElement).toBe(button);
  });

  it('is hidden when the list cannot be read', async () => {
    fetchProviderHealth.mockRejectedValue(new Error('403'));
    renderControl();
    await waitFor(() => expect(fetchProviderHealth).toHaveBeenCalled());
    expect(screen.queryByRole('button', { name: /provider health/i })).toBeNull();
  });
});
