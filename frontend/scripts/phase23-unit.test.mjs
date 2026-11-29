import test, { after, before } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { resources } from '../src/i18n/resources.ts';
import {
  ANNOUNCEMENT_REFRESH_MS,
  ANNOUNCEMENT_RESUME_GAP_MS,
  DISMISSED_KEY,
  dismissalKey,
  isInWindow,
  isTokenExpired,
  nextWindowChange,
  parseServerTime,
  platformDismissalStorageKey,
  readDismissed,
  rememberDismissal,
  sameAnnouncements,
  timerDelay,
  visibleAnnouncements,
  watchAnnouncements,
} from '../src/components/layout/announcementDismissals.ts';

// Platform announcements in the tenant app: the banner shows title and message as plain text,
// and a dismissal is remembered per user, keyed by announcement id AND version.

const frontendDir = path.resolve(import.meta.dirname, '..');
const frontendSrc = path.join(frontendDir, 'src');

class MemoryStorage {
  constructor() {
    this.values = new Map();
  }
  getItem(key) {
    return this.values.has(key) ? this.values.get(key) : null;
  }
  setItem(key, value) {
    this.values.set(key, String(value));
  }
}

const stores = () => ({ local: new MemoryStorage(), session: new MemoryStorage() });

const platform = (id, version, extra = {}) => ({
  id,
  title: `Platform ${id}`,
  message: 'From the platform',
  severity: 'Info',
  source: 'Platform',
  version,
  ...extra,
});
const local = (id) => ({ id, title: `Local ${id}`, message: 'Ours', severity: 'Info', source: 'Local' });

// ── dismissal ────────────────────────────────────────────────────────────

test('Dismissal keys: the id for the product\'s own announcements, id and version for platform ones', () => {
  assert.equal(dismissalKey(local('a')), 'a');
  assert.equal(dismissalKey({ id: 'a', title: 't', message: 'm', severity: 'Info' }), 'a'); // older answers had no source
  assert.equal(dismissalKey(platform('p', 1)), 'p:v1');
  assert.equal(dismissalKey(platform('p', 2)), 'p:v2');
});

test('A dismissed platform announcement shows again once the platform edits it (new version)', () => {
  const s = stores();
  let dismissed = readDismissed('user-1', s);
  dismissed = rememberDismissal(platform('p', 1), 'user-1', dismissed, s);

  assert.deepEqual(visibleAnnouncements([platform('p', 1)], dismissed), []);
  assert.deepEqual(visibleAnnouncements([platform('p', 2)], dismissed).map((a) => a.version), [2]);

  // Remembered per user in localStorage: survives a reload, does not carry over to another user.
  assert.deepEqual(JSON.parse(s.local.getItem(platformDismissalStorageKey('user-1'))), ['p:v1']);
  assert.deepEqual(visibleAnnouncements([platform('p', 1)], readDismissed('user-1', s)), []);
  assert.deepEqual(visibleAnnouncements([platform('p', 1)], readDismissed('user-2', s)).length, 1);
  assert.equal(s.session.getItem(DISMISSED_KEY), null);

  // Dismissing v2 as well keeps both, once each.
  dismissed = rememberDismissal(platform('p', 2), 'user-1', dismissed, s);
  dismissed = rememberDismissal(platform('p', 2), 'user-1', dismissed, s);
  assert.deepEqual(JSON.parse(s.local.getItem(platformDismissalStorageKey('user-1'))), ['p:v1', 'p:v2']);
});

test('The product\'s own announcements keep the old dismissal: per session, keyed by id', () => {
  const s = stores();
  const dismissed = rememberDismissal(local('a'), 'user-1', [], s);

  assert.deepEqual(JSON.parse(s.session.getItem(DISMISSED_KEY)), ['a']);
  assert.equal(s.local.getItem(platformDismissalStorageKey('user-1')), null);
  assert.deepEqual(visibleAnnouncements([local('a'), local('b')], dismissed).map((a) => a.id), ['b']);
  assert.deepEqual(readDismissed('user-2', s), ['a']); // session-wide, as before
});

