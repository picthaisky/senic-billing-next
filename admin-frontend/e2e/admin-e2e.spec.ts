import { test, expect } from '../../frontend/node_modules/@playwright/test/index.mjs';
import type { Page } from '../../frontend/node_modules/@playwright/test/index.mjs';

interface BillingInvoiceMock {
  id: string;
  tenantName: string;
  planName: string;
  amount: number;
  status: string;
  startDate: string;
  endDate: string;
}

interface AnnouncementMock {
  id: string;
  title: string;
  message: string;
  severity: 'Info' | 'Warning' | 'Critical';
  isActive: boolean;
  startsAt: string | null;
  endsAt: string | null;
  createdBy: string | null;
  createdAt: string;
}

async function setupAdminMocks(page: Page) {
  const invoices: BillingInvoiceMock[] = [
    {
      id: 'inv-saas-1',
      tenantName: 'บจก. สยามเทค โซลูชั่น',
      planName: 'Pro Business',
      amount: 990,
      status: 'Pending',
      startDate: '2026-11-01T00:00:00Z',
      endDate: '2026-12-01T00:00:00Z',
    },
  ];

  const plans = [
    {
      id: 'plan-1',
      name: 'Pro Business',
      monthlyPrice: 990,
      yearlyPrice: 9900,
      maxUsers: 10,
      maxDocumentsPerMonth: 1000,
      features: '["ออกเอกสารครบทุกประเภท","PromptPay QR","รายงานภาษีขาย Excel"]',
      isActive: true,
    },
  ];

  const announcements: AnnouncementMock[] = [
    {
      id: 'ann-1',
      title: 'อัปเดตระบบ Phase 14',
      message: 'เพิ่มความเสถียรของ PDF โลโก้และ e-Tax XML',
      severity: 'Info',
      isActive: true,
      startsAt: null,
      endsAt: null,
      createdBy: 'superadmin',
      createdAt: '2026-11-14T00:00:00Z',
    },
  ];

  const tenants = [
    {
      id: 'ten-1',
      companyName: 'บจก. สยามเทค โซลูชั่น',
      email: 'owner@siamtech.co.th',
      currentPlanId: 'plan-1',
      currentPlan: 'Pro Business',
      maxUsers: 10,
      maxDocumentsPerMonth: 1000,
      userCount: 4,
      documentsCreatedThisMonth: 120,
      subscriptionStatus: 'Active',
    },
  ];

  await page.route('**/api/**', async (route) => {
    const req = route.request();
    const url = new URL(req.url());
    const pathname = url.pathname;
    const method = req.method();

    const json = (body: unknown, status = 200) =>
      route.fulfill({
        status,
        contentType: 'application/json',
        body: JSON.stringify(body),
      });

    if (pathname === '/api/auth/login' && method === 'POST') {
      return json({
        success: true,
        data: {
          token: 'sa-jwt-token',
          user: {
            id: 'sa-user-1',
            username: 'superadmin',
            role: 'SuperAdmin',
            isPlatformAdmin: true,
          },
        },
      });
    }

    if (pathname === '/api/auth/me') {
      return json({
        success: true,
        data: {
          id: 'sa-user-1',
          username: 'superadmin',
          role: 'SuperAdmin',
          isPlatformAdmin: true,
        },
      });
    }

    if (pathname === '/api/superadmin/billing/stats') {
      return json({
        success: true,
        data: {
          totalTenants: 42,
          activeTenants: 39,
          totalUsers: 128,
          mrr: 19500,
          recentInvoices: invoices,
        },
      });
    }

    if (pathname === '/api/superadmin/tenants' && method === 'GET') {
      return json({ success: true, data: tenants });
    }

    if (pathname === '/api/superadmin/tenants' && method === 'POST') {
      const payload = req.postDataJSON() as Record<string, unknown>;
      const created = {
        id: `ten-${tenants.length + 1}`,
        companyName: String(payload.companyName || 'New Tenant Co.'),
        email: (payload.email as string) || 'contact@newtenant.th',
        currentPlanId: 'plan-1',
        currentPlan: 'Pro Business',
        maxUsers: 10,
        maxDocumentsPerMonth: 1000,
        userCount: 1,
        documentsCreatedThisMonth: 0,
        subscriptionStatus: 'Active',
      };
      tenants.push(created);
      return json({ success: true, data: created });
    }

    if (pathname === '/api/superadmin/tenants/ten-1/impersonate' && method === 'POST') {
      return json({
        success: true,
        data: {
          token: 'impersonate-token-xyz',
          frontendUrl: 'https://app.senic.co.th',
        },
      });
    }

    if (pathname === '/api/superadmin/plans' && method === 'GET') {
      return json({ success: true, data: plans });
    }

    if (pathname === '/api/superadmin/plans' && method === 'POST') {
      const payload = req.postDataJSON() as Record<string, unknown>;
      const created = {
        id: `plan-${plans.length + 1}`,
        name: String(payload.name || 'Enterprise'),
        monthlyPrice: Number(payload.monthlyPrice || 0),
        yearlyPrice: Number(payload.yearlyPrice || 0),
        maxUsers: Number(payload.maxUsers || 5),
        maxDocumentsPerMonth: Number(payload.maxDocumentsPerMonth || 300),
        features: String(payload.features || '[]'),
        isActive: Boolean(payload.isActive ?? true),
      };
      plans.push(created);
      return json({ success: true, data: created });
    }

    if (pathname === '/api/superadmin/billing/invoices' && method === 'GET') {
      return json({ success: true, data: invoices });
    }

    if (pathname === '/api/superadmin/billing/invoices/inv-saas-1/mark-paid' && method === 'POST') {
      invoices[0].status = 'Paid';
      return json({ success: true, data: invoices[0] });
    }

    if (pathname === '/api/superadmin/announcements' && method === 'GET') {
      return json({ success: true, data: announcements });
    }

    if (pathname === '/api/superadmin/announcements' && method === 'POST') {
      const payload = req.postDataJSON() as Partial<AnnouncementMock>;
      const created: AnnouncementMock = {
        id: `ann-${announcements.length + 1}`,
        title: payload.title || 'New Alert',
        message: payload.message || 'Maintenance scheduled',
        severity: payload.severity || 'Warning',
        isActive: payload.isActive ?? true,
        startsAt: null,
        endsAt: null,
        createdBy: 'superadmin',
        createdAt: '2026-11-14T12:00:00Z',
      };
      announcements.unshift(created);
      return json({ success: true, data: created });
    }

    return json({ success: true, data: null });
  });
}

