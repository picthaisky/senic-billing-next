import { test, expect, type Page } from '@playwright/test';

const envelope = (data: unknown) => ({
  status: 200,
  contentType: 'application/json',
  body: JSON.stringify({ success: true, message: 'สำเร็จ', data }),
});

async function setupApiMocks(page: Page, captured: { createdInvoice?: Record<string, unknown> } = {}) {
  await page.route('**/hubs/**', async (route) => {
    await route.fulfill({
      status: 200,
      contentType: 'application/json',
      body: JSON.stringify({ connectionId: 'e2e-conn', availableTransports: [] }),
    });
  });

  await page.route('**/api/**', async (route) => {
    const url = new URL(route.request().url());
    const path = url.pathname;
    const method = route.request().method();

    if (path.endsWith('/auth/login') && method === 'POST') {
      return route.fulfill(
        envelope({
          token: 'e2e-jwt-token',
          refreshToken: 'e2e-refresh',
          expiresAt: new Date(Date.now() + 8 * 3600_000).toISOString(),
          user: {
            id: '00000000-0000-0000-0000-000000000002',
            username: 'admin',
            displayName: 'System Admin',
            role: 'Admin',
            tenantId: '00000000-0000-0000-0000-000000000001',
            tenantName: 'Senic Corporation',
          },
        })
      );
    }

    if (path.endsWith('/announcements/active')) {
      return route.fulfill(
        envelope([
          {
            id: 'ann-e2e-1',
            title: 'แจ้งปิดปรับปรุงระบบทดสอบ',
            message: 'คืนนี้เวลา 02:00 น. จะมีการสำรองข้อมูลอัตโนมัติ',
            severity: 'Warning',
            isActive: true,
          },
        ])
      );
    }

    if (path.endsWith('/dashboard/summary')) {
      return route.fulfill(
        envelope({ totalRevenue: 325000, documentsIssued: 42, pendingDocuments: 3, monthlyGrowthPercent: 18.5 })
      );
    }

    if (path.endsWith('/dashboard/revenue-chart')) {
      return route.fulfill(envelope([{ month: '2026-11', goodsValue: 180000, vatAmount: 12600 }]));
    }

    if (path.endsWith('/dashboard/top-products')) {
      return route.fulfill(envelope([{ productName: 'บริการระบบบัญชี Cloud', totalRevenue: 95000, totalQuantity: 10 }]));
    }

    if (path.endsWith('/dashboard/recent-activity')) {
      return route.fulfill(envelope([]));
    }

    if (path.endsWith('/dashboard/aging-report')) {
      return route.fulfill(
        envelope({
          current: 25000,
          overdue1_30: 0,
          overdue31_60: 0,
          overdue61_90: 0,
          overdue90Plus: 0,
          totalOverdue: 0,
          customers: [],
        })
      );
    }

    if (path.endsWith('/dashboard/tax-estimator')) {
      return route.fulfill(
        envelope({
          year: 2026,
          month: 11,
          totalSalesBeforeVat: 180000,
          totalVatCollected: 12600,
          totalWhtDeducted: 2400,
          totalInputVat: 4200,
          netVatPayable: 8400,
          documentCount: 15,
        })
      );
    }

    if (path.endsWith('/dashboard/top-spenders')) {
      return route.fulfill(
        envelope([
          {
            customerId: 'cust-1',
            customerName: 'บจก. สยามพริ้นท์',
            totalOrders: 9,
            totalSpent: 145000,
            lastPurchaseDate: '2026-11-12T00:00:00Z',
          },
        ])
      );
    }

    if (path.endsWith('/products')) {
      return route.fulfill(
        envelope({
          items: [
            {
              id: 'prod-1',
              sku: 'SRV-001',
              name: 'ซอฟต์แวร์บัญชีรายปี',
              unitPrice: 1000,
              unit: 'สิทธิ์',
              stockQuantity: 50,
            },
          ],
          totalCount: 1,
        })
      );
    }

    if (path.endsWith('/customers')) {
      return route.fulfill(envelope({ items: [], totalCount: 0 }));
    }

    if (path.endsWith('/tax-invoices') && method === 'POST') {
      captured.createdInvoice = JSON.parse(route.request().postData() || '{}') as Record<string, unknown>;
      return route.fulfill(
        envelope({
          id: 'doc-created-1',
          documentNumber: 'INV-202611-0099',
        })
      );
    }

    if (path.endsWith('/audit-logs/filters')) {
      return route.fulfill(
        envelope({
          entityNames: ['DocumentHeader', 'AccountingPeriodLock'],
          actions: ['Update', 'LockPeriod'],
        })
      );
    }

    if (path.endsWith('/audit-logs')) {
      return route.fulfill(
        envelope({
          items: [
            {
              id: 'log-1',
              username: 'admin',
              action: 'Update',
              entityName: 'DocumentHeader',
              entityId: 'INV-202611-0001',
              oldValues: JSON.stringify({ status: 'Draft', grandTotal: 1070 }),
              newValues: JSON.stringify({ status: 'Issued', grandTotal: 2140 }),
              timestamp: '2026-11-14T01:30:00Z',
            },
          ],
          totalCount: 1,
          page: 1,
          pageSize: 25,
          stats: {
            totalLogs: 12,
            todayLogs: 4,
            distinctUsers: 2,
            latestTimestamp: '2026-11-14T01:30:00Z',
          },
        })
      );
    }

    if (path.includes('/accounting/summary')) {
      return route.fulfill(
        envelope({
          totalAssets: 500000,
          totalLiabilities: 120000,
          totalEquity: 380000,
          revenue: 250000,
          expenses: 110000,
          netProfit: 140000,
        })
      );
    }

    if (path.includes('/bank-reconciliation/summary')) {
      return route.fulfill(
        envelope({
          totalTransactions: 0,
          matchedCount: 0,
          suggestedCount: 0,
          unmatchedCount: 0,
          matchedDepositsTotal: 0,
          unmatchedDepositsTotal: 0,
        })
      );
    }

    if (path.includes('/bank-reconciliation/candidates')) {
      return route.fulfill(envelope({ documents: [], expenses: [] }));
    }

    if (path.endsWith('/notifications/feed')) {
      return route.fulfill(
        envelope([
          {
            id: 'notif-e2e-1',
            title: 'เกินกำหนดชำระ INV-202611-0001',
            detail: 'บจก. สยามพริ้นท์ • ฿12,500.00',
            timeLabel: '2 ชั่วโมงที่แล้ว',
            occurredAt: new Date().toISOString(),
            tone: 'danger',
            route: '/documents/taxinvoice',
          },
        ])
      );
    }

    if (path.endsWith('/search')) {
      const q = (url.searchParams.get('q') || '').toLowerCase();
      const items = q.includes('siam') || q.includes('inv')
        ? [
            {
              id: 'search-doc-1',
              category: 'document',
              title: 'INV-202611-0001',
              subtitle: 'บจก. สยามพริ้นท์ • ฿12,500.00',
              badge: 'Issued',
              route: '/documents/taxinvoice',
            },
          ]
        : [];
      return route.fulfill(envelope({ query: q, items }));
    }

    if (path.endsWith('/payments/callback-status')) {
      const docId = url.searchParams.get('documentId') || '';
      if (docId === 'doc-paid-1') {
        return route.fulfill({
          status: 200,
          contentType: 'application/json',
          body: JSON.stringify({
            success: true,
            documentId: 'doc-paid-1',
            documentNumber: 'INV-202611-0099',
            documentType: 'TaxInvoice',
            status: 'Paid',
            isPaid: true,
            grandTotal: 2140,
            paymentStatus: 'successful',
          }),
        });
      }
      if (docId === 'doc-pending-1') {
        return route.fulfill({
          status: 200,
          contentType: 'application/json',
          body: JSON.stringify({
            success: true,
            documentId: 'doc-pending-1',
            documentNumber: 'INV-202611-0088',
            documentType: 'TaxInvoice',
            status: 'Issued',
            isPaid: false,
            grandTotal: 1070,
            paymentStatus: 'pending',
          }),
        });
      }
      return route.fulfill({
        status: 404,
        contentType: 'application/json',
        body: JSON.stringify({ success: false, message: 'Not found' }),
      });
    }

    if (path.endsWith('/tenants/current') && method === 'GET') {
      return route.fulfill(
        envelope({
          id: '00000000-0000-0000-0000-000000000001',
          companyName: 'Senic Corporation',
          taxId: '0105559999999',
          email: 'billing@senic.co.th',
          phone: '02-123-4567',
          address: '99 Sathorn, Bangkok',
          branchName: 'สำนักงานใหญ่',
          logoUrl: '',
        })
      );
    }

    if (path.endsWith('/subscriptions/current')) {
      return route.fulfill(
        envelope({
          subscriptionStatus: 'Active',
          subscriptionValidUntil: '2026-12-31T00:00:00Z',
          currentPlan: {
            id: 'plan-free',
            name: 'Free Starter',
            monthlyPrice: 0,
            yearlyPrice: 0,
            maxUsers: 2,
            maxDocumentsPerMonth: 20,
            features: '["ออกเอกสารพื้นฐาน"]',
          },
          usage: {
            currentMonthDocuments: 3,
            maxDocumentsPerMonth: 20,
            currentUsers: 1,
            maxUsers: 2,
          },
          availablePlans: [
            {
              id: 'plan-free',
              name: 'Free Starter',
              monthlyPrice: 0,
              yearlyPrice: 0,
              maxUsers: 2,
              maxDocumentsPerMonth: 20,
              features: '["ออกเอกสารพื้นฐาน"]',
            },
            {
              id: 'plan-pro',
              name: 'Pro Business',
              monthlyPrice: 990,
              yearlyPrice: 9900,
              maxUsers: 10,
              maxDocumentsPerMonth: 500,
              features: '["PromptPay QR","e-Tax XML"]',
            },
          ],
        })
      );
    }

    if (path.endsWith('/subscriptions/checkout') && method === 'POST') {
      return route.fulfill({
        status: 200,
        contentType: 'application/json',
        body: JSON.stringify({
          success: true,
          requiresPayment: true,
          paymentMethod: 'promptpay',
          status: 'Pending',
          subscriptionId: 'sub-e2e-pp-1',
          chargeId: 'chrg_e2e_pp',
          qrCodeUrl: 'data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=',
          amount: 990,
          billingCycle: 'Monthly',
          planName: 'Pro Business',
        }),
      });
    }

    if (path.endsWith('/subscriptions/status/sub-e2e-pp-1')) {
      return route.fulfill({
        status: 200,
        contentType: 'application/json',
        body: JSON.stringify({
          success: true,
          status: 'Pending',
          isPaid: false,
          subscriptionId: 'sub-e2e-pp-1',
        }),
      });
    }

    if (path.endsWith('/auth/forgot-password') && method === 'POST') {
      return route.fulfill(envelope(null));
    }

    if (path.endsWith('/auth/signup-tenant') && method === 'POST') {
      return route.fulfill(
        envelope({
          token: 'e2e-signup-jwt',
          refreshToken: 'e2e-refresh',
          expiresAt: new Date(Date.now() + 8 * 3600_000).toISOString(),
          user: {
            id: 'user-signup-1',
            username: 'founder1',
            displayName: 'New Organization',
            role: 'Admin',
            tenantId: 'ten-signup-1',
            tenantName: 'บจก. สตาร์ทอัพ ใหม่',
          },
        })
      );
    }

    return route.fulfill(envelope([]));
  });
}

