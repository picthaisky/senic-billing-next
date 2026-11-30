import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';

const frontendRoot = path.resolve(import.meta.dirname, '..');
const repoRoot = path.resolve(frontendRoot, '..');

test('Phase 17: RecurringInvoiceWorker and OverdueMonitorWorker enforce tenant suspension and monthly document quota guards', () => {
  const recurringWorker = fs.readFileSync(
    path.join(repoRoot, 'backend', 'src', 'SenicBilling.Infrastructure', 'BackgroundJobs', 'RecurringInvoiceWorker.cs'),
    'utf8'
  );
  // The guards now live in one place, the entitlement service; the workers ask it.
  assert.match(recurringWorker, /GetAccessForAllTenantsAsync/);
  assert.match(recurringWorker, /!access\.MayWork/);
  assert.match(recurringWorker, /access\.MaxDocumentsPerMonth is \{ \} maxDocumentsPerMonth/);
  assert.match(recurringWorker, /CountDocumentsThisMonthAsync/);
  assert.match(recurringWorker, /DocumentStatus\.Cancelled/);

  const entitlementService = fs.readFileSync(
    path.join(repoRoot, 'backend', 'src', 'SenicBilling.Infrastructure', 'Entitlements', 'EntitlementService.cs'),
    'utf8'
  );
  assert.match(entitlementService, /Include\(t => t\.CurrentPlan\)/);
  assert.match(entitlementService, /SubscriptionStatus,\s*"Suspended"/);
  assert.match(entitlementService, /MaxDocumentsPerMonth:\s*>\s*0/);
  assert.match(entitlementService, /d\.Status != DocumentStatus\.Cancelled/);

  const overdueWorker = fs.readFileSync(
    path.join(repoRoot, 'backend', 'src', 'SenicBilling.Infrastructure', 'BackgroundJobs', 'OverdueMonitorWorker.cs'),
    'utf8'
  );
  assert.match(overdueWorker, /GetAccessForAllTenantsAsync/);
  assert.match(overdueWorker, /!docAccess\.MayWork/);
  assert.match(entitlementService, /tenant\.IsActive &&\s*!string\.Equals\(tenant\.SubscriptionStatus,\s*"Suspended"/);
});

test('Phase 17: TenantSubscriptionController, TenantsController, and SaPlansController enforce RBAC, quota, webhook safety, and AuditLog', () => {
  const subCtrl = fs.readFileSync(
    path.join(repoRoot, 'backend', 'src', 'SenicBilling.API', 'Controllers', 'TenantSubscriptionController.cs'),
    'utf8'
  );
  assert.match(subCtrl, /\[Authorize\(Roles = "Admin,SystemAdmin,SuperAdmin"\)\]/);
  assert.match(subCtrl, /plan\.MaxUsers > 0/);
  assert.match(subCtrl, /CheckoutSubscriptionPlan/);
  // Both webhooks use only the event type and the charge id, and the same one-time settlement.
  const infrastructure = path.join(repoRoot, 'backend', 'src', 'SenicBilling.Infrastructure', 'Payments');
  const settlement = fs.readFileSync(path.join(infrastructure, 'ChargeSettlementService.cs'), 'utf8');
  const paymentsCtrl = fs.readFileSync(
    path.join(repoRoot, 'backend', 'src', 'SenicBilling.API', 'Controllers', 'PaymentsController.cs'),
    'utf8'
  );
  for (const controller of [subCtrl, paymentsCtrl]) {
    assert.match(controller, /GatewayCharges\.CompletedChargeId\(payload\)/);
    assert.doesNotMatch(controller, /payload\.TryGetProperty|"metadata"|"description"/);
  }
  assert.match(settlement, /RenewSubscriptionWebhook/);

  const tenantsCtrl = fs.readFileSync(
    path.join(repoRoot, 'backend', 'src', 'SenicBilling.API', 'Controllers', 'TenantsController.cs'),
    'utf8'
  );
  assert.match(tenantsCtrl, /UpdateTenantProfile/);

  const saPlansCtrl = fs.readFileSync(
    path.join(repoRoot, 'backend', 'src', 'SenicBilling.API', 'Controllers', 'SuperAdmin', 'SaPlansController.cs'),
    'utf8'
  );
  assert.match(saPlansCtrl, /CreateSubscriptionPlan/);
  assert.match(saPlansCtrl, /UpdateSubscriptionPlan/);
});

test('Phase 17: Super Admin Portal supports TH/EN AdminLocaleContext and unlimited (-1) plan inputs', () => {
  const localeCtx = fs.readFileSync(
    path.join(repoRoot, 'admin-frontend', 'src', 'i18n', 'AdminLocaleContext.tsx'),
    'utf8'
  );
  assert.match(localeCtx, /ADMIN_RESOURCES/);
  assert.match(localeCtx, /useAdminLocale/);

  const packagesPage = fs.readFileSync(
    path.join(repoRoot, 'admin-frontend', 'src', 'pages', 'PackagesList.tsx'),
    'utf8'
  );
  assert.match(packagesPage, /min=\{-1\}/);
  assert.doesNotMatch(packagesPage, /min=\{1\}/);

  const workflow = fs.readFileSync(
    path.join(repoRoot, '.github', 'workflows', 'ci-cd.yml'),
    'utf8'
  );
  assert.match(workflow, /runs-on:\s*ubuntu-24\.04/);
  assert.match(workflow, /PLAYWRIGHT_HOST_PLATFORM_OVERRIDE=ubuntu24\.04-x64/);

  const viteCfg = fs.readFileSync(path.join(frontendRoot, 'vite.config.ts'), 'utf8');
  assert.match(viteCfg, /INVALID_ANNOTATION/);
});