test('While the platform manages tenants, the console shows the entitlements and changes nothing', async ({ page }) => {
  await setupAdminMocks(page);
  await page.addInitScript(() => {
    localStorage.setItem('sa_token', 'sa-jwt-token');
    localStorage.setItem('sa_locale', 'en');
  });
  const tenant = (id: string, values: Record<string, unknown>) => ({
    id, companyName: id, email: null, currentPlan: 'Platform Pro', maxUsers: 3, maxDocumentsPerMonth: -1,
    userCount: 2, documentsCreatedThisMonth: 7, managedByPlatform: true, ...values,
  });
  const writes: string[] = [];
  await page.route('**/api/superadmin/**', async (route) => {
    const pathname = new URL(route.request().url()).pathname;
    const json = (body: unknown) =>
      route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({ success: true, ...(body as object) }) });
    if (route.request().method() !== 'GET') writes.push(pathname);
    if (pathname.endsWith('/tenants')) {
      return json({
        managedByPlatform: true,
        data: [
          tenant('Working shop', { subscriptionStatus: 'Trial' }),
          tenant('Finished shop', { subscriptionStatus: 'Active', blockedReason: 'ended' }),
          tenant('Suspended shop', { subscriptionStatus: 'Suspended', blockedReason: 'status' }),
          tenant('Unknown shop', { currentPlan: 'N/A', maxUsers: -1, blockedReason: 'no_entitlement' }),
          tenant('Owner', { managedByPlatform: false, subscriptionStatus: 'Active', currentPlan: 'Old plan' }),
        ],
      });
    }
    if (pathname.endsWith('/plans')) return json({ managedByPlatform: true, data: [] });
    if (pathname.endsWith('/stats')) {
      return json({ data: { totalTenants: 5, activeTenants: 2, totalUsers: 9, managedByPlatform: true, recentInvoices: [] } });
    }
    if (pathname.endsWith('/invoices')) {
      return json({
        total: 1,
        data: [{
          id: 'bill-1', tenantName: 'Working shop', planName: 'Old plan', amount: 990, billingCycle: 'Monthly', status: 'Pending',
          startDate: '2026-11-01T00:00:00Z', endDate: '2026-12-01T00:00:00Z', createdAt: '2026-11-01T00:00:00Z', managedByPlatform: true,
        }],
      });
    }
    if (pathname.endsWith('/payments-to-review')) {
      return json({
        total: 1,
        data: [{
          chargeId: 'chrg_1', purpose: 'Subscription', tenantName: 'Working shop', subscriptionId: 'bill-1', planName: 'Old plan',
          billingCycle: 'Monthly', billStatus: 'Pending', amount: 990, currency: 'THB', reason: 'managed_by_platform', canConfirm: false,
          recordedAt: '2026-11-02T00:00:00Z',
        }],
      });
    }
    return json({ data: [] });
  });

  await page.goto('/');
  await expect(page.getByText('See the platform for income')).toBeVisible();

  await page.getByRole('link', { name: 'Tenants' }).click();
  const row = (name: string) => page.getByRole('row').filter({ hasText: name });
  await expect(page.getByRole('note')).toContainText('managed on the platform');
  await expect(page.getByRole('button', { name: 'Add Tenant' })).toHaveCount(0);
  await expect(row('Working shop')).toContainText('Trial');
  await expect(row('Working shop')).toContainText('2 / 3');
  await expect(row('Working shop')).toContainText('7 / Unlimited');
  await expect(row('Finished shop')).toContainText('Active (time has run out)');
  await expect(row('Suspended shop')).toContainText('Suspended');
  await expect(row('Unknown shop')).toContainText('No entitlement received');
  for (const name of ['Working shop', 'Finished shop', 'Suspended shop', 'Unknown shop']) {
    await expect(row(name).getByRole('combobox')).toHaveCount(0);
    await expect(row(name).getByRole('button', { name: /Suspend Tenant|Activate Tenant/ })).toHaveCount(0);
  }
  // The owner organization still uses its own fields.
  await expect(row('Owner').getByRole('combobox')).toBeVisible();
  await expect(row('Owner').getByRole('button', { name: 'Suspend Tenant' })).toBeVisible();

  await page.locator('a[href="/packages"]').first().click();
  await expect(page.getByRole('note')).toContainText('have no effect');

  await page.locator('a[href="/invoices"]').first().click();
  await expect(page.getByText('Managed on the platform', { exact: true })).toBeVisible();
  await expect(page.getByText('The platform now manages the plan. Record this payment there, or refund it')).toBeVisible();
  await expect(page.getByRole('button', { name: /Confirm/ })).toHaveCount(0);
  expect(writes).toEqual([]);
});

