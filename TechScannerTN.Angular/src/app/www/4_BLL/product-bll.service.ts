import { Injectable, inject, signal } from '@angular/core';
import { catchError, finalize, forkJoin, map, of, switchMap } from 'rxjs';
import { ProductDALService } from '../3_DAL/product-dal.service';
import { ProviderDALService } from '../3_DAL/provider-dal.service';
import {
  ProductComparisonDto,
  ProductFilterRequest,
  PriceHistoryDto,
  MarketOverviewDto,
  CatalogFilterOptionsDto
} from '../2_Models/products/product-comparison.model';
import { IspPlanDto } from '../2_Models/providers/internet-provider.model';

export function normalizePriceRange(
  min: number | null | undefined,
  max: number | null | undefined
): { minPrice: number | null; maxPrice: number | null } {
  let cleanMin = min !== null && min !== undefined && Number.isFinite(Number(min)) ? Math.max(0, Number(min)) : null;
  let cleanMax = max !== null && max !== undefined && Number.isFinite(Number(max)) ? Math.max(0, Number(max)) : null;

  if (cleanMin !== null && cleanMax !== null && cleanMin > cleanMax) {
    [cleanMin, cleanMax] = [cleanMax, cleanMin];
  }

  return { minPrice: cleanMin, maxPrice: cleanMax };
}

export interface TickerItem {
  id: number;
  symbol: string;
  title: string;
  query: string;
  price: number;
  retailerCode: string;
  badgeText: string;
  badgeType: 'down' | 'neutral';
}

export interface ProductSpecEntry {
  key: string;
  value: string;
}

export interface PriceHistoryTimeframe {
  days: number;
  label: string;
  description: string;
}

export const PRICE_HISTORY_TIMEFRAMES: readonly PriceHistoryTimeframe[] = [
  { days: 7, label: '7D', description: 'Last 7 days' },
  { days: 30, label: '30D', description: 'Last 30 days' },
  { days: 90, label: '90D', description: 'Last 90 days' },
  { days: 180, label: '6M', description: 'Last 6 months' },
  { days: 365, label: '1Y', description: 'Last 12 months' }
];

export interface PriceChartPoint {
  id: number;
  x: number;
  y: number;
  ts: number;
  recordedAt: string;
  finalPrice: number;
  regularPrice: number;
  isInStock: boolean;
  retailerCode: string;
  retailerName: string;
  color: string;
}

export interface PriceChartSeries {
  retailerCode: string;
  retailerName: string;
  color: string;
  visible: boolean;
  points: string;
  linePath: string;
  stepPath: string;
  trailingTailPath: string;
  areaPath: string;
  dataPoints: PriceChartPoint[];
  lastX: number;
  lastY: number;
  firstPrice: number;
  latestPrice: number;
  priceChange: number;
  priceChangePercent: number;
  minPrice: number;
  maxPrice: number;
  isInStock: boolean;
  sampleCount: number;
}

export interface PriceChartYTick {
  y: number;
  label: string;
}

export interface PriceChartXTick {
  x: number;
  label: string;
  anchor: 'start' | 'middle' | 'end';
}

export interface PriceChartSnapshotEntry {
  retailerCode: string;
  retailerName: string;
  color: string;
  x: number;
  y: number;
  finalPrice: number;
  regularPrice: number;
  isInStock: boolean;
  recordedAt: string;
  isCarriedForward: boolean;
  isCheapestAtTimestamp: boolean;
}

export interface PriceChartSnapshot {
  ts: number;
  x: number;
  dateLabel: string;
  entries: PriceChartSnapshotEntry[];
}

export interface PriceChartData {
  hasData: boolean;
  width: number;
  height: number;
  plotLeft: number;
  plotRight: number;
  plotTop: number;
  plotBottom: number;
  minTs: number;
  maxTs: number;
  pointCount: number;
  visibleSeriesCount: number;
  minPrice: number;
  maxPrice: number;
  avgPrice: number;
  cheapestRetailerCode: string | null;
  cheapestLatestPrice: number;
  spreadAmount: number;
  startDateLabel: string;
  endDateLabel: string;
  yTicks: PriceChartYTick[];
  xTicks: PriceChartXTick[];
  timestamps: number[];
  series: PriceChartSeries[];
}

export function parseProductIdParam(raw: string | null | undefined): number | null {
  const trimmed = raw?.trim();
  if (!trimmed || !/^\d+$/.test(trimmed)) {
    return null;
  }
  const parsed = Number(trimmed);
  return Number.isSafeInteger(parsed) && parsed > 0 ? parsed : null;
}

export function normalizeHistoryDays(
  raw: string | number | null | undefined,
  fallback: number = 30
): number {
  if (raw === null || raw === undefined || raw === '') {
    return fallback;
  }
  const parsed = typeof raw === 'number' ? raw : Number.parseInt(String(raw).trim(), 10);
  if (!Number.isFinite(parsed) || parsed < 1) {
    return fallback;
  }
  return Math.min(365, Math.max(1, Math.round(parsed)));
}

