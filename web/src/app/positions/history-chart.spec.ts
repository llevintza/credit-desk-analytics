import { PositionHistory, PositionHistoryPoint } from '../data-access/api.types';
import { chartBox, chartGeometry, historyMetrics, rangePoints } from './history-chart';

const point = (asOfDate: string, marketValue: number): PositionHistoryPoint =>
  ({ asOfDate, marketValue, face: 1000, price: 99, spreadBp: 200, dv01: 1, cs01: 1, wal: 3, pnlMtd: 0 });

const history = (dailyFrom: string | null, points: PositionHistoryPoint[]): PositionHistory => ({
  asOf: points[points.length - 1]?.asOfDate ?? '2026-10-06',
  position: { positionId: 1, portfolioId: 1, portfolio: 'P', cusip: 'X', dealName: 'D', class: 'A' },
  dailyFrom,
  points,
});

describe('history chart', () => {
  const pts = [point('2026-08-31', 10), point('2026-09-04', 20), point('2026-09-08', 30), point('2026-09-09', 15)];

  it('daily range keeps the window from dailyFrom; all keeps the month-ends too', () => {
    expect(rangePoints(history('2026-09-04', pts), 'daily').map((p) => p.asOfDate)).toEqual(['2026-09-04', '2026-09-08', '2026-09-09']);
    expect(rangePoints(history('2026-09-04', pts), 'all')).toHaveLength(4);
    // No daily window: daily falls back to every point.
    expect(rangePoints(history(null, pts), 'daily')).toHaveLength(4);
  });

  it('places the min at the bottom, the max at the top and dates by calendar time', () => {
    const g = chartGeometry(pts, 'marketValue')!;
    expect(g.min).toBe(10);
    expect(g.max).toBe(30);
    expect(g.first).toBe('2026-08-31');
    expect(g.last).toBe('2026-09-09');
    const [a, b, c, d] = g.dots;
    expect(a.x).toBe(chartBox.padLeft);
    expect(d.x).toBe(chartBox.width - chartBox.padRight);
    expect(a.y).toBe(chartBox.height - chartBox.padBottom); // min
    expect(c.y).toBe(chartBox.padTop); // max
    // 2026-08-31 → 09-04 is 4 of 9 days.
    expect(b.x).toBeCloseTo(chartBox.padLeft + (4 / 9) * (chartBox.width - chartBox.padLeft - chartBox.padRight), 0);
    expect(g.line.split(' ')).toHaveLength(4);
    expect(g.line.startsWith(`${a.x},${a.y}`)).toBe(true);
  });

  it('centres a single point and a flat series, and has nothing to draw for no points', () => {
    const one = chartGeometry([point('2026-10-06', 5)], 'marketValue')!;
    expect(one.dots[0].x).toBe(chartBox.width / 2);
    expect(one.dots[0].y).toBe(chartBox.height / 2);
    const flat = chartGeometry([point('2026-10-05', 5), point('2026-10-06', 5)], 'marketValue')!;
    expect(flat.dots.every((d) => d.y === chartBox.height / 2)).toBe(true);
    expect(chartGeometry([], 'price')).toBeNull();
  });

  it('plots whichever metric is chosen', () => {
    expect(historyMetrics.map((m) => m.id)).toEqual(['marketValue', 'price', 'spreadBp', 'pnlMtd', 'dv01']);
    expect(chartGeometry(pts, 'spreadBp')!.max).toBe(200);
  });
});
