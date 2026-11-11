import { ChangeDetectionStrategy, Component, computed, inject, input, output, signal } from '@angular/core';
import { toObservable, toSignal } from '@angular/core/rxjs-interop';
import { HttpErrorResponse } from '@angular/common/http';
import { catchError, map, of, startWith, switchMap } from 'rxjs';
import { formatCell } from '../core/format';
import { ThemeService } from '../core/theme.service';
import { PositionHistory } from '../data-access/api.types';
import { DeskApi } from '../data-access/desk-api';
import { HistoryMetric, HistoryRange, chartBox, chartGeometry, historyMetrics, rangePoints } from './history-chart';

const metricById = Object.fromEntries(historyMetrics.map((m) => [m.id, m])) as Record<HistoryMetric, (typeof historyMetrics)[number]>;

type State =
  | { kind: 'loading' }
  | { kind: 'error'; message: string }
  | { kind: 'ready'; history: PositionHistory };

/**
 * #629: one position's narrow history under the positions grid: the daily NYSE-session window (the default) or the
 * month-end series too, as an inline-SVG line for one metric at a time. Opened by double-clicking a row or Enter.
 */
@Component({
  selector: 'app-position-history',
  templateUrl: './position-history.html',
  styleUrl: './position-history.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class PositionHistoryPanel {
  private readonly api = inject(DeskApi);
  private readonly theme = inject(ThemeService);
  readonly positionId = input.required<number>();
  readonly asOf = input<string | null>(null);
  readonly closed = output<void>();

  protected readonly metrics = historyMetrics;
  protected readonly box = chartBox;
  protected readonly metric = signal<HistoryMetric>('marketValue');
  protected readonly range = signal<HistoryRange>('daily');

  private readonly request = computed(() => ({ id: this.positionId(), asOf: this.asOf() }));
  /** switchMap: a new position or as-of supersedes the read in flight. */
  protected readonly state = toSignal(
    toObservable(this.request).pipe(
      switchMap(({ id, asOf }) =>
        this.api.positionHistory(id, asOf).pipe(
          map((history): State => ({ kind: 'ready', history })),
          catchError((e: unknown) => of<State>({ kind: 'error', message: PositionHistoryPanel.message(e, id) })),
          startWith<State>({ kind: 'loading' }),
        ),
      ),
    ),
    { initialValue: { kind: 'loading' } as State },
  );

  protected readonly history = computed(() => {
    const s = this.state();
    return s.kind === 'ready' ? s.history : null;
  });
  protected readonly points = computed(() => {
    const h = this.history();
    return h ? rangePoints(h, this.range()) : [];
  });
  private readonly metricDef = computed(() => metricById[this.metric()]);
  protected readonly kind = computed(() => this.metricDef().kind);
  protected readonly metricLabel = computed(() => this.metricDef().label);
  protected readonly errorMessage = computed(() => {
    const s = this.state();
    return s.kind === 'error' ? s.message : null;
  });
  protected readonly chart = computed(() => chartGeometry(this.points(), this.metric()));
  protected readonly sessions = computed(() => {
    const h = this.history();
    return h?.dailyFrom ? h.points.filter((p) => p.asOfDate >= h.dailyFrom!).length : 0;
  });
  protected readonly change = computed(() => {
    const c = this.chart();
    return c && c.dots.length > 1 ? c.dots[c.dots.length - 1].value - c.dots[0].value : null;
  });

  protected fmt(value: number | null): string {
    return value === null ? '—' : formatCell(this.kind(), value, this.theme.negatives());
  }

  protected setMetric(event: Event): void {
    this.metric.set((event.target as HTMLSelectElement).value as HistoryMetric);
  }

  private static message(e: unknown, id: number): string {
    if (e instanceof HttpErrorResponse && e.status === 404) return `No history for position ${id} in your portfolios on this date.`;
    return 'Could not load the history. Try again.';
  }
}
