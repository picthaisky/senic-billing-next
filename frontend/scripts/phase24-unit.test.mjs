import test, { after, before } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { resources } from '../src/i18n/resources.ts';

// What a tenant's users see about their plan while the platform decides it, and what the
// application does when the organization may not work.

const frontendDir = path.resolve(import.meta.dirname, '..');
const frontendSrc = path.join(frontendDir, 'src');
const read = (...parts) => fs.readFileSync(path.join(frontendSrc, ...parts), 'utf8');

let server;
let store;
let summary;
let renderToStaticMarkup;
let createElement;

before(async () => {
  const { createServer } = await import('vite');
  const { default: react } = await import('@vitejs/plugin-react');
  server = await createServer({
    root: frontendDir,
    configFile: false,
    logLevel: 'error',
    appType: 'custom',
    plugins: [react()],
    server: { middlewareMode: true, hmr: false, watch: null },
    optimizeDeps: { noDiscovery: true, include: [] },
  });
  await server.ssrLoadModule('/src/i18n/index.ts'); // Thai, as for a first visit
  store = await server.ssrLoadModule('/src/store/useSubscriptionStore.ts');
  summary = await server.ssrLoadModule('/src/components/subscription/SubscriptionSummary.tsx');
  ({ renderToStaticMarkup } = await import('react-dom/server'));
  ({ createElement } = await import('react'));
});

after(async () => {
  await server?.close();
});

const th = resources.th.translation.subscription;
const en = resources.en.translation.subscription;

const entitlement = (extra = {}) => ({
  exists: true,
  mayWork: true,
  planName: 'Growth',
  status: 'Active',
  blockedReason: null,
  validUntil: '2027-01-31T17:00:00Z',
  blockAfter: '2027-02-07T17:00:00Z',
  ...extra,
});

test('Only a refusal about the subscription is read, and only an https link is kept from it', () => {
  assert.equal(store.readSubscriptionBlock(null), null);
  assert.equal(store.readSubscriptionBlock('Forbidden'), null);
  assert.equal(store.readSubscriptionBlock({ success: false, message: 'No permission' }), null);
  assert.equal(store.readSubscriptionBlock({ code: 'tenant_managed_by_platform' }), null);

  assert.deepEqual(
    store.readSubscriptionBlock({
      code: 'subscription_inactive',
      status: 'Suspended',
      reason: 'status',
      validUntil: '2027-01-31T17:00:00Z',
      manageUrl: 'https://example.com/account',
      message: 'ignored',
    }),
    {
      code: 'subscription_inactive',
      status: 'Suspended',
      reason: 'status',
      validUntil: '2027-01-31T17:00:00Z',
      manageUrl: 'https://example.com/account',
    }
  );

  for (const manageUrl of ['http://example.com/', 'javascript:alert(1)', 'data:text/html,x', '/relative', 42, null]) {
    assert.equal(store.readSubscriptionBlock({ code: 'subscription_inactive', manageUrl }).manageUrl, null, String(manageUrl));
    assert.equal(store.httpsLink(manageUrl), null, String(manageUrl));
  }
});

test('Every reason has its own explanation, in Thai and English', () => {
  const key = (status, reason) => store.blockMessageKey({ status, reason }).replace('subscription.', '');
  assert.equal(key(null, 'no_entitlement'), 'blockedMissing');
  assert.equal(key('Active', 'ended'), 'blockedEnded');
  assert.equal(key('Trial', 'ended'), 'blockedEnded');
  assert.equal(key('Expired', 'status'), 'blockedEnded');
  assert.equal(key('Cancelled', 'status'), 'blockedCancelled');
  assert.equal(key('Suspended', 'status'), 'blockedSuspended');

  for (const name of ['blockedMissing', 'blockedEnded', 'blockedCancelled', 'blockedSuspended']) {
    assert.ok(th[name], `th ${name}`);
    assert.ok(en[name], `en ${name}`);
  }
});

test('A refused change by a support session shows a notice and does not hide the application', () => {
  const state = store.useSubscriptionStore;
  state.getState().clear();

  state.getState().show({ code: 'support_read_only', status: 'Suspended' });
  assert.equal(state.getState().block, null);
  assert.equal(state.getState().supportReadOnly, true);
  state.getState().closeSupportNotice();
  assert.equal(state.getState().supportReadOnly, false);

  state.getState().show({ code: 'subscription_inactive', status: 'Suspended' });
  assert.equal(state.getState().block.status, 'Suspended');
  state.getState().clear();
  assert.equal(state.getState().block, null);
});

