import { create } from 'zustand';
import { useAuthStore } from './useAuthStore.ts';

/** What the API says when the organization may not work (see SubscriptionInactive in the backend). */
export interface SubscriptionBlock {
  /** support_read_only: a support session tried to change an organization it may only view. */
  code: 'subscription_inactive' | 'support_read_only';
  status?: string | null;
  reason?: string | null;
  validUntil?: string | null;
  manageUrl?: string | null;
}

/** Only a plain https address from the API is ever used as a link. */
export function httpsLink(value: unknown): string | null {
  if (typeof value !== 'string') return null;
  try {
    const url = new URL(value);
    return url.protocol === 'https:' ? url.href : null;
  } catch {
    return null;
  }
}

/** The explanation in a refused answer, or null when it was refused for another reason. */
export function readSubscriptionBlock(body: unknown): SubscriptionBlock | null {
  if (typeof body !== 'object' || body === null) return null;
  const data = body as Record<string, unknown>;
  if (data.code !== 'subscription_inactive' && data.code !== 'support_read_only') return null;

  const text = (value: unknown) => (typeof value === 'string' ? value : null);
  return {
    code: data.code,
    status: text(data.status),
    reason: text(data.reason),
    validUntil: text(data.validUntil),
    manageUrl: httpsLink(data.manageUrl),
  };
}

/** The translation key of the explanation. */
export function blockMessageKey(block: Pick<SubscriptionBlock, 'status' | 'reason'>): string {
  if (block.reason === 'no_entitlement') return 'subscription.blockedMissing';
  if (block.reason === 'ended' || block.status === 'Expired') return 'subscription.blockedEnded';
  if (block.status === 'Cancelled') return 'subscription.blockedCancelled';
  return 'subscription.blockedSuspended';
}

interface SubscriptionState {
  /** Set while the organization may not work. The application shows only the explanation then. */
  block: SubscriptionBlock | null;
  /** A support session was not allowed to make a change. It can go on viewing. */
  supportReadOnly: boolean;
  show: (block: SubscriptionBlock) => void;
  clear: () => void;
  closeSupportNotice: () => void;
}

export const useSubscriptionStore = create<SubscriptionState>((set) => ({
  block: null,
  supportReadOnly: false,
  show: (block) => set(block.code === 'support_read_only' ? { supportReadOnly: true } : { block }),
  clear: () => set({ block: null, supportReadOnly: false }),
  closeSupportNotice: () => set({ supportReadOnly: false }),
}));

// Another sign-in can be another organization. Nothing is kept from the one before.
useAuthStore.subscribe((state, previous) => {
  if (state.token !== previous.token) useSubscriptionStore.getState().clear();
});
