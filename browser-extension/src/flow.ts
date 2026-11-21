// Rate limiting and batching in the service worker.

/** Token bucket: `rate` events per second, at most `burst` at once. */
export class TokenBucket {
  private readonly rate: number;
  private readonly burst: number;
  private tokens: number;
  private last: number;

  constructor(rate: number, burst: number, now: number) {
    this.rate = rate;
    this.burst = burst;
    this.tokens = burst;
    this.last = now;
  }

  take(now: number): boolean {
    this.tokens = Math.min(this.burst, this.tokens + ((now - this.last) / 1000) * this.rate);
    this.last = now;
    if (this.tokens < 1) return false;
    this.tokens -= 1;
    return true;
  }
}

export const LIMITS = { perTabRate: 20, perTabBurst: 40, totalRate: 50, totalBurst: 100, batchMs: 250, batchMax: 50 } as const;

/** Per-tab and total rate limits; counts what it refused. */
export class RateLimiter {
  private readonly tabs = new Map<number, TokenBucket>();
  private readonly total: TokenBucket;
  dropped = 0;

  constructor(now: number) {
    this.total = new TokenBucket(LIMITS.totalRate, LIMITS.totalBurst, now);
  }

  allow(tab: number, now: number): boolean {
    let b = this.tabs.get(tab);
    if (!b) {
      if (this.tabs.size > 500) this.tabs.clear();
      b = new TokenBucket(LIMITS.perTabRate, LIMITS.perTabBurst, now);
      this.tabs.set(tab, b);
    }
    if (b.take(now) && this.total.take(now)) return true;
    this.dropped++;
    return false;
  }

  forget(tab: number): void {
    this.tabs.delete(tab);
  }
}

/** Collects events and hands them out at most every `batchMs` or at `batchMax` events. The first event after a quiet
 * period goes out at once (leading edge): a click's report must reach the recorder while it still holds the hook's
 * click for fusion; only bursts are batched. */
export class Batcher<T> {
  private items: T[] = [];
  private timer: ReturnType<typeof setTimeout> | null = null;
  private lastFlush = Number.NEGATIVE_INFINITY;
  private readonly flush: (items: T[]) => void;
  private readonly ms: number;
  private readonly max: number;
  private readonly now: () => number;

  constructor(flush: (items: T[]) => void, ms: number = LIMITS.batchMs, max: number = LIMITS.batchMax, now: () => number = Date.now) {
    this.flush = flush;
    this.ms = ms;
    this.max = max;
    this.now = now;
  }

  push(item: T): void {
    this.items.push(item);
    if (this.items.length >= this.max) this.flushNow();
    else if (this.timer === null) {
      const wait = this.lastFlush + this.ms - this.now();
      if (wait <= 0) this.flushNow();
      else this.timer = setTimeout(() => this.flushNow(), wait);
    }
  }

  flushNow(): void {
    if (this.timer !== null) clearTimeout(this.timer);
    this.timer = null;
    if (this.items.length === 0) return;
    this.lastFlush = this.now();
    const items = this.items;
    this.items = [];
    this.flush(items);
  }
}