test('Login, Dashboard Top Spenders, Platform Announcement, Invoice Form, Audit Explorer & Lazy Routes work E2E', async ({
  page,
}) => {
  const pageErrors: string[] = [];
  page.on('pageerror', (err) => pageErrors.push(err.message));

  const captured: { createdInvoice?: Record<string, unknown> } = {};
  await setupApiMocks(page, captured);

  // 1. Login -> Dashboard
  await page.goto('/login');
  await page.getByPlaceholder('admin').fill('admin');
  await page.locator('input[type="password"]').fill('e2e-test-password');
  await page.getByRole('button', { name: 'เข้าสู่ระบบ' }).click();

  await expect(page).toHaveURL(/\/dashboard$/);
  await expect(page.getByText('แจ้งปิดปรับปรุงระบบทดสอบ:')).toBeVisible();
  await expect(page.getByText('บจก. สยามพริ้นท์')).toBeVisible();

  // Dismiss announcement banner
  await page.getByRole('button', { name: 'ปิดประกาศ แจ้งปิดปรับปรุงระบบทดสอบ' }).click();
  await expect(page.getByText('แจ้งปิดปรับปรุงระบบทดสอบ:')).toBeHidden();

  // 1b. Live Notification Bell & Bilingual TH/EN Switcher + Global Search (⌘K)
  await page.getByRole('button', { name: /การแจ้งเตือน \(1 รายการใหม่\)/ }).click();
  await expect(page.getByText('เกินกำหนดชำระ INV-202611-0001')).toBeVisible();
  await page.keyboard.press('Escape');

  await page.getByRole('button', { name: 'เปลี่ยนภาษาเป็น English' }).click();
  await expect(page.getByRole('button', { name: 'Credit Note (CN)' })).toBeVisible();
  await expect(page.getByRole('heading', { name: 'Business Overview' })).toBeVisible();
  await expect(page.getByRole('heading', { name: 'Tax Estimator' })).toBeVisible();
  await expect(page.getByRole('heading', { name: 'Top Spenders' })).toBeVisible();
  await expect(page.getByRole('heading', { name: 'Recent Documents' })).toBeVisible();

  await page.getByRole('button', { name: 'Switch language to Thai' }).click();
  await expect(page.getByRole('button', { name: 'ใบลดหนี้ (CN)' })).toBeVisible();
  await expect(page.getByRole('heading', { name: 'ภาพรวมธุรกิจ' })).toBeVisible();

  const searchBox = page.getByPlaceholder('ค้นหาเอกสาร, ลูกค้า, สินค้า...').first();
  await searchBox.fill('INV');
  await expect(page.getByRole('option').filter({ hasText: 'INV-202611-0001' })).toBeVisible();
  await searchBox.press('Escape');

  // 1c. Bilingual Toggle on Documents List Page
  await page.goto('/documents/taxinvoice');
  await expect(page.getByRole('heading', { name: 'รายการใบกำกับภาษี' })).toBeVisible();
  await page.getByRole('button', { name: 'เปลี่ยนภาษาเป็น English' }).click();
  await expect(page.getByRole('heading', { name: 'Tax Invoice List' })).toBeVisible();
  await expect(page.getByRole('link', { name: 'New Tax Invoice' })).toBeVisible();
  await page.getByRole('button', { name: 'Switch language to Thai' }).click();
  await expect(page.getByRole('heading', { name: 'รายการใบกำกับภาษี' })).toBeVisible();

  // 2. Create Tax Invoice with Local Date & DueDate
  page.on('dialog', (dialog) => dialog.accept());
  await page.goto('/documents/taxinvoice/create');
  await expect(page.getByText('สร้างใบกำกับภาษี')).toBeVisible();

  const docDateVal = await page.getByLabel('วันที่ออกเอกสาร').inputValue();
  expect(docDateVal).toMatch(/^\d{4}-\d{2}-\d{2}$/);
  await page.getByLabel('วันครบกำหนดชำระ').fill('2026-12-14');
  await page.getByPlaceholder('พิมพ์เพื่อค้นหา...').fill('บริษัท ทดสอบ อีทูอี จำกัด');
  await page.getByPlaceholder('เลข 13 หลัก').fill('0105561234567');
  await page.getByPlaceholder('ชื่อสินค้า / รายละเอียด').first().fill('ซอฟต์แวร์บัญชีรายปี');
  await page.getByLabel('จำนวน').first().fill('2');
  await page.getByLabel('ราคาต่อหน่วย').first().fill('1000');

  await page.getByRole('button', { name: 'บันทึกเอกสาร' }).click();
  await expect
    .poll(() => captured.createdInvoice?.customerName)
    .toBe('บริษัท ทดสอบ อีทูอี จำกัด');
  expect(String(captured.createdInvoice?.dueDate || '')).toContain('2026-12-14');

  // 3. Audit Log Explorer & Diff Modal + Bilingual Toggle
  await page.goto('/audit-logs');
  await expect(page.getByText('ประวัติการใช้งานและตรวจสอบ (Audit Log Explorer)')).toBeVisible();
  await expect(page.getByText('INV-202611-0001')).toBeVisible();

  await page.getByRole('button', { name: 'เปลี่ยนภาษาเป็น English' }).click();
  await expect(page.locator('h1').first()).not.toContainText(/[\u0E00-\u0E7F]/);
  await page.getByRole('button', { name: 'Switch language to Thai' }).click();
  await expect(page.getByText('ประวัติการใช้งานและตรวจสอบ (Audit Log Explorer)')).toBeVisible();

  await page.getByRole('button', { name: 'ดู Diff' }).click();
  await expect(page.getByText('ข้อมูลเดิม (OldValues)')).toBeVisible();
  await expect(page.getByText('ข้อมูลใหม่ (NewValues)')).toBeVisible();
  await page.getByRole('button', { name: 'ปิดหน้าต่าง' }).click();

  // 4. Verify lazy-loaded Phase 9–11 pages mount cleanly & toggle TH/EN cleanly
  const routes: Array<[string, string]> = [
    ['/accounting', 'บัญชีอัตโนมัติ & งบการเงิน (Auto-Accounting)'],
    ['/bank-reconciliation', 'กระทบยอดธนาคาร (Bank Reconciliation)'],
    ['/purchase-orders', 'จัดซื้อ & ใบสั่งซื้อ (Purchase Orders & Vendors)'],
    ['/warehouses', 'คลังสินค้าหลายสาขา (Multi-Warehouse & Stock Ledger)'],
    ['/expenses', 'ค่าใช้จ่าย & ภาษีซื้อ (Expenses & Input VAT)'],
  ];

  for (const [routePath, headingText] of routes) {
    await page.goto(routePath);
    await expect(page.getByText(headingText)).toBeVisible();
  }

  // Toggle TH/EN on Enterprise Accounting & Expenses pages
  await page.goto('/accounting');
  await expect(page.getByText('บัญชีอัตโนมัติ & งบการเงิน (Auto-Accounting)')).toBeVisible();
  await page.getByRole('button', { name: 'เปลี่ยนภาษาเป็น English' }).click();
  await expect(page.locator('h1').first()).not.toContainText(/[\u0E00-\u0E7F]/);
  await page.getByRole('button', { name: 'Switch language to Thai' }).click();
  await expect(page.getByText('บัญชีอัตโนมัติ & งบการเงิน (Auto-Accounting)')).toBeVisible();

  await page.goto('/expenses');
  await expect(page.getByText('ค่าใช้จ่าย & ภาษีซื้อ (Expenses & Input VAT)')).toBeVisible();
  await page.getByRole('button', { name: 'เปลี่ยนภาษาเป็น English' }).click();
  await expect(page.locator('h1').first()).not.toContainText(/[\u0E00-\u0E7F]/);
  await page.getByRole('button', { name: 'Switch language to Thai' }).click();
  await expect(page.getByText('ค่าใช้จ่าย & ภาษีซื้อ (Expenses & Input VAT)')).toBeVisible();

  // 5. Phase 16 Deep Bilingual Toggle on Products, Customers & Settings pages
  await page.goto('/products');
  await expect(page.getByRole('heading', { name: 'รายการสินค้า / บริการ' })).toBeVisible();
  await page.getByRole('button', { name: 'เปลี่ยนภาษาเป็น English' }).first().click();
  await expect(page.getByRole('heading', { name: 'Products & Services' }).first()).toBeVisible();
  await expect(page.getByRole('button', { name: 'Add Product' })).toBeVisible();
  await page.getByRole('button', { name: 'Switch language to Thai' }).first().click();
  await expect(page.getByRole('heading', { name: 'รายการสินค้า / บริการ' })).toBeVisible();

  await page.goto('/customers');
  await expect(page.getByRole('heading', { name: 'รายชื่อลูกค้า' })).toBeVisible();
  await page.getByRole('button', { name: 'เปลี่ยนภาษาเป็น English' }).first().click();
  await expect(page.getByRole('heading', { name: 'Customers' }).first()).toBeVisible();
  await expect(page.getByRole('button', { name: 'Add Customer' })).toBeVisible();
  await page.getByRole('button', { name: 'Switch language to Thai' }).first().click();
  await expect(page.getByRole('heading', { name: 'รายชื่อลูกค้า' })).toBeVisible();

  await page.goto('/settings');
  await expect(page.getByRole('heading', { name: 'ตั้งค่าระบบ' }).first()).toBeVisible();
  await page.getByRole('button', { name: 'เปลี่ยนภาษาเป็น English' }).first().click();
  await expect(page.getByRole('heading', { name: 'System Settings' }).first()).toBeVisible();
  await page.getByRole('button', { name: 'Switch language to Thai' }).first().click();
  await expect(page.getByRole('heading', { name: 'ตั้งค่าระบบ' }).first()).toBeVisible();

  // 6. Phase 20 Help Center & Expert Accountant Knowledge verification
  await page.getByTestId('header-help-btn').click();
  await expect(page).toHaveURL(/\/help/);
  await expect(
    page.getByRole('heading', { name: 'คู่มือการใช้งานทุกเมนู & ความรู้การทำบัญชีในระบบ' }),
  ).toBeVisible();

  await page.getByTestId('help-search-input').fill('2130');
  await page.getByTestId('help-guide-item-taxinvoice').click();
  await expect(page.getByTestId('help-guide-detail')).toContainText('1130');
  await expect(page.getByTestId('help-guide-detail')).toContainText('2130');

  await page.getByTestId('help-tab-academy').click();
  await expect(page.getByTestId('help-academy-view')).toBeVisible();
  await expect(page.getByText('ภ.พ. 30')).toBeVisible();
  await expect(page.getByText('0 / 6')).toBeVisible();
  await page.getByTestId('help-academy-view').locator('input[type="checkbox"]').first().click();
  await expect(page.getByText('1 / 6')).toBeVisible();

  await page.getByRole('button', { name: 'เปลี่ยนภาษาเป็น English' }).first().click();
  await expect(
    page.getByRole('heading', { name: 'Complete Menu Guides & Expert System Accounting Manual' }),
  ).toBeVisible();
  await page.getByRole('button', { name: 'Switch language to Thai' }).first().click();
  await expect(
    page.getByRole('heading', { name: 'คู่มือการใช้งานทุกเมนู & ความรู้การทำบัญชีในระบบ' }),
  ).toBeVisible();

  expect(pageErrors).toEqual([]);
});
test('Payment Callback route renders paid, pending refresh & missing-reference states E2E', async ({
  page,
}) => {
  const pageErrors: string[] = [];
  page.on('pageerror', (err) => pageErrors.push(err.message));

  await setupApiMocks(page);

  let callbackHits = 0;
  page.on('request', (req) => {
    if (req.url().includes('/api/payments/callback-status')) {
      callbackHits += 1;
    }
  });

  // 1. Paid callback status
  await page.goto('/payments/callback?documentId=doc-paid-1');
  await expect(page.getByText('INV-202611-0099')).toBeVisible();
  await expect(page.getByText('฿2,140.00')).toBeVisible();
  await expect(page.locator('a[href="/print/doc-paid-1"]')).toBeVisible();
  await expect(page.locator('a[href="/login"]')).toBeVisible();

  // 2. Pending callback status + manual refresh re-query
  await page.goto('/payments/callback?documentId=doc-pending-1');
  await expect(page.getByText('INV-202611-0088')).toBeVisible();
  await expect(page.getByText('฿1,070.00')).toBeVisible();
  const hitsBeforeRefresh = callbackHits;
  await page.locator('button').first().click();
  await expect.poll(() => callbackHits).toBeGreaterThan(hitsBeforeRefresh);

  // 3. Missing query reference state
  await page.goto('/payments/callback');
  await expect(page.locator('h1').first()).toBeVisible();
  await expect(page.locator('a[href="/login"]')).toBeVisible();

  expect(pageErrors).toEqual([]);
});
test('Login Forgot Password / Signup Tenant and Settings SaaS Checkout Modal work E2E', async ({
  page,
}) => {
  const pageErrors: string[] = [];
  page.on('pageerror', (err) => pageErrors.push(err.message));

  await setupApiMocks(page);

  // 1. Login -> Forgot Password -> Self-Service Signup
  await page.goto('/login');
  await page.getByRole('button', { name: 'ลืมรหัสผ่าน?' }).click();
  await page.locator('input[type="text"]').fill('admin@senic.co.th');
  await page.getByRole('button', { name: 'ส่งลิงก์ตั้งรหัสผ่านใหม่' }).click();
  await expect(page.getByText(/ลิงก์ตั้งรหัสผ่านใหม่ถูกส่ง/)).toBeVisible();

  await page.getByRole('button', { name: 'กลับไปหน้าเข้าสู่ระบบ' }).click();
  await page.getByRole('button', { name: 'สมัครเปิดใช้งานองค์กรใหม่' }).click();
  await page.locator('form input[type="text"]').first().fill('บจก. สตาร์ทอัพ ใหม่');
  const signupTextInputs = page.locator('form input[type="text"]');
  await signupTextInputs.last().fill('founder1');
  await page.locator('form input[type="password"]').fill('SecretPass123!');
  await page.getByRole('button', { name: 'เปิดใช้งานองค์กรใหม่' }).click();
  await expect(page).toHaveURL(/\/dashboard/);

  // 2. Settings -> Open Checkout Modal -> PromptPay QR
  await page.goto('/settings');
  await expect(page.getByText('Pro Business')).toBeVisible();
  await page.getByRole('button', { name: 'เลือกแพ็กเกจนี้' }).first().click();
  await expect(page.getByText(/อัปเกรดแพ็กเกจ \/ ชำระค่าบริการ: Pro Business/)).toBeVisible();
  await page.getByRole('button', { name: 'ดำเนินการชำระเงิน / เปิดใช้งาน' }).click();
  await expect(page.getByAltText('PromptPay QR')).toBeVisible();
  await expect(page.getByRole('button', { name: 'ตรวจสอบสถานะการชำระ' })).toBeVisible();

  expect(pageErrors).toEqual([]);
});
test('Mobile viewport (390x844) renders responsive navigation, non-overlapping AI chat & FAB, responsive tables, and PWA offline assets', async ({
  page,
}) => {
  const pageErrors: string[] = [];
  page.on('pageerror', (err) => pageErrors.push(err.message));

  await page.setViewportSize({ width: 390, height: 844 });
  await setupApiMocks(page);

  await page.goto('/login');
  await page.getByPlaceholder('admin').fill('admin');
  await page.locator('input[type="password"]').fill('e2e-test-password');
  await page.getByRole('button', { name: 'เข้าสู่ระบบ' }).click();
  await expect(page).toHaveURL(/\/dashboard/);

  // 1. Check horizontal overflow across key mobile pages
  for (const route of ['/dashboard', '/documents/taxinvoice', '/accounting', '/warehouses', '/settings']) {
    await page.goto(route);
    await page.waitForLoadState('networkidle');
    const overflow = await page.evaluate(() => ({
      scrollWidth: document.documentElement.scrollWidth,
      clientWidth: document.documentElement.clientWidth,
    }));
    expect(overflow.scrollWidth).toBeLessThanOrEqual(overflow.clientWidth + 1);
  }

  // 2. Verify BottomNav & scrollable More bottom sheet + Escape close
  await page.goto('/dashboard');
  const moreBtn = page.locator('.layout-bottom-nav button', { hasText: 'เพิ่มเติม' });
  await expect(moreBtn).toBeVisible();
  await moreBtn.click();
  const moreSheet = page.locator('#mobile-more-sheet');
  await expect(moreSheet).toBeVisible();
  await page.keyboard.press('Escape');
  await expect(moreSheet).toHaveCount(0);

  // 3. Verify FloatingAIChat trigger does not collide with FloatingActionButton on mobile
  const aiBtn = page.getByRole('button', { name: 'เปิดผู้ช่วย AI ด้านบัญชีและบิลลิ่ง' });
  const fabBtn = page.locator('.layout-fab-main');
  await expect(aiBtn).toBeVisible();
  await expect(fabBtn).toBeVisible();
  const aiBox = await aiBtn.boundingBox();
  const fabBox = await fabBtn.boundingBox();
  expect(aiBox).not.toBeNull();
  expect(fabBox).not.toBeNull();
  if (aiBox && fabBox) {
    const horizontalOverlap = aiBox.x < fabBox.x + fabBox.width && aiBox.x + aiBox.width > fabBox.x;
    const verticalOverlap = aiBox.y < fabBox.y + fabBox.height && aiBox.y + aiBox.height > fabBox.y;
    expect(horizontalOverlap && verticalOverlap).toBe(false);
  }

  // 4. Verify PWA manifest, icons, and offline fallback page load
  const manifestRes = await page.request.get('/manifest.json');
  expect(manifestRes.ok()).toBe(true);
  const manifestJson = await manifestRes.json();
  expect(manifestJson.display).toBe('standalone');

  const offlineRes = await page.request.get('/offline.html');
  expect(offlineRes.ok()).toBe(true);
  expect(await offlineRes.text()).toContain('Senic Billing Next PWA');

  expect(pageErrors).toEqual([]);
});

