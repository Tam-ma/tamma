/** Starts the GitHub App install: the API sends the browser on to GitHub with a signed state. */
export const GITHUB_APP_INSTALL_PATH = '/api/v1/onboarding/install-github';

/**
 * Connects an installation that exists but is not linked yet, without visiting GitHub again.
 * Null when the address holds no usable installation number.
 */
export function connectInstallationPath(installationId: string | null): string | null {
  return installationId !== null && /^\d+$/.test(installationId)
    ? `${GITHUB_APP_INSTALL_PATH}?installation_id=${installationId}`
    : null;
}
