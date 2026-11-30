import { useState, useEffect, useCallback, useRef } from 'react';
import { createPortal } from 'react-dom';
import { useTranslation } from 'react-i18next';
import { X, CheckCircle, Clock } from 'lucide-react';
import { useAppSystem } from '../../hooks/useAppSystem';
import { signalRClient } from '../../services/signalrClient';
import { apiClient } from '../../services/apiClient';
import { getApiErrorMessage } from '../../utils/errorUtils';
import axios from 'axios';

const STATUS_CHECK_MS = 5000;

interface PaymentModalProps {
  documentId: string;
  documentNumber: string;
  amount: number;
  isOpen: boolean;
  onClose: () => void;
  onSuccess: () => void;
  /** A payment was received and is being checked, so the document must not be paid again. */
  onUnderReview?: () => void;
}

type PaymentReceivedEvent = {
  documentId?: string;
};

type SignalRConnectionLike = {
  on: (eventName: string, handler: (data: PaymentReceivedEvent) => void) => void;
  off: (eventName: string, handler: (data: PaymentReceivedEvent) => void) => void;
};

export default function PaymentModal({ documentId, documentNumber, amount, isOpen, onClose, onSuccess, onUnderReview }: PaymentModalProps) {
  const { t, i18n } = useTranslation();
  const [qrCodeUrl, setQrCodeUrl] = useState<string | null>(null);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [isPaid, setIsPaid] = useState(false);
  const [underReview, setUnderReview] = useState(false);

  const { isConnected } = useAppSystem();

  // The parent passes new functions on every render. Keeping them here does not restart the checks below.
  const callbacks = useRef({ onClose, onSuccess, onUnderReview });
  useEffect(() => {
    callbacks.current = { onClose, onSuccess, onUnderReview };
  }, [onClose, onSuccess, onUnderReview]);

  // The live event and the status check can both report the payment: only the first one counts.
  const finished = useRef(false);

  const showPaid = useCallback(() => {
    if (finished.current) return;
    finished.current = true;
    setIsPaid(true);
    window.setTimeout(() => {
      callbacks.current.onSuccess();
      callbacks.current.onClose();
    }, 3000); // close after 3 seconds showing success
  }, []);

  const showUnderReview = useCallback(() => {
    setUnderReview(true);
    setQrCodeUrl(null);
    callbacks.current.onUnderReview?.();
  }, []);

  const createCharge = useCallback(async () => {
    setLoading(true);
    setError(null);
    try {
      const res = await apiClient.post(`/payments/${documentId}/promptpay`);
      setQrCodeUrl(res.data.qrCodeUrl);
    } catch (err: unknown) {
      console.error(err);
      if (axios.isAxiosError(err) && err.response?.data?.code === 'payment_under_review') {
        showUnderReview();
      } else {
        setError(getApiErrorMessage(err, t('paymentModal.createError')));
      }
    } finally {
      setLoading(false);
    }
  }, [documentId, t, showUnderReview]);

  // Create Charge when modal opens
  useEffect(() => {
    if (!isOpen || !documentId || qrCodeUrl || isPaid || underReview) return;
    const timer = window.setTimeout(() => {
      void createCharge();
    }, 0);
    return () => window.clearTimeout(timer);
  }, [isOpen, documentId, qrCodeUrl, isPaid, underReview, createCharge]);

  // A customer who is not signed in gets no live event, and a payment under review sends none.
  // The next check starts only after the last one has finished.
  useEffect(() => {
    if (!isOpen || !documentId || !qrCodeUrl || isPaid || underReview) return;
    let stopped = false;
    let timer = 0;

    const check = async () => {
      try {
        const res = await apiClient.get('/payments/callback-status', { params: { documentId } });
        if (stopped) return;
        if (res.data?.status === 'Paid') {
          showPaid();
          return;
        }
        if (res.data?.underReview === true) {
          showUnderReview();
          return;
        }
      } catch {
        // Not important: the next check tries again.
      }
      if (!stopped) timer = window.setTimeout(() => void check(), STATUS_CHECK_MS);
    };

    timer = window.setTimeout(() => void check(), STATUS_CHECK_MS);
    return () => {
      stopped = true;
      window.clearTimeout(timer);
    };
  }, [isOpen, documentId, qrCodeUrl, isPaid, underReview, showPaid, showUnderReview]);

  // Listen to SignalR Event for Payment Success
  useEffect(() => {
    if (!isOpen) return;

    // Use a custom event or callback from signalrClient 
    // In our implementation, we'll register a direct listener to the HubConnection
    const handlePaymentReceived = (data: PaymentReceivedEvent) => {
      if (data.documentId === documentId) {
        showPaid();
      }
    };

    // We can expose the connection from signalrClient to add/remove handlers directly
    const conn = (signalRClient as unknown as { connection?: SignalRConnectionLike }).connection;
    if (conn) {
      conn.on('PaymentReceived', handlePaymentReceived);
    }

    return () => {
      if (conn) {
        conn.off('PaymentReceived', handlePaymentReceived);
      }
    };
  }, [isOpen, documentId, showPaid]);

  if (!isOpen) return null;

  return createPortal(
    <div className="fixed inset-0 z-50 flex items-center justify-center p-4 bg-black/50 backdrop-blur-sm animate-fade-in overflow-y-auto">
      <div className="layout-payment-modal rounded-2xl shadow-2xl w-full max-w-md overflow-hidden animate-scale-in relative border ">
        
        {/* Header */}
        <div className="layout-payment-modal-header layout-payment-modal-header-shell border-b flex justify-between items-center">
          <h3 className="font-bold text-lg text-[var(--color-primary)]">{t('paymentModal.title')}</h3>
          {!isPaid && (
            <button
              onClick={onClose}
              className="layout-payment-modal-close p-1 rounded-full transition-colors text-[var(--color-text-secondary)]"
              aria-label={t('paymentModal.closeAria')}
              title={t('paymentModal.closeTitle')}
            >
              <X size={20} />
            </button>
          )}
        </div>

        {/* Body */}
        <div className="form-modal-content form-stack-xl text-center">
          <div>
            <p className="layout-payment-modal-field-label text-[var(--color-text-muted)] text-sm">{t('paymentModal.docNoLabel')}</p>
            <p className="font-semibold text-lg">{documentNumber}</p>
          </div>

          <div>
            <p className="layout-payment-modal-field-label text-[var(--color-text-muted)] text-sm">{t('paymentModal.netAmountLabel')}</p>
            <p className="text-3xl font-bold text-[var(--color-primary)]">
              ฿{amount.toLocaleString(i18n.language === 'en' ? 'en-US' : 'th-TH', { minimumFractionDigits: 2 })}
            </p>
          </div>

          <div className="layout-payment-modal-body-surface flex justify-center items-center min-h-[250px] rounded-xl p-4 border">
            {isPaid ? (
              <div className="flex flex-col items-center gap-4 text-green-500 animate-fade-in-up">
                <CheckCircle size={80} className="text-green-500" />
                <h4 className="text-xl font-bold">{t('paymentModal.paidTitle')}</h4>
                <p className="text-sm text-[var(--color-text-muted)]">{t('paymentModal.paidSubtitle')}</p>
              </div>
            ) : underReview ? (
              <div role="status" className="flex flex-col items-center gap-3">
                <Clock size={64} className="text-amber-500" />
                <h4 className="text-lg font-bold">{t('paymentCallback.reviewTitle')}</h4>
                <p className="text-sm text-[var(--color-text-muted)]">{t('paymentCallback.reviewDesc')}</p>
              </div>
            ) : loading ? (
              <div className="flex flex-col items-center gap-4 text-[var(--color-text-muted)]">
                <div className="layout-payment-modal-spinner w-10 h-10 border-4 rounded-full animate-spin"></div>
                <p>{t('paymentModal.creatingQr')}</p>
              </div>
            ) : error ? (
              <div className="text-red-500">
                <X size={40} className="layout-payment-modal-error-icon" />
                <p>{error}</p>
                <button onClick={createCharge} className="layout-payment-modal-retry text-sm underline">{t('paymentModal.retry')}</button>
              </div>
            ) : qrCodeUrl ? (
              <div className="flex flex-col items-center gap-2 animate-fade-in">
                <img src={qrCodeUrl} alt="PromptPay QR Code" className="w-48 h-48 rounded-lg shadow-sm bg-white p-2" />
                <div className="layout-payment-modal-hint flex items-center gap-2 text-sm text-[var(--color-text-muted)]">
                  {isConnected ? (
                    <span className="flex items-center gap-1 text-green-500"><CheckCircle size={14} /> {t('paymentModal.waitingPayment')}</span>
                  ) : (
                    <span className="flex items-center gap-1 text-yellow-500"><Clock size={14} /> {t('paymentModal.disconnectedHint')}</span>
                  )}
                </div>
              </div>
            ) : null}
          </div>

          {!isPaid && !underReview && (
            <div className="layout-payment-modal-brand-wrap flex justify-center">
              <img src="https://upload.wikimedia.org/wikipedia/commons/thumb/2/2f/PromptPay_logo.png/600px-PromptPay_logo.png" alt="PromptPay" className="h-8 object-contain opacity-70 grayscale hover:grayscale-0 transition-all" />
            </div>
          )}
        </div>

      </div>
    </div>,
    document.body
  );
}
