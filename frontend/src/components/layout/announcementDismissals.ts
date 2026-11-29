// Which announcement banners a user has closed, and which are still inside their time window.
//
// Two kinds of announcement come from GET /announcements/active:
// * "Local": made by this product's own operators (Super Admin console). A dismissal is
//   remembered for the browser session, keyed by id, exactly as before.
// * "Platform": sent by senic-tenants-platform. A dismissal is remembered per user in
//   localStorage, keyed by id AND version, so an edited announcement (new version) shows again.
//
// The layout stays mounted for the whole signed-in session, so it asks the server again every few
// minutes and when the tab comes back (a withdrawn, re-targeted or newly started announcement), and
// hides one the moment its endsAt passes, between two refetches.

export interface ActiveAnnouncement {
  id: string;
  title: string;
  message: string;
  severity: 'Info' | 'Warning' | 'Critical' | string;
  source?: 'Local' | 'Platform' | string;
  version?: number | null;
  startsAt?: string | null;
  endsAt?: string | null;
}

/** How often an open tab asks GET /announcements/active again. */
export const ANNOUNCEMENT_REFRESH_MS = 5 * 60 * 1000;

/** A refetch on focus or tab switch is skipped when the last one started less than this ago. */
export const ANNOUNCEMENT_RESUME_GAP_MS = 30 * 1000;

/** The longest delay setTimeout accepts (about 24.8 days); a later end is re-checked then. */
const MAX_TIMER_DELAY_MS = 2_147_483_647;

const HAS_ZONE = /(?:Z|[+-]\d{2}:?\d{2})$/i;

/** Milliseconds since the epoch. A time sent without a zone is read as UTC, as the server stores it. */
export function parseServerTime(value: string | null | undefined): number | null {
  if (!value) return null;
  const ms = Date.parse(HAS_ZONE.test(value) ? value : `${value}Z`);
  return Number.isNaN(ms) ? null : ms;
}

/**
 * The first moment at or after which the announcement is no longer shown, or null when it is
 * open-ended. The same rule as the server: a platform announcement's endsAt is exclusive
 * (startsAt <= now < endsAt); the product's own keep their inclusive endsAt, as before.
 */
function hiddenFrom(item: Pick<ActiveAnnouncement, 'source' | 'endsAt'>): number | null {
  const ends = parseServerTime(item.endsAt);
  if (ends === null) return null;
  return isPlatformAnnouncement(item) ? ends : ends + 1;
}

/**
 * Whether an announcement the server sent is still inside its window at `now`. Only endsAt is
 * checked here: the server sends only announcements that have started, and checking startsAt
 * again against this browser's clock would let a clock running behind hide one the server shows.
 */
export function isInWindow(item: Pick<ActiveAnnouncement, 'source' | 'endsAt'>, now: number): boolean {
  const from = hiddenFrom(item);
  return from === null || now < from;
}

/** The next time (ms) after `now` at which one of these announcements leaves its window, or null. */
export function nextWindowChange(items: readonly Pick<ActiveAnnouncement, 'source' | 'endsAt'>[], now: number): number | null {
  let next: number | null = null;
  for (const item of items) {
    const from = hiddenFrom(item);
    if (from !== null && from > now && (next === null || from < next)) next = from;
  }
  return next;
}

/** A setTimeout delay that fires at `at` (never negative, never beyond what setTimeout accepts). */
export function timerDelay(at: number, current: number): number {
  return Math.min(Math.max(at - current, 0), MAX_TIMER_DELAY_MS);
}

/** True when two answers from the server hold the same announcements, so the banner need not re-render. */
export function sameAnnouncements(a: readonly ActiveAnnouncement[], b: readonly ActiveAnnouncement[]): boolean {
  return a.length === b.length && JSON.stringify(a) === JSON.stringify(b);
}

export interface AnnouncementWatchEnv {
  doc: Pick<Document, 'visibilityState' | 'addEventListener' | 'removeEventListener'>;
  win: Pick<Window, 'addEventListener' | 'removeEventListener' | 'setInterval' | 'clearInterval'>;
  /** The current sign-in token (read at each refetch). */
  token: () => string | null | undefined;
  now?: () => number;
}

/**
 * Loads the list at once, then again every ANNOUNCEMENT_REFRESH_MS while the tab is visible, and
 * when the tab comes back (focus or visibilitychange, at most once per ANNOUNCEMENT_RESUME_GAP_MS).
 * Only one request runs at a time; a failed one leaves the banner as it is. A background refetch is
 * skipped once the sign-in token has expired. Returns the function that stops it all.
 */
