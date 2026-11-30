import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';

const adminRoot = path.resolve(import.meta.dirname, '..');
const adminSrc = path.join(adminRoot, 'src');

test('Admin apiClient and App isolate sa_token from SME senic_token and verify /auth/me', () => {
  const apiClientSource = fs.readFileSync(path.join(adminSrc, 'services', 'apiClient.ts'), 'utf8');
  assert.match(apiClientSource, /sa_token/);
  assert.doesNotMatch(apiClientSource, /senic_token/);

  const appSource = fs.readFileSync(path.join(adminSrc, 'App.tsx'), 'utf8');
  assert.doesNotMatch(appSource, /senic_token/);
  assert.match(appSource, /\/auth\/me/);
  assert.match(appSource, /isPlatformAdmin/);
});

test('Login form ships no credentials and shows demo sign-in only when the API enables it', () => {
  const appSource = fs.readFileSync(path.join(adminSrc, 'App.tsx'), 'utf8');
  assert.match(appSource, /useState\(''\);\s*const \[password, setPassword\] = useState\(''\)/);
  assert.match(appSource, /\/auth\/config/);
  assert.match(appSource, /demoLoginEnabled === true/);
  assert.match(appSource, /\{demoLoginEnabled && \(/);
});

test('While the platform manages tenants, the console offers none of the changes the API refuses', () => {
  const tenants = fs.readFileSync(path.join(adminSrc, 'pages', 'TenantsList.tsx'), 'utf8');
  assert.match(tenants, /\{!managedByPlatform && \(\s*<button[\s\S]{0,120}setShowCreateModal\(true\)/);
  assert.match(tenants, /\{tenant\.managedByPlatform \? \(\s*<span[^>]*>\{tenant\.currentPlan/);
  assert.match(tenants, /\{!tenant\.managedByPlatform && \(\s*<button[\s\S]{0,120}toggleStatus/);

  const bills = fs.readFileSync(path.join(adminSrc, 'pages', 'BillingInvoices.tsx'), 'utf8');
  assert.match(bills, /row\.status === 'Pending' && row\.managedByPlatform \?/);

  // The report of shared user names only reads.
  const report = fs.readFileSync(path.join(adminSrc, 'components', 'DuplicateUsernames.tsx'), 'utf8');
  assert.doesNotMatch(report, /\.(post|put|patch|delete)\(|<button|dangerouslySetInnerHTML/);
});

test('nginx refuses /internal/ before the /api/ proxy in both frontends', () => {
  for (const app of ['admin-frontend', 'frontend']) {
    const nginx = fs.readFileSync(path.resolve(adminRoot, '..', app, 'nginx.conf'), 'utf8');
    // Any letter case: the backend ignores case in paths.
    const internal = nginx.search(/location ~\* \^\/internal\(\/\|\$\) \{\s*return 404;\s*\}/);
    const api = nginx.indexOf('location /api/');
    assert.ok(internal >= 0, `${app}: /internal/ block missing`);
    assert.ok(api > internal, `${app}: /internal/ must come before /api/`);
    assert.doesNotMatch(nginx, /8081/);
    // The backend's name is looked up again while nginx runs, so a new address is followed.
    assert.match(nginx, /resolver 127\.0\.0\.11 valid=\d+s/);
    assert.match(nginx, /set \$backend http:\/\/backend:8080;/);
    assert.equal(nginx.match(/proxy_pass \$backend;/g)?.length, 2, `${app}: both proxies use the looked-up name`);
    assert.doesNotMatch(nginx, /proxy_pass http/);
  }
});

test('Only the API decides who is a platform admin, and only Pending bills can be confirmed', () => {
  const appSource = fs.readFileSync(path.join(adminSrc, 'App.tsx'), 'utf8');
  assert.match(appSource, /return user\?\.isPlatformAdmin === true;/);
  assert.doesNotMatch(appSource, /=== 'SuperAdmin'|=== 'SystemAdmin'/);

  const billingSource = fs.readFileSync(path.join(adminSrc, 'pages', 'BillingInvoices.tsx'), 'utf8');
  assert.match(billingSource, /row\.status === 'Pending' \? \(/);
  assert.match(billingSource, /\/superadmin\/billing\/payments-to-review/);

  // Every reason the API can give is explained in both languages.
  const settlement = fs.readFileSync(
    path.join(adminRoot, '..', 'backend', 'src', 'SenicBilling.Infrastructure', 'Payments', 'ChargeSettlementService.cs'),
    'utf8'
  );
  const locale = fs.readFileSync(path.join(adminSrc, 'i18n', 'AdminLocaleContext.tsx'), 'utf8');
  const reasons = [...settlement.matchAll(/const string Reason\w+ = "(\w+)"/g)].map((m) => m[1]);
  assert.ok(reasons.length >= 11);
  for (const reason of reasons) {
    assert.ok(locale.split(` ${reason}: '`).length - 1 >= 2, `${reason} needs a Thai and an English text`);
  }

  // So is every error code and decision, and both sides know the same decisions.
  const api = fs.readFileSync(
    path.join(adminRoot, '..', 'backend', 'src', 'SenicBilling.API', 'Controllers', 'SuperAdmin', 'SaBillingController.cs'),
    'utf8'
  );
  const quoted = (text) => [...text.matchAll(/["'](\w+)["']/g)].map((m) => m[1]);
  const codes = new Set([...api.matchAll(/code = "(\w+)"/g)].map((m) => m[1]));
  assert.match(api, /code = EntitlementMessages\.ManagedByPlatformCode/);
  codes.add('tenant_managed_by_platform');
  const decisions = quoted(api.match(/ReviewDecisions =\s*\[([^\]]+)\]/)[1]);
  const dialogs = fs.readFileSync(path.join(adminSrc, 'components', 'BillingDialogs.tsx'), 'utf8');
  assert.deepEqual(quoted(dialogs.match(/REVIEW_DECISIONS = \[([^\]]+)\]/)[1]), decisions);
  assert.ok(codes.size >= 7 && decisions.length === 4);
  for (const [group, keys] of [['errors', [...codes]], ['decisions', decisions]]) {
    const texts = [...locale.matchAll(new RegExp(`\\n      ${group}: \\{([^}]+)\\}`, 'g'))].map((m) => m[1]);
    assert.equal(texts.length, 2);
    for (const key of keys) {
      assert.ok(texts.every((text) => text.includes(` ${key}: '`)), `${key} needs a Thai and an English text`);
    }
  }
});

test('BillingInvoices supports manual mark-paid flow and TenantsList uses fragment impersonation URL', () => {
  const billingSource = fs.readFileSync(path.join(adminSrc, 'pages', 'BillingInvoices.tsx'), 'utf8');
  const dialogSource = fs.readFileSync(path.join(adminSrc, 'components', 'BillingDialogs.tsx'), 'utf8');
  assert.match(dialogSource, /\/superadmin\/billing\/invoices\/\$\{bill\.billId\}\/mark-paid/);
  assert.match(billingSource, /ยืนยันชำระเงิน/);

  const tenantsSource = fs.readFileSync(path.join(adminSrc, 'pages', 'TenantsList.tsx'), 'utf8');
  assert.match(tenantsSource, /\/superadmin\/tenants\/\$\{tenant\.id\}\/impersonate/);
  assert.match(tenantsSource, /\/login#impersonate=/);
  assert.match(tenantsSource, /res\.data\?\.data\?\.frontendUrl/);
});

test('Phase 15 SaTenantsController populates dynamic FrontendUrl from App:FrontendBaseUrl for impersonation', () => {
  const repoRoot = path.resolve(adminRoot, '..');
  const dtoSource = fs.readFileSync(
    path.join(repoRoot, 'backend', 'src', 'SenicBilling.Application', 'DTOs', 'Phase12Dtos.cs'),
    'utf8'
  );
  assert.match(dtoSource, /TenantImpersonationResultDto/);
  assert.match(dtoSource, /FrontendUrl/);

  const saTenantsSource = fs.readFileSync(
    path.join(repoRoot, 'backend', 'src', 'SenicBilling.API', 'Controllers', 'SuperAdmin', 'SaTenantsController.cs'),
    'utf8'
  );
  assert.match(saTenantsSource, /App:FrontendBaseUrl/);
  assert.match(saTenantsSource, /FrontendUrl/);
});

test('Phase 17 Super Admin Portal provides TH/EN AdminLocaleContext across all pages and allows -1 unlimited quotas', () => {
  const localeCtxSource = fs.readFileSync(path.join(adminSrc, 'i18n', 'AdminLocaleContext.tsx'), 'utf8');
  assert.match(localeCtxSource, /sa_locale/);
  assert.match(localeCtxSource, /ADMIN_RESOURCES/);

  for (const relPath of [
    'App.tsx',
    'components/Sidebar.tsx',
    'pages/Dashboard.tsx',
    'pages/TenantsList.tsx',
    'pages/PackagesList.tsx',
    'pages/BillingInvoices.tsx',
    'pages/AnnouncementsPage.tsx',
  ]) {
    const src = fs.readFileSync(path.join(adminSrc, relPath), 'utf8');
    assert.match(src, /useAdminLocale/, `Expected ${relPath} to use useAdminLocale()`);
  }

  const packagesSource = fs.readFileSync(path.join(adminSrc, 'pages', 'PackagesList.tsx'), 'utf8');
  assert.match(packagesSource, /min=\{-1\}/);
  assert.doesNotMatch(packagesSource, /min=\{1\}/);
});

test('Phase 21 TenantsList supports Super Admin Create Tenant modal and bilingual TH/EN keys', () => {
  const tenantsSource = fs.readFileSync(path.join(adminSrc, 'pages', 'TenantsList.tsx'), 'utf8');
  assert.match(tenantsSource, /saApiClient\.post\('\/superadmin\/tenants'/);
  assert.match(tenantsSource, /t\.tenants\.createBtn/);
  assert.match(tenantsSource, /t\.tenants\.createModalTitle/);

  const localeCtxSource = fs.readFileSync(path.join(adminSrc, 'i18n', 'AdminLocaleContext.tsx'), 'utf8');
  assert.match(localeCtxSource, /createModalTitle/);
  assert.match(localeCtxSource, /adminUsernameLabel/);
});

test('The create-organization form offers active plans only, and Assign Plan still offers all', () => {
  const tenants = fs.readFileSync(path.join(adminSrc, 'pages', 'TenantsList.tsx'), 'utf8');
  const createForm = tenants.indexOf('value={createForm.planId}');
  assert.ok(createForm > 0);
  assert.match(tenants.slice(createForm, createForm + 900), /plans\.filter\(\(p\) => p\.isActive !== false\)\.map\(/);
  assert.equal(tenants.split('plans.filter(').length - 1, 1);
  assert.match(tenants.slice(0, createForm), /\{plans\.map\(\(p\) => \(/);

  const locale = fs.readFileSync(path.join(adminSrc, 'i18n', 'AdminLocaleContext.tsx'), 'utf8');
  assert.match(locale, /user management page \(section 4 of the access release guide\)/);
});

test('Senic Platform Admin custom favicon suite is present and wired in index.html', () => {
  const indexHtml = fs.readFileSync(path.join(adminRoot, 'index.html'), 'utf8');
  assert.match(indexHtml, /href="\/senic-admin-favicon\.svg"/);
  assert.match(indexHtml, /href="\/favicon-32x32\.png"/);
  assert.match(indexHtml, /href="\/favicon-16x16\.png"/);
  assert.match(indexHtml, /href="\/favicon\.ico"/);
  assert.match(indexHtml, /href="\/apple-touch-icon\.png"/);
  assert.match(indexHtml, /href="\/manifest\.json"/);

  const publicDir = path.join(adminRoot, 'public');
  for (const fileName of [
    'senic-admin-favicon.svg',
    'favicon.svg',
    'favicon.ico',
    'favicon-16x16.png',
    'favicon-32x32.png',
    'apple-touch-icon.png',
    'icon-192.png',
    'icon-512.png',
    'manifest.json',
  ]) {
    const filePath = path.join(publicDir, fileName);
    assert.ok(fs.existsSync(filePath), `Expected favicon asset to exist: ${fileName}`);
    assert.ok(fs.statSync(filePath).size > 0, `Expected favicon asset to be non-empty: ${fileName}`);
  }

  const svgContent = fs.readFileSync(path.join(publicDir, 'senic-admin-favicon.svg'), 'utf8');
  assert.doesNotMatch(svgContent, /#863bff/, 'SVG favicon must not be the default Vite icon');
  assert.match(svgContent, /senic-admin-bg/);
  assert.match(svgContent, /#1d4ed8/);

  const legacySvgContent = fs.readFileSync(path.join(publicDir, 'favicon.svg'), 'utf8');
  assert.equal(legacySvgContent, svgContent);
});



test('Phase 22 Admin Portal supports PWA manifest/sw/offline assets and mobile drawer navigation', () => {
  const adminRootDir = path.resolve(import.meta.dirname, '..');
  const adminPublicDir = path.join(adminRootDir, 'public');
  const adminSrcDir = path.join(adminRootDir, 'src');

  for (const file of [
    'favicon.ico',
    'favicon-16x16.png',
    'favicon-32x32.png',
    'senic-admin-favicon.svg',
    'apple-touch-icon.png',
    'icon-192.png',
    'icon-512.png',
    'icon-maskable-512.png',
    'manifest.json',
    'sw.js',
    'offline.html',
  ]) {
    const p = path.join(adminPublicDir, file);
    assert.ok(fs.existsSync(p), `Missing admin asset: ${file}`);
    assert.ok(fs.statSync(p).size > 0, `Empty admin asset: ${file}`);
  }

  const manifest = JSON.parse(fs.readFileSync(path.join(adminPublicDir, 'manifest.json'), 'utf8'));
  assert.equal(manifest.display, 'standalone');
  assert.ok(manifest.icons.some((i) => i.sizes === '512x512' && i.purpose === 'maskable'));

  const indexHtml = fs.readFileSync(path.join(adminRootDir, 'index.html'), 'utf8');
  assert.match(indexHtml, /viewport-fit=cover/);
  assert.match(indexHtml, /apple-mobile-web-app-capable/);

  const mainSrc = fs.readFileSync(path.join(adminSrcDir, 'main.tsx'), 'utf8');
  assert.match(mainSrc, /serviceWorker\.register\('\/sw\.js'/);

  const nginxSrc = fs.readFileSync(path.join(adminRootDir, 'nginx.conf'), 'utf8');
  assert.match(nginxSrc, /location = \/sw\.js/);
  assert.match(nginxSrc, /no-cache, no-store, must-revalidate/);

  const sidebarSrc = fs.readFileSync(path.join(adminSrcDir, 'components', 'Sidebar.tsx'), 'utf8');
  assert.match(sidebarSrc, /-translate-x-full md:translate-x-0/);
  assert.match(sidebarSrc, /min-h-\[44px\]/);

  const appSrc = fs.readFileSync(path.join(adminSrcDir, 'App.tsx'), 'utf8');
  assert.match(appSrc, /md:hidden flex items-center justify-between/);
  assert.match(appSrc, /offlineBanner/);

  const localeSrc = fs.readFileSync(path.join(adminSrcDir, 'i18n', 'AdminLocaleContext.tsx'), 'utf8');
  assert.match(localeSrc, /openMenuAria/);
  assert.match(localeSrc, /closeMenuAria/);
  assert.match(localeSrc, /offlineBanner/);
});

test('Announcements from senic-tenants-platform are marked and read-only in the Super Admin console', () => {
  const page = fs.readFileSync(path.join(adminSrc, 'pages', 'AnnouncementsPage.tsx'), 'utf8');
  assert.match(page, /const isFromPlatform = \(item: AnnouncementItem\) => item\.source === 'Platform';/);
  // Edit and delete buttons exist only on the branch for the console's own announcements.
  const readOnlyBranch = page.indexOf('{isFromPlatform(item) ? (');
  const ownBranch = page.indexOf(') : (', readOnlyBranch);
  assert.ok(readOnlyBranch > 0 && ownBranch > readOnlyBranch, 'platform rows must branch away from the edit/delete buttons');
  assert.ok(page.indexOf('onClick={() => openEdit(item)}') > ownBranch);
  assert.ok(page.indexOf('onClick={() => handleDelete(item.id)}') > ownBranch);
  assert.match(page, /t\.announcements\.platformReadOnlyNote/);
  assert.match(page, /t\.announcements\.sourcePlatformBadge/);
  assert.match(page, /if \(isFromPlatform\(item\)\) return;/);
  // Plain text only.
  assert.doesNotMatch(page, /dangerouslySetInnerHTML|innerHTML/);
  assert.match(page, /whitespace-pre-line/);

  const locale = fs.readFileSync(path.join(adminSrc, 'i18n', 'AdminLocaleContext.tsx'), 'utf8');
  for (const key of ['sourcePlatformBadge', 'platformReadOnlyNote', 'versionLabel', 'audienceEveryone', 'audiencePlans', 'audienceTenants']) {
    const count = locale.split(new RegExp(`\\b${key}:`)).length - 1;
    assert.equal(count, 3, `${key} must be declared once and translated in th and en`);
  }
});
