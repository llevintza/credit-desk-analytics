import { ChangeDetectionStrategy, Component, DestroyRef, computed, inject, input, output, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { HttpErrorResponse } from '@angular/common/http';
import { AnalyticsService } from '../core/analytics/analytics.service';
import { AccessRequestService } from './access-request.service';

/** ADR-0029 §4: email at most 254 characters, name and purpose at most 500. */
export const EMAIL_MAX = 254;
export const TEXT_MAX = 500;

/** ADR-0029 §4: the privacy notice, word for word. A test pins it to the ADR's text. */
export const PRIVACY_NOTICE =
  'We store the email address, and the name and purpose if you give them, only to decide on your request and to run a ' +
  'demo account if we approve it. Pending and rejected requests are deleted after 30 days. If we approve, we keep the ' +
  "request until 30 days after your account expires, then delete it with the account. We don't share it with anyone " +
  'or use it for anything else. To have it deleted sooner, contact the site owner through the repository page.';

/**
 * The one confirmation every accepted submit gets (#539). It never says whether the address has an account or a
 * pending request: the API answers the same 202 either way (#538), and this copy must not undo that.
 */
export const CONFIRMATION = "Thanks. If this address can be given access, you'll hear back from the site owner.";

/** One plain address: something@domain.tld, no spaces. The API runs the full check. */
const EMAIL_PATTERN = /^[^\s@]+@[^\s@]+\.[^\s@]+$/;

type State =
  | { kind: 'editing' }
  | { kind: 'sending' }
  | { kind: 'sent' }
  | { kind: 'failed'; message: string };

/** "in about 5 minutes" from a Retry-After in seconds; HTTP dates and junk fall back to "later". */
export function retryWhen(header: string | null): string {
  const seconds = header !== null && /^\d+$/.test(header.trim()) ? Number(header.trim()) : NaN;
  if (!Number.isFinite(seconds)) return 'later';
  if (seconds < 60) {
    const s = Math.max(seconds, 1);
    return `in ${s} second${s === 1 ? '' : 's'}`;
  }
  const minutes = Math.ceil(seconds / 60);
  if (minutes < 60) return `in about ${minutes} minute${minutes === 1 ? '' : 's'}`;
  const hours = Math.ceil(minutes / 60);
  return `in about ${hours} hour${hours === 1 ? '' : 's'}`;
}

/**
 * "Request a demo account" (ADR-0029 §1, #539): email, optional name and purpose, the privacy notice and a hidden
 * honeypot. It submits once, disables while in flight, and then shows the single neutral confirmation.
 */
@Component({
  selector: 'app-request-demo',
  templateUrl: './request-demo.html',
  styleUrl: './login.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class RequestDemo {
  private readonly requests = inject(AccessRequestService);
  private readonly destroyRef = inject(DestroyRef);
  private readonly analytics = inject(AnalyticsService);
  /** When the form rendered: the API drops a submit sooner than 3 s after it (ADR-0029 §3). */
  private readonly startedAt = new Date().toISOString();

  /** The /health probe's maintenance flag, so this card shows the login page's banner too. */
  readonly maintenance = input(false);
  readonly closed = output<void>();

  protected readonly emailMax = EMAIL_MAX;
  protected readonly textMax = TEXT_MAX;
  protected readonly privacyNotice = PRIVACY_NOTICE;
  protected readonly confirmation = CONFIRMATION;

  protected readonly email = signal('');
  protected readonly name = signal('');
  protected readonly purpose = signal('');
  protected readonly website = signal('');
  protected readonly touched = signal(false);
  protected readonly state = signal<State>({ kind: 'editing' });
  /** A 503 from the maintenance switch (rather than the pending cap): the banner says it, not a retry message. */
  protected readonly maintenanceRefusal = signal(false);

  protected readonly purposeLeft = computed(() => TEXT_MAX - this.purpose().length);
  protected readonly emailError = computed(() => {
    const e = this.email().trim();
    if (!e) return 'Enter your email address.';
    if (e.length > EMAIL_MAX || !EMAIL_PATTERN.test(e)) return 'Enter a valid email address.';
    return null;
  });
  protected readonly nameError = computed(() => (this.name().trim().length > TEXT_MAX ? `At most ${TEXT_MAX} characters.` : null));
  protected readonly purposeError = computed(() => (this.purpose().trim().length > TEXT_MAX ? `At most ${TEXT_MAX} characters.` : null));
  protected readonly invalid = computed(() => !!(this.emailError() || this.nameError() || this.purposeError()));
  protected readonly sending = computed(() => this.state().kind === 'sending');
  protected readonly sent = computed(() => this.state().kind === 'sent');
  protected readonly failure = computed(() => {
    const s = this.state();
    return s.kind === 'failed' ? s.message : null;
  });
  protected readonly showBanner = computed(() => this.maintenance() || this.maintenanceRefusal());

  protected set(field: 'email' | 'name' | 'purpose' | 'website', event: Event): void {
    this[field].set((event.target as HTMLInputElement | HTMLTextAreaElement).value);
  }

  protected submit(event: Event): void {
    event.preventDefault();
    // Once in flight or done, a second submit (Enter twice, a double click) sends nothing.
    if (this.sending() || this.sent()) return;
    this.touched.set(true);
    if (this.invalid()) return;
    this.state.set({ kind: 'sending' });
    this.maintenanceRefusal.set(false);
    this.requests
      .submit({
        email: this.email().trim(),
        name: this.name().trim() || null,
        purpose: this.purpose().trim() || null,
        website: this.website(),
        startedAt: this.startedAt,
      })
      .pipe(takeUntilDestroyed(this.destroyRef))
      .subscribe({
        next: () => {
          this.state.set({ kind: 'sent' });
          this.analytics.track('cda-request-demo');
        },
        error: (e: unknown) => this.state.set({ kind: 'failed', message: this.explain(e) }),
      });
  }

  private explain(e: unknown): string {
    if (!(e instanceof HttpErrorResponse)) return 'Could not reach the server. Try again.';
    const when = retryWhen(e.headers.get('Retry-After'));
    if (e.status === 429) return `Too many requests from this network. Please try again ${when}.`;
    if (e.status === 503) {
      const maintenance = (e.error as { title?: unknown } | null)?.title === 'Maintenance';
      this.maintenanceRefusal.set(maintenance);
      return maintenance
        ? `The site is down for maintenance. Please try again ${when}.`
        : `Requests are paused for now. Please try again ${when}.`;
    }
    if (e.status === 400) return 'Check the email address and the lengths of the fields, then try again.';
    if (e.status === 404) return 'Demo requests are switched off right now.';
    return 'Could not reach the server. Try again.';
  }
}
