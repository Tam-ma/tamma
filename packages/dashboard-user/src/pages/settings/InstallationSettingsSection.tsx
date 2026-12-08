/**
 * InstallationSettingsSection — part of /settings/platforms.
 *
 * Story 18-4 AC5. One form per GitHub App installation of the tenant:
 *   - Default branch: where runs start and pull requests go (blank = main).
 *   - Auto-run: whether Tamma picks up labelled issues on its own.
 *   - Trigger labels: the labels that mark an issue for Tamma (blank = tamma:auto).
 *
 * The page sits behind TenantAdminGuard; the server enforces owner/admin on save.
 */

import { useEffect, useState, type FormEvent, type JSX } from 'react';
import { ApiError } from '../../api/client';
import {
  getInstallationSettings,
  getOnboardingStatus,
  parseLabels,
  saveInstallationSettings,
  type InstallationSettings,
} from '../../api/onboarding';

const SAVE_ERRORS: Record<string, string> = {
  invalid_default_branch: 'That is not a valid branch name.',
  invalid_trigger_label: 'Labels must be 50 characters or fewer and cannot contain commas.',
  too_many_trigger_labels: 'Use 20 trigger labels or fewer.',
};

function saveErrorMessage(err: unknown): string {
  if (err instanceof ApiError) {
    const code = (err.body as { error?: string } | null)?.error;
    if (code !== undefined && code in SAVE_ERRORS) return SAVE_ERRORS[code]!;
    if (err.status === 403) return 'Only organization owners and admins can change these settings.';
  }
  return 'Could not save the settings. Try again.';
}

export function InstallationSettingsSection(): JSX.Element | null {
  const [installs, setInstalls] = useState<InstallationSettings[] | null>(null);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    let cancelled = false;
    void (async () => {
      try {
        const status = await getOnboardingStatus();
        const settings = await Promise.all(
          status.installations.map((i) => getInstallationSettings(i.installationId))
        );
        if (!cancelled) setInstalls(settings);
      } catch {
        if (!cancelled) setError('Could not load the GitHub App settings.');
      }
    })();
    return () => {
      cancelled = true;
    };
  }, []);

  if (error !== null) {
    return (
      <section className="mt-8">
        <div role="alert" className="p-4 bg-red-50 text-red-700 rounded text-sm">
          {error}
        </div>
      </section>
    );
  }
  if (installs === null || installs.length === 0) return null;

  return (
    <section className="mt-8" aria-labelledby="github-app-settings-heading">
      <h2 id="github-app-settings-heading" className="text-lg font-semibold text-gray-900">
        GitHub App settings
      </h2>
      <p className="mt-1 text-sm text-gray-600">
        How Tamma starts work in the repositories of each GitHub App installation.
      </p>
      <div className="mt-4 space-y-4">
        {installs.map((s) => (
          <InstallationSettingsForm key={s.installationId} initial={s} />
        ))}
      </div>
    </section>
  );
}

function InstallationSettingsForm({ initial }: { initial: InstallationSettings }): JSX.Element {
  const [branch, setBranch] = useState(initial.defaultBranch ?? '');
  const [autoRun, setAutoRun] = useState(initial.autoRun);
  const [labels, setLabels] = useState(initial.triggerLabels.join(', '));
  const [saving, setSaving] = useState(false);
  const [message, setMessage] = useState<{ kind: 'ok' | 'error'; text: string } | null>(null);

  const id = `install-${initial.installationId}`;

  async function onSubmit(e: FormEvent): Promise<void> {
    e.preventDefault();
    setSaving(true);
    setMessage(null);
    try {
      const saved = await saveInstallationSettings(initial.installationId, {
        defaultBranch: branch.trim() === '' ? null : branch.trim(),
        autoRun,
        triggerLabels: parseLabels(labels),
      });
      setBranch(saved.defaultBranch ?? '');
      setAutoRun(saved.autoRun);
      setLabels(saved.triggerLabels.join(', '));
      setMessage({ kind: 'ok', text: 'Saved.' });
    } catch (err) {
      setMessage({ kind: 'error', text: saveErrorMessage(err) });
    } finally {
      setSaving(false);
    }
  }

  return (
    <form
      onSubmit={(e) => void onSubmit(e)}
      className="p-4 bg-white border border-gray-200 rounded"
      aria-label={`Settings for ${initial.accountLogin}`}
    >
      <h3 className="text-sm font-medium text-gray-900">{initial.accountLogin}</h3>

      <div className="mt-3 grid gap-4 sm:grid-cols-2">
        <div>
          <label htmlFor={`${id}-branch`} className="block text-sm font-medium text-gray-700">
            Default branch
          </label>
          <input
            id={`${id}-branch`}
            type="text"
            value={branch}
            placeholder="main"
            onChange={(e) => setBranch(e.target.value)}
            className="mt-1 w-full rounded-md border border-gray-300 px-3 py-2 text-sm"
          />
          <p className="mt-1 text-xs text-gray-500">Runs start here and open pull requests against it.</p>
        </div>

        <div>
          <label htmlFor={`${id}-labels`} className="block text-sm font-medium text-gray-700">
            Trigger labels
          </label>
          <input
            id={`${id}-labels`}
            type="text"
            value={labels}
            placeholder="tamma:auto"
            onChange={(e) => setLabels(e.target.value)}
            className="mt-1 w-full rounded-md border border-gray-300 px-3 py-2 text-sm"
          />
          <p className="mt-1 text-xs text-gray-500">Comma-separated. Issues with one of these labels are picked up.</p>
        </div>
      </div>

      <div className="mt-4 flex items-center gap-2">
        <input
          id={`${id}-autorun`}
          type="checkbox"
          checked={autoRun}
          onChange={(e) => setAutoRun(e.target.checked)}
          className="h-4 w-4"
        />
        <label htmlFor={`${id}-autorun`} className="text-sm text-gray-700">
          Auto-run: pick up labelled issues without being asked
        </label>
      </div>

      <div className="mt-4 flex items-center gap-3">
        <button
          type="submit"
          disabled={saving}
          className="px-3 py-2 bg-blue-600 text-white rounded-md text-sm hover:bg-blue-700 disabled:opacity-50"
        >
          {saving ? 'Saving…' : 'Save'}
        </button>
        {message !== null && (
          <span
            role={message.kind === 'error' ? 'alert' : 'status'}
            className={message.kind === 'error' ? 'text-sm text-red-700' : 'text-sm text-green-700'}
          >
            {message.text}
          </span>
        )}
      </div>
    </form>
  );
}
