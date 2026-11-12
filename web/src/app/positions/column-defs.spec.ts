import type { ColDef } from 'ag-grid-community';
import { CatalogColumn } from '../data-access/api.types';
import { UNAVAILABLE, UNAVAILABLE_NOTE, columnDefs, heat, isScenario, latestOnly, totalLabel, totalNote } from './column-defs';

const catalog: CatalogColumn[] = [
  { name: 'position_id', group: 'Keys', kind: 'Key', aggregation: 'None', header: 'Position' },
  { name: 'deal_name', group: 'Keys', kind: 'Text', aggregation: 'None', header: 'Deal' },
  { name: 'market_value', group: 'Holding', kind: 'Money', aggregation: 'Sum', header: 'Market value' },
  { name: 'spread_bp', group: 'Holding', kind: 'Bp', aggregation: 'WeightedByMarketValue', header: 'Spread' },
  { name: 'next_pay_date', group: 'Cash flow', kind: 'Date', aggregation: 'None', header: 'Next pay' },
  { name: 'watchlist_flag', group: 'Flags', kind: 'Flag', aggregation: 'None', header: 'Watchlist' },
  { name: 'scn_rp100_sp50', group: 'Scenarios', kind: 'Price', aggregation: 'WeightedByCurrentFace', header: '+100/+50' },
];

const leaf = (name: string): ColDef =>
  columnDefs(catalog, () => 'minus').flatMap((g) => g.children as ColDef[]).find((c) => c.colId === name)!;