test('Unreadable or blocked storage never breaks the banner', () => {
  const broken = {
    getItem() {
      throw new Error('blocked');
    },
    setItem() {
      throw new Error('quota');
    },
  };
  assert.deepEqual(readDismissed('u', { local: broken, session: broken }), []);
  assert.deepEqual(rememberDismissal(platform('p', 1), 'u', [], { local: broken, session: broken }), ['p:v1']);

  const garbage = new MemoryStorage();
  garbage.setItem(platformDismissalStorageKey('u'), '{"not":"a list"}');
  garbage.setItem(DISMISSED_KEY, 'not json');
  assert.deepEqual(readDismissed('u', { local: garbage, session: garbage }), []);

  // Without a signed-in user id a platform dismissal lasts only for this page view.
  const s = stores();
  assert.deepEqual(rememberDismissal(platform('p', 1), null, [], s), ['p:v1']);
  assert.equal(s.local.values.size, 0);
});

// ── time window (the layout stays mounted for the whole session) ─────────

const T = Date.parse('2026-12-01T10:00:00Z');

test('The window on the client mirrors the server: platform endsAt exclusive, local inclusive, null open-ended', () => {
  const endsAt = '2026-12-01T10:00:00Z';
  assert.equal(isInWindow(platform('p', 1, { endsAt }), T - 1), true);
  assert.equal(isInWindow(platform('p', 1, { endsAt }), T), false); // startsAt <= now < endsAt
  assert.equal(isInWindow({ ...local('a'), endsAt }, T), true); // the product's own: inclusive, as before
  assert.equal(isInWindow({ ...local('a'), endsAt }, T + 1), false);
  assert.equal(isInWindow(platform('p', 1, { endsAt: null }), T + 365 * 86_400_000), true);
  assert.equal(isInWindow(local('a'), T), true);

  // startsAt is the server's to apply (it sends only started ones): a browser clock running behind
  // must not hide an announcement the server shows.
  assert.equal(isInWindow(platform('p', 1, { startsAt: '2026-12-01T10:05:00Z', endsAt: null }), T), true);
});

test('An announcement leaves the banner the moment its endsAt passes, between two refetches', () => {
  const items = [
    platform('soon', 1, { endsAt: '2026-12-01T10:00:00Z' }),
    platform('later', 1, { endsAt: '2026-12-01T12:00:00Z' }),
    platform('open', 1, { endsAt: null }),
    { ...local('mine'), endsAt: '2026-12-01T11:00:00Z' },
  ];
  const shownAt = (now) => visibleAnnouncements(items.filter((a) => isInWindow(a, now)), []).map((a) => a.id);

  assert.deepEqual(shownAt(T - 60_000), ['soon', 'later', 'open', 'mine']);
  // The layout's timer is set for the next end, and at that moment the item is gone.
  assert.equal(nextWindowChange(items, T - 60_000), T);
  assert.deepEqual(shownAt(T), ['later', 'open', 'mine']);
  assert.equal(nextWindowChange(items, T), Date.parse('2026-12-01T11:00:00Z') + 1); // local end is inclusive
  assert.deepEqual(shownAt(Date.parse('2026-12-01T11:00:00Z') + 1), ['later', 'open']);
  assert.equal(nextWindowChange(items, Date.parse('2026-12-01T12:00:00Z')), null); // only open-ended left
  assert.equal(nextWindowChange([], T), null);

  assert.equal(timerDelay(T + 5_000, T), 5_000);
  assert.equal(timerDelay(T - 5_000, T), 0); // already passed: at once
  assert.equal(timerDelay(T + 400 * 86_400_000, T), 2_147_483_647); // beyond setTimeout: re-checked then
});

test('Server times are read as UTC, also without a zone', () => {
  assert.equal(parseServerTime('2026-12-01T10:00:00Z'), T);
  assert.equal(parseServerTime('2026-12-01T10:00:00'), T);
  assert.equal(parseServerTime('2026-12-01T17:00:00+07:00'), T);
  assert.equal(parseServerTime('2026-12-01T10:00:00.123456Z'), T + 123);
  assert.equal(parseServerTime(null), null);
  assert.equal(parseServerTime('not a date'), null);
});

// ── refetching ───────────────────────────────────────────────────────────

const jwt = (expSeconds) =>
  ['eyJhbGciOiJIUzI1NiJ9', Buffer.from(JSON.stringify({ sub: 'u', exp: expSeconds })).toString('base64url'), 'sig'].join('.');

const flush = () => new Promise((resolve) => setImmediate(resolve));

