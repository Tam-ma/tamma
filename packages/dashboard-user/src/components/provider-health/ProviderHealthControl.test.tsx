/**
 * Port of tamma-desktop #630: one provider-health control in the top bar. A
 * green check with no number when every provider can take work; otherwise a
 * warning with the count. Its list shows each provider with its own icon.
 */

import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, waitFor, fireEvent, cleanup } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { ProviderHealthControl } from './ProviderHealthControl';
import { ApiError } from '../../api/client';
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
    expect(button.textContent).toBe('✓AI providers ready');
    expect(screen.queryByTestId('provider-health-count')).toBeNull();
  });

  it('says so, without a check, when no provider has run yet', async () => {
    fetchProviderHealth.mockResolvedValue([]);
    renderControl();
    const button = await screen.findByRole('button', { name: /no provider has run yet/i });
    expect(button.textContent).toBe('No AI provider used yet');
  });

  it('counts the providers that cannot take work and lists each with its problem', async () => {
    fetchProviderHealth.mockResolvedValue([
      row('anthropic', { problem: { kind: 'out_of_usage', fallback: 'openai', until: null, since: '2026-12-07T10:00:00Z' } }),
      row('google', { state: 'Open', circuitOpenUntil: new Date(Date.now() + 300_000).toISOString() }),
      row('openai'),
      row('zai', { problem: { kind: 'needs_key', fallback: null, until: null, since: '2026-12-07T10:00:00Z' } }),
    ]);
    renderControl();
    const button = await screen.findByRole('button', { name: /3 providers can't take work/i });
    expect(screen.getByTestId('provider-health-count').textContent).toBe('3');
    expect(button.textContent).toBe("⚠3 AI providers can't work");

    fireEvent.click(button);
    const dialog = screen.getByRole('dialog', { name: 'Provider health' });
    expect(dialog.textContent).toContain('Out of usage, no reset time given; work moved to openai');
    expect(dialog.textContent).toContain('Key refused');
    expect(dialog.textContent).toContain('Not responding until');
    expect(dialog.textContent).toContain('Ready');
    expect(screen.getByRole('link', { name: 'Provider settings' }).getAttribute('href')).toBe('/settings/models');
  });

  it('says when out-of-usage ends when the provider said so', async () => {
    const until = new Date(Date.now() + 86_400_000).toISOString();
    fetchProviderHealth.mockResolvedValue([
      row('anthropic', { problem: { kind: 'out_of_usage', fallback: null, until, since: '2026-12-07T10:00:00Z' } }),
    ]);
    renderControl();
    fireEvent.click(await screen.findByRole('button', { name: /1 provider can't take work/i }));
    const text = screen.getByRole('dialog', { name: 'Provider health' }).textContent ?? '';
    expect(text).toContain('Out of usage until');
    expect(text).not.toContain('no reset time');
  });

  it('shows a billing refusal as its own state, counted as an issue', async () => {
    fetchProviderHealth.mockResolvedValue([
      row('anthropic', { problem: { kind: 'payment_due', fallback: null, until: null, since: '2026-12-07T10:00:00Z' } }),
      row('openai', { problem: { kind: 'subscription_unusable', fallback: null, until: null, since: '2026-12-07T10:00:00Z' } }),
    ]);
    renderControl();
    const button = await screen.findByRole('button', { name: /2 providers can't take work/i });
    fireEvent.click(button);
    const dialog = screen.getByRole('dialog', { name: 'Provider health' });
    expect(dialog.textContent).toContain('Payment past due');
    expect(dialog.textContent).toContain("Subscription can't be used");
    expect(dialog.textContent).not.toContain('Ready');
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

  it('shows a breaker past its cooldown as trying again, not as an issue', async () => {
    fetchProviderHealth.mockResolvedValue([
      row('google', {
        state: 'HalfOpen',
        circuitOpenUntil: '2020-01-01T00:00:00Z',
        problem: { kind: 'not_responding', fallback: 'openai', until: '2020-01-01T00:00:00Z', since: '2020-01-01T00:00:00Z' },
      }),
    ]);
    renderControl();
    const button = await screen.findByRole('button', { name: /every provider can take work/i });
    fireEvent.click(button);
    const text = screen.getByRole('dialog').textContent ?? '';
    expect(text).toContain('Trying again');
    expect(text).not.toContain('until');
  });

  it('a click elsewhere closes the list and leaves focus where it went', async () => {
    fetchProviderHealth.mockResolvedValue([row('anthropic')]);
    render(
      <MemoryRouter>
        <ProviderHealthControl />
        <input aria-label="elsewhere" />
      </MemoryRouter>,
    );
    const button = await screen.findByRole('button', { name: /provider health/i });
    fireEvent.click(button);
    const other = screen.getByLabelText('elsewhere');
    other.focus();
    fireEvent.mouseDown(other);
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(document.activeElement).toBe(other);
  });

  it('is hidden when the caller may not read provider health', async () => {
    fetchProviderHealth.mockRejectedValue(new ApiError(403, 'forbidden', null));
    renderControl();
    await waitFor(() => expect(fetchProviderHealth).toHaveBeenCalled());
    expect(screen.queryByRole('button', { name: /provider health/i })).toBeNull();
  });
});