for (const { language, pay, notice } of [
  { language: 'th', pay: 'สแกนชำระเงิน (PromptPay)', notice: 'ได้รับเงินแล้ว อยู่ระหว่างตรวจสอบ' },
  { language: 'en', pay: 'Pay Online (PromptPay)', notice: 'Payment Received, Being Checked' },
]) {
  test(`A customer whose document payment is under review is not asked to pay again (${language}) E2E`, async ({ page }) => {
    const pageErrors: string[] = [];
    page.on('pageerror', (err) => pageErrors.push(err.message));
    await page.addInitScript((value) => {
      localStorage.setItem('senic-locale-storage', JSON.stringify({ state: { language: value }, version: 0 }));
    }, language);
    await setupApiMocks(page);

    const state = { status: 'Sent', underReview: false, refuse: null as null | { status: number; body: unknown } };
    const calls = { charges: 0, checks: 0 };
    const json = (body: unknown, status = 200) => ({ status, contentType: 'application/json', body: JSON.stringify(body) });

    await page.route('**/api/documents/doc-review/public', (route) =>
      route.fulfill(
        json({
          success: true,
          data: {
            document: {
              id: 'doc-review',
              documentType: 'TaxInvoice',
              documentNumber: 'INV-REVIEW',
              status: state.status,
              grandTotal: 990,
              lines: [],
            },
            companyName: 'Shop',
            underReview: state.underReview,
          },
        }),
      ),
    );
    await page.route('**/api/payments/doc-review/promptpay', (route) => {
      calls.charges += 1;
      return route.fulfill(
        state.refuse
          ? json(state.refuse.body, state.refuse.status)
          : json({ chargeId: 'chrg_e2e', qrCodeUrl: 'data:image/gif;base64,R0lGODlhAQABAAAAACw=', amount: 990 }),
      );
    });
    await page.route('**/api/payments/callback-status**', (route) => {
      calls.checks += 1;
      return route.fulfill(json({ success: true, status: state.status, underReview: state.underReview, isPaid: false }));
    });

    const payButton = page.getByRole('button', { name: pay });
    const qr = page.getByAltText('PromptPay QR Code');

    // 1. The payment goes to review while the QR code is open: the code disappears and the notice appears.
    await page.clock.install();
    await page.goto('/print/doc-review');
    await page.clock.runFor(1000);
    await payButton.click();
    await page.clock.runFor(1000);
    await expect(qr).toBeVisible();
    await page.clock.runFor(6000);
    await expect.poll(() => calls.checks).toBe(1);
    await expect(qr).toBeVisible();
    state.underReview = true;
    await page.clock.runFor(6000);
    await expect(page.getByText(notice).first()).toBeVisible();
    await expect(qr).toHaveCount(0);
    await expect(payButton).toHaveCount(0);
    const checks = calls.checks;
    await page.clock.runFor(20_000);
    expect(calls).toEqual({ charges: 1, checks }); // no more checks, and no second charge

    // 2. After a reload there is still no way to pay.
    await page.goto('/print/doc-review');
    await page.clock.runFor(1000);
    await expect(page.getByText(notice)).toBeVisible();
    await expect(payButton).toHaveCount(0);

    // 3. The page was opened before the review: the API refuses, and the same notice appears.
    state.underReview = false;
    state.refuse = { status: 409, body: { success: false, code: 'payment_under_review', message: 'server text' } };
    await page.goto('/print/doc-review');
    await page.clock.runFor(1000);
    await payButton.click();
    await page.clock.runFor(1000);
    await expect(page.getByText(notice)).toBeVisible();
    await expect(qr).toHaveCount(0);
    expect(calls.charges).toBe(2);

    // 4. Any other error that is not plain text is shown as text too.
    state.refuse = { status: 400, body: { title: 'Bad Request', errors: { documentId: ['bad'] } } };
    await page.goto('/print/doc-review');
    await page.clock.runFor(1000);
    await payButton.click();
    await page.clock.runFor(1000);
    await expect(page.locator('.layout-payment-modal-retry')).toBeVisible();

    // 5. Paid while the QR code is open, without any live event: the page shows it and loads again.
    state.refuse = null;
    await page.goto('/print/doc-review');
    await page.clock.runFor(1000);
    await payButton.click();
    await page.clock.runFor(1000);
    await expect(qr).toBeVisible();
    state.status = 'Paid';
    await page.clock.runFor(6000);
    await expect(qr).toHaveCount(0);
    await expect(page.locator('.layout-payment-modal')).toBeVisible();
    await page.clock.runFor(4000);
    await expect(page.locator('.layout-payment-modal')).toHaveCount(0);
    await page.clock.runFor(1000);
    await expect(payButton).toHaveCount(0);

    expect(pageErrors).toEqual([]);
  });
}