export function buildProductSlug(title: string | null | undefined): string {
  if (!title) {
    return '';
  }
  return title
    .normalize('NFKD')
    .replace(/[\u0300-\u036f]/g, '')
    .toLowerCase()
    .replace(/[^a-z0-9]+/g, '-')
    .replace(/^-+|-+$/g, '')
    .slice(0, 80)
    .replace(/-+$/g, '');
}

export function buildProductDetailUrl(
  origin: string,
  productId: number,
  days: number = 30,
  title?: string | null
): string {
  const cleanOrigin = origin.replace(/\/+$/, '');
  const slug = buildProductSlug(title);
  const path = slug ? `/products/${productId}/${slug}` : `/products/${productId}`;
  const cleanDays = normalizeHistoryDays(days, 30);
  return cleanDays !== 30 ? `${cleanOrigin}${path}?days=${cleanDays}` : `${cleanOrigin}${path}`;
}

export function parseSpecifications(raw: string | null | undefined): ProductSpecEntry[] {
  const trimmed = raw?.trim();
  if (!trimmed) {
    return [];
  }

  try {
    const parsed = JSON.parse(trimmed);
    if (Array.isArray(parsed)) {
      const entries: ProductSpecEntry[] = [];
      for (const item of parsed) {
        if (item && typeof item === 'object') {
          const obj = item as Record<string, unknown>;
          const key = String(obj['key'] ?? obj['name'] ?? obj['label'] ?? '').trim();
          const val = obj['value'] ?? obj['val'];
          if (key && val !== undefined && val !== null && String(val).trim() !== '') {
            entries.push({ key, value: String(val).trim() });
          }
        }
      }
      if (entries.length > 0) {
        return entries;
      }
    } else if (parsed && typeof parsed === 'object') {
      const entries: ProductSpecEntry[] = [];
      for (const [k, v] of Object.entries(parsed as Record<string, unknown>)) {
        const key = k.trim();
        if (key && v !== undefined && v !== null && String(v).trim() !== '') {
          const value = typeof v === 'object' ? JSON.stringify(v) : String(v).trim();
          entries.push({ key, value });
        }
      }
      if (entries.length > 0) {
        return entries;
      }
    }
  } catch {
    // Plain text fallback handled below
  }

  const lines = trimmed
    .split(/\r?\n/)
    .map(line => line.trim())
    .filter(Boolean);

  const keyValueEntries: ProductSpecEntry[] = [];
  for (const line of lines) {
    const sepIdx = line.indexOf(':');
    if (sepIdx > 0 && sepIdx < line.length - 1) {
      const key = line.slice(0, sepIdx).trim();
      const value = line.slice(sepIdx + 1).trim();
      if (key && value) {
        keyValueEntries.push({ key, value });
      }
    }
  }

  if (keyValueEntries.length > 0 && keyValueEntries.length === lines.length) {
    return keyValueEntries;
  }

  return [{ key: 'SPECIFICATIONS', value: trimmed }];
}

export function getRetailerChartColor(retailerCode: string): string {
  const code = retailerCode.toUpperCase();
  if (code.includes('MYTEK')) return '#ef4444';
  if (code.includes('TUNISIANET')) return '#f59e0b';
  if (code.includes('SPACENET')) return '#22c55e';
  return '#38bdf8';
}

function getRetailerCodeKey(point: PriceHistoryDto): string {
  return (point.retailerCode || point.retailerName || 'STORE').toUpperCase();
}

function formatTickPrice(value: number, span: number): string {
  if (span === 0) {
    const decimals = Number.isInteger(value) || value >= 20 ? 0 : 2;
    return `${value.toFixed(decimals)} DT`;
  }
  const decimals = span < 2 ? 2 : span < 20 ? 1 : 0;
  return `${value.toFixed(decimals)} DT`;
}

