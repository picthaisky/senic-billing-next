import { useEffect, useState } from 'react';
import { UsersRound } from 'lucide-react';
import { saApiClient } from '../services/apiClient';
import { useAdminLocale } from '../i18n/AdminLocaleContext';

interface SharedName {
  normalizedName: string;
  users: Array<{
    userId: string;
    tenantName: string;
    username: string;
    isActive: boolean;
    lastLoginAt?: string | null;
  }>;
}

/**
 * User names that more than one account has, from before they had to be unique. It only reads, and
 * shows nothing when there are none. Someone has to agree each change with the organizations.
 */
export default function DuplicateUsernames() {
  const { locale, t } = useAdminLocale();
  const dateLocale = locale === 'th' ? 'th-TH' : 'en-US';
  const [names, setNames] = useState<SharedName[]>([]);
  const [truncated, setTruncated] = useState(false);
  const [failed, setFailed] = useState(false);

  useEffect(() => {
    let active = true;
    saApiClient
      .get('/superadmin/users/duplicate-usernames')
      .then((res) => {
        if (!active) return;
        setNames(Array.isArray(res.data?.data) ? (res.data.data as SharedName[]) : []);
        setTruncated(res.data?.truncated === true);
      })
      .catch(() => {
        // An empty list would look like good news.
        if (active) setFailed(true);
      });
    return () => {
      active = false;
    };
  }, []);

  if (failed) {
    return <p role="alert" className="text-sm text-rose-700">{t.duplicates.failed}</p>;
  }
  if (names.length === 0) return null;

  return (
    <details className="bg-amber-50 rounded-2xl border border-amber-200 p-4 text-sm text-slate-800">
      <summary className="cursor-pointer font-semibold text-amber-900">
        <UsersRound size={16} className="inline mr-2 -mt-0.5" />
        {t.duplicates.title(names.length)}
      </summary>
      <p className="mt-2 text-amber-900">{t.duplicates.help}</p>
      {truncated && <p className="mt-1 font-medium text-amber-900">{t.duplicates.truncated}</p>}
      <ul className="mt-3 space-y-3">
        {names.map((name) => (
          <li key={name.normalizedName}>
            <p className="font-semibold break-all">{name.normalizedName}</p>
            <ul className="mt-1 space-y-1">
              {name.users.map((user) => (
                <li key={user.userId} className="break-words">
                  {/* Spaces around a name matter at sign-in, so they are shown. */}
                  <code className="whitespace-pre-wrap bg-white border border-amber-200 rounded px-1">{user.username}</code>
                  {' — '}
                  {user.tenantName} · {user.isActive ? t.duplicates.active : t.duplicates.inactive}
                  {user.lastLoginAt && ` · ${t.duplicates.lastLogin(new Date(user.lastLoginAt).toLocaleDateString(dateLocale))}`}
                  <span className="block font-mono text-xs text-slate-500">{user.userId}</span>
                </li>
              ))}
            </ul>
          </li>
        ))}
      </ul>
    </details>
  );
}
