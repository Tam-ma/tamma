/**
 * InstallError tests (Story 45-2 AC3). The redirect contract was read from
 * GitHubEndpoints.Callback: failures carry ?reason=<code> (the router
 * service's ErrorReason, or the literal "server_error").
 */

import { describe, it, expect, afterEach } from 'vitest';
import { render, screen, cleanup } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { InstallError } from './InstallError';

function renderPage(url: string): void {
  render(
    <MemoryRouter initialEntries={[url]}>
      <InstallError />
    </MemoryRouter>,
  );
}

afterEach(() => cleanup());

describe('InstallError', () => {
  it('shows the failure with its reason code and links back to platform setup', () => {
    renderPage('/onboarding/error?reason=server_error');

    expect(screen.getByText(/github is not connected/i)).toBeInTheDocument();
    expect(screen.getByText('server_error')).toBeInTheDocument();
    expect(screen.getByRole('link', { name: /back to platform setup/i })).toHaveAttribute(
      'href',
      '/onboarding/platforms',
    );
  });

  it.each([
    ['link_expired', /expired or was already used/i, /connect it now/i],
    ['not_confirmed', /has not confirmed that you installed/i, /try again/i],
  ])('%s explains itself and offers to connect the installation', (reason, text, button) => {
    renderPage(`/onboarding/error?reason=${reason}&installation_id=77`);
    expect(screen.getByText(text)).toBeInTheDocument();
    expect(screen.getByRole('link', { name: button })).toHaveAttribute(
      'href',
      '/api/v1/onboarding/install-github?installation_id=77',
    );
  });

  it.each([
    ['linked_elsewhere', /uninstall the app on GitHub/i],
    ['not_allowed', /only an owner or admin/i],
  ])('%s says what to do and offers no retry', (reason, text) => {
    renderPage(`/onboarding/error?reason=${reason}`);
    expect(screen.getByText(text)).toBeInTheDocument();
    expect(screen.getAllByRole('link')).toHaveLength(1);
  });

  it('tells a person without an organization to ask for an invitation', () => {
    renderPage('/onboarding/error?reason=no_active_tenant');
    expect(screen.getByText(/ask an owner or admin of the organization for an invitation/i)).toBeInTheDocument();
    expect(screen.queryByText(/create/i)).not.toBeInTheDocument();
    expect(screen.queryByText(/no_active_tenant/)).not.toBeInTheDocument();
    expect(screen.getAllByRole('link')).toHaveLength(1);
    expect(screen.getByRole('link', { name: /back to tamma/i })).toHaveAttribute('href', '/');
  });

  it('ignores an installation number that is not a number', () => {
    renderPage('/onboarding/error?reason=link_expired&installation_id=7%26x');
    expect(screen.queryByRole('link', { name: /connect it now/i })).not.toBeInTheDocument();
  });

  it('renders without a reason too', () => {
    renderPage('/onboarding/error');
    expect(screen.getByText(/github is not connected/i)).toBeInTheDocument();
  });
});