test('A limit of null is shown as unlimited, and zero stays a real limit', () => {
  const meter = (max) =>
    renderToStaticMarkup(createElement(summary.QuotaMeter, { label: 'Documents', unit: 'docs', used: 3, max }));

  const unlimited = meter(null);
  assert.ok(unlimited.includes(th.unlimited), unlimited);
  assert.ok(!unlimited.includes('width:'), unlimited); // no bar that looks like a limit

  assert.ok(meter(undefined).includes(th.unlimited));

  const limited = meter(20);
  assert.ok(limited.includes('20'), limited);
  assert.ok(limited.includes('width:15%'), limited);
  assert.ok(!limited.includes(th.unlimited));

  const zero = meter(0);
  assert.ok(!zero.includes(th.unlimited), zero);
  assert.ok(zero.includes('width:100%'), zero);
});

const renderSummary = (data, manageUrl) =>
  renderToStaticMarkup(createElement(summary.EntitlementSummary, { entitlement: data, manageUrl }));

test('The summary shows the real status of every entitlement', () => {
  for (const status of ['Trial', 'Active', 'PastDue', 'Suspended', 'Cancelled', 'Expired']) {
    assert.ok(th.status[status], `th status.${status}`);
    assert.ok(en.status[status], `en status.${status}`);

    const mayWork = ['Trial', 'Active', 'PastDue'].includes(status);
    const html = renderSummary(entitlement({ status, mayWork, blockedReason: mayWork ? null : 'status' }));
    assert.ok(html.includes(th.status[status]), `${status}: ${html}`);
    assert.ok(html.includes('Growth'), html);
    assert.equal(html.includes('role="alert"'), !mayWork, status);
    assert.equal(html.includes('badge-danger'), !mayWork, status);
  }

  assert.ok(renderSummary(entitlement({ status: 'PastDue' })).includes('badge-warning'));
  assert.ok(renderSummary(entitlement({ status: 'Trial' })).includes(th.trialEndLabel));
  assert.ok(renderSummary(entitlement()).includes(th.periodEndLabel));
  assert.ok(renderSummary(entitlement()).includes(th.blockAfterLabel));
});

test('A status that still looks fine after its last moment is shown as ended', () => {
  const html = renderSummary(entitlement({ mayWork: false, blockedReason: 'ended' }));
  assert.ok(html.includes(th.statusEnded), html);
  assert.ok(html.includes(th.blockedEnded), html);
  assert.ok(!html.includes(`>${th.status.Active}<`), html);
});

test('A missing entitlement is its own state, with no made-up plan or dates', () => {
  const html = renderSummary({
    exists: false,
    mayWork: false,
    planName: null,
    status: null,
    blockedReason: 'no_entitlement',
    validUntil: null,
    blockAfter: null,
  });
  assert.ok(html.includes(th.statusMissing), html);
  assert.ok(html.includes(th.blockedMissing), html);
  assert.ok(html.includes(th.noPlan), html);
  assert.ok(!html.includes(th.periodEndLabel), html);
  assert.ok(!html.includes(th.blockAfterLabel), html);
  assert.ok(!html.includes('Pro Business'), html);
});

test('The manage link is shown only for an https address, otherwise the support text', () => {
  const linked = renderSummary(entitlement(), 'https://example.com/account');
  assert.ok(linked.includes('href="https://example.com/account"'), linked);
  assert.ok(linked.includes('rel="noopener noreferrer"'), linked);
  assert.ok(!linked.includes(th.contactSupport));

  for (const url of [null, undefined, 'http://example.com', 'javascript:alert(1)']) {
    const html = renderSummary(entitlement(), url);
    assert.ok(!html.includes('<a '), html);
    assert.ok(html.includes(th.contactSupport), html);
  }
  assert.ok(linked.includes(th.managedNote));
});

