import { Injectable, signal } from '@angular/core';
import { GA_SESSION_KEY } from './ga';

/** ADR-0034 §2: the GA choice, kept in localStorage. Storage can be blocked (privacy modes): then it lasts the page. */
export const CONSENT_KEY = 'desk.analytics-consent';
/** The GA client id, created after Allow and deleted on Decline. */
export const GA_CLIENT_KEY = 'desk.ga-client';

export type Consent = 'granted' | 'denied';

/**
 * The visitor's GA choice: null until they answer the banner. The stored value is advisory (ADR-0034 §3a: another
 * script on the shared Pages origin could write it), so the server forwards GA events only from signed-in users.
 */
@Injectable({ providedIn: 'root' })
export class ConsentStore {
  private readonly value = signal<Consent | null>(readConsent());
  readonly consent = this.value.asReadonly();

  set(consent: Consent): void {
    this.value.set(consent);
    write(CONSENT_KEY, consent);
    if (consent === 'denied') forgetGa();
  }

  /** A random GA client id, kept after consent only (ADR-0034 §2). */
  clientId(): string {
    const saved = read(GA_CLIENT_KEY);
    if (saved && /^\d+\.\d+$/.test(saved)) return saved;
    const id = `${crypto.getRandomValues(new Uint32Array(1))[0]}.${Math.floor(Date.now() / 1000)}`;
    write(GA_CLIENT_KEY, id);
    return id;
  }
}

/** Decline drops every piece of GA state: the client id (localStorage) and the tab's GA session (sessionStorage). */
function forgetGa(): void {
  write(GA_CLIENT_KEY, null);
  try {
    sessionStorage.removeItem(GA_SESSION_KEY);
  } catch {
    // Blocked storage: nothing was kept there.
  }
}

function readConsent(): Consent | null {
  const v = read(CONSENT_KEY);
  return v === 'granted' || v === 'denied' ? v : null;
}

function read(key: string): string | null {
  try {
    return localStorage.getItem(key);
  } catch {
    return null;
  }
}

function write(key: string, value: string | null): void {
  try {
    if (value === null) localStorage.removeItem(key);
    else localStorage.setItem(key, value);
  } catch {
    // Blocked storage: the signal still holds the choice for this page.
  }
}
