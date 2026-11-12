import { ChangeDetectionStrategy, Component, inject } from '@angular/core';
import { RouterOutlet } from '@angular/router';
import { AnalyticsService } from './core/analytics/analytics.service';
import { CanonicalLinkService } from './core/canonical-link';
import { ThemeService } from './core/theme.service';

@Component({
  selector: 'app-root',
  imports: [RouterOutlet],
  template: '<router-outlet />',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class App {
  // Applies the saved theme before the first page renders.
  protected readonly theme = inject(ThemeService);
  // ADR-0034: page views from the first navigation on; sends nothing until /health says what is configured.
  protected readonly analytics = inject(AnalyticsService);
  // #684: every route names its Pages URL as canonical, so the Render copy isn't indexed as a second site.
  protected readonly canonical = inject(CanonicalLinkService);
}
