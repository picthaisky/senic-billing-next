import { useState, useEffect, useCallback } from 'react';
import { Receipt, Search, CheckCircle, Clock, AlertCircle, BadgeCheck } from 'lucide-react';
import { saApiClient } from '../services/apiClient';
import { useAdminLocale } from '../i18n/AdminLocaleContext';
import {
  ConfirmBillDialog,
  ResolveReviewDialog,
  type BillToConfirm,
  type ConfirmResult,
} from '../components/BillingDialogs';

const PAGE_SIZE = 50;
const SEARCH_DELAY_MS = 300;

interface SaaSInvoiceRow {
  id: string;
  reference?: string | null;
  hasOpenReview?: boolean;
  /** Its organization's plan is decided on the platform, so the bill cannot be confirmed here. */
  managedByPlatform?: boolean;
  tenantName: string;
  tenantValidUntil?: string | null;
  planName: string;
  billingCycle: string;
  /** Today's price of the plan, which may differ from what was charged. */
  amount: number;
  status: string;
  startDate: string;
  endDate: string;
  createdAt: string;
}

interface PaymentToReview {
  chargeId: string;
  purpose: 'Subscription' | 'Document';
  tenantName?: string | null;
  tenantValidUntil?: string | null;
  subscriptionId?: string | null;
  planName?: string | null;
  billingCycle?: string | null;
  billStatus?: string | null;
  billCreatedAt?: string | null;
  /** What the charge was created with, or null when that is not known. */
  expectedAmount?: number | null;
  documentId?: string | null;
  documentNumber?: string | null;
  amount: number;
  currency: string;
  reason: string;
  canConfirm: boolean;
  recordedAt: string;
}

interface PagedRows<T> {
  rows: T[];
  total: number;
}

async function fetchPage<T>(path: string, params: Record<string, string | number>): Promise<PagedRows<T>> {
  const res = await saApiClient.get(path, { params: { ...params, pageSize: PAGE_SIZE } });
  const rows = res.data?.success && Array.isArray(res.data?.data) ? (res.data.data as T[]) : [];
  return { rows, total: typeof res.data?.total === 'number' ? res.data.total : rows.length };
}

/** The page to show instead when the current one no longer exists. */
const lastPage = (total: number) => Math.max(1, Math.ceil(total / PAGE_SIZE));

function Pager({ page, total, label, onChange }: {
  page: number;
  total: number;
  label: string;
  onChange: (page: number) => void;
}) {
  const { t } = useAdminLocale();
  if (total <= PAGE_SIZE) return null;
  const buttonClass = 'px-3 py-1.5 rounded-lg border border-slate-200 bg-white text-slate-700 disabled:opacity-50';
  return (
    <nav aria-label={label} className="flex flex-wrap items-center gap-2 text-sm text-slate-600">
      <button type="button" disabled={page <= 1} onClick={() => onChange(page - 1)} className={buttonClass}>
        {t.invoices.previousPage}
      </button>
      <span className="tabular-nums">{page} / {lastPage(total)}</span>
      <button type="button" disabled={page >= lastPage(total)} onClick={() => onChange(page + 1)} className={buttonClass}>
        {t.invoices.nextPage}
      </button>
    </nav>
  );
}

