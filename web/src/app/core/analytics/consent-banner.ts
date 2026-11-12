import { ChangeDetectionStrategy, Component, inject } from '@angular/core';
import { RouterLink } from '@angular/router';
import { AnalyticsService } from './analytics.service';

/**
 * ADR-0034 §2 and §8: the GA consent banner. Signed-in users only, GA configured, no DNT or GPC, and only until they
 * answer. Allow and Decline are equal buttons; nothing goes to GA before Allow.
 */
@Component({
  selector: 'app-consent-banner',
  imports: [RouterLink],
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    @if (analytics.bannerVisible()) {
      <section class="consent" role="region" aria-labelledby="consent-text" data-testid="consent-banner">
        <p id="consent-text">
          May we send anonymous usage counts to Google Analytics? They carry a code for your account, never your name or email.
        </p>
        <div class="actions">
          <button type="button" data-testid="consent-allow" (click)="analytics.setConsent('granted')">Allow</button>
          <button type="button" data-testid="consent-decline" (click)="analytics.setConsent('denied')">Decline</button>
          <a routerLink="/privacy" data-testid="consent-privacy">Privacy</a>
        </div>
      </section>
    }
  `,
  styles: `
    .consent { display: flex; flex-wrap: wrap; align-items: center; gap: 8px 16px; padding: 8px 12px;
      background: var(--surface-3); border-bottom: 1px solid var(--line); }
    p { margin: 0; flex: 1 1 320px; }
    .actions { display: flex; align-items: center; gap: 8px; }
    button { min-width: 84px; padding: 4px 12px; border: 1px solid var(--line); border-radius: 4px; color: var(--text); }
    a { color: var(--accent); }
  `,
})
export class ConsentBanner {
  protected readonly analytics = inject(AnalyticsService);
}
