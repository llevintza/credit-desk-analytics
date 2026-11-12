import { HttpErrorResponse } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, DestroyRef, computed, inject, signal } from '@angular/core';
import { takeUntilDestroyed, toObservable, toSignal } from '@angular/core/rxjs-interop';
import { catchError, map, of, startWith, switchMap } from 'rxjs';
import {
  AccessAlertView, AccessMonitorReport, AccessMonitorService, AccountKeyMap, AlertKind, KeyLookupResult, SignInOutcome,
} from './access-monitor.service';

/** Window choices in days; the API takes 1 to the sign-in event retention (90 by default). */
export const windows = [1, 7, 30, 90] as const;

export const kindLabels: Record<AlertKind, string> = {
  account_failures: 'Failed sign-ins (account)',
  address_failures: 'Failed sign-ins (address)',
  several_places: 'Several places',
  new_user_agent: 'New browser',
};

export const outcomeLabels: Record<SignInOutcome, string> = {
  success: 'Signed in',
  wrong_password: 'Wrong password',
  unknown_account: 'Unknown account',
  locked_out: 'Locked out',
  not_allowed: 'Not allowed',
  rate_limited: 'Rate limited',
};

/** DB-IP Lite's licence (CC BY 4.0) asks for this link wherever a country is shown (ADR-0034 §6, §7). */
export const DBIP_URL = 'https://db-ip.com';

type State = { kind: 'loading' } | { kind: 'ready'; report: AccessMonitorReport } | { kind: 'forbidden' } | { kind: 'error' };
type Reveal = { kind: 'idle' } | { kind: 'busy' } | { kind: 'ready'; map: AccountKeyMap } | { kind: 'off' } | { kind: 'error' };
type Lookup = { kind: 'idle' } | { kind: 'busy' } | { kind: 'ready'; result: KeyLookupResult } | { kind: 'invalid' } | { kind: 'off' } | { kind: 'error' };

/** "2026-11-11 14:05 UTC" from an ISO timestamp; null shows as a dash. */
export function whenText(at: string | null): string {
  return at === null ? '—' : `${new Date(at).toISOString().slice(0, 16).replace('T', ' ')} UTC`;
}

/** A short sentence from an alert's counts: what fired, in the alert's own numbers. */
export function detailText(alert: Pick<AccessAlertView, 'kind' | 'detail'>): string {
  const d = alert.detail;
  const n = (k: string) => (typeof d[k] === 'number' ? (d[k] as number) : 0);
  const list = (k: string) => (Array.isArray(d[k]) ? (d[k] as unknown[]).filter((x): x is string => typeof x === 'string') : []);
  switch (alert.kind) {
    case 'account_failures': return `${n('failures')} failures in ${n('windowMinutes')} min`;
    case 'address_failures': return `${n('failures')} failures, ${n('subjects')} accounts in ${n('windowMinutes')} min`;
    case 'several_places': {
      const countries = list('countries');
      return `${countries.length ? countries.join(', ') + ' · ' : ''}${n('addresses')} addresses in ${n('windowHours')} h`;
    }
    case 'new_user_agent': return `${list('new').join(', ')} (${n('known')} known before)`;
    default: return '';
  }
}

/**
 * Admin "Access monitor" (ADR-0034 §6, #649): sign-in counts per pseudonymous key, the breach alerts (acknowledge),
 * and the newest attempts. Labels (`u-xxxxxx`) are for reading: the full key always sits next to them. Resolving keys
 * to accounts is a deliberate, audited action: "Show accounts" loads the whole map once, and the lookup HMACs a typed
 * email on the server. Neither is kept beyond this page. A new window or a refresh supersedes the load in flight.
 */