export function buildPriceChartGeometry(
  history: PriceHistoryDto[],
  days: number = 30,
  nowMs: number = Date.now(),
  width: number = 760,
  height: number = 250,
  hiddenRetailers?: ReadonlySet<string>
): PriceChartData {
  const padLeft = 72;
  const padRight = 20;
  const padTop = 18;
  const padBottom = 30;
  const plotW = Math.max(40, width - padLeft - padRight);
  const plotH = Math.max(40, height - padTop - padBottom);
  const plotRight = padLeft + plotW;
  const plotBottom = padTop + plotH;

  const cleanDays = normalizeHistoryDays(days, 30);
  const cutoff = nowMs - cleanDays * 24 * 60 * 60 * 1000;
  const valid = history
    .map(point => ({
      point,
      ts: new Date(point.recordedAt).getTime(),
      code: getRetailerCodeKey(point)
    }))
    .filter(entry => !Number.isNaN(entry.ts) && entry.ts >= cutoff && entry.point.finalPrice > 0)
    .sort((a, b) => a.ts - b.ts);

  if (valid.length === 0) {
    return {
      hasData: false,
      width,
      height,
      plotLeft: padLeft,
      plotRight,
      plotTop: padTop,
      plotBottom,
      minTs: 0,
      maxTs: 0,
      pointCount: 0,
      visibleSeriesCount: 0,
      minPrice: 0,
      maxPrice: 0,
      avgPrice: 0,
      cheapestRetailerCode: null,
      cheapestLatestPrice: 0,
      spreadAmount: 0,
      startDateLabel: '',
      endDateLabel: '',
      yTicks: [],
      xTicks: [],
      timestamps: [],
      series: []
    };
  }

  const visibleEntries = hiddenRetailers && hiddenRetailers.size > 0
    ? valid.filter(entry => !hiddenRetailers.has(entry.code))
    : valid;
  const statsSource = visibleEntries.length > 0 ? visibleEntries : valid;

  const prices = statsSource.map(v => v.point.finalPrice);
  const minPrice = Math.min(...prices);
  const maxPrice = Math.max(...prices);
  const avgPrice = prices.reduce((acc, val) => acc + val, 0) / prices.length;
  const minTs = statsSource[0].ts;
  const maxTs = statsSource[statsSource.length - 1].ts;
  const tsSpan = maxTs - minTs;
  const priceSpan = maxPrice - minPrice;

  const domainMin = priceSpan > 0 ? Math.max(0, minPrice - priceSpan * 0.08) : minPrice;
  const domainMax = priceSpan > 0 ? maxPrice + priceSpan * 0.08 : maxPrice;
  const domainSpan = domainMax - domainMin;

  const mapX = (ts: number): number => {
    if (tsSpan === 0) {
      return padLeft + plotW / 2;
    }
    return padLeft + ((ts - minTs) / tsSpan) * plotW;
  };

  const mapY = (price: number): number => {
    if (domainSpan === 0) {
      return padTop + plotH / 2;
    }
    return padTop + ((domainMax - price) / domainSpan) * plotH;
  };

  const yTicks: PriceChartYTick[] = domainSpan === 0
    ? [{ y: Number((padTop + plotH / 2).toFixed(1)), label: formatTickPrice(minPrice, 0) }]
    : [0, 1 / 3, 2 / 3, 1].map(t => ({
        y: Number((padTop + t * plotH).toFixed(1)),
        label: formatTickPrice(domainMax - t * domainSpan, domainSpan)
      }));

  const crossesYear = new Date(minTs).getFullYear() !== new Date(maxTs).getFullYear();
  const dateFmt = new Intl.DateTimeFormat(
    'fr-TN',
    crossesYear ? { day: '2-digit', month: 'short', year: '2-digit' } : { day: '2-digit', month: 'short' }
  );

  const xTicks: PriceChartXTick[] = tsSpan === 0
    ? [
        {
          x: Number((padLeft + plotW / 2).toFixed(1)),
          label: dateFmt.format(new Date(minTs)),
          anchor: 'middle'
        }
      ]
    : (tsSpan >= 4 * 24 * 60 * 60 * 1000 ? [0, 0.25, 0.5, 0.75, 1] : [0, 0.5, 1]).map(ratio => ({
        x: Number((padLeft + ratio * plotW).toFixed(1)),
        label: dateFmt.format(new Date(minTs + ratio * tsSpan)),
        anchor: ratio === 0 ? 'start' : ratio === 1 ? 'end' : 'middle'
      }));

  const grouped = new Map<
    string,
    { retailerName: string; items: Array<{ point: PriceHistoryDto; ts: number }> }
  >();
  for (const entry of valid) {
    const existing = grouped.get(entry.code);
    if (existing) {
      existing.items.push({ point: entry.point, ts: entry.ts });
    } else {
      grouped.set(entry.code, {
        retailerName: entry.point.retailerName || entry.code,
        items: [{ point: entry.point, ts: entry.ts }]
      });
    }
  }

  const series: PriceChartSeries[] = [];
  for (const [retailerCode, group] of grouped.entries()) {
    const color = getRetailerChartColor(retailerCode);
    const visible = !hiddenRetailers?.has(retailerCode);
    const dataPoints: PriceChartPoint[] = group.items.map(item => ({
      id: item.point.id,
      x: Number(mapX(item.ts).toFixed(1)),
      y: Number(mapY(item.point.finalPrice).toFixed(1)),
      ts: item.ts,
      recordedAt: item.point.recordedAt,
      finalPrice: item.point.finalPrice,
      regularPrice: item.point.regularPrice,
      isInStock: item.point.isInStock,
      retailerCode,
      retailerName: group.retailerName,
      color
    }));

    let points: string;
    let linePath: string;
    let stepPath: string;
    let trailingTailPath = '';
    let areaPath = '';

    if (dataPoints.length === 1) {
      const only = dataPoints[0];
      if (tsSpan === 0) {
        points = `${padLeft.toFixed(1)},${only.y} ${plotRight.toFixed(1)},${only.y}`;
        linePath = `M ${padLeft.toFixed(1)},${only.y} L ${plotRight.toFixed(1)},${only.y}`;
        stepPath = linePath;
        areaPath = `M ${padLeft.toFixed(1)},${only.y} H ${plotRight.toFixed(1)} V ${plotBottom.toFixed(1)} H ${padLeft.toFixed(1)} Z`;
      } else {
        points = `${only.x},${only.y} ${plotRight.toFixed(1)},${only.y}`;
        linePath = `M ${only.x},${only.y}`;
        stepPath = linePath;
        if (only.x < plotRight) {
          trailingTailPath = `M ${only.x},${only.y} H ${plotRight.toFixed(1)}`;
        }
      }
    } else {
      points = dataPoints.map(c => `${c.x},${c.y}`).join(' ');
      linePath = dataPoints.map((c, idx) => `${idx === 0 ? 'M' : 'L'} ${c.x},${c.y}`).join(' ');
      stepPath = dataPoints
        .map((c, idx) => (idx === 0 ? `M ${c.x},${c.y}` : `H ${c.x} V ${c.y}`))
        .join(' ');
      const lastPt = dataPoints[dataPoints.length - 1];
      if (lastPt.x < plotRight) {
        trailingTailPath = `M ${lastPt.x},${lastPt.y} H ${plotRight.toFixed(1)}`;
      }
      areaPath = `${stepPath} V ${plotBottom.toFixed(1)} H ${dataPoints[0].x} Z`;
    }

    const firstPt = dataPoints[0];
    const lastPt = dataPoints[dataPoints.length - 1];
    const seriesPrices = group.items.map(i => i.point.finalPrice);
    const priceChange = lastPt.finalPrice - firstPt.finalPrice;
    const priceChangePercent = firstPt.finalPrice > 0 ? (priceChange / firstPt.finalPrice) * 100 : 0;

    series.push({
      retailerCode,
      retailerName: group.retailerName,
      color,
      visible,
      points,
      linePath,
      stepPath,
      trailingTailPath,
      areaPath,
      dataPoints,
      lastX: dataPoints.length === 1 && tsSpan === 0 ? Number(plotRight.toFixed(1)) : lastPt.x,
      lastY: lastPt.y,
      firstPrice: firstPt.finalPrice,
      latestPrice: lastPt.finalPrice,
      priceChange,
      priceChangePercent,
      minPrice: Math.min(...seriesPrices),
      maxPrice: Math.max(...seriesPrices),
      isInStock: lastPt.isInStock,
      sampleCount: dataPoints.length
    });
  }

  const visibleSeries = series.filter(s => s.visible);
  const timestamps = Array.from(
    new Set(visibleSeries.flatMap(s => s.dataPoints.map(p => p.ts)))
  ).sort((a, b) => a - b);

  let cheapestRetailerCode: string | null = null;
  let cheapestLatestPrice = 0;
  let spreadAmount = 0;

  if (visibleSeries.length > 0) {
    const sortedByLatest = [...visibleSeries].sort((a, b) => a.latestPrice - b.latestPrice);
    cheapestRetailerCode = sortedByLatest[0].retailerCode;
    cheapestLatestPrice = sortedByLatest[0].latestPrice;
    if (sortedByLatest.length >= 2) {
      spreadAmount = sortedByLatest[sortedByLatest.length - 1].latestPrice - cheapestLatestPrice;
    }
  }

  return {
    hasData: true,
    width,
    height,
    plotLeft: padLeft,
    plotRight,
    plotTop: padTop,
    plotBottom,
    minTs,
    maxTs,
    pointCount: visibleEntries.length,
    visibleSeriesCount: visibleSeries.length,
    minPrice: visibleEntries.length > 0 ? minPrice : 0,
    maxPrice: visibleEntries.length > 0 ? maxPrice : 0,
    avgPrice: visibleEntries.length > 0 ? avgPrice : 0,
    cheapestRetailerCode,
    cheapestLatestPrice,
    spreadAmount,
    startDateLabel: dateFmt.format(new Date(minTs)),
    endDateLabel: dateFmt.format(new Date(maxTs)),
    yTicks,
    xTicks,
    timestamps,
    series
  };
}

