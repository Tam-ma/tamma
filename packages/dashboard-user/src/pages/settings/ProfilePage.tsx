/**
 * ProfilePage — /settings/profile (issue #438).
 *
 * Any signed-in member edits their own display name (PATCH /api/auth/me).
 * Email is the sign-in identity and is shown read-only.
 */

import { useEffect, useState, type FormEvent, type JSX } from 'react';
import { useAuth } from '../../hooks/useAuth';
import { errorMessage, updateProfile } from '../../api/account';
import { words } from '../../lib/words';

const MAX_DISPLAY_NAME = 100;

export function ProfilePage(): JSX.Element {
  const { user, updateUser } = useAuth();
  const [displayName, setDisplayName] = useState(user?.displayName ?? '');
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [saved, setSaved] = useState(false);

  useEffect(() => {
    setDisplayName(user?.displayName ?? '');
  }, [user?.displayName]);

  if (user === null) {
    return <div className="text-sm text-gray-500">Not signed in.</div>;
  }

  const trimmed = displayName.trim();
  const unchanged = trimmed === (user.displayName ?? '');
  const invalid = trimmed.length === 0 || trimmed.length > MAX_DISPLAY_NAME;

  async function handleSubmit(e: FormEvent): Promise<void> {
    e.preventDefault();
    if (invalid || unchanged) return;
    setSaving(true);
    setError(null);
    setSaved(false);
    try {
      const res = await updateProfile(trimmed);
      updateUser({ displayName: res.displayName });
      setSaved(true);
    } catch (err) {
      setError(errorMessage(err, 'Failed to save profile'));
    } finally {
      setSaving(false);
    }
  }

  return (
    <div className="max-w-xl">
      <h1 className="text-2xl font-semibold text-gray-900 mb-6">Profile</h1>
      <form
        onSubmit={(e) => void handleSubmit(e)}
        className="bg-white rounded-lg border border-gray-200 p-6 space-y-4"
      >
        <div>
          <div className="text-sm font-medium text-gray-700">Email</div>
          <div className="mt-1 text-sm text-gray-900">{user.email}</div>
        </div>
        <div>
          <label htmlFor="displayName" className="block text-sm font-medium text-gray-700">
            Display name
          </label>
          <input
            id="displayName"
            type="text"
            value={displayName}
            maxLength={MAX_DISPLAY_NAME}
            onChange={(e) => {
              setDisplayName(e.target.value);
              setSaved(false);
            }}
            className="mt-1 w-full px-3 py-2 text-sm border border-gray-300 rounded-md focus:outline-none focus:ring-2 focus:ring-blue-500"
          />
        </div>
        {user.role !== undefined && user.role !== null && user.role !== '' ? (
          <div>
            <div className="text-sm font-medium text-gray-700">Role in this organization</div>
            <div className="mt-1 text-sm text-gray-900">{words(user.role)}</div>
          </div>
        ) : null}
        {error !== null ? (
          <div role="alert" className="p-3 text-sm text-red-700 bg-red-50 border border-red-200 rounded-md">
            {error}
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
    </div>
  );
}
