import { ColumnKind, PositionHistory, PositionHistoryPoint } from '../data-access/api.types';

/** The series the history panel can plot, with the catalog kind that formats them. */
export const historyMetrics = [
  { id: 'marketValue', label: 'Market value', kind: 'Money' },
  { id: 'price', label: 'Price', kind: 'Price' },
  { id: 'spreadBp', label: 'Spread (bp)', kind: 'Bp' },
  { id: 'pnlMtd', label: 'P&L MTD', kind: 'Money' },
  { id: 'dv01', label: 'DV01', kind: 'Money' },
] as const satisfies readonly { id: keyof PositionHistoryPoint; label: string; kind: ColumnKind }[];

export type HistoryMetric = (typeof historyMetrics)[number]['id'];

/** `daily`: the daily NYSE-session window only (the default); `all`: the month-ends before it too. */
export type HistoryRange = 'daily' | 'all';

/** The points one range shows, oldest first. Without a daily window, `daily` falls back to every point. */
export function rangePoints(history: PositionHistory, range: HistoryRange): PositionHistoryPoint[] {
  const from = history.dailyFrom;
  if (range === 'all' || from === null) return history.points;
  return history.points.filter((p) => p.asOfDate >= from);
}

export interface ChartDot { date: string; value: number; x: number; y: number; }

/** An inline-SVG line chart's geometry: the polyline, its dots, and the y range the axis labels show. */
export interface ChartGeometry { line: string; dots: ChartDot[]; min: number; max: number; first: string; last: string; }

export const chartBox = { width: 640, height: 200, padLeft: 8, padRight: 8, padTop: 10, padBottom: 10 } as const;

/**
 * x by date (calendar time, so the month-end series and the daily window keep their real spacing), y by value with
 * the min at the bottom. A flat series sits in the middle. Null for no points.
 */
export function chartGeometry(points: PositionHistoryPoint[], metric: HistoryMetric, box = chartBox): ChartGeometry | null {
  if (points.length === 0) return null;
  const values = points.map((p) => Number(p[metric]));
  const days = points.map((p) => Date.parse(`${p.asOfDate}T00:00:00Z`) / 86_400_000);
  const [min, max] = [Math.min(...values), Math.max(...values)];
  const [d0, d1] = [days[0], days[days.length - 1]];
  const w = box.width - box.padLeft - box.padRight;
  const h = box.height - box.padTop - box.padBottom;
  const x = (d: number) => box.padLeft + (d1 === d0 ? w / 2 : ((d - d0) / (d1 - d0)) * w);
  const y = (v: number) => box.padTop + (max === min ? h / 2 : (1 - (v - min) / (max - min)) * h);
  const dots = points.map((p, i) => ({ date: p.asOfDate, value: values[i], x: round(x(days[i])), y: round(y(values[i])) }));
  return {
    line: dots.map((d) => `${d.x},${d.y}`).join(' '),
    dots,
    min,
    max,
    first: points[0].asOfDate,
    last: points[points.length - 1].asOfDate,
  };
}

const round = (n: number) => Math.round(n * 10) / 10;