test('The settings page sells nothing while the platform decides the plan, and has no made-up plan name', () => {
  const page = read('components', 'settings', 'SettingsPage.tsx');
  assert.doesNotMatch(page, /Pro Business/);
  assert.match(page, /subscription\.currentPlan\?\.name \|\| t\('subscription\.noPlan'\)/);
  assert.match(page, /!subscription\.managedByPlatform && subscription\.availablePlans\?\.length > 0/);
  assert.match(page, /subscription\.managedByPlatform && subscription\.entitlement && \(\s*<EntitlementSummary/);
  assert.match(page, /max=\{subscription\.usage\.maxDocumentsPerMonth\}/);
  assert.match(page, /max=\{subscription\.usage\.maxUsers\}/);
  // A limit is never formatted without checking that there is one.
  assert.doesNotMatch(page, /usage\.max\w+\.toLocaleString/);
  assert.ok(th.noPlan && en.noPlan);
});

test('A blocked organization is explained in place: no sign-out, no page left open behind it', () => {
  const client = read('services', 'apiClient.ts');
  // Only 401 signs the user out. 403 about the subscription shows the explanation instead.
  assert.match(client, /status === 401\) \{[\s\S]*?logout\(\);[\s\S]*?\} else if \(error\.response\?\.status === 403\)/);
  assert.match(client, /if \(block\) useSubscriptionStore\.getState\(\)\.show\(block\)/);
  assert.match(client, /isAboutCurrentSession\(error\)/);

  const app = read('App.tsx');
  assert.match(app, /<ProtectedRoute>\s*<SubscriptionGate>\s*<DashboardLayout \/>\s*<\/SubscriptionGate>\s*<\/ProtectedRoute>/);

  const gate = read('components', 'subscription', 'SubscriptionGate.tsx');
  assert.match(gate, /return block \? \(\s*<SubscriptionBlocked \/>/);
  assert.match(gate, /apiClient\.get\('\/subscriptions\/current'\)/);
  assert.doesNotMatch(gate, /window\.location/);

  for (const key of [
    'blockedTitle', 'dataKept', 'manageLink', 'contactSupport', 'checkAgain', 'stillBlocked', 'checkFailed',
    'supportReadOnly', 'closeNotice', 'unlimited', 'planLabel', 'statusLabel', 'statusMissing', 'statusEnded',
    'trialEndLabel', 'periodEndLabel', 'blockAfterLabel', 'managedNote', 'periodEnd',
  ]) {
    assert.ok(th[key], `th subscription.${key}`);
    assert.ok(en[key], `en subscription.${key}`);
  }

  // The date is shown for every reason, also while the period is still running: no text calls it past.
  assert.doesNotMatch(en.periodEnd, /ended|expired/i);
  assert.doesNotMatch(th.periodEnd, /แล้ว/);
});

test('An administrator can rename a user, and the name is sent only when it changed', () => {
  const form = read('components', 'users', 'UserFormModal.tsx');
  assert.doesNotMatch(form, /disabled=\{isEditing\}/);
  assert.match(form, /username: username && username !== user\.username \? username : undefined,/);
  assert.match(form, /t\('usersPage\.usernameChangeHint'\)/);
  for (const language of ['th', 'en']) {
    const users = resources[language].translation.usersPage;
    assert.ok(users.usernameChangeHint, `${language} usersPage.usernameChangeHint`);
    assert.equal(users.usernameCannotChange, undefined);
  }
});

test('After a password change this browser keeps working with the new token from the answer', () => {
  const profile = read('components', 'profile', 'ProfilePage.tsx');
  assert.match(profile, /const freshToken = res\.data\.data;/);
  assert.match(profile, /typeof freshToken === 'string' && freshToken && user\) \{\s*setAuth\(freshToken, user\);/);
});

test('The sign-in page follows the server: sign-up form, a link elsewhere, or a plain note', () => {
  const login = read('components', 'auth', 'LoginPage.tsx');
  assert.match(login, /\.get\('\/auth\/config'\)/);
  assert.match(login, /config\?\.signupEnabled === false/);
  assert.match(login, /setSignup\(\{ open: false, url: httpsLink\(config\.signupUrl\) \}\)/);
  assert.match(login, /mode === 'signup' && !signup\.open \? 'login' : mode/);
  assert.match(login, /code === 'signup_closed' \|\| code === 'tenant_managed_by_platform'/);
  assert.match(login, /code === 'subscription_inactive'/);
  // The plan is never sent from this page.
  assert.doesNotMatch(login, /planId/i);
  assert.ok(resources.th.translation.auth.signupClosed);
  assert.ok(resources.en.translation.auth.signupClosed);
});
