import { ChangeDetectionStrategy, Component, computed, inject } from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { RouterLink } from '@angular/router';
import { AnalyticsService } from '../core/analytics/analytics.service';
import { HealthService } from '../core/health.service';

/**
 * The privacy notice (ADR-0034 §8), public, linked from the login page and the consent banner. The GA choice can be
 * changed here at any time; the notice's wording is the ADR's.
 */
@Component({
  selector: 'app-privacy',
  imports: [RouterLink],
  templateUrl: './privacy.html',
  styleUrl: './privacy.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class Privacy {
  protected readonly analytics = inject(AnalyticsService);
  private readonly health = inject(HealthService);
  /** Reads /api/health, which carries the runtime analytics config the choice below depends on. */
  private readonly api = toSignal(this.health.state(), { initialValue: { kind: 'waking', attempt: 0 } as const });
  protected readonly choice = computed(() => {
    if (this.analytics.optedOut) return 'opted-out';
    if (this.health.analytics() === undefined) return this.api().kind === 'unreachable' || this.api().kind === 'blocked' ? 'off' : 'loading';
    return this.analytics.gaAvailable() ? 'available' : 'off';
  });
  protected readonly consentLabel = computed(() => {
    const c = this.analytics.consent();
    return c === 'granted' ? 'Allowed' : c === 'denied' ? 'Declined' : 'Not chosen yet';
  });
}