export function buildPriceChartSnapshot(
  chart: PriceChartData,
  targetTs: number
): PriceChartSnapshot | null {
  if (!chart.hasData || chart.timestamps.length === 0) {
    return null;
  }

  let snapTs = chart.timestamps[0];
  let bestDist = Math.abs(snapTs - targetTs);
  for (let i = 1; i < chart.timestamps.length; i++) {
    const candidate = chart.timestamps[i];
    const dist = Math.abs(candidate - targetTs);
    if (dist < bestDist) {
      bestDist = dist;
      snapTs = candidate;
    }
  }

  const tsSpan = chart.maxTs - chart.minTs;
  const plotW = chart.plotRight - chart.plotLeft;
  const x = tsSpan === 0
    ? Number((chart.plotLeft + plotW / 2).toFixed(1))
    : Number((chart.plotLeft + ((snapTs - chart.minTs) / tsSpan) * plotW).toFixed(1));

  const rawEntries: PriceChartSnapshotEntry[] = [];
  for (const s of chart.series) {
    if (!s.visible || s.dataPoints.length === 0) {
      continue;
    }

    let exact: PriceChartPoint | null = null;
    let carried: PriceChartPoint | null = null;
    for (const pt of s.dataPoints) {
      if (pt.ts === snapTs) {
        exact = pt;
      } else if (pt.ts < snapTs) {
        carried = pt;
      } else {
        break;
      }
    }

    const chosen = exact ?? carried;
    if (!chosen) {
      continue;
    }

    rawEntries.push({
      retailerCode: s.retailerCode,
      retailerName: s.retailerName,
      color: s.color,
      x: exact ? exact.x : x,
      y: chosen.y,
      finalPrice: chosen.finalPrice,
      regularPrice: chosen.regularPrice,
      isInStock: chosen.isInStock,
      recordedAt: chosen.recordedAt,
      isCarriedForward: exact === null,
      isCheapestAtTimestamp: false
    });
  }

  if (rawEntries.length === 0) {
    return null;
  }

  const lowestPrice = Math.min(...rawEntries.map(e => e.finalPrice));
  const entries = rawEntries
    .map(e => ({
      ...e,
      isCheapestAtTimestamp: e.finalPrice === lowestPrice
    }))
    .sort((a, b) => a.finalPrice - b.finalPrice);

  const dateLabel = new Intl.DateTimeFormat('fr-TN', {
    day: '2-digit',
    month: 'short',
    year: 'numeric',
    hour: '2-digit',
    minute: '2-digit'
  }).format(new Date(snapTs));

  return {
    ts: snapTs,
    x,
    dateLabel,
    entries
  };
}