@Component({
  selector: 'app-access-monitor',
  templateUrl: './access-monitor.html',
  styleUrl: './access-monitor.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class AccessMonitorPage {
  private readonly api = inject(AccessMonitorService);
  private readonly destroyRef = inject(DestroyRef);

  protected readonly windows = windows;
  protected readonly kindLabels = kindLabels;
  protected readonly outcomeLabels = outcomeLabels;
  protected readonly dbIpUrl = DBIP_URL;
  protected readonly whenText = whenText;
  protected readonly detailText = detailText;

  protected readonly days = signal<number>(7);
  protected readonly openOnly = signal(true);
  private readonly reloads = signal(0);
  protected readonly acking = signal<number | null>(null);
  protected readonly ackFailed = signal(false);
  protected readonly reveal = signal<Reveal>({ kind: 'idle' });
  protected readonly lookup = signal<Lookup>({ kind: 'idle' });

  protected readonly state = toSignal(
    toObservable(computed(() => ({ days: this.days(), reload: this.reloads() }))).pipe(
      switchMap(({ days }) => this.api.report(days).pipe(
        map((report): State => ({ kind: 'ready', report })),
        catchError((e: unknown) => of<State>(e instanceof HttpErrorResponse && e.status === 403 ? { kind: 'forbidden' } : { kind: 'error' })),
        startWith<State>({ kind: 'loading' }),
      )),
    ),
    { initialValue: { kind: 'loading' } as State },
  );

  protected readonly report = computed(() => {
    const s = this.state();
    return s.kind === 'ready' ? s.report : null;
  });

  protected readonly alerts = computed(() => {
    const all = this.report()?.alerts ?? [];
    return this.openOnly() ? all.filter((a) => a.acknowledgedAt === null) : all;
  });

  protected readonly totals = computed(() => {
    const keys = this.report()?.keys ?? [];
    return {
      keys: keys.length,
      signIns: keys.reduce((s, k) => s + k.signIns, 0),
      failures: keys.reduce((s, k) => s + k.failures, 0),
    };
  });

  /** Full key → account email, current or previous secret, once the map is revealed. */
  protected readonly accountOf = computed(() => {
    const r = this.reveal();
    const byKey = new Map<string, string>();
    if (r.kind === 'ready') {
      for (const a of r.map.accounts) {
        byKey.set(a.key, a.email);
        if (a.previousKey) byKey.set(a.previousKey, `${a.email} (previous secret)`);
      }
    }
    return byKey;
  });

  protected setWindow(days: number): void {
    this.days.set(days);
  }

  protected refresh(): void {
    this.reloads.update((n) => n + 1);
  }

  protected toggleOpenOnly(): void {
    this.openOnly.update((v) => !v);
  }

  protected acknowledge(alert: AccessAlertView): void {
    if (this.acking() !== null) return;
    this.acking.set(alert.id);
    this.ackFailed.set(false);
    this.api.acknowledge(alert.id).pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
      next: () => { this.acking.set(null); this.refresh(); },
      error: (e: unknown) => {
        this.acking.set(null);
        // 404: purged meanwhile; the reload shows the current list either way.
        if (!(e instanceof HttpErrorResponse && e.status === 404)) this.ackFailed.set(true);
        this.refresh();
      },
    });
  }

  protected showAccounts(): void {
    this.reveal.set({ kind: 'busy' });
    this.api.accounts().pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
      next: (m) => this.reveal.set({ kind: 'ready', map: m }),
      error: (e: unknown) => this.reveal.set(e instanceof HttpErrorResponse && e.status === 409 ? { kind: 'off' } : { kind: 'error' }),
    });
  }

  protected hideAccounts(): void {
    this.reveal.set({ kind: 'idle' });
  }

  protected find(event: Event, input: HTMLInputElement): void {
    event.preventDefault();
    const identifier = input.value.trim();
    if (identifier.length === 0 || identifier.length > 256) {
      this.lookup.set({ kind: 'invalid' });
      return;
    }
    this.lookup.set({ kind: 'busy' });
    this.api.lookup(identifier).pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
      next: (result) => this.lookup.set({ kind: 'ready', result }),
      error: (e: unknown) => this.lookup.set(
        e instanceof HttpErrorResponse && e.status === 409 ? { kind: 'off' }
          : e instanceof HttpErrorResponse && e.status === 400 ? { kind: 'invalid' } : { kind: 'error' }),
    });
  }

  protected clearLookup(input: HTMLInputElement): void {
    input.value = '';
    this.lookup.set({ kind: 'idle' });
  }
}
