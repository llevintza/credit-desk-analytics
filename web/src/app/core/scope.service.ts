import { DestroyRef, Injectable, computed, inject, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { Subscription, forkJoin } from 'rxjs';
import { Portfolio } from '../data-access/api.types';
import { DeskApi } from '../data-access/desk-api';

/** The shell's scope controls (README §9.2): as-of date and the fund/portfolio selection, shared by every page. */
@Injectable({ providedIn: 'root' })
export class ScopeService {
  private readonly api = inject(DeskApi);
  private readonly destroyRef = inject(DestroyRef);

  readonly dates = signal<string[]>([]);
  readonly asOf = signal<string | null>(null);
  readonly portfolios = signal<Portfolio[]>([]);
  /** Empty means "all entitled portfolios". */
  readonly selected = signal<number[]>([]);
  readonly isLatest = computed(() => this.asOf() !== null && this.asOf() === this.dates()[0]);
  /** The dates with a wide snapshot (#661): the latest two. Every other listed date is an older session of the daily window. */
  readonly wide = signal<string[]>([]);
  /** True on an older session: columns kept for the wide dates only are unavailable there (#661). */
  readonly isOlderSession = computed(() => {
    const asOf = this.asOf();
    return asOf !== null && this.wide().length > 0 && !this.wide().includes(asOf);
  });
  readonly funds = computed(() => {
    const byFund = new Map<number, { fundId: number; fundName: string; portfolios: Portfolio[] }>();
    for (const p of this.portfolios()) {
      const f = byFund.get(p.fundId) ?? { fundId: p.fundId, fundName: p.fundName, portfolios: [] };
      f.portfolios.push(p);
      byFund.set(p.fundId, f);
    }
    return [...byFund.values()];
  });
  readonly error = signal(false);
  /** True once dates are known or loading failed: pages can start their first request. */
  readonly ready = computed(() => this.asOf() !== null || this.error());
  private loading = false;
  private loadSub?: Subscription;

  /** Idempotent: the shell and the first page may both ask; one request goes out. */
  load(): void {
    if (this.loading || this.dates().length) return;
    this.loading = true;
    // Root injector: fires only at app teardown; reset() is what cancels an in-flight load on sign-out.
    this.loadSub = forkJoin({ asOf: this.api.asOf(), portfolios: this.api.portfolios() })
      .pipe(takeUntilDestroyed(this.destroyRef))
      .subscribe({
        next: ({ asOf, portfolios }) => {
          this.loading = false;
          this.dates.set(asOf.dates);
          this.wide.set(asOf.wide ?? asOf.dates);
          this.asOf.set(asOf.latest);
          this.portfolios.set(portfolios);
        },
        error: () => {
          this.loading = false;
          this.error.set(true);
        },
      });
  }

  /**
   * Forget everything (sign-out / a new account): the next load reads this user's entitlements.
   * An in-flight load is cancelled first, so a late response can't write the previous user's scope back.
   */
  reset(): void {
    this.loadSub?.unsubscribe();
    this.loading = false;
    this.dates.set([]);
    this.wide.set([]);
    this.asOf.set(null);
    this.portfolios.set([]);
    this.selected.set([]);
    this.error.set(false);
  }

  toggle(portfolioId: number): void {
    this.selected.update((s) => (s.includes(portfolioId) ? s.filter((x) => x !== portfolioId) : [...s, portfolioId].sort((a, b) => a - b)));
  }

  toggleFund(fundId: number): void {
    const ids = this.portfolios().filter((p) => p.fundId === fundId).map((p) => p.portfolioId);
    const all = ids.every((id) => this.selected().includes(id));
    this.selected.update((s) => (all ? s.filter((x) => !ids.includes(x)) : [...new Set([...s, ...ids])].sort((a, b) => a - b)));
  }
}