// ── Sign-up and the plan while the platform decides it ───────────────────

const json = (status: number, body: unknown) => ({
  status,
  contentType: 'application/json',
  body: JSON.stringify(body),
});

async function signIn(page: Page) {
  await page.goto('/login');
  await page.getByPlaceholder('admin').fill('admin');
  await page.locator('input[type="password"]').fill('e2e-test-password');
  await page.getByRole('button', { name: 'เข้าสู่ระบบ' }).click();
  await expect(page).toHaveURL(/\/dashboard$/);
}

test('Closed sign-up: the form is not offered, and a configured https page is linked instead E2E', async ({ page }) => {
  const pageErrors: string[] = [];
  page.on('pageerror', (err) => pageErrors.push(err.message));
  await setupApiMocks(page);

  let config: Record<string, unknown> = { demoLoginEnabled: false, signupEnabled: false, signupUrl: null };
  let signups = 0;
  await page.route('**/api/auth/config', (route) => route.fulfill(envelope(config)));
  await page.route('**/api/auth/signup-tenant', (route) => {
    signups += 1;
    return route.fulfill(json(403, { success: false, code: 'tenant_managed_by_platform', message: 'closed' }));
  });

  // 1. Closed, nowhere else to go: a plain note.
  await page.goto('/login');
  await expect(page.getByText('ขณะนี้ปิดรับสมัครผ่านหน้านี้ กรุณาติดต่อผู้ให้บริการ')).toBeVisible();
  await expect(page.getByRole('button', { name: 'สมัครเปิดใช้งานองค์กรใหม่' })).toHaveCount(0);
  await expect(page.getByRole('link', { name: 'สมัครเปิดใช้งานองค์กรใหม่' })).toHaveCount(0);

  // 2. Closed, with the platform's page: a link to it. Anything but https is not linked.
  config = { ...config, signupUrl: 'https://signup.example.com/billing' };
  await page.reload();
  await expect(page.getByRole('link', { name: 'สมัครเปิดใช้งานองค์กรใหม่' })).toHaveAttribute(
    'href',
    'https://signup.example.com/billing'
  );
  await expect(page.getByRole('button', { name: 'สมัครเปิดใช้งานองค์กรใหม่' })).toHaveCount(0);

  config = { ...config, signupUrl: 'javascript:alert(1)' };
  await page.reload();
  await expect(page.getByText('ขณะนี้ปิดรับสมัครผ่านหน้านี้ กรุณาติดต่อผู้ให้บริการ')).toBeVisible();
  await expect(page.getByRole('link', { name: 'สมัครเปิดใช้งานองค์กรใหม่' })).toHaveCount(0);

  // 3. It closed while the form was open: the refusal leads back to sign-in, which says so.
  config = { demoLoginEnabled: false, signupEnabled: true, signupUrl: null };
  await page.reload();
  await page.getByRole('button', { name: 'สมัครเปิดใช้งานองค์กรใหม่' }).click();
  await page.locator('form input[type="text"]').first().fill('บจก. มาช้า');
  await page.locator('form input[type="text"]').last().fill('late1');
  await page.locator('form input[type="password"]').fill('SecretPass123!');
  await page.getByRole('button', { name: 'เปิดใช้งานองค์กรใหม่' }).click();
  await expect(page.getByRole('button', { name: 'เข้าสู่ระบบ', exact: true })).toBeVisible();
  await expect(page.getByText('ขณะนี้ปิดรับสมัครผ่านหน้านี้ กรุณาติดต่อผู้ให้บริการ').first()).toBeVisible();
  await expect(page.getByRole('button', { name: 'สมัครเปิดใช้งานองค์กรใหม่' })).toHaveCount(0);
  await expect(page).toHaveURL(/\/login/);
  expect(signups).toBe(1);

  expect(pageErrors).toEqual([]);
});

