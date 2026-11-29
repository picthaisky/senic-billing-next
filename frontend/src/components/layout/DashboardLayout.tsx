import { useState, useEffect } from 'react';
import { signalRClient } from '../../services/signalrClient';
import { apiClient } from '../../services/apiClient';
import Sidebar from './Sidebar';
import Header from './Header';
import BottomNav from './BottomNav';
import FloatingActionButton from './FloatingActionButton';
import FloatingAIChat from './FloatingAIChat';
import { PwaStatusBanners } from '../pwa/PwaStatusBanners';
import { useTranslation } from 'react-i18next';
import { Outlet, useLocation } from 'react-router-dom';
import AnnouncementBanner from './AnnouncementBanner';
import {
  isInWindow,
  nextWindowChange,
  readDismissed,
  rememberDismissal,
  sameAnnouncements,
  timerDelay,
  visibleAnnouncements as filterVisibleAnnouncements,
  watchAnnouncements,
  type ActiveAnnouncement,
} from './announcementDismissals.ts';
import { useAuthStore } from '../../store/useAuthStore';

export default function DashboardLayout() {
  const { t } = useTranslation();
  const location = useLocation();
  const [sidebarCollapsed, setSidebarCollapsed] = useState(() => {
    return localStorage.getItem('sidebar_collapsed') === 'true';
  });
  const userId = useAuthStore((state) => state.user?.id ?? null);
  const [announcements, setAnnouncements] = useState<ActiveAnnouncement[]>([]);
  const [dismissedKeys, setDismissedKeys] = useState<string[]>(() => readDismissed(userId));
  // The time the banner was last checked against endsAt; moved on by the timer below.
  const [now, setNow] = useState(() => Date.now());

  const toggleSidebar = () => {
    setSidebarCollapsed((prev) => {
      const next = !prev;
      localStorage.setItem('sidebar_collapsed', String(next));
      return next;
    });
  };

  useEffect(() => {
    signalRClient.connect();
    return () => {
      signalRClient.disconnect();
    };
  }, []);

  // This layout stays mounted for the whole session, so the list is asked for again: every few
  // minutes and when the tab comes back. A withdrawn (DELETE) or re-targeted announcement then goes
  // away, and one whose startsAt has come shows, without the user reloading the page.
  useEffect(
    () =>
      watchAnnouncements(
        () =>
          apiClient
            .get('/announcements/active')
            .then((res) =>
              res.data?.success && Array.isArray(res.data?.data) ? (res.data.data as ActiveAnnouncement[]) : null
            ),
        (next) => setAnnouncements((prev) => (sameAnnouncements(prev, next) ? prev : next)),
        { doc: document, win: window, token: () => useAuthStore.getState().token }
      ),
    []
  );

  // Hides an announcement the moment its endsAt passes, also between two refetches.
  useEffect(() => {
    const next = nextWindowChange(announcements, now);
    if (next === null) return undefined;
    const timer = window.setTimeout(() => setNow(Date.now()), timerDelay(next, Date.now()));
    return () => window.clearTimeout(timer);
  }, [announcements, now]);

  const dismissAnnouncement = (item: ActiveAnnouncement) => {
    setDismissedKeys((prev) => rememberDismissal(item, userId, prev));
  };

  const getPageTitle = () => {
    const path = location.pathname;
    if (path.startsWith('/dashboard')) return t('pageTitles.dashboard');
    if (path.startsWith('/customers')) return t('pageTitles.customers');
    if (path.startsWith('/products')) return t('pageTitles.products');
    if (path.startsWith('/expenses')) return t('pageTitles.expenses');
    if (path.startsWith('/purchase-orders')) return t('pageTitles.purchaseOrders');
    if (path.startsWith('/warehouses')) return t('pageTitles.warehouses');
    if (path.startsWith('/accounting')) return t('pageTitles.accounting');
    if (path.startsWith('/bank-reconciliation')) return t('pageTitles.bankReconciliation');
    if (path.startsWith('/settings')) return t('pageTitles.settings');
    if (path.startsWith('/users')) return t('pageTitles.users');
    if (path.startsWith('/audit-logs')) return t('pageTitles.auditLogs');
    if (path.startsWith('/help')) return t('pageTitles.help');
    if (path.startsWith('/profile')) return t('pageTitles.profile');
    if (path.startsWith('/documents/receipt')) return t('pageTitles.receipt');
    if (path.startsWith('/documents/cashbill')) return t('pageTitles.cashbill');
    if (path.startsWith('/documents/delivery')) return t('pageTitles.delivery');
    if (path.startsWith('/documents/quotation')) return t('pageTitles.quotation');
    if (path.startsWith('/documents/taxinvoice')) return t('pageTitles.taxinvoice');
    if (path.startsWith('/documents/creditnote')) return t('pageTitles.creditnote');
    if (path.startsWith('/documents/debitnote')) return t('pageTitles.debitnote');
    return 'Senic Billing Next';
  };

  const visibleAnnouncements = filterVisibleAnnouncements(
    announcements.filter((item) => isInWindow(item, now)),
    dismissedKeys
  );

  return (
    <div className="min-h-screen dashboard-root">
      {/* Desktop sidebar — hidden on mobile */}
      <div className="hidden md:block">
        <Sidebar collapsed={sidebarCollapsed} onToggleCollapse={toggleSidebar} />
      </div>

      {/* Main content — offset by sidebar on desktop */}
      <div className={`dashboard-main-shell ${sidebarCollapsed ? 'is-collapsed' : 'is-expanded'}`}>
        <Header pageTitle={getPageTitle()} />
        <main className="app-main-content flex-1">
          <div className="app-page-container animate-fade-in-up">
            <PwaStatusBanners />
            <AnnouncementBanner announcements={visibleAnnouncements} onDismiss={dismissAnnouncement} />
            <Outlet />
          </div>
        </main>
      </div>

      {/* Mobile navigation */}
      <div className="md:hidden">
        <BottomNav />
        <FloatingActionButton />
      </div>

      <FloatingAIChat />
    </div>
  );
}
