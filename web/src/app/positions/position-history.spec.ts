import { Component, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ThemeService } from '../core/theme.service';
import { PositionHistory, PositionHistoryPoint } from '../data-access/api.types';
import { PositionHistoryPanel } from './position-history';

@Component({
  imports: [PositionHistoryPanel],
  template: `<app-position-history
    [positionId]="id()"
    [asOf]="asOf()"
    (closed)="closes = closes + 1"
  />`,
})
class Host {
  readonly id = signal(7);
  readonly asOf = signal<string | null>('2026-10-06');
  closes = 0;
}

const p = (asOfDate: string, marketValue: number, pnlMtd = 0): PositionHistoryPoint => ({
  asOfDate,
  marketValue,
  face: 1_000_000,
  price: 98.5,
  spreadBp: 210,
  dv01: 300,
  cs01: 280,
  wal: 4.1,
  pnlMtd,
});

const body: PositionHistory = {
  asOf: '2026-10-06',
  position: {
    positionId: 7,
    portfolioId: 1,
    portfolio: 'Core Credit',
    cusip: 'ABC123XYZ',
    dealName: 'Alder 2021-1',
    class: 'A2',
  },
  dailyFrom: '2026-10-01',
  points: [
    p('2026-08-31', 900_000),
    p('2026-09-30', 950_000),
    p('2026-10-01', 1_000_000),
    p('2026-10-02', 990_000, -1500),
    p('2026-10-05', 980_000),
    p('2026-10-06', 985_000),
  ],
};

async function render() {
  TestBed.configureTestingModule({
    imports: [Host],
    providers: [provideHttpClient(), provideHttpClientTesting()],
  });
  const fixture = TestBed.createComponent(Host);
  await fixture.whenStable();
  const http = TestBed.inject(HttpTestingController);
  const el = fixture.nativeElement as HTMLElement;
  const q = <T extends Element>(id: string) =>
    el.querySelector<T & HTMLElement>(`[data-testid="${id}"]`);
  return { fixture, http, el, q };
}

describe('Position history panel (#629)', () => {
  it('loads the history for the position and as-of, and charts the daily window by default', async () => {
    const { fixture, http, el, q } = await render();
    expect(el.querySelector('.skeleton')).not.toBeNull();
    http.expectOne('/api/positions/7/history?asOf=2026-10-06').flush(body);
    await fixture.whenStable();

    expect(q('history-title')!.textContent).toContain('Alder 2021-1 A2');
    expect(el.textContent).toContain('ABC123XYZ');
    expect(el.textContent).toContain('Core Credit');
    expect(q('history-caption')!.textContent).toContain(
      '4 NYSE sessions · 2026-10-01 → 2026-10-06',
    );
    expect(q('history-caption')!.textContent).toContain('-15,000'); // 985,000 − 1,000,000
    expect(el.querySelectorAll('circle')).toHaveLength(4);
    expect(el.querySelector('circle title')!.textContent).toBe('2026-10-01: 1,000,000');
    expect(q('history-chart')!.getAttribute('aria-label')).toBe('Market value history');
    expect(q('history-daily')!.getAttribute('aria-pressed')).toBe('true');
  });

  it('shows the month-ends too, and switches series', async () => {
    const { fixture, http, el, q } = await render();
    http.expectOne('/api/positions/7/history?asOf=2026-10-06').flush(body);
    await fixture.whenStable();

    q<HTMLButtonElement>('history-all')!.click();
    await fixture.whenStable();
    expect(el.querySelectorAll('circle')).toHaveLength(6);
    expect(q('history-caption')!.textContent).toContain('6 points · 2026-08-31 → 2026-10-06');

    const select = q<HTMLSelectElement>('history-metric')!;
    select.value = 'pnlMtd';
    select.dispatchEvent(new Event('change'));
    await fixture.whenStable();
    expect(q('history-chart')!.getAttribute('aria-label')).toBe('P&L MTD history');
    expect(el.querySelector('.axis')!.textContent).toContain('-1,500');

    TestBed.inject(ThemeService).negatives.set('parens');
    await fixture.whenStable();
    expect(el.querySelector('.axis')!.textContent).toContain('(1,500)');

    q<HTMLButtonElement>('history-daily')!.click();
    await fixture.whenStable();
    expect(el.querySelectorAll('circle')).toHaveLength(4);
  });

  it('says so when the position is not in scope, and when the read fails', async () => {
    const { fixture, http, q } = await render();
    http
      .expectOne('/api/positions/7/history?asOf=2026-10-06')
      .flush({ title: 'No such position' }, { status: 404, statusText: 'Not Found' });
    await fixture.whenStable();
    expect(q('history-error')!.textContent).toContain(
      'No history for position 7 in your portfolios on this date.',
    );

    fixture.componentInstance.id.set(8);
    await fixture.whenStable();
    http
      .expectOne('/api/positions/8/history?asOf=2026-10-06')
      .flush('boom', { status: 500, statusText: 'x' });
    await fixture.whenStable();
    expect(q('history-error')!.textContent).toContain('Could not load the history. Try again.');
  });

  it('a new position or as-of supersedes the read in flight', async () => {
    const { fixture, http, q } = await render();
    const first = http.expectOne('/api/positions/7/history?asOf=2026-10-06');
    fixture.componentInstance.asOf.set(null);
    await fixture.whenStable();
    expect(first.cancelled).toBe(true);
    http
      .expectOne('/api/positions/7/history')
      .flush({ ...body, dailyFrom: null, points: [p('2026-10-06', 1)] });
    await fixture.whenStable();
    // No daily window: the caption counts points, and a single point has no change.
    expect(q('history-caption')!.textContent).toContain('1 points');
    expect(q('history-caption')!.textContent).toContain('—');
    http.verify();
  });

  it('emits closed from the close button', async () => {
    const { fixture, http, q } = await render();
    http.expectOne('/api/positions/7/history?asOf=2026-10-06').flush(body);
    q<HTMLButtonElement>('history-close')!.click();
    expect(fixture.componentInstance.closes).toBe(1);
  });

  it('shows a header with the id while loading, and no chart for an empty history', async () => {
    const { fixture, http, el } = await render();
    expect(el.querySelector('h2')!.textContent).toContain('Position 7');
    http.expectOne('/api/positions/7/history?asOf=2026-10-06').flush({ ...body, points: [] });
    await fixture.whenStable();
    expect(el.querySelector('svg')).toBeNull();
  });
});
