import type { CellClassParams, ColDef, ColGroupDef, ITooltipParams, ValueFormatterParams } from 'ag-grid-community';
import { Aggregation, CatalogColumn } from '../data-access/api.types';
import { NegativeStyle, formatCell, fullPrecision, isNumeric } from '../core/format';

/** Identity columns pinned to the left (README §6 P1). */
export const pinnedLeft = ['deal_name', 'class', 'cusip'];

/** Internal ids and the as-of date (shown in the top bar) are never grid columns. */
const internal = new Set(['as_of_date', 'position_id', 'portfolio_id', 'fund_id', 'bond_id', 'deal_id']);

export const isScenario = (name: string): boolean => name.startsWith('scn_');

/**
 * Scenario heat map (README §9.1): the shocked price against the position's base price, on a diverging scale.
 * A ±10 point move is full intensity. Colours are the theme's up/down variables, so the colorblind palette applies.
 */
export function heat(value: unknown, base: unknown): Record<string, string> | null {
  if (typeof value !== 'number' || typeof base !== 'number' || !Number.isFinite(value) || !Number.isFinite(base)) return null;
  const diff = value - base;
  if (diff === 0) return null;
  const pct = Math.round(Math.min(1, Math.abs(diff) / 10) * 45);
  return { backgroundColor: `color-mix(in srgb, var(${diff > 0 ? '--up' : '--down'}) ${pct}%, transparent)` };
}

/**
 * The pinned Total row mixes net sums with gross averages (#191, Helms 2026-10-16): SUM columns are signed, so
 * shorts net against longs, while weighted averages weigh rows by size: prices by ABS(current_face), the par-weighted
 * price (#459), and everything else by ABS(market_value) (README §8). The row label says so, and each Total cell and
 * column header tooltip names its aggregation. Both follow the catalog the API serves, so a catalog that still
 * weighs prices by |MV| is labelled that way. Per-leg (long/short) totals are out of scope (#459).
 */
export function totalLabel(catalog: readonly CatalogColumn[]): string {
  return catalog.some((c) => c.aggregation === 'WeightedByCurrentFace') ? 'Total · face/|MV|-wtd' : 'Total · avgs |MV|-wtd';
}

export function totalNote(aggregation: Aggregation): string | null {
  if (aggregation === 'WeightedByCurrentFace') return 'Total: gross |current face|-weighted average';
  if (aggregation === 'WeightedByMarketValue') return 'Total: gross |MV|-weighted average';
  if (aggregation === 'Sum') return 'Total: net (signed) sum';
  return null;
}

const inTotal = (p: { node?: { rowPinned?: string | null } | null }): boolean => p.node?.rowPinned === 'bottom';

/** Shown in a column kept for the two wide dates only, on an older session of the daily window (#661). */
export const UNAVAILABLE = 'n/a';
export const UNAVAILABLE_NOTE = 'Kept for the two latest dates only: not available for an older session.';

/** Header note on a Static column on an older session (#667): ratings, flags and terms show today's value. */
export const staticNote = (session: string | null): string => `Current value, not as of ${session ?? 'this session'}.`;

/** True when the column has no value on an older session (#661): unknown or missing history counts as latest-only. */
export const latestOnly = (c: CatalogColumn): boolean => c.history !== 'Daily' && c.history !== 'Static';

function filterFor(c: CatalogColumn): string | false {
  if (c.kind === 'Text') return 'agTextColumnFilter';
  if (c.kind === 'Date') return 'agDateColumnFilter';
  if (isNumeric(c.kind)) return 'agNumberColumnFilter';
  return false; // flags: no Community filter fits (the set filter is Enterprise)
}

/**
 * AG Grid column definitions generated from the catalog (README §5.3: the catalog drives the UI), grouped by
 * catalog group. Every column exists but starts hidden; presets decide what's visible, and only visible columns
 * are requested from the API.
 */
export function columnDefs(
  catalog: CatalogColumn[],
  negatives: () => NegativeStyle,
  olderSession: () => boolean = () => false,
  session: () => string | null = () => null,
): ColGroupDef[] {
  const groups = new Map<string, ColDef[]>();
  for (const c of catalog) {
    if (internal.has(c.name)) continue;
    const numeric = isNumeric(c.kind);
    const note = totalNote(c.aggregation);
    const weighted = c.aggregation === 'WeightedByMarketValue' || c.aggregation === 'WeightedByCurrentFace';
    // #661: on an older session of the daily window this column has no value; it says so instead of a blank or a number.
    const gone = latestOnly(c) ? (p: { value?: unknown }) => olderSession() && p.value == null : () => false;
    const header = note ? `${c.header} (${c.name}). ${note}` : `${c.header} (${c.name})`;
    const def: ColDef = {
      colId: c.name,
      field: c.name,
      headerName: c.header,
      // The header says so only when the catalog does (a catalog without history classes says nothing about dates).
      // A Static column on an older session shows today's value (#667), so its header says so while that session is shown.
      headerTooltip:
        c.history === 'Latest'
          ? `${header} ${UNAVAILABLE_NOTE}`
          : c.history === 'Static'
            ? () => (olderSession() ? `${header}. ${staticNote(session())}` : header)
            : header,
      hide: true,
      sortable: true,
      filter: filterFor(c),
      pinned: pinnedLeft.includes(c.name) ? 'left' : null,
      lockPinned: pinnedLeft.includes(c.name),
      type: numeric ? 'rightAligned' : undefined,
      width: numeric ? 104 : c.kind === 'Text' ? 150 : 110,
      valueFormatter: (p: ValueFormatterParams) => (gone(p) ? UNAVAILABLE : formatCell(c.kind, p.value, negatives())),
      tooltip: (p: ITooltipParams) => {
        if (gone(p)) return UNAVAILABLE_NOTE;
        const full = fullPrecision(c.kind, p.value);
        if (!note || !inTotal(p)) return full;
        return full ? `${full} (${note})` : note;
      },
      cellClass: numeric ? 'num' : c.kind === 'Flag' ? 'flag' : undefined,
      cellClassRules: {
        unavailable: (p: CellClassParams) => gone(p),
        ...(numeric
          ? {
              neg: (p: CellClassParams) => typeof p.value === 'number' && p.value < 0,
              ...(weighted ? { wavg: (p: CellClassParams) => inTotal(p) } : {}),
            }
          : {}),
      },
      cellStyle: isScenario(c.name) ? (p: CellClassParams) => heat(p.value, p.data?.price) : undefined,
    };
    const list = groups.get(c.group) ?? [];
    list.push(def);
    groups.set(c.group, list);
  }
  return [...groups].map(([group, children]) => ({ headerName: group, groupId: group, children }));
}
