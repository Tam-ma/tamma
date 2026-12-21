/**
 * OrganizationPage — /settings/organization (issue #438).
 *
 * Every member sees the active organization (GET /api/v1/orgs/{tenantId});
 * only admins and owners can rename it (PUT …/settings). The server's
 * membership filter and admin check are the real enforcement — the page
 * only hides the form from members.
 */

import { useEffect, useState, type FormEvent, type JSX } from 'react';
import { useAuth } from '../../hooks/useAuth';
import { errorMessage, getOrg, renameOrg, type OrgInfo } from '../../api/account';
import { When } from '../../lib/When';

const ADMIN_OR_HIGHER = new Set(['admin', 'owner']);

export function OrganizationPage(): JSX.Element {
  const { user } = useAuth();
  const tenantId = user?.tenantId ?? null;
  const canEdit = ADMIN_OR_HIGHER.has(user?.role ?? '');

  const [org, setOrg] = useState<OrgInfo | null>(null);
  const [name, setName] = useState('');
  const [loading, setLoading] = useState(true);
  const [loadError, setLoadError] = useState<string | null>(null);
  const [saveError, setSaveError] = useState<string | null>(null);
  const [saving, setSaving] = useState(false);
  const [saved, setSaved] = useState(false);

  useEffect(() => {
    // Start clean for each organization (the active one can change while mounted).
    setOrg(null);
    setLoadError(null);
    setSaveError(null);
    setSaved(false);
    if (tenantId === null) {
      setLoading(false);
      return;
    }
    setLoading(true);
    let cancelled = false;
    void (async () => {
      try {
        const o = await getOrg(tenantId);
        if (!cancelled) {
          setOrg(o);
          setName(o.name);
        }
      } catch (err) {
        if (!cancelled) setLoadError(errorMessage(err, 'Failed to load organization'));
      } finally {
        if (!cancelled) setLoading(false);
      }
    })();
    return () => {
      cancelled = true;
    };
  }, [tenantId]);

  if (tenantId === null) {
    return <div className="text-sm text-gray-500">You are not in an organization.</div>;
  }
  if (loading) {
    return (
      <div role="status" className="text-sm text-gray-500">
        Loading organization…
      </div>
    );
  }
  if (loadError !== null || org === null) {
    return (
      <div role="alert" className="p-3 text-sm text-red-700 bg-red-50 border border-red-200 rounded-md">
        {loadError ?? 'Failed to load organization'}
      </div>
    );
  }

  const trimmed = name.trim();
  const invalid = trimmed.length < 2 || trimmed.length > 100;
  const unchanged = trimmed === org.name;

  async function handleSubmit(e: FormEvent): Promise<void> {
    e.preventDefault();
    if (tenantId === null || invalid || unchanged) return;
    setSaving(true);
    setSaveError(null);
    setSaved(false);
    try {
      const updated = await renameOrg(tenantId, trimmed);
      setOrg(updated);
      setName(updated.name);
      setSaved(true);
    } catch (err) {
      setSaveError(errorMessage(err, 'Failed to save organization'));
    } finally {
      setSaving(false);
    }
  }

  return (
    <div className="max-w-xl">
      <h1 className="text-2xl font-semibold text-gray-900 mb-6">Organization</h1>
      <div className="bg-white rounded-lg border border-gray-200 p-6 space-y-4">
        {canEdit ? (
          <form onSubmit={(e) => void handleSubmit(e)} className="space-y-3">
            <label htmlFor="orgName" className="block text-sm font-medium text-gray-700">
              Name
            </label>
            <input
              id="orgName"
              type="text"
              value={name}
              maxLength={100}
              onChange={(e) => {
                setName(e.target.value);
                setSaved(false);
              }}
              className="w-full px-3 py-2 text-sm border border-gray-300 rounded-md focus:outline-none focus:ring-2 focus:ring-blue-500"
            />
            {invalid ? (
              <p className="text-xs text-gray-500">Name must be 2 to 100 characters.</p>
            ) : null}
            {saveError !== null ? (
              <div role="alert" className="p-3 text-sm text-red-700 bg-red-50 border border-red-200 rounded-md">
                {saveError}
              </div>
            ) : null}
            {saved ? (
              <div role="status" className="text-sm text-green-700">
                Saved.
              </div>
            ) : null}
            <button
              type="submit"
              disabled={saving || invalid || unchanged}
              className="px-4 py-2 text-sm font-medium text-on-action bg-action hover:bg-action-hover rounded-md disabled:opacity-50"
            >
              {saving ? 'Saving…' : 'Save'}
            </button>
          </form>
        ) : (
          <div>
            <div className="text-sm font-medium text-gray-700">Name</div>
            <div className="mt-1 text-sm text-gray-900">{org.name}</div>
            <p className="mt-2 text-xs text-gray-500">Only admins and owners can change organization settings.</p>
          </div>
        )}
        <dl className="grid grid-cols-[auto_1fr] gap-x-6 gap-y-2 text-sm border-t border-gray-100 pt-4">
          <dt className="text-gray-500">Slug</dt>
          <dd className="text-gray-900 font-mono">{org.slug}</dd>
          <dt className="text-gray-500">Plan</dt>
          <dd className="text-gray-900">{org.plan}</dd>
          <dt className="text-gray-500">Created</dt>
          <dd className="text-gray-900"><When at={org.createdAt} dateOnly /></dd>
        </dl>
      </div>
    </div>
  );
}