test('A session that has ended leads to the sign-in page once', async ({ page }) => {
  await setupAdminMocks(page);
  await page.goto('/');
  await page.evaluate(() => localStorage.setItem('sa_token', 'ended-token'));
  let refused = 0;
  await page.route('**/api/superadmin/**', (route) => {
    refused += 1;
    return route.fulfill({ status: 401 });
  });
  await page.reload();
  await expect(page.getByRole('heading', { name: 'Senic Super Admin Portal' })).toBeVisible();
  expect(refused).toBeGreaterThan(0);
  const before = refused;
  await page.waitForTimeout(1000);
  expect(refused).toBe(before);
  expect(await page.evaluate(() => localStorage.getItem('sa_token'))).toBeNull();
});

test('The console says why a change was refused, and lists shared user names', async ({ page }) => {
  await setupAdminMocks(page);
  await page.addInitScript(() => {
    localStorage.setItem('sa_token', 'sa-jwt-token');
    localStorage.setItem('sa_locale', 'en');
  });
  await page.route('**/api/superadmin/tenants/ten-1/plan', (route) =>
    route.fulfill({
      status: 409,
      contentType: 'application/json',
      body: JSON.stringify({ success: false, code: 'tenant_blocked', message: 'Activate it before you change its plan.' }),
    })
  );
  await page.route('**/api/superadmin/users/duplicate-usernames', (route) =>
    route.fulfill({
      status: 200,
      contentType: 'application/json',
      body: JSON.stringify({
        success: true,
        truncated: false,
        data: [{
          normalizedName: 'cashier',
          users: [
            { userId: 'user-1', tenantName: 'First shop', username: 'cashier', isActive: true, lastLoginAt: '2026-11-01T00:00:00Z' },
            { userId: 'user-2', tenantName: 'Second shop', username: '<b>Cashier</b>', isActive: false },
          ],
        }],
      }),
    })
  );

  await page.goto('/tenants');
  await page.getByRole('row').filter({ hasText: 'owner@siamtech.co.th' }).getByRole('combobox').selectOption('plan-1');
  // Choosing the plan it already has sends nothing, so choose "no change" first.
  await page.getByRole('row').filter({ hasText: 'owner@siamtech.co.th' }).getByRole('combobox').evaluate((el) => {
    const select = el as HTMLSelectElement;
    select.selectedIndex = 0;
    select.selectedIndex = 1;
    select.dispatchEvent(new Event('change', { bubbles: true }));
  });
  await expect(page.getByText('Activate it before you change its plan.')).toBeVisible();

  const report = page.getByText('1 user name(s) used by more than one account');
  await report.click();
  await expect(page.getByText('First shop · active')).toBeVisible();
  await expect(page.getByText('Second shop · inactive')).toBeVisible();
  await expect(page.getByText('<b>Cashier</b>')).toBeVisible(); // shown as text
  await expect(page.locator('details').getByRole('button')).toHaveCount(0); // it can only be read
});

