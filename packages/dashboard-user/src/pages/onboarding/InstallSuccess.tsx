/**
 * InstallSuccess — /onboarding/success (Story 45-2 AC3).
 *
 * Terminal state of the GitHub App install flow. The API's install callback
 * (Endpoints/GitHubEndpoints.cs — Callback) redirects here with:
 *   - no query params, when the installation was linked to the caller's
 *     tenant, or
 *   - `?orphan=1&installation_id=<id>` when the install completed without a
 *     Tamma session (Marketplace-first install): it is not linked yet, and
 *     the person who installed it connects it from here.
 * That is the complete redirect contract — nothing else is appended.
 *
 * A linked install continues to the guided first run (Story 18-4 AC6).
 */

import type { JSX } from 'react';
import { Link, useSearchParams } from 'react-router-dom';
import { FirstRunStep } from './FirstRunStep';
import { connectInstallationPath } from './github-app';

export function InstallSuccess(): JSX.Element {
  const [params] = useSearchParams();
  const orphan = params.get('orphan') === '1';
  const connect = orphan ? connectInstallationPath(params.get('installation_id')) : null;

  return (
    <div className="max-w-md mx-auto mt-16 p-6 bg-white rounded-lg shadow-sm border border-gray-200 text-center">
      <p className="text-4xl mb-3" aria-hidden="true">
        &#10003;
      </p>
      <h1 className="text-lg font-medium text-gray-900">GitHub App installed</h1>
      {orphan ? (
        <p className="mt-2 text-sm text-gray-500">
          It is not connected to an organization yet. If you installed it, connect it to your
          organization now. You need to be an owner or admin there.
        </p>
      ) : (
        <p className="mt-2 text-sm text-gray-500">
          The installation is linked to your organization. You can review connected platforms and
          repositories now.
        </p>
      )}
      {connect !== null ? (
        <a
          href={connect}
          className="mt-4 inline-block px-4 py-2 text-sm font-medium text-on-action bg-action rounded-md"
        >
          Connect to your organization
        </a>
      ) : (
        <Link
          to="/settings/platforms"
          className="mt-4 inline-block px-4 py-2 text-sm font-medium text-on-action bg-action rounded-md"
        >
          View connected platforms
        </Link>
      )}
      {!orphan && <FirstRunStep />}
    </div>
  );
}