export default function BillingInvoices() {
  const { locale, t } = useAdminLocale();
  const dateLocale = locale === 'th' ? 'th-TH' : 'en-US';
  const [invoices, setInvoices] = useState<PagedRows<SaaSInvoiceRow>>({ rows: [], total: 0 });
  const [invoicePage, setInvoicePage] = useState(1);
  const [reviews, setReviews] = useState<PagedRows<PaymentToReview>>({ rows: [], total: 0 });
  const [reviewPage, setReviewPage] = useState(1);
  const [reviewsFailed, setReviewsFailed] = useState(false);
  const [search, setSearch] = useState('');
  const [statusFilter, setStatusFilter] = useState('All');
  const [loading, setLoading] = useState(true);
  const [refresh, setRefresh] = useState(0);
  const [billToConfirm, setBillToConfirm] = useState<BillToConfirm | null>(null);
  const [toResolve, setToResolve] = useState<PaymentToReview | null>(null);
  const [notice, setNotice] = useState<string | null>(null);

  // The API filters and searches all bills, not only the ones on this page.
  useEffect(() => {
    let active = true;
    const text = search.trim();
    const timer = window.setTimeout(() => {
      fetchPage<SaaSInvoiceRow>('/superadmin/billing/invoices', {
        page: invoicePage,
        ...(statusFilter === 'All' ? {} : { status: statusFilter }),
        ...(text ? { search: text } : {}),
      })
        .then((result) => {
          if (!active) return;
          setInvoices(result);
          setInvoicePage((current) => Math.min(current, lastPage(result.total)));
        })
        .catch((err) => {
          console.error('Failed to fetch SaaS invoices', err);
        })
        .finally(() => {
          if (active) setLoading(false);
        });
    }, text ? SEARCH_DELAY_MS : 0);

    return () => {
      active = false;
      window.clearTimeout(timer);
    };
  }, [invoicePage, statusFilter, search, refresh]);

  useEffect(() => {
    let active = true;
    fetchPage<PaymentToReview>('/superadmin/billing/payments-to-review', { page: reviewPage })
      .then((result) => {
        if (!active) return;
        setReviews(result);
        setReviewsFailed(false);
        setReviewPage((current) => Math.min(current, lastPage(result.total)));
      })
      .catch((err) => {
        console.error('Failed to fetch payments to review', err);
        if (active) setReviewsFailed(true);
      });
    return () => {
      active = false;
    };
  }, [reviewPage, refresh]);

  const closeDialogs = useCallback(() => {
    setBillToConfirm(null);
    setToResolve(null);
  }, []);

  const finish = (text: string) => {
    closeDialogs();
    setNotice(text);
    setRefresh((n) => n + 1);
  };

  const handleConfirmed = ({ changed, validUntil }: ConfirmResult) =>
    finish(
      changed
        ? t.invoices.confirmedNotice.replace(
            '{date}',
            validUntil ? new Date(validUntil).toLocaleDateString(dateLocale) : '—',
          )
        : t.invoices.unchangedNotice,
    );

  const money = (amount: number, currency: string) =>
    `${Number(amount || 0).toLocaleString(dateLocale, { minimumFractionDigits: 2 })} ${currency}`;

  const expectedText = (row: PaymentToReview) =>
    row.expectedAmount === null || row.expectedAmount === undefined ? null : money(row.expectedAmount, 'THB');

  const confirmReviewed = (row: PaymentToReview, billId: string) =>
    setBillToConfirm({
      billId,
      tenantName: row.tenantName || '—',
      tenantValidUntil: row.tenantValidUntil,
      planName: row.planName || '—',
      billingCycle: row.billingCycle || '—',
      payment: {
        chargeId: row.chargeId,
        received: money(row.amount, row.currency),
        expected: expectedText(row),
        mustConfirmAmount: row.reason === 'amount_unknown',
      },
    });

  const totalRevenue = invoices.rows.reduce((acc, row) => acc + Number(row.amount || 0), 0);

  return (
    <div className="space-y-6">
      <div className="flex flex-col sm:flex-row sm:items-center justify-between gap-4">
        <div>
          <h1 className="text-2xl font-bold text-slate-800 flex items-center gap-2">
            <Receipt className="text-blue-600" size={24} />
            {t.invoices.title}
          </h1>
          <p className="text-sm text-slate-500 mt-1">
            {t.invoices.subtitle}
          </p>
        </div>

        <div className="bg-white px-4 py-2.5 rounded-xl border border-slate-200 shadow-sm text-right">
          <p className="text-xs text-slate-500">{t.invoices.filteredTotalLabel}</p>
          <p className="text-lg font-bold text-emerald-600 tabular-nums">
            ฿ {totalRevenue.toLocaleString(dateLocale, { minimumFractionDigits: 2 })}
          </p>
        </div>
      </div>

      {notice && (
        <p role="status" className="rounded-xl border border-emerald-200 bg-emerald-50 px-4 py-3 text-sm text-emerald-900">
          {notice}
        </p>
      )}

      {reviewsFailed && (
        <p role="alert" className="rounded-xl border border-red-200 bg-red-50 px-4 py-3 text-sm text-red-800">
          {t.invoices.reviewLoadFailed}
        </p>
      )}

      {reviews.total > 0 && (
        <section
          aria-labelledby="payments-to-review"
          className="bg-amber-50 rounded-2xl border border-amber-200 p-4 sm:p-6 space-y-3"
        >
          <div>
            <h2 id="payments-to-review" className="font-semibold text-amber-900 flex items-center gap-2">
              <AlertCircle size={18} /> {t.invoices.reviewTitle} ({reviews.total})
            </h2>
            <p className="text-sm text-amber-800 mt-1">{t.invoices.reviewSubtitle}</p>
          </div>
          <div className="overflow-x-auto">
            <table className="w-full text-left text-sm">
              <thead>
                <tr className="text-amber-900">
                  <th className="py-2 pr-4 font-semibold">{t.invoices.colTenant}</th>
                  <th className="py-2 pr-4 font-semibold">{t.invoices.reviewColFor}</th>
                  <th className="py-2 pr-4 font-semibold">{t.invoices.reviewColReference}</th>
                  <th className="py-2 pr-4 font-semibold">{t.invoices.amountReceived}</th>
                  <th className="py-2 pr-4 font-semibold">{t.invoices.reviewColReason}</th>
                  <th className="py-2 pr-4 font-semibold">{t.invoices.reviewColDate}</th>
                  <th className="py-2 font-semibold text-right">{t.invoices.colManage}</th>
                </tr>
              </thead>
              <tbody className="divide-y divide-amber-200 text-slate-800 align-top">
                {reviews.rows.map((row) => {
                  const billId = row.subscriptionId;
                  return (
                    <tr key={row.chargeId}>
                      <td className="py-2 pr-4">{row.tenantName || '—'}</td>
                      <td className="py-2 pr-4 space-y-0.5">
                        {row.purpose === 'Subscription' ? (
                          <>
                            <p className="font-medium">
                              {t.invoices.purposeBill}: {row.planName || '—'} (
                              {(row.billingCycle && t.invoices.cycles[row.billingCycle]) || row.billingCycle || '—'})
                            </p>
                            <p className="text-xs">
                              {row.billStatus || t.invoices.notFound}
                              {row.billCreatedAt && ` • ${new Date(row.billCreatedAt).toLocaleString(dateLocale)}`}
                            </p>
                            <p className="text-xs">
                              {t.invoices.amountExpected}: {expectedText(row) ?? t.invoices.amountNotKnown}
                            </p>
                          </>
                        ) : (
                          <p className="font-medium">
                            {t.invoices.purposeDocument}: {row.documentNumber || t.invoices.notFound}
                          </p>
                        )}
                        <p className="font-mono text-xs text-slate-600">{billId || row.documentId || '—'}</p>
                      </td>
                      <td className="py-2 pr-4 font-mono text-xs">{row.chargeId}</td>
                      <td className="py-2 pr-4 tabular-nums">{money(row.amount, row.currency)}</td>
                      <td className="py-2 pr-4">{t.invoices.reviewReasons[row.reason] ?? row.reason}</td>
                      <td className="py-2 pr-4">{new Date(row.recordedAt).toLocaleString(dateLocale)}</td>
                      <td className="py-2">
                        <div className="flex flex-col items-end gap-1.5">
                          {row.canConfirm && billId && (
                            <button
                              type="button"
                              onClick={() => confirmReviewed(row, billId)}
                              className="px-3 py-1.5 rounded-lg bg-emerald-600 hover:bg-emerald-700 text-white text-xs font-medium"
                            >
                              {t.invoices.confirmReviewBtn}
                            </button>
                          )}
                          <button
                            type="button"
                            onClick={() => setToResolve(row)}
                            className="px-3 py-1.5 rounded-lg border border-amber-300 bg-white hover:bg-amber-100 text-amber-900 text-xs font-medium"
                          >
                            {t.invoices.resolveBtn}
                          </button>
                        </div>
                      </td>
                    </tr>
                  );
                })}
              </tbody>
            </table>
          </div>
          <Pager page={reviewPage} total={reviews.total} label={t.invoices.reviewTitle} onChange={setReviewPage} />
        </section>
      )}

      <div className="flex flex-col sm:flex-row gap-3">
        <div className="relative flex-1 max-w-md">
          <Search size={18} className="absolute left-3 top-1/2 -translate-y-1/2 text-slate-400" />
          <input
            type="text"
            placeholder={t.invoices.searchPlaceholder}
            value={search}
            onChange={(e) => {
              setSearch(e.target.value);
              setInvoicePage(1);
            }}
            className="w-full pl-10 pr-4 py-2 border border-slate-200 rounded-xl bg-white focus:outline-none focus:ring-2 focus:ring-blue-500"
          />
        </div>

        <select
          aria-label={t.invoices.filterAria}
          value={statusFilter}
          onChange={(e) => {
            setStatusFilter(e.target.value);
            setInvoicePage(1);
          }}
          className="px-4 py-2 border border-slate-200 rounded-xl bg-white focus:outline-none focus:ring-2 focus:ring-blue-500 text-sm"
        >
          <option value="All">{t.invoices.filterAll}</option>
          <option value="Active">Active</option>
          <option value="Paid">Paid</option>
          <option value="Pending">Pending</option>
          <option value="Expired">Expired</option>
        </select>
      </div>

      <div className="bg-white rounded-2xl shadow-sm border border-slate-100 overflow-x-auto">
        <table className="w-full text-left">
          <thead className="bg-slate-50 border-b border-slate-100">
            <tr>
              <th className="py-4 px-6 text-sm font-semibold text-slate-600">{t.invoices.colTenant}</th>
              <th className="py-4 px-6 text-sm font-semibold text-slate-600">{t.invoices.colBill}</th>
              <th className="py-4 px-6 text-sm font-semibold text-slate-600">{t.invoices.colPlan}</th>
              <th className="py-4 px-6 text-sm font-semibold text-slate-600">{t.invoices.colAmount}</th>
              <th className="py-4 px-6 text-sm font-semibold text-slate-600">{t.invoices.colPeriod}</th>
              <th className="py-4 px-6 text-sm font-semibold text-slate-600">{t.invoices.colStatus}</th>
              <th className="py-4 px-6 text-sm font-semibold text-slate-600 text-right">{t.invoices.colManage}</th>
            </tr>
          </thead>
          <tbody className="divide-y divide-slate-100">
            {invoices.rows.map((row) => (
              <tr key={row.id} className="hover:bg-slate-50 transition-colors">
                <td className="py-4 px-6 font-medium text-slate-800">{row.tenantName}</td>
                <td className="py-4 px-6 font-mono text-xs text-slate-500">
                  <p className="text-slate-800">{row.reference || '—'}</p>
                  <p>{row.id}</p>
                  {row.hasOpenReview && (
                    <p className="mt-1 font-sans text-amber-700">{t.invoices.openReviewBadge}</p>
                  )}
                </td>
                <td className="py-4 px-6">
                  <span className="px-2.5 py-1 rounded-lg bg-blue-50 text-blue-700 text-xs font-semibold">
                    {row.planName}
                  </span>
                </td>
                <td className="py-4 px-6 font-semibold text-slate-800 tabular-nums">
                  ฿ {Number(row.amount || 0).toLocaleString(dateLocale, { minimumFractionDigits: 2 })}
                </td>
                <td className="py-4 px-6 text-sm text-slate-500">
                  {new Date(row.startDate).toLocaleDateString(dateLocale)} —{' '}
                  {new Date(row.endDate).toLocaleDateString(dateLocale)}
                </td>
                <td className="py-4 px-6">
                  {row.status === 'Active' || row.status === 'Paid' ? (
                    <span className="px-2.5 py-1 rounded-full bg-emerald-100 text-emerald-700 text-xs font-medium inline-flex items-center gap-1">
                      <CheckCircle size={13} /> {row.status}
                    </span>
                  ) : row.status === 'Pending' ? (
                    <span className="px-2.5 py-1 rounded-full bg-amber-100 text-amber-700 text-xs font-medium inline-flex items-center gap-1">
                      <Clock size={13} /> {row.status}
                    </span>
                  ) : (
                    <span className="px-2.5 py-1 rounded-full bg-slate-100 text-slate-700 text-xs font-medium inline-flex items-center gap-1">
                      <AlertCircle size={13} /> {row.status}
                    </span>
                  )}
                </td>
                <td className="py-4 px-6 text-right">
                  {row.status === 'Pending' && row.managedByPlatform ? (
                    <span className="text-xs text-slate-500">{t.invoices.managedBill}</span>
                  ) : row.status === 'Pending' ? (
                    <button
                      type="button"
                      title={t.invoices.confirmOutsideTitle}
                      onClick={() => setBillToConfirm({ ...row, billId: row.id })}
                      className="inline-flex items-center gap-1.5 px-3 py-1.5 rounded-lg bg-emerald-600 hover:bg-emerald-700 text-white text-xs font-medium transition-colors"
                    >
                      <BadgeCheck size={14} />
                      {/* ยืนยันชำระเงิน */}
                      {t.invoices.confirmPaidBtn}
                    </button>
                  ) : (
                    <span className="text-xs text-slate-400">
                      {row.status === 'Paid' || row.status === 'Active' ? t.invoices.paidDone : '—'}
                    </span>
                  )}
                </td>
              </tr>
            ))}
            {invoices.rows.length === 0 && (
              <tr>
                <td colSpan={7} className="py-8 text-center text-slate-500">
                  {loading ? t.invoices.loading : t.invoices.empty}
                </td>
              </tr>
            )}
          </tbody>
        </table>
      </div>
      <Pager page={invoicePage} total={invoices.total} label={t.invoices.title} onChange={setInvoicePage} />

      {billToConfirm && (
        <ConfirmBillDialog bill={billToConfirm} onClose={closeDialogs} onDone={handleConfirmed} />
      )}

      {toResolve && (
        <ResolveReviewDialog
          chargeId={toResolve.chargeId}
          details={[
            [t.invoices.colTenant, toResolve.tenantName || '—'],
            [
              toResolve.purpose === 'Subscription' ? t.invoices.purposeBill : t.invoices.purposeDocument,
              toResolve.documentNumber || toResolve.subscriptionId || toResolve.documentId || '—',
            ],
            [t.invoices.reviewColReference, toResolve.chargeId],
            [t.invoices.amountReceived, money(toResolve.amount, toResolve.currency)],
            [t.invoices.reviewColReason, t.invoices.reviewReasons[toResolve.reason] ?? toResolve.reason],
          ]}
          onClose={closeDialogs}
          onDone={(changed) => finish(changed ? t.invoices.resolvedNotice : t.invoices.unchangedNotice)}
        />
      )}
    </div>
  );
}