export function watchAnnouncements(
  fetchList: () => Promise<readonly ActiveAnnouncement[] | null | undefined>,
  onList: (items: ActiveAnnouncement[]) => void,
  env: AnnouncementWatchEnv
): () => void {
  const clock = env.now ?? Date.now;
  let stopped = false;
  let inFlight = false;
  let lastStarted = Number.NEGATIVE_INFINITY;

  const load = (trigger: 'start' | 'interval' | 'resume') => {
    if (stopped || inFlight) return;
    const started = clock();
    if (trigger !== 'start') {
      if (env.doc.visibilityState === 'hidden') return; // caught up when the tab is shown again
      if (trigger === 'resume' && started - lastStarted < ANNOUNCEMENT_RESUME_GAP_MS) return;
      if (isTokenExpired(env.token(), started)) return; // never the request that signs an idle user out
    }
    inFlight = true;
    lastStarted = started;
    new Promise<readonly ActiveAnnouncement[] | null | undefined>((resolve) => resolve(fetchList()))
      .then((items) => {
        if (!stopped && Array.isArray(items)) onList([...items]);
      })
      .catch(() => {
        // Non-blocking: the banner keeps what it has until the next refetch.
      })
      .finally(() => {
        inFlight = false;
      });
  };

  const onVisibilityChange = () => {
    if (env.doc.visibilityState === 'visible') load('resume');
  };
  const onFocus = () => load('resume');

  load('start');
  const refresh = env.win.setInterval(() => load('interval'), ANNOUNCEMENT_REFRESH_MS);
  env.doc.addEventListener('visibilitychange', onVisibilityChange);
  env.win.addEventListener('focus', onFocus);

  return () => {
    stopped = true;
    env.win.clearInterval(refresh);
    env.doc.removeEventListener('visibilitychange', onVisibilityChange);
    env.win.removeEventListener('focus', onFocus);
  };
}

/**
 * True when the stored sign-in token has expired (or there is none). A background refetch is then
 * skipped, so that it is never the request whose 401 signs an idle user out. A token whose expiry
 * cannot be read is left to the server.
 */
export function isTokenExpired(token: string | null | undefined, now: number): boolean {
  if (!token) return true;
  const payload = token.split('.')[1];
  if (!payload) return false;
  try {
    const base64 = payload.replace(/-/g, '+').replace(/_/g, '/');
    const claims: unknown = JSON.parse(atob(base64.padEnd(Math.ceil(base64.length / 4) * 4, '=')));
    const exp = (claims as { exp?: unknown } | null)?.exp;
    return typeof exp === 'number' && exp * 1000 <= now;
  } catch {
    return false;
  }
}

export type StorageLike = Pick<Storage, 'getItem' | 'setItem'>;

export interface DismissalStores {
  /** Per-user, persistent: platform announcements. */
  local?: StorageLike | null;
  /** Per-tab session: the product's own announcements (the behaviour from before). */
  session?: StorageLike | null;
}

export const DISMISSED_KEY = 'senic_dismissed_announcements';

/** Older dismissals are dropped once a user has closed this many platform announcements. */
const MAX_REMEMBERED = 200;

export const isPlatformAnnouncement = (item: Pick<ActiveAnnouncement, 'source'>): boolean =>
  item.source === 'Platform';

/** The id for the product's own announcements; id plus version for platform ones. */
export function dismissalKey(item: Pick<ActiveAnnouncement, 'id' | 'source' | 'version'>): string {
  return isPlatformAnnouncement(item) ? `${item.id}:v${item.version ?? 0}` : item.id;
}

export function platformDismissalStorageKey(userId: string): string {
  return `${DISMISSED_KEY}:${userId}`;
}

function browserStores(): DismissalStores {
  try {
    return { local: window.localStorage, session: window.sessionStorage };
  } catch {
    // No window (tests, SSR) or storage blocked by the browser.
    return {};
  }
}

function readList(store: StorageLike | null | undefined, key: string): string[] {
  if (!store) return [];
  try {
    const raw = store.getItem(key);
    const parsed: unknown = raw ? JSON.parse(raw) : [];
    return Array.isArray(parsed) ? parsed.filter((v): v is string => typeof v === 'string') : [];
  } catch {
    return [];
  }
}

function writeList(store: StorageLike | null | undefined, key: string, values: string[]): void {
  if (!store) return;
  try {
    store.setItem(key, JSON.stringify(values));
  } catch {
    // Quota exceeded or storage blocked: the banner just shows again next time.
  }
}

/** Every dismissal key this user has stored (both kinds). */
export function readDismissed(userId: string | null | undefined, stores: DismissalStores = browserStores()): string[] {
  const local = readList(stores.session, DISMISSED_KEY);
  const platform = userId ? readList(stores.local, platformDismissalStorageKey(userId)) : [];
  return [...local, ...platform];
}

/** Stores the dismissal and returns the new list of keys. */
export function rememberDismissal(
  item: Pick<ActiveAnnouncement, 'id' | 'source' | 'version'>,
  userId: string | null | undefined,
  current: readonly string[],
  stores: DismissalStores = browserStores()
): string[] {
  const key = dismissalKey(item);
  const next = current.includes(key) ? [...current] : [...current, key];

  if (isPlatformAnnouncement(item)) {
    if (userId) {
      const storageKey = platformDismissalStorageKey(userId);
      const stored = readList(stores.local, storageKey).filter((k) => k !== key);
      writeList(stores.local, storageKey, [...stored, key].slice(-MAX_REMEMBERED));
    }
  } else {
    const stored = readList(stores.session, DISMISSED_KEY);
    if (!stored.includes(key)) writeList(stores.session, DISMISSED_KEY, [...stored, key]);
  }

  return next;
}

export function visibleAnnouncements<T extends Pick<ActiveAnnouncement, 'id' | 'source' | 'version'>>(
  items: readonly T[],
  dismissed: readonly string[]
): T[] {
  return items.filter((item) => !dismissed.includes(dismissalKey(item)));
}