export function buildSparklinePoints(
  history: PriceHistoryDto[],
  days: number = 90,
  nowMs: number = Date.now()
): string {
  const cutoff = nowMs - days * 24 * 60 * 60 * 1000;
  const recent = history
    .filter(point => {
      const ts = new Date(point.recordedAt).getTime();
      return !Number.isNaN(ts) && ts >= cutoff && point.finalPrice > 0;
    })
    .sort((a, b) => new Date(a.recordedAt).getTime() - new Date(b.recordedAt).getTime());

  if (recent.length < 2) {
    return '2,12 94,12';
  }

  const prices = recent.map(p => p.finalPrice);
  const minPrice = Math.min(...prices);
  const maxPrice = Math.max(...prices);
  const span = maxPrice - minPrice;

  return recent
    .map((point, index) => {
      const x = 2 + (index / (recent.length - 1)) * 92;
      const y = span === 0 ? 12 : 3 + ((maxPrice - point.finalPrice) / span) * 18;
      return `${x.toFixed(1)},${y.toFixed(1)}`;
    })
    .join(' ');
}

export function buildTickerItems(products: ProductComparisonDto[]): TickerItem[] {
  return products
    .filter(p => p.cheapestPrice > 0)
    .map(product => {
      const bestOffer = product.offers.find(o => o.isCheapest) || product.offers[0];
      const symbolSource = product.normalizedSku?.trim() || product.title.trim();
      const symbol = symbolSource.length > 22
        ? `${symbolSource.slice(0, 20).trim()}..`
        : symbolSource;

      const retailerCode = (
        bestOffer?.retailerCode ||
        product.cheapestRetailerName ||
        'TN'
      ).toUpperCase();

      let badgeText: string;
      let badgeType: 'down' | 'neutral' = 'down';

      if (bestOffer && bestOffer.discountPercentage > 0) {
        const pct = bestOffer.discountPercentage.toFixed(1).replace(/\.0$/, '');
        badgeText = `▼ -${pct}%`;
      } else if (product.maxSavingsPercentage > 0) {
        const pct = product.maxSavingsPercentage.toFixed(1).replace(/\.0$/, '');
        badgeText = `▼ -${pct}% SPREAD`;
      } else if (product.isAtHistoricalLow) {
        badgeText = '★ ALL-TIME LOW';
      } else {
        badgeText = `${product.offersCount} ${product.offersCount === 1 ? 'OFFER' : 'OFFERS'}`;
        badgeType = 'neutral';
      }

      return {
        id: product.id,
        symbol,
        title: product.title,
        query: product.normalizedSku?.trim() || product.title,
        price: product.cheapestPrice,
        retailerCode,
        badgeText,
        badgeType
      };
    });
}

@Injectable({
  providedIn: 'root'
})
export class ProductBLLService {
  private dal = inject(ProductDALService);
  private providerDal = inject(ProviderDALService);

  // State signals
  readonly products = signal<ProductComparisonDto[]>([]);
  readonly totalCount = signal<number>(0);
  readonly page = signal<number>(1);
  readonly pageSize = signal<number>(12);
  readonly totalPages = signal<number>(0);
  readonly loading = signal<boolean>(false);

