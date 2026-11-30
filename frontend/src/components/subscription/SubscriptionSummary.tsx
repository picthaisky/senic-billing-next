import { useTranslation } from 'react-i18next';
import { ExternalLink } from 'lucide-react';
import { blockMessageKey, httpsLink } from '../../store/useSubscriptionStore';

/** The platform's entitlement, as GET /subscriptions/current returns it. */
export interface EntitlementData {
  exists: boolean;
  mayWork: boolean;
  planName: string | null;
  status: string | null;
  blockedReason: string | null;
  validUntil: string | null;
  blockAfter: string | null;
}

/** Usage next to its limit. No limit (null) is shown as unlimited. Zero is a real limit. */
export function QuotaMeter({ label, unit, used, max }: {
  label: string;
  unit: string;
  used: number;
  max: number | null | undefined;
}) {
  const { t, i18n } = useTranslation();
  const limited = typeof max === 'number';
  const percent = limited ? Math.min(100, (used / Math.max(1, max)) * 100) : 0;

  return (
    <div className="p-4 rounded-xl border border-[var(--color-border)] bg-[var(--color-bg-secondary)]">
      <div className="flex justify-between gap-3 text-sm font-medium mb-2">
        <span>{label}</span>
        <span className="font-bold text-[var(--color-primary)]">
          {used} / {limited ? `${max.toLocaleString(i18n.language === 'en' ? 'en-US' : 'th-TH')} ${unit}` : t('subscription.unlimited')}
        </span>
      </div>
      {limited && (
        <div className="w-full h-2.5 bg-[var(--color-border)] rounded-full overflow-hidden">
          <div className="h-full bg-[var(--color-primary)] rounded-full transition-all" style={{ width: `${percent}%` }} />
        </div>
      )}
    </div>
  );
}

/** Plan, real status and dates from the platform. Nothing can be bought or changed here. */
export function EntitlementSummary({ entitlement, manageUrl }: {
  entitlement: EntitlementData;
  manageUrl?: string | null;
}) {
  const { t, i18n } = useTranslation();
  const link = httpsLink(manageUrl);
  const date = (value: string) =>
    new Date(value).toLocaleString(i18n.language === 'en' ? 'en-GB' : 'th-TH', { dateStyle: 'medium', timeStyle: 'short' });
  const badge = !entitlement.mayWork
    ? 'badge-danger'
    : entitlement.status === 'PastDue' ? 'badge-warning' : 'badge-success';
  const status = !entitlement.exists
    ? t('subscription.statusMissing')
    : entitlement.blockedReason === 'ended'
      ? t('subscription.statusEnded')
      : t(`subscription.status.${entitlement.status}`, { defaultValue: entitlement.status ?? '' });

  return (
    <div className="space-y-3">
      <dl className="grid grid-cols-1 sm:grid-cols-2 gap-3 text-sm">
        <div>
          <dt className="text-xs text-[var(--color-text-muted)]">{t('subscription.planLabel')}</dt>
          <dd className="font-semibold text-[var(--color-text)] break-words">
            {entitlement.planName || t('subscription.noPlan')}
          </dd>
        </div>
        <div>
          <dt className="text-xs text-[var(--color-text-muted)]">{t('subscription.statusLabel')}</dt>
          <dd><span className={`badge ${badge}`}>{status}</span></dd>
        </div>
        {entitlement.validUntil && (
          <div>
            <dt className="text-xs text-[var(--color-text-muted)]">
              {t(entitlement.status === 'Trial' ? 'subscription.trialEndLabel' : 'subscription.periodEndLabel')}
            </dt>
            <dd>{date(entitlement.validUntil)}</dd>
          </div>
        )}
        {entitlement.blockAfter && (
          <div>
            <dt className="text-xs text-[var(--color-text-muted)]">{t('subscription.blockAfterLabel')}</dt>
            <dd>{date(entitlement.blockAfter)}</dd>
          </div>
        )}
      </dl>

      {!entitlement.mayWork && (
        <p role="alert" className="p-3 rounded-xl text-sm bg-amber-50 border border-amber-200 text-amber-800">
          {t(blockMessageKey({ status: entitlement.status, reason: entitlement.blockedReason }))}
        </p>
      )}

      <p className="text-sm text-[var(--color-text-secondary)]">{t('subscription.managedNote')}</p>
      {link ? (
        <a href={link} target="_blank" rel="noopener noreferrer" className="btn btn-primary">
          <ExternalLink size={16} /> {t('subscription.manageLink')}
        </a>
      ) : (
        <p className="text-sm text-[var(--color-text-secondary)]">{t('subscription.contactSupport')}</p>
      )}
    </div>
  );
}