function watchHarness(answers) {
  const doc = new EventTarget();
  doc.visibilityState = 'visible';
  const win = new EventTarget();
  const intervals = new Map();
  let nextId = 1;
  win.setInterval = (fn, ms) => {
    intervals.set(nextId, { fn, ms });
    return nextId++;
  };
  win.clearInterval = (id) => intervals.delete(id);

  const h = {
    doc,
    win,
    intervals,
    clock: T,
    token: jwt(T / 1000 + 3600),
    calls: 0,
    lists: [],
    runInterval: () => [...intervals.values()].forEach((i) => i.fn()),
  };
  h.stop = watchAnnouncements(
    () => {
      const answer = answers[Math.min(h.calls, answers.length - 1)];
      h.calls += 1;
      return typeof answer === 'function' ? answer() : Promise.resolve(answer);
    },
    (items) => h.lists.push(items.map((a) => `${a.id}:v${a.version ?? 0}`)),
    { doc, win, token: () => h.token, now: () => h.clock }
  );
  return h;
}

test('An open tab asks again on an interval and when it comes back, so a withdrawn or re-targeted announcement goes away', async () => {
  // 1st answer: the announcement; 2nd: the platform sent v2; 3rd: withdrawn (DELETE) or no longer for this tenant.
  const h = watchHarness([[platform('p', 1)], [platform('p', 2)], []]);
  assert.equal(h.calls, 1); // at once, as before
  await flush();
  assert.deepEqual(h.lists, [['p:v1']]);

  assert.deepEqual([...h.intervals.values()].map((i) => i.ms), [ANNOUNCEMENT_REFRESH_MS]);
  h.clock += ANNOUNCEMENT_REFRESH_MS;
  h.runInterval();
  await flush();
  assert.equal(h.calls, 2);
  assert.deepEqual(h.lists.at(-1), ['p:v2']);

  // A hidden tab does not ask; it catches up when shown again.
  h.doc.visibilityState = 'hidden';
  h.clock += ANNOUNCEMENT_REFRESH_MS;
  h.runInterval();
  assert.equal(h.calls, 2);
  h.doc.visibilityState = 'visible';
  h.doc.dispatchEvent(new Event('visibilitychange'));
  await flush();
  assert.equal(h.calls, 3);
  assert.deepEqual(h.lists.at(-1), []); // the banner drops it without a reload

  // focus right after the tab switch is not a second request; later it is.
  h.win.dispatchEvent(new Event('focus'));
  assert.equal(h.calls, 3);
  h.clock += ANNOUNCEMENT_RESUME_GAP_MS;
  h.win.dispatchEvent(new Event('focus'));
  assert.equal(h.calls, 4);
  await flush();

  // Unmounting the layout stops everything.
  h.stop();
  assert.equal(h.intervals.size, 0);
  h.clock += ANNOUNCEMENT_REFRESH_MS;
  h.win.dispatchEvent(new Event('focus'));
  h.doc.dispatchEvent(new Event('visibilitychange'));
  assert.equal(h.calls, 4);
});

test('Refetching: one request at a time, a failure keeps the banner, an answer after unmount is ignored', async () => {
  let release;
  const slow = () => new Promise((resolve) => (release = resolve));
  const h = watchHarness([slow, () => Promise.reject(new Error('offline')), [platform('late', 1)]]);

  h.clock += ANNOUNCEMENT_REFRESH_MS;
  h.runInterval(); // the first request has not answered yet
  assert.equal(h.calls, 1);
  release([platform('p', 1)]);
  await flush();
  assert.deepEqual(h.lists, [['p:v1']]);

  h.clock += ANNOUNCEMENT_REFRESH_MS;
  h.runInterval(); // fails
  await flush();
  assert.equal(h.calls, 2);
  assert.deepEqual(h.lists, [['p:v1']]); // nothing replaced, nothing thrown

  h.clock += ANNOUNCEMENT_REFRESH_MS;
  h.runInterval();
  h.stop(); // unmounted while the request runs
  await flush();
  assert.equal(h.calls, 3);
  assert.deepEqual(h.lists, [['p:v1']]);
});

test('A background refetch never runs on an expired sign-in token, so it never signs an idle user out', async () => {
  const h = watchHarness([[platform('p', 1)]]);
  assert.equal(h.calls, 1); // the first load runs as before
  await flush();

  h.token = jwt(T / 1000 - 1);
  h.clock += ANNOUNCEMENT_REFRESH_MS;
  h.runInterval();
  h.win.dispatchEvent(new Event('focus'));
  assert.equal(h.calls, 1);

  h.token = jwt(h.clock / 1000 + 3600); // signed in again
  h.runInterval();
  assert.equal(h.calls, 2);
  h.stop();

  assert.equal(isTokenExpired(null, T), true);
  assert.equal(isTokenExpired(jwt(T / 1000), T), true);
  assert.equal(isTokenExpired(jwt(T / 1000 + 1), T), false);
  assert.equal(isTokenExpired('opaque-token', T), false); // unreadable: left to the server
  assert.equal(isTokenExpired('a.%%%.c', T), false);
});