  // Selected product modal state
  readonly selectedProduct = signal<ProductComparisonDto | null>(null);
  readonly selectedPriceHistory = signal<PriceHistoryDto[]>([]);
  readonly loadingHistory = signal<boolean>(false);
  readonly historyDays = signal<number>(30);

  // Deep-linkable product detail page state
  readonly detailProduct = signal<ProductComparisonDto | null>(null);
  readonly detailPriceHistory = signal<PriceHistoryDto[]>([]);
  readonly loadingDetail = signal<boolean>(false);
  readonly loadingDetailHistory = signal<boolean>(false);
  readonly detailHistoryDays = signal<number>(30);
  readonly detailNotFound = signal<boolean>(false);
  readonly detailError = signal<string | null>(null);
  private detailRequestSeq = 0;
  private detailHistoryRequestSeq = 0;
  private modalHistoryRequestSeq = 0;

  // Market overview & live landing / ticker state
  readonly marketOverview = signal<MarketOverviewDto | null>(null);
  readonly loadingMarketOverview = signal<boolean>(false);
  readonly priceDrops = signal<ProductComparisonDto[]>([]);
  readonly loadingPriceDrops = signal<boolean>(false);
  readonly featuredDeals = signal<ProductComparisonDto[]>([]);
  readonly loadingFeaturedDeals = signal<boolean>(false);
  readonly sparklineByProductId = signal<Record<number, string>>({});
  readonly ispPlans = signal<IspPlanDto[]>([]);
  readonly ispProviderCount = signal<number>(0);
  readonly loadingIspPlans = signal<boolean>(false);

  // Filter options & active filters
  readonly filterOptions = signal<CatalogFilterOptionsDto | null>(null);
  readonly loadingFilters = signal<boolean>(false);
  readonly searchTerm = signal<string>('');
  readonly selectedBrandId = signal<number | null>(null);
  readonly selectedCategoryId = signal<number | null>(null);
  readonly selectedCategoryName = signal<string | null>(null);
  readonly selectedRetailerId = signal<number | null>(null);
  readonly onlyInStock = signal<boolean>(false);
  readonly onlyHistoricalLows = signal<boolean>(false);
  readonly minPrice = signal<number | null>(null);
  readonly maxPrice = signal<number | null>(null);
  readonly sortBy = signal<string>('cheapest');

  loadProducts(targetPage: number = 1): void {
    this.page.set(targetPage);
    this.loading.set(true);

    const filter: ProductFilterRequest = {
      page: this.page(),
      pageSize: this.pageSize(),
      searchTerm: this.searchTerm() || undefined,
      brandId: this.selectedBrandId() ?? undefined,
      categoryId: this.selectedCategoryId() ?? undefined,
      category: this.selectedCategoryId() === null ? (this.selectedCategoryName() || undefined) : undefined,
      retailerId: this.selectedRetailerId() ?? undefined,
      onlyInStock: this.onlyInStock() || undefined,
      onlyHistoricalLows: this.onlyHistoricalLows() || undefined,
      minPrice: this.minPrice() ?? undefined,
      maxPrice: this.maxPrice() ?? undefined,
      sortBy: this.sortBy()
    };

    this.dal.getProducts$(filter)
      .pipe(finalize(() => this.loading.set(false)))
      .subscribe({
        next: result => {
          this.products.set(result.items || []);
          this.totalCount.set(result.totalCount || 0);
          this.totalPages.set(result.totalPages || 0);
        },
        error: err => {
          console.error('Error fetching products:', err);
          this.products.set([]);
          this.totalCount.set(0);
        }
      });
  }

  loadMarketOverview(force: boolean = false): void {
    if (!force && (this.loadingMarketOverview() || this.marketOverview() !== null)) {
      return;
    }

    this.loadingMarketOverview.set(true);
    this.dal.getMarketOverview$()
      .pipe(finalize(() => this.loadingMarketOverview.set(false)))
      .subscribe({
        next: overview => this.marketOverview.set(overview),
        error: err => console.warn('Could not load market overview:', err)
      });
  }

  loadPriceDrops(limit: number = 12, force: boolean = false): void {
    if (!force && (this.loadingPriceDrops() || this.priceDrops().length > 0)) {
      return;
    }

    this.loadingPriceDrops.set(true);
    this.dal.getPriceDrops$(limit)
      .pipe(finalize(() => this.loadingPriceDrops.set(false)))
      .subscribe({
        next: drops => {
          const items = drops || [];
          this.priceDrops.set(items);
          this.loadSparklinesForProducts(items.slice(0, 6).map(p => p.id));
        },
        error: err => {
          console.warn('Could not load price drops:', err);
          this.priceDrops.set([]);
        }
      });
  }

