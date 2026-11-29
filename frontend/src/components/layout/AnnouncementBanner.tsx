import { useTranslation } from 'react-i18next';
import { Megaphone, AlertTriangle, ShieldAlert, X } from 'lucide-react';
import { dismissalKey, type ActiveAnnouncement } from './announcementDismissals.ts';

interface AnnouncementBannerProps {
  announcements: readonly ActiveAnnouncement[];
  onDismiss: (item: ActiveAnnouncement) => void;
}

const getSeverityStyles = (severity: string) => {
  if (severity === 'Critical') {
    return {
      wrapper: 'bg-rose-500/10 border-rose-500/30 text-rose-800 dark:text-rose-200',
      Icon: ShieldAlert,
      labelKey: 'header.announcementSeverityCritical',
    };
  }
  if (severity === 'Warning') {
    return {
      wrapper: 'bg-amber-500/10 border-amber-500/30 text-amber-800 dark:text-amber-200',
      Icon: AlertTriangle,
      labelKey: 'header.announcementSeverityWarning',
    };
  }
  return {
    wrapper: 'bg-blue-500/10 border-blue-500/30 text-blue-800 dark:text-blue-200',
    Icon: Megaphone,
    labelKey: 'header.announcementSeverityInfo',
  };
};

/**
 * The dismissible announcement banners above every page. Title and message are plain text:
 * they are rendered as React text nodes only (never as HTML or Markdown), and line breaks in
 * the message are kept with CSS `white-space: pre-line`.
 */
export default function AnnouncementBanner({ announcements, onDismiss }: AnnouncementBannerProps) {
  const { t } = useTranslation();

  if (announcements.length === 0) return null;

  return (
    <div className="space-y-2 mb-5" role="region" aria-label={t('header.announcementRegionAria')}>
      {announcements.map((item) => {
        const { wrapper, Icon, labelKey } = getSeverityStyles(item.severity);
        return (
          <div
            key={dismissalKey(item)}
            data-announcement-id={item.id}
            className={`rounded-xl border px-4 py-3 flex items-start justify-between gap-3 ${wrapper}`}
          >
            <div className="flex items-start gap-2.5 min-w-0">
              <Icon size={18} className="shrink-0 mt-0.5" aria-hidden="true" />
              <div className="text-sm leading-snug min-w-0 break-words whitespace-pre-line">
                <span className="sr-only">{t(labelKey)}: </span>
                <span className="font-semibold mr-1.5">{item.title}:</span>
                <span>{item.message}</span>
              </div>
            </div>
            <button
              type="button"
              onClick={() => onDismiss(item)}
              aria-label={t('header.dismissAnnouncement', { title: item.title })}
              className="p-1 rounded-lg hover:bg-black/5 shrink-0"
            >
              <X size={15} />
            </button>
          </div>
        );
      })}
    </div>
  );
}
