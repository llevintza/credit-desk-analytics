import { HttpClient } from '@angular/common/http';
import { Injectable, inject, signal } from '@angular/core';
import { Observable, catchError, map, of, tap } from 'rxjs';

export type AlertKind = 'account_failures' | 'address_failures' | 'several_places' | 'new_user_agent';
export type SignInOutcome = 'success' | 'wrong_password' | 'unknown_account' | 'locked_out' | 'not_allowed' | 'rate_limited';

/** Sign-in counts of one pseudonymous key (ADR-0034 §6, #649: `AccessKeyStats`). `key` is the full key; `label` is for reading only. */
export interface AccessKeyStats {
  key: string;
  label: string;
  known: boolean;
  signIns: number;
  failures: number;
  addresses: number;
  countries: string[];
  lastSeen: string;
}

/** One breach alert (`AccessAlertView`). `detail` holds counts, countries or browser families; never an email or an address. */
export interface AccessAlertView {
  id: number;
  kind: AlertKind;
  scope: 'subject' | 'address';
  key: string;
  label: string;
  at: string;
  lastAt: string;
  hits: number;
  detail: Record<string, unknown>;
  acknowledgedAt: string | null;
}

/** One recent sign-in attempt (`SignInEventView`): keys and labels only. */
export interface SignInEventView {
  id: number;
  at: string;
  key: string | null;
  label: string | null;
  addressLabel: string;
  outcome: SignInOutcome;
  known: boolean;
  country: string | null;
  uaFamily: string | null;
}

export interface AccessMonitorReport {
  enabled: boolean;
  days: number;
  from: string;
  openAlerts: number;
  keys: AccessKeyStats[];
  alerts: AccessAlertView[];
  events: SignInEventView[];
}

/** One account's key, and its key under the previous secret after a rotation (`AccountKey`). */
export interface AccountKey {
  email: string;
  key: string;
  label: string;
  previousKey: string | null;
  previousLabel: string | null;
}

export interface AccountKeyMap {
  accounts: AccountKey[];
  collisions: string[];
  hasPrevious: boolean;
}

export interface KeyLookupResult {
  identifierKey: string;
  identifierLabel: string;
  account: AccountKey | null;
}

/**
 * The admin Access monitor API (ADR-0034 §6, #649). Admin only and read live (`no-store`). The account map and the
 * lookup are audited on the server; nothing here caches or stores what they return. `openAlerts` is the admin menu
 * badge: loaded by the shell once for an admin, and kept current by the page (no polling, README §7.2).
 */
@Injectable({ providedIn: 'root' })
export class AccessMonitorService {
  static readonly url = '/api/admin/access-monitor';
  private readonly http = inject(HttpClient);

  /** Open (unacknowledged) alerts; null until loaded or when the API can't answer. */
  readonly openAlerts = signal<number | null>(null);

  report(days: number): Observable<AccessMonitorReport> {
    return this.http.get<AccessMonitorReport>(AccessMonitorService.url, { params: { days } }).pipe(
      tap((r) => this.openAlerts.set(r.openAlerts)),
    );
  }

  /** Loads the badge count into {@link openAlerts}; a failure clears it (the badge just doesn't show). Never errors. */
  refreshBadge(): Observable<number | null> {
    return this.http.get<{ open: number }>(`${AccessMonitorService.url}/summary`).pipe(
      map((s): number | null => s.open),
      catchError(() => of(null)),
      tap((open) => this.openAlerts.set(open)),
    );
  }

  acknowledge(id: number): Observable<void> {
    return this.http.post(`${AccessMonitorService.url}/alerts/${id}/acknowledge`, null).pipe(map(() => undefined));
  }

  accounts(): Observable<AccountKeyMap> {
    return this.http.get<AccountKeyMap>(`${AccessMonitorService.url}/accounts`);
  }

  /** The identifier goes in the body, never the URL, so no log line or history entry carries it. */
  lookup(identifier: string): Observable<KeyLookupResult> {
    return this.http.post<KeyLookupResult>(`${AccessMonitorService.url}/lookup`, { identifier });
  }
}