test('Super Admin Portal enforces token isolation and completes Dashboard, Tenants, Packages, Invoices & Announcements E2E', async ({
  page,
}) => {
  const pageErrors: string[] = [];
  page.on('pageerror', (err) => pageErrors.push(err.message));

  await setupAdminMocks(page);

  // 1. Pre-seeding SME senic_token alone must NOT authenticate Admin Portal
  await page.addInitScript(() => {
    if (!localStorage.getItem('sa_token')) {
      localStorage.setItem('senic_token', 'sme-tenant-token-should-be-ignored');
    }
  });

  await page.goto('/');
  await expect(page.getByRole('heading', { name: 'Senic Super Admin Portal' })).toBeVisible();

  // 2. Super Admin Login -> Dashboard
  await page.locator('input[type="text"]').fill('superadmin');
  await page.locator('input[type="password"]').fill('e2e-test-password');
  await page.getByRole('button', { name: 'เข้าสู่ระบบ', exact: true }).click();

  await expect(page.getByRole('heading', { name: 'ภาพรวมระบบ (Platform Dashboard)' })).toBeVisible();
  await expect(page.getByText('42')).toBeVisible();
  await expect(page.getByText('฿ 19,500')).toBeVisible();

  // 3. Tenants List & Impersonation URL guard
  await page.getByRole('link', { name: 'ผู้ใช้บริการ (Tenants)' }).click();
  await expect(page.getByRole('heading', { name: 'ผู้ใช้บริการ (Tenants)' })).toBeVisible();
  await expect(page.getByText('4 / 10')).toBeVisible();

  await page.evaluate(() => {
    const win = window as Window & { __lastOpenedUrl?: string };
    window.open = (url?: string | URL) => {
      win.__lastOpenedUrl = String(url || '');
      return null;
    };
  });
  await page.getByRole('button', { name: 'เข้าดูในฐานะองค์กร' }).click();
  await expect(page.getByText(/สร้างลิงก์เข้าดู บจก\. สยามเทค โซลูชั่น สำเร็จ/)).toBeVisible();
  const openedUrl = await page.evaluate(() => (window as Window & { __lastOpenedUrl?: string }).__lastOpenedUrl);
  expect(openedUrl).toBe('https://app.senic.co.th/login#impersonate=impersonate-token-xyz');

  // 4. Packages List & Create Plan Modal
  await page.getByRole('link', { name: 'แพ็กเกจราคา (Packages)' }).click();
  await expect(page.getByRole('heading', { name: 'แพ็กเกจราคา (Subscription Plans)' })).toBeVisible();
  await expect(page.getByText('Pro Business')).toBeVisible();

  // 5. SaaS Billing Invoices & Manual Mark-Paid flow
  await page.getByRole('link', { name: 'บิลค่าบริการ SaaS' }).click();
  await expect(page.getByRole('heading', { name: 'บิลค่าบริการแพ็กเกจ (SaaS Billing Invoices)' })).toBeVisible();
  page.on('dialog', (dialog) => dialog.accept());
  await page.getByRole('button', { name: 'ยืนยันชำระเงิน' }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'ยืนยันชำระเงิน' }).click();
  await expect(page.getByText('ชำระแล้ว')).toBeVisible();

  // 6. Platform Announcements & Create Announcement flow
  await page.getByRole('link', { name: 'ประกาศส่วนกลาง' }).click();
  await expect(page.getByRole('heading', { name: 'ประกาศส่วนกลาง (Platform Announcements)' })).toBeVisible();
  await expect(page.getByText('อัปเดตระบบ Phase 14')).toBeVisible();

  await page.getByRole('button', { name: 'สร้างประกาศใหม่' }).click();
  await page.locator('form input[type="text"]').fill('แจ้งเปิดใช้งาน PromptPay เวอร์ชันใหม่');
  await page.locator('form textarea').fill('อัปเกรดการรับ Webhook สำเร็จแล้ว');
  await page.getByRole('button', { name: 'บันทึกประกาศ' }).click();
  await expect(page.getByText('แจ้งเปิดใช้งาน PromptPay เวอร์ชันใหม่')).toBeVisible();

  // 7. Toggle TH -> EN locale and verify English UI labels + Unlimited (-1) plan creation
  await page.getByTestId('admin-locale-toggle').click();
  await expect(page.getByRole('heading', { name: 'Platform Announcements' })).toBeVisible();

  await page.getByRole('link', { name: 'Pricing Plans (Packages)' }).click();
  await expect(page.getByRole('heading', { name: 'Subscription Plans' })).toBeVisible();
  await page.getByRole('button', { name: 'Add New Plan' }).click();
  await page.locator('form input[type="text"]').fill('Enterprise Unlimited');
  const numInputs = page.locator('form input[type="number"]');
  await numInputs.nth(2).fill('-1');
  await numInputs.nth(3).fill('-1');
  await page.getByRole('button', { name: 'Save Plan' }).click();
  await expect(page.getByText('Enterprise Unlimited')).toBeVisible();
  await expect(page.getByText('Unlimited').first()).toBeVisible();

  // 8. Provision New Tenant modal in Super Admin Tenants page
  await page.getByRole('link', { name: 'Organizations (Tenants)' }).click();
  await page.getByRole('button', { name: 'Add Tenant' }).click();
  await expect(page.getByRole('heading', { name: 'Provision New Tenant Organization' })).toBeVisible();
  const tenantInputs = page.locator('form input');
  await tenantInputs.nth(0).fill('Siam Provisioned Co.');
  await tenantInputs.nth(5).fill('siamadmin');
  await tenantInputs.nth(6).fill('Pass1234!');
  await page.getByRole('button', { name: 'Create Organization' }).click();
  await expect(page.getByText('Siam Provisioned Co.')).toBeVisible();

  expect(pageErrors).toEqual([]);
});
test('Admin Portal mobile viewport (390x844) provides slide-over sidebar drawer, zero horizontal overflow, and PWA offline assets', async ({
  page,
}) => {
  const pageErrors: string[] = [];
  page.on('pageerror', (err) => pageErrors.push(err.message));

  await page.setViewportSize({ width: 390, height: 844 });
  await setupAdminMocks(page);

  await page.goto('/');
  await page.locator('input[type="text"]').fill('superadmin');
  await page.locator('input[type="password"]').fill('e2e-test-password');
  await page.getByRole('button', { name: 'เข้าสู่ระบบ', exact: true }).click();
  await expect(page.getByRole('heading', { name: 'ภาพรวมระบบ (Platform Dashboard)' })).toBeVisible();

  // Check zero page-level horizontal overflow on dashboard
  const dashOverflow = await page.evaluate(() => ({
    scrollWidth: document.documentElement.scrollWidth,
    clientWidth: document.documentElement.clientWidth,
  }));
  expect(dashOverflow.scrollWidth).toBeLessThanOrEqual(dashOverflow.clientWidth + 1);

  // Open mobile hamburger menu -> navigate to Tenants -> close drawer automatically
  const openMenuBtn = page.getByRole('button', { name: 'เปิดเมนูนำทาง' });
  await expect(openMenuBtn).toBeVisible();
  await openMenuBtn.click();

  const tenantsLink = page.getByRole('link', { name: 'ผู้ใช้บริการ (Tenants)' });
  await expect(tenantsLink).toBeVisible();
  await tenantsLink.click();
  await expect(page.getByRole('heading', { name: 'ผู้ใช้บริการ (Tenants)' })).toBeVisible();

  const tenantsOverflow = await page.evaluate(() => ({
    scrollWidth: document.documentElement.scrollWidth,
    clientWidth: document.documentElement.clientWidth,
  }));
  expect(tenantsOverflow.scrollWidth).toBeLessThanOrEqual(tenantsOverflow.clientWidth + 1);

  // Verify admin PWA manifest and offline page
  const manifestRes = await page.request.get('/manifest.json');
  expect(manifestRes.ok()).toBe(true);
  const offlineRes = await page.request.get('/offline.html');
  expect(offlineRes.ok()).toBe(true);

  expect(pageErrors).toEqual([]);
});