test('A refused sign-in for a blocked organization says why and links to the manage page E2E', async ({ page }) => {
  await setupApiMocks(page);
  await page.route('**/api/auth/login', (route) =>
    route.fulfill(
      json(403, {
        success: false,
        code: 'subscription_inactive',
        message: 'แพ็กเกจขององค์กรหมดอายุแล้ว',
        status: 'Expired',
        reason: 'status',
        manageUrl: 'https://account.example.com/plans',
      })
    )
  );

  await page.goto('/login');
  await page.getByPlaceholder('admin').fill('admin');
  await page.locator('input[type="password"]').fill('e2e-test-password');
  await page.getByRole('button', { name: 'เข้าสู่ระบบ' }).click();

  await expect(page.getByRole('alert')).toContainText('แพ็กเกจขององค์กรหมดอายุแล้ว');
  await expect(page.getByRole('link', { name: 'จัดการแพ็กเกจ / ติดต่อผู้ให้บริการ' })).toHaveAttribute(
    'href',
    'https://account.example.com/plans'
  );
  await expect(page).toHaveURL(/\/login$/);
});

test('Settings shows the entitlement and sells nothing while the platform decides the plan E2E', async ({ page }) => {
  const pageErrors: string[] = [];
  page.on('pageerror', (err) => pageErrors.push(err.message));
  await setupApiMocks(page);

  let current: Record<string, unknown> = {
    managedByPlatform: true,
    manageUrl: 'https://account.example.com/plans',
    entitlement: {
      exists: true,
      mayWork: true,
      planName: 'Growth',
      status: 'Trial',
      blockedReason: null,
      validUntil: '2027-01-14T17:00:00Z',
      blockAfter: '2027-01-21T17:00:00Z',
    },
    subscriptionStatus: 'Trial',
    subscriptionValidUntil: '2027-01-14T17:00:00Z',
    usage: { currentMonthDocuments: 3, maxDocumentsPerMonth: null, currentUsers: 1, maxUsers: 5 },
    availablePlans: [],
  };
  let checkouts = 0;
  await page.route('**/api/subscriptions/current', (route) => route.fulfill(envelope(current)));
  await page.route('**/api/subscriptions/checkout', (route) => {
    checkouts += 1;
    return route.fulfill(json(403, { success: false, code: 'tenant_managed_by_platform', message: 'managed' }));
  });

  await signIn(page);
  await page.goto('/settings');

  await expect(page.getByText('Growth')).toBeVisible();
  await expect(page.getByText('ทดลองใช้', { exact: true })).toBeVisible();
  await expect(page.getByText('สิ้นสุดช่วงทดลองใช้')).toBeVisible();
  await expect(page.getByText('ใช้งานได้ถึง')).toBeVisible();
  await expect(page.getByText('3 / ไม่จำกัด')).toBeVisible(); // no limit is not shown as a number
  await expect(page.getByText(/1 \/ 5 /)).toBeVisible();
  await expect(page.getByRole('link', { name: 'จัดการแพ็กเกจ / ติดต่อผู้ให้บริการ' })).toHaveAttribute(
    'href',
    'https://account.example.com/plans'
  );
  // Nothing from the old price list.
  await expect(page.getByText('Pro Business')).toHaveCount(0);
  await expect(page.getByText('Free Starter')).toHaveCount(0);
  await expect(page.getByRole('button', { name: 'เลือกแพ็กเกจนี้' })).toHaveCount(0);

  // Past due is still usable and is shown as such. No manage page: the support text.
  current = {
    ...current,
    manageUrl: null,
    entitlement: { ...(current.entitlement as object), status: 'PastDue' },
  };
  await page.reload();
  await expect(page.getByText('ค้างชำระ', { exact: true })).toBeVisible();
  await expect(page.getByText('กรุณาติดต่อผู้ให้บริการเพื่อจัดการแพ็กเกจ')).toBeVisible();
  await expect(page.getByRole('link', { name: 'จัดการแพ็กเกจ / ติดต่อผู้ให้บริการ' })).toHaveCount(0);

  expect(checkouts).toBe(0);
  expect(pageErrors).toEqual([]);
});