  loadFeaturedDeals(limit: number = 12, force: boolean = false): void {
    if (!force && (this.loadingFeaturedDeals() || this.featuredDeals().length > 0)) {
      return;
    }

    this.loadingFeaturedDeals.set(true);
    this.dal.getProducts$({ sortBy: 'savings', onlyInStock: true, page: 1, pageSize: limit })
      .pipe(
        switchMap(result => {
          const items = result?.items || [];
          if (items.length > 0) {
            return of(items);
          }
          return this.dal.getProducts$({ sortBy: 'savings', page: 1, pageSize: limit })
            .pipe(map(fallback => fallback?.items || []));
        }),
        finalize(() => this.loadingFeaturedDeals.set(false))
      )
      .subscribe({
        next: items => {
          this.featuredDeals.set(items);
          if (this.priceDrops().length === 0) {
            this.loadSparklinesForProducts(items.slice(0, 6).map(p => p.id));
          }
        },
        error: err => {
          console.warn('Could not load featured deals:', err);
          this.featuredDeals.set([]);
        }
      });
  }

  loadIspPlans(force: boolean = false): void {
    if (!force && (this.loadingIspPlans() || this.ispPlans().length > 0)) {
      return;
    }

    this.loadingIspPlans.set(true);
    this.providerDal.getAllPlans$()
      .pipe(finalize(() => this.loadingIspPlans.set(false)))
      .subscribe({
        next: response => {
          this.ispPlans.set(response?.plans || []);
          this.ispProviderCount.set(response?.providerCount || 0);
        },
        error: err => {
          console.warn('Could not load ISP plans:', err);
          this.ispPlans.set([]);
        }
      });
  }

  loadSparklinesForProducts(productIds: number[]): void {
    const existing = this.sparklineByProductId();
    const missingIds = [...new Set(productIds)].filter(id => !(id in existing));
    if (missingIds.length === 0) {
      return;
    }

    forkJoin(
      missingIds.map(id =>
        this.dal.getPriceHistory$(id).pipe(
          map(history => ({ id, points: buildSparklinePoints(history || []) })),
          catchError(() => of({ id, points: '2,12 94,12' }))
        )
      )
    ).subscribe(results => {
      this.sparklineByProductId.update(current => {
        const next = { ...current };
        for (const item of results) {
          next[item.id] = item.points;
        }
        return next;
      });
    });
  }

  loadLandingData(): void {
    this.loadMarketOverview();
    this.loadPriceDrops(12);
    this.loadFeaturedDeals(12);
    this.loadIspPlans();
  }

  selectProduct(product: ProductComparisonDto): void {
    this.selectedProduct.set(product);
    this.selectedPriceHistory.set([]);
    this.loadPriceHistory(product.id, 30);
  }

  loadPriceHistory(id: number, days?: number): void {
    const targetDays = normalizeHistoryDays(days ?? this.historyDays(), 30);
    this.historyDays.set(targetDays);

    const requestSeq = ++this.modalHistoryRequestSeq;
    this.loadingHistory.set(true);

    this.dal.getPriceHistory$(id, targetDays)
      .pipe(
        finalize(() => {
          if (requestSeq === this.modalHistoryRequestSeq) {
            this.loadingHistory.set(false);
          }
        })
      )
      .subscribe({
        next: history => {
          if (requestSeq === this.modalHistoryRequestSeq) {
            this.selectedPriceHistory.set(history || []);
          }
        },
        error: err => {
          if (requestSeq === this.modalHistoryRequestSeq) {
            console.error('Error fetching price history:', err);
            this.selectedPriceHistory.set([]);
          }
        }
      });
  }

  closeSelectedProduct(): void {
    this.modalHistoryRequestSeq++;
    this.loadingHistory.set(false);
    this.selectedProduct.set(null);
    this.selectedPriceHistory.set([]);
  }

  loadProductDetail(productId: number, days: number = 30): void {
    const cleanDays = normalizeHistoryDays(days, 30);
    this.detailHistoryDays.set(cleanDays);

    if (!Number.isInteger(productId) || productId <= 0) {
      this.detailRequestSeq++;
      this.detailHistoryRequestSeq++;
      this.detailProduct.set(null);
      this.detailPriceHistory.set([]);
      this.loadingDetail.set(false);
      this.loadingDetailHistory.set(false);
      this.detailNotFound.set(true);
      this.detailError.set(null);
      return;
    }

    const requestSeq = ++this.detailRequestSeq;
    this.detailNotFound.set(false);
    this.detailError.set(null);
    this.detailProduct.set(null);
    this.detailPriceHistory.set([]);
    this.loadingDetail.set(true);

    this.dal.getProductDetails$(productId)
      .pipe(
        finalize(() => {
          if (requestSeq === this.detailRequestSeq) {
            this.loadingDetail.set(false);
          }
        })
      )
      .subscribe({
        next: product => {
          if (requestSeq !== this.detailRequestSeq) {
            return;
          }
          if (!product) {
            this.detailNotFound.set(true);
            return;
          }
          this.detailProduct.set(product);
          this.loadDetailPriceHistory(productId, cleanDays);
        },
        error: err => {
          if (requestSeq !== this.detailRequestSeq) {
            return;
          }
          this.detailProduct.set(null);
          this.detailPriceHistory.set([]);
          if (err?.status === 404) {
            this.detailNotFound.set(true);
            this.detailError.set(null);
          } else {
            this.detailError.set('Unable to retrieve product telemetry from TechScannerTN.');
          }
        }
      });
  }

