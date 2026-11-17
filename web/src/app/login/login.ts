import { ChangeDetectionStrategy, Component, DestroyRef, computed, inject, signal } from '@angular/core';
import { takeUntilDestroyed, toObservable, toSignal } from '@angular/core/rxjs-interop';
import { concat, filter, of, switchMap, take } from 'rxjs';
import { HttpErrorResponse } from '@angular/common/http';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { AnalyticsService } from '../core/analytics/analytics.service';
import { AuthService } from '../core/auth.service';
import { HealthService } from '../core/health.service';
import { RepoBadge } from '../repo/repo-badge';
import { AccessRequestService } from './access-request.service';
import { RequestDemo } from './request-demo';

/**
 * Sign-in (README §9.2): minimal, with a "Waking the server…" progress state while the free-tier instance
 * cold-starts (it polls /api/health), and the maintenance banner. When the API has demo access requests switched on
 * (ADR-0029 §2: its probe answers 204), a "Request a demo account" link swaps the card for the request form (#539).
 */
@Component({
  selector: 'app-login',
  templateUrl: './login.html',
  styleUrl: './login.scss',
  imports: [RequestDemo, RouterLink, RepoBadge],
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class Login {
  private readonly auth = inject(AuthService);
  private readonly router = inject(Router);
  private readonly destroyRef = inject(DestroyRef);
  private readonly analytics = inject(AnalyticsService);

  protected readonly api = toSignal(inject(HealthService).state(), { initialValue: { kind: 'waking', attempt: 0 } as const });
  protected readonly waking = computed(() => this.api().kind === 'waking');
  protected readonly progress = computed(() => {
    const s = this.api();
    return s.kind === 'waking' ? Math.min(100, Math.round(((s.attempt + 1) / HealthService.maxAttempts) * 100)) : 100;
  });
  protected readonly maintenance = computed(() => {
    const s = this.api();
    return s.kind === 'ready' && s.maintenance;
  });
  protected readonly unreachable = computed(() => this.api().kind === 'unreachable');
  /** #689: the browser or an extension refused the probe; say so at once instead of running the 90 s bar. */
  protected readonly blocked = computed(() => this.api().kind === 'blocked');
  /** Shell's logout failed with a 403, 5xx or network error: the server may still accept the tokens (#208). */
  protected readonly signoutUnconfirmed = inject(ActivatedRoute).snapshot.queryParamMap.get('signout') === 'unconfirmed';
  private readonly access = inject(AccessRequestService);
  private readonly ready$ = toObservable(this.api).pipe(filter((s) => s.kind === 'ready'), take(1));
  /**
   * Hidden until the probe answers 204; a 404, a 503 or a network error keeps it hidden. A probe that fails during a
   * cold start (#639) is tried once more when /api/health turns ready, so the link appears without a reload.
   */
  protected readonly demoAvailable = toSignal(
    this.access.available().pipe(
      switchMap((on) => on ? of(true) : concat(of(false), this.ready$.pipe(switchMap(() => this.access.available())))),
    ),
    { initialValue: false },
  );
  protected readonly requesting = signal(false);
  protected readonly busy = signal(false);
  protected readonly error = signal<string | null>(null);

  protected submit(event: Event): void {
    event.preventDefault();
    const form = new FormData(event.target as HTMLFormElement);
    const email = String(form.get('email') ?? '').trim();
    const password = String(form.get('password') ?? '');
    if (!email || !password) {
      this.error.set('Enter your email and password.');
      return;
    }
    this.busy.set(true);
    this.error.set(null);
    this.auth.login(email, password).pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
      next: () => {
        this.analytics.track('cda-login');
        void this.router.navigate(['/positions']);
      },
      error: (e: unknown) => {
        this.busy.set(false);
        const status = e instanceof HttpErrorResponse ? e.status : 0;
        this.error.set(
          status === 429 ? 'Too many attempts. Wait a minute and try again.'
          : status === 503 ? 'Down for maintenance. Please try again later.'
          : status === 401 ? 'Invalid email or password, or the account is locked, disabled or expired.'
          : 'Could not reach the server. Try again.');
      },
    });
  }
}
