/**
 * ApiKeysPage — /settings/api-keys (issue #438).
 *
 * Personal API keys for the signed-in user in the active organization,
 * ported from the admin app's MyApiKeysPage onto the member-safe
 * /api/v1/me/keys routes. The raw key is shown once after creation and
 * kept only in component state until dismissed.
 */

import { useCallback, useEffect, useState, type FormEvent, type JSX } from 'react';
import {
  createMyApiKey,
  errorMessage,
  listMyApiKeys,
  revokeMyApiKey,
  type ApiKeyEntry,
} from '../../api/account';
import { When } from '../../lib/When';

const MAX_LABEL = 100;

export function ApiKeysPage(): JSX.Element {
  const [keys, setKeys] = useState<ApiKeyEntry[]>([]);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [label, setLabel] = useState('');
  const [creating, setCreating] = useState(false);
  const [createdKey, setCreatedKey] = useState<string | null>(null);
  const [copyFailed, setCopyFailed] = useState(false);
  const [revokingId, setRevokingId] = useState<string | null>(null);

  const load = useCallback(async () => {
    try {
      const list = await listMyApiKeys();
      setKeys(list.filter((k) => k.revokedAt === null));
      setError(null);
    } catch (err) {
      setError(errorMessage(err, 'Failed to load API keys'));
    } finally {
      setLoading(false);
    }
  }, []);

  useEffect(() => {
    void load();
  }, [load]);

  async function handleCreate(e: FormEvent): Promise<void> {
    e.preventDefault();
    const trimmed = label.trim();
    if (trimmed.length === 0) return;
    setCreating(true);
    try {
      const created = await createMyApiKey(trimmed);
      setCreatedKey(created.key);
      setCopyFailed(false);
      setLabel('');
      await load();
    } catch (err) {
      setError(errorMessage(err, 'Failed to create API key'));
    } finally {
      setCreating(false);
    }
  }

  async function handleRevoke(key: ApiKeyEntry): Promise<void> {
    if (!globalThis.confirm(`Revoke "${key.label ?? key.keyPrefix}"? Requests using it will stop working.`)) return;
    setRevokingId(key.id);
    try {
      await revokeMyApiKey(key.id);
      await load();
    } catch (err) {
      setError(errorMessage(err, 'Failed to revoke API key'));
    } finally {
      setRevokingId(null);
    }
  }

  return (
    <div className="max-w-3xl">
      <h1 className="text-2xl font-semibold text-gray-900 mb-2">API keys</h1>
      <p className="text-sm text-gray-600 mb-6">
        Personal keys for scripts and CI that call the Tamma API as you. A key can read dashboard
        data and workflow status in this organization; it cannot change anything. You don't need
        one to use this dashboard.
      </p>

      {error !== null ? (
        <div role="alert" className="mb-4 p-3 text-sm text-red-700 bg-red-50 border border-red-200 rounded-md">
          {error}
        </div>
      ) : null}

      {createdKey !== null ? (
        <div className="mb-4 p-3 text-sm text-green-800 bg-green-50 border border-green-200 rounded-md">
          <div className="font-medium mb-1">Key created. Copy it now — it won't be shown again.</div>
          <code className="block p-2 bg-white rounded border text-xs break-all">{createdKey}</code>
          <div className="mt-2 flex gap-3">
            <button
              type="button"
              onClick={() => {
                const clip = globalThis.navigator.clipboard as Clipboard | undefined;
                if (clip === undefined) {
                  setCopyFailed(true);
                  return;
                }
                clip.writeText(createdKey).then(
                  () => setCopyFailed(false),
                  () => setCopyFailed(true),
                );
              }}
              className="text-xs text-green-700 hover:underline"
            >
              Copy
            </button>
            <button
              type="button"
              onClick={() => setCreatedKey(null)}
              className="text-xs text-green-700 hover:underline"
            >
              Dismiss
            </button>
          </div>
          {copyFailed ? (
            <div className="mt-1 text-xs text-red-700">Couldn't copy. Select the key and copy it by hand.</div>
          ) : null}
        </div>
      ) : null}

      <form
        onSubmit={(e) => void handleCreate(e)}
        className="bg-white rounded-lg border border-gray-200 p-4 mb-6"
      >
        <label htmlFor="keyLabel" className="block text-sm font-medium text-gray-700 mb-2">
          New key label
        </label>
        <div className="flex gap-2">
          <input
            id="keyLabel"
            type="text"
            value={label}
            maxLength={MAX_LABEL}
            onChange={(e) => setLabel(e.target.value)}
            placeholder="e.g. CI pipeline"
            className="flex-1 min-w-0 px-3 py-2 text-sm border border-gray-300 rounded-md focus:outline-none focus:ring-2 focus:ring-blue-500"
          />
          <button
            type="submit"
            disabled={creating || label.trim().length === 0}
            className="px-4 py-2 text-sm font-medium text-on-action bg-action hover:bg-action-hover rounded-md disabled:opacity-50"
          >
            {creating ? 'Creating…' : 'Create key'}
          </button>
        </div>
      </form>

      {loading ? (
        <div role="status" className="text-sm text-gray-500">
          Loading API keys…
        </div>
      ) : keys.length === 0 ? (
        <p className="text-sm text-gray-500">No API keys yet.</p>
      ) : (
        <div className="bg-white rounded-lg border border-gray-200 overflow-x-auto">
          <table className="w-full text-sm">
            <thead className="bg-gray-50 border-b border-gray-200">
              <tr>
                <th className="text-left px-4 py-2 font-medium text-gray-500">Label</th>
                <th className="text-left px-4 py-2 font-medium text-gray-500">Prefix</th>
                <th className="text-left px-4 py-2 font-medium text-gray-500">Created</th>
                <th className="text-left px-4 py-2 font-medium text-gray-500">Last used</th>
                <th className="px-4 py-2">
                  <span className="sr-only">Actions</span>
                </th>
              </tr>
            </thead>
            <tbody>
              {keys.map((k) => (
                <tr key={k.id} className="border-b border-gray-100 last:border-0">
                  <td className="px-4 py-3 font-medium text-gray-900">{k.label ?? '—'}</td>
                  <td className="px-4 py-3 text-gray-500 font-mono text-xs">{k.keyPrefix}…</td>
                  <td className="px-4 py-3 text-gray-500"><When at={k.createdAt} dateOnly /></td>
                  <td className="px-4 py-3 text-gray-500">
                    {k.lastUsedAt !== null ? <When at={k.lastUsedAt} dateOnly /> : 'Never'}
                  </td>
                  <td className="px-4 py-3 text-right">
                    <button
                      type="button"
                      onClick={() => void handleRevoke(k)}
                      disabled={revokingId !== null}
                      className="text-xs font-medium text-red-600 hover:text-red-800 disabled:opacity-50"
                    >
                      Revoke
                    </button>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}
    </div>
  );
}
