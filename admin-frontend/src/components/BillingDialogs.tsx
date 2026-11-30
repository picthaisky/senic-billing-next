import { useEffect, useState, type ReactNode } from 'react';
import { isAxiosError } from 'axios';
import { saApiClient } from '../services/apiClient';
import { useAdminLocale } from '../i18n/AdminLocaleContext';

/** The API accepts only these. Each one has a text in both languages. */
const REVIEW_DECISIONS = ['refunded', 'duplicate_refunded', 'recorded_manually', 'no_action_needed'] as const;
const MAX_REFERENCE_LENGTH = 200;

export interface BillToConfirm {
  billId: string;
  tenantName: string;
  planName: string;
  billingCycle: string;
  tenantValidUntil?: string | null;
  /** The bank reference or charge id saved with the bill. */
  reference?: string | null;
  hasOpenReview?: boolean;
  /** Set only when a payment under review pays this bill. */
  payment?: {
    chargeId: string;
    received: string;
    /** What the charge was created with, or null when that is not known. */
    expected: string | null;
    mustConfirmAmount: boolean;
  };
}

export interface ConfirmResult {
  changed: boolean;
  validUntil: string | null;
}

function Dialog({ title, onClose, busy, children }: { title: string; onClose: () => void; busy: boolean; children: ReactNode }) {
  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if (e.key === 'Escape' && !busy) onClose();
    };
    window.addEventListener('keydown', onKey);
    return () => window.removeEventListener('keydown', onKey);
  }, [busy, onClose]);

  return (
    <div className="fixed inset-0 z-50 bg-slate-900/50 flex items-center justify-center p-4">
      <div
        role="dialog"
        aria-modal="true"
        aria-labelledby="billing-dialog-title"
        className="bg-white rounded-2xl shadow-xl border border-slate-100 w-full max-w-lg max-h-full overflow-y-auto p-6 space-y-4"
      >
        <h2 id="billing-dialog-title" className="text-lg font-bold text-slate-800">{title}</h2>
        {children}
      </div>
    </div>
  );
}

function Details({ rows }: { rows: [string, string][] }) {
  return (
    <dl className="grid grid-cols-[auto_1fr] gap-x-4 gap-y-1.5 text-sm">
      {rows.map(([label, value]) => (
        <div key={label} className="contents">
          <dt className="text-slate-500">{label}</dt>
          <dd className="text-slate-800 break-all">{value}</dd>
        </div>
      ))}
    </dl>
  );
}

function Buttons({ onClose, busy, disabled, submitLabel }: {
  onClose: () => void;
  busy: boolean;
  disabled: boolean;
  submitLabel: string;
}) {
  const { t } = useAdminLocale();
  return (
    <div className="flex flex-wrap justify-end gap-2">
      <button
        type="button"
        autoFocus
        disabled={busy}
        onClick={onClose}
        className="px-4 py-2 rounded-xl border border-slate-200 text-sm text-slate-700 hover:bg-slate-50 disabled:opacity-50"
      >
        {t.invoices.cancelBtn}
      </button>
      <button
        type="submit"
        disabled={busy || disabled}
        className="px-4 py-2 rounded-xl bg-emerald-600 hover:bg-emerald-700 text-sm font-medium text-white disabled:opacity-50"
      >
        {busy ? t.invoices.updatingBtn : submitLabel}
      </button>
    </div>
  );
}

/** The text for the API's error code, or a general one. */
function useErrorText() {
  const { t } = useAdminLocale();
  return (err: unknown) => {
    const code: unknown = isAxiosError(err) ? err.response?.data?.code : undefined;
    return (typeof code === 'string' && t.invoices.errors[code]) || t.invoices.markPaidFailed;
  };
}