test('An unchanged answer keeps the same list, so a refetch does not re-render the page', () => {
  const a = [platform('p', 1, { endsAt: null })];
  assert.equal(sameAnnouncements(a, [platform('p', 1, { endsAt: null })]), true);
  assert.equal(sameAnnouncements(a, [platform('p', 2, { endsAt: null })]), false);
  assert.equal(sameAnnouncements(a, []), false);
});

// ── rendering ────────────────────────────────────────────────────────────

let server;
let AnnouncementBanner;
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
  ({ default: AnnouncementBanner } = await server.ssrLoadModule('/src/components/layout/AnnouncementBanner.tsx'));
  ({ renderToStaticMarkup } = await import('react-dom/server'));
  ({ createElement } = await import('react'));
});

after(async () => {
  await server?.close();
});

const render = (announcements) =>
  renderToStaticMarkup(createElement(AnnouncementBanner, { announcements, onDismiss: () => {} }));

test('The banner renders title and message as text, never as HTML, and keeps line breaks', () => {
  const html = render([
    platform('p', 2, {
      title: '<img src=x onerror=alert(1)>',
      message: 'Line one\n<b>not bold</b>\n<a href="javascript:alert(1)">link</a>',
      severity: 'Critical',
    }),
  ]);

  assert.ok(!html.includes('<img'), html);
  assert.ok(!html.includes('<b>'), html);
  assert.ok(!html.includes('<a '), html);
  assert.ok(html.includes('&lt;img src=x onerror=alert(1)&gt;'), html);
  assert.ok(html.includes('Line one\n&lt;b&gt;not bold&lt;/b&gt;\n&lt;a href='), html); // the newlines stay in the text
  assert.match(html, /whitespace-pre-line/);
  assert.match(html, /role="region"/);
  assert.ok(html.includes(resources.th.translation.header.announcementSeverityCritical));
  assert.ok(html.includes(resources.th.translation.header.announcementRegionAria));
});

test('The banner renders nothing when every announcement is dismissed', () => {
  assert.equal(render([]), '');
});

test('Banner source has no HTML injection path and the layout uses the versioned dismissal', () => {
  const banner = fs.readFileSync(path.join(frontendSrc, 'components', 'layout', 'AnnouncementBanner.tsx'), 'utf8');
  assert.doesNotMatch(banner, /dangerouslySetInnerHTML|innerHTML|from 'marked'|react-markdown/);
  assert.match(banner, /\{item\.title\}/);
  assert.match(banner, /\{item\.message\}/);

  const layout = fs.readFileSync(path.join(frontendSrc, 'components', 'layout', 'DashboardLayout.tsx'), 'utf8');
  assert.match(layout, /<AnnouncementBanner announcements=\{visibleAnnouncements\} onDismiss=\{dismissAnnouncement\} \/>/);
  assert.match(layout, /readDismissed\(userId\)/);
  assert.match(layout, /rememberDismissal\(item, userId, prev\)/);
  assert.match(layout, /\.get\('\/announcements\/active'\)/);

  // Not fetched once and kept for the whole session: refetched, and filtered by endsAt with a timer.
  assert.match(layout, /watchAnnouncements\(/);
  assert.match(layout, /\{ doc: document, win: window, token: \(\) => useAuthStore\.getState\(\)\.token \}/);
  assert.match(layout, /announcements\.filter\(\(item\) => isInWindow\(item, now\)\)/);
  assert.match(layout, /nextWindowChange\(announcements, now\)/);
  assert.match(layout, /clearTimeout\(timer\)/);
});

test('Announcement banner strings exist in Thai and English', () => {
  for (const key of [
    'announcementRegionAria',
    'dismissAnnouncement',
    'announcementSeverityInfo',
    'announcementSeverityWarning',
    'announcementSeverityCritical',
  ]) {
    assert.ok(resources.th.translation.header[key], `th header.${key}`);
    assert.ok(resources.en.translation.header[key], `en header.${key}`);
  }
});
