import { useState, type ReactNode } from 'react';
import { useTranslation } from 'react-i18next';
import { ExternalLink, Loader2, Lock, LogOut, RefreshCw } from 'lucide-react';
import { apiClient } from '../../services/apiClient';
import { useAuthStore } from '../../store/useAuthStore';
import { blockMessageKey, httpsLink, useSubscriptionStore } from '../../store/useSubscriptionStore';

/**
 * Shows the explanation instead of the application while the organization may not work. No page
 * stays open behind it, so nothing can be typed or sent, and the live connection closes. The user
 * stays signed in.
 */
export default function SubscriptionGate({ children }: { children: ReactNode }) {
  const block = useSubscriptionStore((state) => state.block);
  return block ? (
    <SubscriptionBlocked />
  ) : (
    <>
      <SupportReadOnlyNotice />
      {children}
    </>
  );
}

/** Tells a support session that its change was refused. It can go on viewing. */
function SupportReadOnlyNotice() {
  const { t } = useTranslation();
  const shown = useSubscriptionStore((state) => state.supportReadOnly);
  const close = useSubscriptionStore((state) => state.closeSupportNotice);
  if (!shown) return null;

  return (
    <div
      role="alert"
      className="fixed top-3 left-1/2 -translate-x-1/2 z-[1000] w-[calc(100%-1.5rem)] max-w-[560px] p-3 rounded-xl text-sm bg-amber-50 border border-amber-200 text-amber-900 shadow-lg flex items-start gap-3"
    >
      <span className="flex-1">{t('subscription.supportReadOnly')}</span>
      <button type="button" onClick={close} className="font-medium underline shrink-0">
        {t('subscription.closeNotice')}
      </button>
    </div>
  );
}

function SubscriptionBlocked() {
  const { t, i18n } = useTranslation();
  const block = useSubscriptionStore((state) => state.block);
  const show = useSubscriptionStore((state) => state.show);
  const clear = useSubscriptionStore((state) => state.clear);
  const logout = useAuthStore((state) => state.logout);
  const user = useAuthStore((state) => state.user);
  const [checking, setChecking] = useState(false);
  const [checked, setChecked] = useState<'still' | 'failed' | null>(null);

  if (!block) return null;

  const checkAgain = async () => {
    setChecking(true);
    setChecked(null);
    try {
      const res = await apiClient.get('/subscriptions/current');
      const data = res.data?.data;
      // Without an entitlement in the answer, the platform does not decide about this organization.
      if (!data?.entitlement || data.entitlement.mayWork === true) {
        clear();
        return;
      }
      show({
        code: 'subscription_inactive',
        status: data.entitlement.status,
        reason: data.entitlement.blockedReason,
        validUntil: data.entitlement.validUntil,
        manageUrl: httpsLink(data.manageUrl),
      });
      setChecked('still');
    } catch {
      setChecked('failed');
    } finally {
      setChecking(false);
    }
  };

  return (
    <main className="min-h-screen flex items-center justify-center p-4 bg-[var(--color-bg)]">
      <section
        role="alert"
        aria-labelledby="subscription-blocked"
        className="card w-full max-w-[520px] p-6 md:p-8 space-y-5 text-center"
      >
        <Lock size={36} className="mx-auto text-[var(--color-primary)]" aria-hidden="true" />
        <div className="space-y-2">
          <h1 id="subscription-blocked" className="text-xl font-bold text-[var(--color-text)]">
            {t('subscription.blockedTitle')}
          </h1>
          {user?.tenantName && (
            <p className="text-sm font-medium text-[var(--color-text-secondary)] break-words">{user.tenantName}</p>
          )}
          <p className="text-sm text-[var(--color-text-secondary)]">{t(blockMessageKey(block))}</p>
          {block.validUntil && (
            <p className="text-xs text-[var(--color-text-muted)]">
              {t('subscription.periodEnd', {
                date: new Date(block.validUntil).toLocaleDateString(i18n.language === 'en' ? 'en-GB' : 'th-TH'),
              })}
            </p>
          )}
          <p className="text-xs text-[var(--color-text-muted)]">{t('subscription.dataKept')}</p>
        </div>

        {checked && (
          <p role="status" className="text-sm text-amber-700">
            {t(checked === 'still' ? 'subscription.stillBlocked' : 'subscription.checkFailed')}
          </p>
        )}

        <div className="flex flex-col gap-2">
          {block.manageUrl ? (
            <a href={block.manageUrl} target="_blank" rel="noopener noreferrer" className="btn btn-primary w-full">
              <ExternalLink size={16} /> {t('subscription.manageLink')}
            </a>
          ) : (
            <p className="text-sm text-[var(--color-text-secondary)]">{t('subscription.contactSupport')}</p>
          )}
          <button type="button" onClick={checkAgain} disabled={checking} className="btn btn-secondary w-full">
            {checking ? <Loader2 size={16} className="animate-spin" /> : <RefreshCw size={16} />}
            {t('subscription.checkAgain')}
          </button>
          <button type="button" onClick={logout} className="btn btn-secondary w-full">
            <LogOut size={16} /> {t('auth.logout')}
          </button>
        </div>
      </section>
    </main>
  );
}