test('Finance confirms the exact bill, resolves one payment, and reaches every page E2E', async ({ page }) => {
  const pageErrors: string[] = [];
  page.on('pageerror', (err) => pageErrors.push(err.message));
  await setupAdminMocks(page);

  const review = (n: number, extra: Record<string, unknown> = {}) => ({
    chargeId: `chrg_${n}`,
    purpose: 'Subscription',
    tenantName: 'Same Shop',
    tenantValidUntil: '2027-09-30T00:00:00Z',
    subscriptionId: `bill-${n}`,
    planName: 'Pro',
    billingCycle: 'Monthly',
    billStatus: 'Pending',
    billCreatedAt: '2026-11-01T00:00:00Z',
    expectedAmount: 790,
    documentId: null,
    documentNumber: null,
    amount: 790,
    currency: 'THB',
    reason: 'tenant_blocked',
    canConfirm: true,
    recordedAt: '2026-11-02T00:00:00Z',
    ...extra,
  });
  // Two similar bills. One has no known amount. A payment for a document can only be resolved.
  let open = [
    review(1),
    review(2, { reason: 'amount_unknown', expectedAmount: null }),
    review(3, {
      purpose: 'Document',
      subscriptionId: null,
      planName: null,
      billStatus: null,
      documentId: 'doc-3',
      documentNumber: 'INV-0003',
      reason: 'document_changed',
      canConfirm: false,
    }),
    ...Array.from({ length: 50 }, (_, i) => review(100 + i, { reason: 'refunded', canConfirm: false })),
  ];
  const bill = (id: string, extra: Record<string, unknown> = {}) => ({
    id,
    reference: `BANK-${id}`,
    hasOpenReview: false,
    tenantName: 'Same Shop',
    tenantValidUntil: '2027-09-30T00:00:00Z',
    planName: 'Pro',
    billingCycle: 'Monthly',
    amount: 1290,
    status: 'Pending',
    startDate: '2026-11-01T00:00:00Z',
    endDate: '2026-12-01T00:00:00Z',
    createdAt: '2026-11-01T00:00:00Z',
    ...extra,
  });
  const posts: { path: string; body: unknown }[] = [];
  const billQueries: string[] = [];
  let refuse: string | null = null;

  await page.route('**/api/superadmin/billing/**', async (route) => {
    const req = route.request();
    const url = new URL(req.url());
    const path = url.pathname.replace('/api/superadmin/billing', '');
    const json = (body: unknown, status = 200) =>
      route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) });
    const pageNumber = Number(url.searchParams.get('page') || '1');

    if (req.method() === 'GET' && path === '/payments-to-review') {
      return json({ success: true, data: open.slice((pageNumber - 1) * 50, pageNumber * 50), total: open.length });
    }
    if (req.method() === 'GET' && path === '/invoices') {
      billQueries.push(url.searchParams.toString());
      return pageNumber === 2 || url.searchParams.get('search')
        ? json({ success: true, data: [bill('old-bill', { hasOpenReview: true })], total: 51 })
        : json({ success: true, data: Array.from({ length: 50 }, (_, i) => bill(`new-${i}`)), total: 51 });
    }
    if (req.method() === 'POST') {
      posts.push({ path, body: req.postData() ? req.postDataJSON() : null });
      if (refuse) return json({ success: false, code: refuse }, 409);
      const body = req.postData() ? (req.postDataJSON() as { reviewedChargeId?: string }) : {};
      const done = path.endsWith('/resolve') ? path.split('/')[2] : body.reviewedChargeId;
      open = open.filter((r) => r.chargeId !== done);
      return json({ success: true, changed: true, data: { validUntil: '2027-10-30T00:00:00Z' } });
    }
    return json({ success: true, data: null });
  });

  await page.goto('/');
  await page.locator('input[type="text"]').fill('superadmin');
  await page.locator('input[type="password"]').fill('e2e-test-password');
  await page.getByRole('button', { name: 'เข้าสู่ระบบ', exact: true }).click();
  await expect(page.getByRole('heading', { name: 'ภาพรวมระบบ (Platform Dashboard)' })).toBeVisible();
  await page.getByTestId('admin-locale-toggle').click();
  await page.getByRole('link', { name: /invoices/i }).click();

  const list = page.getByRole('region', { name: /Payments Received but Not Applied/ });
  const dialog = page.getByRole('dialog');
  const rowOf = (text: string) => list.getByRole('row').filter({ hasText: text });
  await expect(list.getByRole('heading')).toContainText('(53)');
  await expect(rowOf('chrg_3').first()).toContainText('INV-0003');
  await expect(rowOf('bill-1').first()).toContainText('790.00 THB');

  // 1. An unknown amount: Finance must confirm it, and only this bill and charge are sent.
  const second = list.getByRole('row').filter({ has: page.getByRole('cell', { name: 'chrg_2', exact: true }) });
  await expect(second).toContainText('Original charge: Not known');
  await second.getByRole('button', { name: 'Confirm this bill with this payment' }).click();
  await expect(dialog).toContainText('bill-2');
  await expect(dialog).toContainText('chrg_2');
  await expect(dialog).toContainText('9/30/2027');
  const confirm = dialog.getByRole('button', { name: 'Confirm this bill with this payment' });
  await expect(confirm).toBeDisabled();
  await dialog.getByRole('checkbox').check();

  // A refusal stays in the dialog, in words.
  refuse = 'review_not_matched';
  await confirm.click();
  await expect(dialog.getByRole('alert')).toContainText('belongs to another bill');
  refuse = null;
  await confirm.click();
  await expect(dialog).toHaveCount(0);
  await expect(page.getByRole('status')).toContainText('10/30/2027');
  await expect(list.getByRole('heading')).toContainText('(52)');
  expect(posts).toEqual(
    Array(2).fill({ path: '/invoices/bill-2/mark-paid', body: { reviewedChargeId: 'chrg_2', amountConfirmed: true } }),
  );

  // 2. A document can only be resolved, with a decision and a reference.
  const third = rowOf('INV-0003');
  await expect(third.getByRole('button', { name: 'Confirm this bill with this payment' })).toHaveCount(0);
  await third.getByRole('button', { name: 'Resolve' }).click();
  const save = dialog.getByRole('button', { name: 'Save decision' });
  await expect(save).toBeDisabled();
  await dialog.getByRole('combobox').selectOption('refunded');
  await dialog.getByRole('textbox').fill('  RF-1  ');
  await save.click();
  await expect(dialog).toHaveCount(0);
  expect(posts.at(-1)).toEqual({
    path: '/payments-to-review/chrg_3/resolve',
    body: { decision: 'refunded', reference: 'RF-1' },
  });

  // 3. The next page of the review list.
  await expect(list.getByRole('heading')).toContainText('(51)');
  await list.getByRole('button', { name: 'Next' }).click();
  await expect(rowOf('chrg_149')).toHaveCount(1);
  await expect(rowOf('chrg_100')).toHaveCount(0);

  // 4. A bill that is not among the newest 50, confirmed for money received outside Omise.
  await expect(page.getByText('old-bill', { exact: true })).toHaveCount(0);
  await page.getByPlaceholder(/bill id/).fill('old-bill');
  await page.getByRole('combobox').selectOption('Pending');
  await expect(page.getByText('old-bill', { exact: true })).toBeVisible();
  expect(billQueries.at(-1)).toContain('status=Pending');
  expect(billQueries.at(-1)).toContain('search=old-bill');
  await page.getByRole('button', { name: 'Confirm Payment' }).click();
  await expect(dialog).toContainText('Outside Omise');
  await expect(dialog).toContainText('BANK-old-bill');
  await expect(dialog.getByRole('alert')).toContainText('under review');
  await dialog.getByRole('button', { name: 'Confirm Payment' }).click();
  await expect(dialog).toHaveCount(0);
  expect(posts.at(-1)).toEqual({ path: '/invoices/old-bill/mark-paid', body: null });

  expect(pageErrors).toEqual([]);
});