  loadDetailPriceHistory(productId: number, days?: number): void {
    const targetDays = days !== undefined ? normalizeHistoryDays(days, 30) : this.detailHistoryDays();
    this.detailHistoryDays.set(targetDays);

    if (!Number.isInteger(productId) || productId <= 0) {
      this.detailPriceHistory.set([]);
      this.loadingDetailHistory.set(false);
      return;
    }

    const historySeq = ++this.detailHistoryRequestSeq;
    this.loadingDetailHistory.set(true);

    this.dal.getPriceHistory$(productId, targetDays)
      .pipe(
        finalize(() => {
          if (historySeq === this.detailHistoryRequestSeq) {
            this.loadingDetailHistory.set(false);
          }
        })
      )
      .subscribe({
        next: history => {
          if (historySeq === this.detailHistoryRequestSeq) {
            this.detailPriceHistory.set(history || []);
          }
        },
        error: err => {
          if (historySeq === this.detailHistoryRequestSeq) {
            console.warn('Error fetching detail price history:', err);
            this.detailPriceHistory.set([]);
          }
        }
      });
  }

  clearProductDetail(): void {
    this.detailRequestSeq++;
    this.detailHistoryRequestSeq++;
    this.detailProduct.set(null);
    this.detailPriceHistory.set([]);
    this.loadingDetail.set(false);
    this.loadingDetailHistory.set(false);
    this.detailNotFound.set(false);
    this.detailError.set(null);
  }

  loadFilterOptions(force: boolean = false): void {
    if (!force && (this.loadingFilters() || this.filterOptions() !== null)) {
      return;
    }

    this.loadingFilters.set(true);
    this.dal.getFilterOptions$()
      .pipe(finalize(() => this.loadingFilters.set(false)))
      .subscribe({
        next: options => this.filterOptions.set(options),
        error: err => console.warn('Could not load catalog filter options:', err)
      });
  }

  setSearch(term: string): void {
    this.searchTerm.set(term);
    this.loadProducts(1);
  }

  setBrand(brandId: number | null): void {
    this.selectedBrandId.set(brandId);
    this.loadProducts(1);
  }

  setCategory(categoryId: number | null, categoryName: string | null = null): void {
    this.selectedCategoryId.set(categoryId);
    this.selectedCategoryName.set(categoryName);
    this.loadProducts(1);
  }

  setRetailer(retailerId: number | null): void {
    this.selectedRetailerId.set(retailerId);
    this.loadProducts(1);
  }

  setSortBy(sortBy: string): void {
    this.sortBy.set(sortBy);
    this.loadProducts(1);
  }

  toggleInStock(): void {
    this.onlyInStock.set(!this.onlyInStock());
    this.loadProducts(1);
  }

  toggleHistoricalLows(): void {
    this.onlyHistoricalLows.set(!this.onlyHistoricalLows());
    this.loadProducts(1);
  }

  setPriceRange(min: number | null, max: number | null): void {
    const normalized = normalizePriceRange(min, max);
    this.minPrice.set(normalized.minPrice);
    this.maxPrice.set(normalized.maxPrice);
    this.loadProducts(1);
  }

  applyFiltersState(state: {
    searchTerm?: string;
    brandId?: number | null;
    categoryId?: number | null;
    categoryName?: string | null;
    retailerId?: number | null;
    minPrice?: number | null;
    maxPrice?: number | null;
    onlyInStock?: boolean;
    onlyHistoricalLows?: boolean;
    sortBy?: string;
    page?: number;
  }): void {
    const normalized = normalizePriceRange(state.minPrice, state.maxPrice);
    this.searchTerm.set(state.searchTerm ?? '');
    this.selectedBrandId.set(state.brandId ?? null);
    this.selectedCategoryId.set(state.categoryId ?? null);
    this.selectedCategoryName.set(state.categoryName ?? null);
    this.selectedRetailerId.set(state.retailerId ?? null);
    this.minPrice.set(normalized.minPrice);
    this.maxPrice.set(normalized.maxPrice);
    this.onlyInStock.set(state.onlyInStock ?? false);
    this.onlyHistoricalLows.set(state.onlyHistoricalLows ?? false);
    this.sortBy.set(state.sortBy || 'cheapest');
    this.loadProducts(state.page && state.page >= 1 ? state.page : 1);
  }

  resetFilters(): void {
    this.searchTerm.set('');
    this.selectedBrandId.set(null);
    this.selectedCategoryId.set(null);
    this.selectedCategoryName.set(null);
    this.selectedRetailerId.set(null);
    this.onlyInStock.set(false);
    this.onlyHistoricalLows.set(false);
    this.minPrice.set(null);
    this.maxPrice.set(null);
    this.sortBy.set('cheapest');
    this.loadProducts(1);
  }
}