export function ConfirmBillDialog({ bill, onClose, onDone }: {
  bill: BillToConfirm;
  onClose: () => void;
  onDone: (result: ConfirmResult) => void;
}) {
  const { locale, t } = useAdminLocale();
  const errorText = useErrorText();
  const [amountConfirmed, setAmountConfirmed] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const { payment } = bill;

  const rows: [string, string][] = [
    [t.invoices.colTenant, bill.tenantName],
    [t.invoices.colPlan, `${bill.planName} (${t.invoices.cycles[bill.billingCycle] ?? bill.billingCycle})`],
    [t.invoices.billId, bill.billId],
    ...(payment
      ? ([
          [t.invoices.reviewColReference, payment.chargeId],
          [t.invoices.amountReceived, payment.received],
          [t.invoices.amountExpected, payment.expected ?? t.invoices.amountNotKnown],
        ] as [string, string][])
      : ([[t.invoices.billReference, bill.reference || '—']] as [string, string][])),
    [
      t.invoices.currentEndDate,
      bill.tenantValidUntil
        ? new Date(bill.tenantValidUntil).toLocaleDateString(locale === 'th' ? 'th-TH' : 'en-US')
        : '—',
    ],
  ];

  const handleSubmit = async (e: React.FormEvent) => {
    e.preventDefault();
    setBusy(true);
    setError(null);
    try {
      const res = await saApiClient.post(
        `/superadmin/billing/invoices/${bill.billId}/mark-paid`,
        payment ? { reviewedChargeId: payment.chargeId, amountConfirmed } : undefined,
      );
      onDone({ changed: res.data?.changed !== false, validUntil: res.data?.data?.validUntil ?? null });
    } catch (err) {
      console.error('Failed to mark SaaS invoice paid', err);
      setError(errorText(err));
      setBusy(false);
    }
  };

  return (
    <Dialog
      title={payment ? t.invoices.confirmReviewTitle : t.invoices.confirmOutsideTitle}
      onClose={onClose}
      busy={busy}
    >
      <form onSubmit={(e) => void handleSubmit(e)} className="space-y-4">
        <Details rows={rows} />
        <p className="text-sm text-slate-600">
          {payment ? t.invoices.confirmReviewNote : t.invoices.confirmOutsideNote} {t.invoices.confirmPeriodNote}
        </p>
        {!payment && bill.hasOpenReview && (
          <p role="alert" className="rounded-xl bg-amber-50 border border-amber-200 px-3 py-2 text-sm text-amber-900">
            {t.invoices.openReviewWarning}
          </p>
        )}
        {payment?.mustConfirmAmount && (
          <label className="flex items-start gap-2 text-sm text-slate-800">
            <input
              type="checkbox"
              className="mt-1"
              checked={amountConfirmed}
              onChange={(e) => setAmountConfirmed(e.target.checked)}
            />
            {t.invoices.amountConfirmedLabel}
          </label>
        )}
        {error && <p role="alert" className="text-sm text-red-600">{error}</p>}
        <Buttons
          onClose={onClose}
          busy={busy}
          disabled={payment?.mustConfirmAmount === true && !amountConfirmed}
          submitLabel={payment ? t.invoices.confirmReviewBtn : t.invoices.confirmPaidBtn}
        />
      </form>
    </Dialog>
  );
}

export function ResolveReviewDialog({ chargeId, details, onClose, onDone }: {
  chargeId: string;
  details: [string, string][];
  onClose: () => void;
  onDone: (changed: boolean) => void;
}) {
  const { t } = useAdminLocale();
  const errorText = useErrorText();
  const [decision, setDecision] = useState('');
  const [reference, setReference] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const handleSubmit = async (e: React.FormEvent) => {
    e.preventDefault();
    setBusy(true);
    setError(null);
    try {
      const res = await saApiClient.post(
        `/superadmin/billing/payments-to-review/${encodeURIComponent(chargeId)}/resolve`,
        { decision, reference: reference.trim() },
      );
      onDone(res.data?.changed !== false);
    } catch (err) {
      console.error('Failed to resolve the payment under review', err);
      setError(errorText(err));
      setBusy(false);
    }
  };

  return (
    <Dialog title={t.invoices.resolveTitle} onClose={onClose} busy={busy}>
      <form onSubmit={(e) => void handleSubmit(e)} className="space-y-4">
        <Details rows={details} />
        <p className="rounded-xl bg-amber-50 border border-amber-200 px-3 py-2 text-sm text-amber-900">
          {t.invoices.resolveNote}
        </p>
        <label className="block text-sm text-slate-700">
          {t.invoices.decisionLabel}
          <select
            required
            value={decision}
            onChange={(e) => setDecision(e.target.value)}
            className="mt-1 w-full px-3 py-2 border border-slate-200 rounded-xl bg-white text-sm"
          >
            <option value="">{t.invoices.decisionPlaceholder}</option>
            {REVIEW_DECISIONS.map((value) => (
              <option key={value} value={value}>{t.invoices.decisions[value]}</option>
            ))}
          </select>
        </label>
        <label className="block text-sm text-slate-700">
          {t.invoices.referenceLabel}
          <input
            type="text"
            required
            maxLength={MAX_REFERENCE_LENGTH}
            autoComplete="off"
            value={reference}
            onChange={(e) => setReference(e.target.value)}
            className="mt-1 w-full px-3 py-2 border border-slate-200 rounded-xl text-sm"
          />
          <span className="mt-1 block text-xs text-slate-500">{t.invoices.referenceHint}</span>
        </label>
        {error && <p role="alert" className="text-sm text-red-600">{error}</p>}
        <Buttons
          onClose={onClose}
          busy={busy}
          disabled={!decision || !reference.trim()}
          submitLabel={t.invoices.resolveSubmitBtn}
        />
      </form>
    </Dialog>
  );
}
