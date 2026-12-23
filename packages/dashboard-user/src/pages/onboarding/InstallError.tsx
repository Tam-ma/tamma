/**
 * InstallError — /onboarding/error (Story 45-2 AC3).
 *
 * The GitHub App was not connected. The API (Endpoints/GitHubEndpoints.cs —
 * Callback, and the install link) redirects here with `?reason=<code>`, and
 * with `&installation_id=<id>` when trying again can help.
 */

import type { JSX } from 'react';
import { Link, useSearchParams } from 'react-router-dom';
import { connectInstallationPath } from './github-app';

const EXPLANATIONS: Record<string, string> = {
  link_expired:
    'The install link has expired or was already used. If the app is installed on GitHub, you can connect it to your organization now.',
  not_confirmed:
    'GitHub has not confirmed that you installed the app. If you just installed it, try again in a moment, signed in to Tamma with the same GitHub account. Otherwise ask the person who installed it to connect it.',
  linked_elsewhere:
    'This installation is already connected to another organization. To connect it here, uninstall the app on GitHub, then install it again from Tamma.',
  no_active_tenant:
    'You need an organization before you can connect GitHub. Create one, or accept an invitation to one, and then connect GitHub.',
  not_allowed: 'Only an owner or admin of your organization can connect GitHub. Ask one of them to do it.',
};

export function InstallError(): JSX.Element {
  const [params] = useSearchParams();
  const reason = params.get('reason');
  const explanation = reason !== null && Object.hasOwn(EXPLANATIONS, reason) ? EXPLANATIONS[reason] : undefined;
  const retry = connectInstallationPath(params.get('installation_id'));
  const primary = 'border border-transparent px-4 py-2 text-sm font-medium text-on-action bg-action rounded-md';
  const secondary = 'px-4 py-2 text-sm font-medium text-gray-700 border border-gray-300 rounded-md';

  return (
    <div className="max-w-md mx-auto mt-16 p-6 bg-white rounded-lg shadow-sm border border-gray-200 text-center">
      <p className="text-4xl mb-3" aria-hidden="true">
        &#9888;
      </p>
      <h1 className="text-lg font-medium text-gray-900">GitHub is not connected</h1>
      <p className="mt-2 text-sm text-gray-500">
        {explanation ?? (
          <>
            The installation could not be completed
            {reason !== null && reason !== '' ? (
              <>
                {' '}
                (reason: <span className="font-mono">{reason}</span>)
              </>
            ) : null}
            . You can try connecting the platform again.
          </>
        )}
      </p>
      <div className="mt-4 flex flex-wrap justify-center gap-2">
        {retry !== null && (
          <a href={retry} className={primary}>
            {reason === 'link_expired' ? 'Connect it now' : 'Try again'}
          </a>
        )}
        {reason === 'not_allowed' ? (
          <Link to="/" className={primary}>
            Back to Tamma
          </Link>
        ) : reason === 'no_active_tenant' ? (
          <Link to="/settings/organization" className={primary}>
            Go to organizations
          </Link>
        ) : (
          <Link to="/onboarding/platforms" className={retry === null ? primary : secondary}>
            Back to platform setup
          </Link>
        )}
      </div>
    </div>
  );
}