test('Without enforcement, an organization with no plan shows a neutral label and no limits E2E', async ({ page }) => {
  const pageErrors: string[] = [];
  page.on('pageerror', (err) => pageErrors.push(err.message));
  await setupApiMocks(page);
  await page.route('**/api/subscriptions/current', (route) =>
    route.fulfill(
      envelope({
        subscriptionStatus: 'Active',
        subscriptionValidUntil: null,
        currentPlan: null,
        usage: { currentMonthDocuments: 7, maxDocumentsPerMonth: null, currentUsers: 2, maxUsers: null },
        availablePlans: [
          { id: 'plan-pro', name: 'Pro Business', monthlyPrice: 990, yearlyPrice: 9900, maxUsers: 10, maxDocumentsPerMonth: 500, features: '[]' },
        ],
      })
    )
  );

  await signIn(page);
  await page.goto('/settings');
  await expect(page.getByText('ยังไม่ได้กำหนดแพ็กเกจ')).toBeVisible();
  await expect(page.getByText('7 / ไม่จำกัด')).toBeVisible();
  await expect(page.getByText('2 / ไม่จำกัด')).toBeVisible();
  // The old price list is still offered, as before.
  await expect(page.getByRole('button', { name: 'เลือกแพ็กเกจนี้' })).toBeVisible();
  expect(pageErrors).toEqual([]);
});

