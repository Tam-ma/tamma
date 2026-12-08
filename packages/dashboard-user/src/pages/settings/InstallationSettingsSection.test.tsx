import { describe, it, expect, beforeEach, vi } from 'vitest';
import { render, screen, waitFor, fireEvent } from '@testing-library/react';
import { InstallationSettingsSection } from './InstallationSettingsSection';
import { parseLabels } from '../../api/onboarding';

function jsonResponse(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'content-type': 'application/json' },
  });
}

const STATUS = {
  emailVerified: true,
  hasOrg: true,
  tenantId: 't1',
  hasInstallation: true,
  installationCount: 1,
  hasFirstRun: true,
  installations: [
    { installationId: 42, accountLogin: 'acme', accountType: 'Organization', suspended: false, repoCount: 1, repos: [] },
  ],
};

const SETTINGS = {
  installationId: 42,
  accountLogin: 'acme',
  defaultBranch: 'develop',
  autoRun: true,
  triggerLabels: ['tamma', 'ready'],
};

type Route = (init?: RequestInit) => Response;

function stubFetch(routes: Record<string, Route>) {
  const calls: { url: string; init: RequestInit | undefined }[] = [];
  globalThis.fetch = vi.fn((input: RequestInfo | URL, init?: RequestInit) => {
    const url = String(input);
    calls.push({ url, init });
    const method = init?.method ?? 'GET';
    const key = Object.keys(routes).find((k) => k === `${method} ${new URL(url, 'http://x').pathname}`);
    return Promise.resolve(key ? routes[key]!(init) : jsonResponse({ error: 'not found' }, 404));
  }) as typeof fetch;
  return calls;
}

describe('InstallationSettingsSection', () => {
  beforeEach(() => vi.restoreAllMocks());

  it('shows each installation with its saved settings', async () => {
    stubFetch({
      'GET /api/v1/onboarding/status': () => jsonResponse(STATUS),
      'GET /api/v1/onboarding/installations/42/settings': () => jsonResponse(SETTINGS),
    });

    render(<InstallationSettingsSection />);

    expect(await screen.findByRole('heading', { name: 'GitHub App settings' })).toBeInTheDocument();
    expect(screen.getByLabelText('Default branch')).toHaveValue('develop');
    expect(screen.getByLabelText('Trigger labels')).toHaveValue('tamma, ready');
    expect(screen.getByRole('checkbox')).toBeChecked();
  });

  it('saves the edited settings', async () => {
    const calls = stubFetch({
      'GET /api/v1/onboarding/status': () => jsonResponse(STATUS),
      'GET /api/v1/onboarding/installations/42/settings': () => jsonResponse(SETTINGS),
      'PUT /api/v1/onboarding/installations/42/settings': (init) => {
        const body = JSON.parse(String(init?.body)) as Record<string, unknown>;
        return jsonResponse({ ...SETTINGS, ...body });
      },
    });

    render(<InstallationSettingsSection />);
    const branch = await screen.findByLabelText('Default branch');
    fireEvent.change(branch, { target: { value: ' main ' } });
    fireEvent.change(screen.getByLabelText('Trigger labels'), { target: { value: 'go, , later' } });
    fireEvent.click(screen.getByRole('checkbox'));
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));

    expect(await screen.findByText('Saved.')).toBeInTheDocument();
    const put = calls.find((c) => c.init?.method === 'PUT')!;
    expect(JSON.parse(String(put.init!.body))).toEqual({
      defaultBranch: 'main',
      autoRun: false,
      triggerLabels: ['go', 'later'],
    });
  });

  it('sends a blank branch as null', async () => {
    const calls = stubFetch({
      'GET /api/v1/onboarding/status': () => jsonResponse(STATUS),
      'GET /api/v1/onboarding/installations/42/settings': () => jsonResponse(SETTINGS),
      'PUT /api/v1/onboarding/installations/42/settings': () =>
        jsonResponse({ ...SETTINGS, defaultBranch: null }),
    });

    render(<InstallationSettingsSection />);
    fireEvent.change(await screen.findByLabelText('Default branch'), { target: { value: '  ' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));

    await screen.findByText('Saved.');
    const put = calls.find((c) => c.init?.method === 'PUT')!;
    expect(JSON.parse(String(put.init!.body)).defaultBranch).toBeNull();
    expect(screen.getByLabelText('Default branch')).toHaveValue('');
  });

  it('explains a rejected branch name', async () => {
    stubFetch({
      'GET /api/v1/onboarding/status': () => jsonResponse(STATUS),
      'GET /api/v1/onboarding/installations/42/settings': () => jsonResponse(SETTINGS),
      'PUT /api/v1/onboarding/installations/42/settings': () =>
        jsonResponse({ error: 'invalid_default_branch' }, 400),
    });

    render(<InstallationSettingsSection />);
    fireEvent.change(await screen.findByLabelText('Default branch'), { target: { value: 'a..b' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));

    expect(await screen.findByRole('alert')).toHaveTextContent('That is not a valid branch name.');
  });

  it('explains a 403 for members', async () => {
    stubFetch({
      'GET /api/v1/onboarding/status': () => jsonResponse(STATUS),
      'GET /api/v1/onboarding/installations/42/settings': () => jsonResponse(SETTINGS),
      'PUT /api/v1/onboarding/installations/42/settings': () => jsonResponse({}, 403),
    });

    render(<InstallationSettingsSection />);
    fireEvent.click(await screen.findByRole('button', { name: 'Save' }));

    expect(await screen.findByRole('alert')).toHaveTextContent(/owners and admins/);
  });

  it('renders nothing without a GitHub App installation', async () => {
    const calls = stubFetch({
      'GET /api/v1/onboarding/status': () => jsonResponse({ ...STATUS, installations: [] }),
    });

    const { container } = render(<InstallationSettingsSection />);

    await waitFor(() => expect(calls.length).toBe(1));
    expect(container).toBeEmptyDOMElement();
  });

  it('parseLabels trims and drops blanks', () => {
    expect(parseLabels(' a, b ,,c ,')).toEqual(['a', 'b', 'c']);
    expect(parseLabels('')).toEqual([]);
  });
});