describe('columnDefs', () => {
  it('groups by catalog group and skips internal ids', () => {
    const groups = columnDefs(catalog, () => 'minus');
    expect(groups.map((g) => g.headerName)).toEqual(['Keys', 'Holding', 'Cash flow', 'Flags', 'Scenarios']);
    expect(groups[0].children.map((c) => (c as ColDef).colId)).toEqual(['deal_name']);
  });

  it('pins identity columns left, right-aligns numbers and starts every column hidden', () => {
    expect(leaf('deal_name').pinned).toBe('left');
    expect(leaf('market_value').pinned).toBeNull();
    expect(leaf('market_value').type).toBe('rightAligned');
    expect(leaf('market_value').cellClass).toBe('num');
    expect(leaf('watchlist_flag').cellClass).toBe('flag');
    expect(leaf('deal_name').type).toBeUndefined();
    expect(Object.values(catalog).every((c) => c.name === 'position_id' || leaf(c.name).hide)).toBe(true);
  });

  it('picks the Community filter for each kind', () => {
    expect(leaf('deal_name').filter).toBe('agTextColumnFilter');
    expect(leaf('market_value').filter).toBe('agNumberColumnFilter');
    expect(leaf('next_pay_date').filter).toBe('agDateColumnFilter');
    expect(leaf('watchlist_flag').filter).toBe(false);
  });

  it('formats with the current negative style and gives full precision in the tooltip', () => {
    let style: 'minus' | 'parens' = 'minus';
    const mv = columnDefs(catalog, () => style).flatMap((g) => g.children as ColDef[]).find((c) => c.colId === 'market_value')!;
    const fmt = mv.valueFormatter as (p: { value: unknown }) => string;
    expect(fmt({ value: -1500.4 })).toBe('-1,500');
    style = 'parens';
    expect(fmt({ value: -1500.4 })).toBe('(1,500)');
    expect((mv.tooltip as (p: { value: unknown }) => string)({ value: 1234.567 })).toBe('1234.567');
    const neg = (mv.cellClassRules as Record<string, (p: { value: unknown }) => boolean>)['neg'];
    expect(neg({ value: -1 })).toBe(true);
    expect(neg({ value: 1 })).toBe(false);
  });

  it('heat-maps scenario prices against the base price', () => {
    expect(isScenario('scn_rp100_sp50')).toBe(true);
    expect(isScenario('price')).toBe(false);
    const style = leaf('scn_rp100_sp50').cellStyle as (p: { value: unknown; data?: { price?: number } }) => unknown;
    expect(style({ value: 95, data: { price: 100 } })).toEqual({ backgroundColor: 'color-mix(in srgb, var(--down) 23%, transparent)' });
    expect(style({ value: 120, data: { price: 100 } })).toEqual({ backgroundColor: 'color-mix(in srgb, var(--up) 45%, transparent)' });
    expect(heat(100, 100)).toBeNull();
    expect(heat(null, 100)).toBeNull();
    expect(heat(95, undefined)).toBeNull();
    expect(leaf('market_value').cellStyle).toBeUndefined();
  });

  it('labels the Total row: SUM columns are net, prices are face-weighted, other averages are |MV|-weighted (#191, #459)', () => {
    expect(totalLabel(catalog)).toBe('Total · face/|MV|-wtd');
    // A catalog that still weighs prices by |MV| (before the catalog update) is labelled that way.
    expect(totalLabel(catalog.map((c) => (c.aggregation === 'WeightedByCurrentFace' ? { ...c, aggregation: 'WeightedByMarketValue' } : c)))).toBe('Total · avgs |MV|-wtd');
    expect(totalLabel([])).toBe('Total · avgs |MV|-wtd');
    expect(totalNote('WeightedByCurrentFace')).toBe('Total: gross |current face|-weighted average');
    expect(totalNote('WeightedByMarketValue')).toBe('Total: gross |MV|-weighted average');
    expect(totalNote('Sum')).toBe('Total: net (signed) sum');
    expect(totalNote('None')).toBeNull();
    expect(leaf('scn_rp100_sp50').headerTooltip).toBe('+100/+50 (scn_rp100_sp50). Total: gross |current face|-weighted average');
    expect(leaf('spread_bp').headerTooltip).toBe('Spread (spread_bp). Total: gross |MV|-weighted average');
    expect(leaf('market_value').headerTooltip).toBe('Market value (market_value). Total: net (signed) sum');
    expect(leaf('deal_name').headerTooltip).toBe('Deal (deal_name)');

    type Tip = (p: { value: unknown; node?: { rowPinned?: string | null } }) => string;
    const px = leaf('scn_rp100_sp50').tooltip as Tip;
    const avg = leaf('spread_bp').tooltip as Tip;
    const sum = leaf('market_value').tooltip as Tip;
    const text = leaf('deal_name').tooltip as Tip;
    expect(px({ value: 97.25, node: { rowPinned: 'bottom' } })).toBe('97.25 (Total: gross |current face|-weighted average)');
    expect(avg({ value: 212, node: { rowPinned: 'bottom' } })).toBe('212 (Total: gross |MV|-weighted average)');
    expect(sum({ value: -12, node: { rowPinned: 'bottom' } })).toBe('-12 (Total: net (signed) sum)');
    expect(px({ value: null, node: { rowPinned: 'bottom' } })).toBe('Total: gross |current face|-weighted average');
    expect(px({ value: 97.25, node: { rowPinned: null } })).toBe('97.25');
    expect(px({ value: 97.25 })).toBe('97.25');
    expect(text({ value: totalLabel(catalog), node: { rowPinned: 'bottom' } })).toBe(totalLabel(catalog));

    type Rules = Record<string, (p: { value: unknown; node?: { rowPinned?: string | null } }) => boolean>;
    const marked = leaf('scn_rp100_sp50').cellClassRules as Rules;
    expect(marked['wavg']({ value: 1, node: { rowPinned: 'bottom' } })).toBe(true);
    expect(marked['wavg']({ value: 1, node: { rowPinned: null } })).toBe(false);
    expect((leaf('spread_bp').cellClassRules as Rules)['wavg']({ value: 1, node: { rowPinned: 'bottom' } })).toBe(true);
    expect((leaf('market_value').cellClassRules as Record<string, unknown>)['wavg']).toBeUndefined();
  });

  describe('an older session of the daily window (#661)', () => {
    const history: CatalogColumn[] = [
      { name: 'deal_name', group: 'Keys', kind: 'Text', aggregation: 'None', header: 'Deal', history: 'Static' },
      { name: 'market_value', group: 'Holding', kind: 'Money', aggregation: 'Sum', header: 'Market value', history: 'Daily' },
      { name: 'oas_bp', group: 'Pricing', kind: 'Bp', aggregation: 'WeightedByMarketValue', header: 'OAS', history: 'Latest' },
    ];
    let older = false;
    const col = (name: string): ColDef =>
      columnDefs(history, () => 'minus', () => older).flatMap((g) => g.children as ColDef[]).find((c) => c.colId === name)!;
    const fmt = (c: ColDef, value: unknown): string => (c.valueFormatter as (p: unknown) => string)({ value });
    const tip = (c: ColDef, value: unknown): string | null => (c.tooltip as unknown as (p: unknown) => string | null)({ value, node: null });
    const unavailable = (c: ColDef, value: unknown): boolean =>
      (c.cellClassRules!['unavailable'] as (p: unknown) => boolean)({ value });

    it('classifies a column as latest-only unless the catalog says it is daily or static', () => {
      expect(history.map(latestOnly)).toEqual([false, false, true]);
      expect(latestOnly(catalog[2])).toBe(true); // no history class: shown as unavailable rather than risk a wrong number
    });

    it('shows a latest-only column as n/a with a tooltip on an older session, never a blank or a number', () => {
      older = true;
      const oas = col('oas_bp');
      expect(fmt(oas, null)).toBe(UNAVAILABLE);
      expect(tip(oas, null)).toBe(UNAVAILABLE_NOTE);
      expect(unavailable(oas, null)).toBe(true);
      expect(oas.headerTooltip).toContain('two latest dates only');
    });

    it('formats the same column normally on a wide date, and daily or static columns on every date', () => {
      older = false;
      expect(fmt(col('oas_bp'), null)).not.toBe(UNAVAILABLE);
      expect(unavailable(col('oas_bp'), null)).toBe(false);
      expect(fmt(col('oas_bp'), 123)).toBe('123');
      older = true;
      expect(fmt(col('market_value'), null)).not.toBe(UNAVAILABLE);
      expect(unavailable(col('market_value'), null)).toBe(false);
      expect(unavailable(col('deal_name'), null)).toBe(false);
      expect(col('market_value').headerTooltip).not.toContain('latest dates');
    });

    it('says a static column shows the current value only while an older session is shown (#667)', () => {
      const withDate = (name: string, date: string | null): ColDef =>
        columnDefs(history, () => 'minus', () => older, () => date).flatMap((g) => g.children as ColDef[]).find((c) => c.colId === name)!;
      const headerTip = (c: ColDef): unknown =>
        typeof c.headerTooltip === 'function' ? (c.headerTooltip as (p: unknown) => unknown)({}) : c.headerTooltip;
      older = true;
      expect(headerTip(withDate('deal_name', '2026-10-20'))).toBe('Deal (deal_name). Current value, not as of 2026-10-20.');
      expect(headerTip(withDate('deal_name', null))).toBe('Deal (deal_name). Current value, not as of this session.');
      expect(headerTip(col('deal_name'))).toBe('Deal (deal_name). Current value, not as of this session.'); // no date accessor
      expect(headerTip(withDate('market_value', '2026-10-20'))).not.toContain('Current value'); // daily: that day's value
      expect(headerTip(withDate('oas_bp', '2026-10-20'))).not.toContain('Current value'); // latest-only says n/a instead
      older = false;
      expect(headerTip(withDate('deal_name', '2026-10-20'))).toBe('Deal (deal_name)');
      expect(headerTip(col('deal_name'))).toBe('Deal (deal_name)');
    });
  });
});