test('A blocked organization sees why in place, stays signed in, and works again after a check E2E', async ({ page }) => {
  const pageErrors: string[] = [];
  page.on('pageerror', (err) => pageErrors.push(err.message));
  await setupApiMocks(page);
  await signIn(page);

  const state = { blocked: true, logins: 0 };
  const refusal = {
    success: false,
    code: 'subscription_inactive',
    message: 'server text',
    status: 'Suspended',
    reason: 'status',
    validUntil: '2026-12-31T17:00:00Z',
    manageUrl: 'https://account.example.com/plans',
  };
  await page.route('**/api/auth/login', (route) => {
    state.logins += 1;
    return route.fulfill(json(403, refusal));
  });
  await page.route('**/api/customers**', (route) =>
    state.blocked ? route.fulfill(json(403, refusal)) : route.fulfill(envelope([]))
  );
  await page.route('**/api/subscriptions/current', (route) =>
    route.fulfill(
      envelope({
        managedByPlatform: true,
        manageUrl: 'https://account.example.com/plans',
        entitlement: {
          exists: true,
          mayWork: !state.blocked,
          planName: 'Growth',
          status: state.blocked ? 'Suspended' : 'Active',
          blockedReason: state.blocked ? 'status' : null,
          validUntil: '2026-12-31T17:00:00Z',
          blockAfter: null,
        },
        usage: { currentMonthDocuments: 0, maxDocumentsPerMonth: null, currentUsers: 1, maxUsers: null },
        availablePlans: [],
      })
    )
  );

  // 1. The first refused request replaces the application with the explanation.
  await page.goto('/customers');
  await expect(page.getByRole('heading', { name: 'องค์กรนี้ยังใช้งานไม่ได้ในขณะนี้' })).toBeVisible();
  await expect(page.getByText('องค์กรนี้ถูกระงับการใช้งานชั่วคราว')).toBeVisible();
  await expect(page.getByRole('link', { name: 'จัดการแพ็กเกจ / ติดต่อผู้ให้บริการ' })).toHaveAttribute(
    'href',
    'https://account.example.com/plans'
  );
  // No page stays open behind it, and the user is neither signed out nor sent to sign in.
  await expect(page.locator('nav, aside')).toHaveCount(0);
  await expect(page).toHaveURL(/\/customers$/);
  expect(
    await page.evaluate(() => JSON.parse(localStorage.getItem('senic-auth-storage') ?? '{}')?.state?.token)
  ).toBe('e2e-jwt-token');
  expect(state.logins).toBe(0);

  // The organization is suspended while its period still runs: the date is not called past, in either language.
  await expect(page.getByText(/^สิ้นสุดรอบการใช้งาน: /)).toBeVisible();
  const useLanguage = (language: string) =>
    page.evaluate(
      (value) => localStorage.setItem('senic-locale-storage', JSON.stringify({ state: { language: value }, version: 0 })),
      language
    );
  await useLanguage('en');
  await page.reload();
  await expect(page.getByText(/^End of current period: /)).toBeVisible();
  await expect(page.getByText(/Period ended/i)).toHaveCount(0);
  await useLanguage('th');
  await page.reload();
  await expect(page.getByRole('heading', { name: 'องค์กรนี้ยังใช้งานไม่ได้ในขณะนี้' })).toBeVisible();

  // 2. Still blocked: it says so and stays.
  await page.getByRole('button', { name: 'ตรวจสอบอีกครั้ง' }).click();
  await expect(page.getByText('ยังใช้งานไม่ได้ กรุณาลองใหม่ภายหลัง')).toBeVisible();

  // 3. Resumed on the platform: the application comes back without signing in again.
  state.blocked = false;
  await page.getByRole('button', { name: 'ตรวจสอบอีกครั้ง' }).click();
  await expect(page.getByRole('heading', { name: 'องค์กรนี้ยังใช้งานไม่ได้ในขณะนี้' })).toHaveCount(0);
  await expect(page).toHaveURL(/\/customers$/);
  expect(state.logins).toBe(0);

  // 4. Signing out from the explanation works and ends on the sign-in page once.
  state.blocked = true;
  await page.reload();
  await expect(page.getByRole('heading', { name: 'องค์กรนี้ยังใช้งานไม่ได้ในขณะนี้' })).toBeVisible();
  await page.getByRole('button', { name: 'ออกจากระบบ' }).click();
  await expect(page).toHaveURL(/\/login$/);
  await expect(page.getByRole('button', { name: 'เข้าสู่ระบบ' })).toBeVisible();

  expect(pageErrors).toEqual([]);
});

test('A support session whose change was refused sees a notice and can go on viewing E2E', async ({ page }) => {
  await setupApiMocks(page);
  await signIn(page);
  await page.route('**/api/tenants/profile', (route) =>
    route.request().method() === 'GET'
      ? route.fallback()
      : route.fulfill(
          json(403, { success: false, code: 'support_read_only', message: 'server text', status: 'Suspended', reason: 'status' })
        )
  );

  await page.goto('/settings');
  page.on('dialog', (dialog) => void dialog.accept());
  await page.getByRole('button', { name: /บันทึก/ }).first().click();
  await expect(page.getByText(/ผู้ดูแลระบบดูข้อมูลได้อย่างเดียว/)).toBeVisible();
  await expect(page.getByRole('heading', { name: 'องค์กรนี้ยังใช้งานไม่ได้ในขณะนี้' })).toHaveCount(0);
  await page.getByRole('button', { name: 'ปิด', exact: true }).click();
  await expect(page.getByText(/ผู้ดูแลระบบดูข้อมูลได้อย่างเดียว/)).toHaveCount(0);
  await expect(page).toHaveURL(/\/settings$/);
});
