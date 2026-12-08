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

export interface PriceChartSeries {
  retailerCode: string;
  retailerName: string;
  color: string;
  points: string;
  lastX: number;
  lastY: number;
  latestPrice: number;
  minPrice: number;
  maxPrice: number;
}

export interface PriceChartYTick {
  y: number;
  label: string;
}

export interface PriceChartData {
  hasData: boolean;
  pointCount: number;
  minPrice: number;
  maxPrice: number;
  avgPrice: number;
  startDateLabel: string;
  endDateLabel: string;
  yTicks: PriceChartYTick[];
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

function getRetailerChartColor(retailerCode: string): string {
  const code = retailerCode.toUpperCase();
  if (code.includes('MYTEK')) return '#ef4444';
  if (code.includes('TUNISIANET')) return '#f59e0b';
  if (code.includes('SPACENET')) return '#22c55e';
  return '#38bdf8';
}

export function buildPriceChartGeometry(
  history: PriceHistoryDto[],
  days: number = 30,
  nowMs: number = Date.now(),
  width: number = 720,
  height: number = 220
): PriceChartData {
  const cleanDays = normalizeHistoryDays(days, 30);
  const cutoff = nowMs - cleanDays * 24 * 60 * 60 * 1000;
  const valid = history
    .map(point => ({
      point,
      ts: new Date(point.recordedAt).getTime()
    }))
    .filter(entry => !Number.isNaN(entry.ts) && entry.ts >= cutoff && entry.point.finalPrice > 0)
    .sort((a, b) => a.ts - b.ts);

  if (valid.length === 0) {
    return {
      hasData: false,
      pointCount: 0,
      minPrice: 0,
      maxPrice: 0,
      avgPrice: 0,
      startDateLabel: '',
      endDateLabel: '',
      yTicks: [],
      series: []
    };
  }

  const padLeft = 64;
  const padRight = 18;
  const padTop = 18;
  const padBottom = 26;
  const plotW = Math.max(40, width - padLeft - padRight);
  const plotH = Math.max(40, height - padTop - padBottom);

  const prices = valid.map(v => v.point.finalPrice);
  const minPrice = Math.min(...prices);
  const maxPrice = Math.max(...prices);
  const avgPrice = prices.reduce((acc, val) => acc + val, 0) / prices.length;
  const minTs = valid[0].ts;
  const maxTs = valid[valid.length - 1].ts;
  const tsSpan = maxTs - minTs;
  const priceSpan = maxPrice - minPrice;

  const mapX = (ts: number): number => {
    if (tsSpan === 0) {
      return padLeft + plotW / 2;
    }
    return padLeft + ((ts - minTs) / tsSpan) * plotW;
  };

  const mapY = (price: number): number => {
    if (priceSpan === 0) {
      return padTop + plotH / 2;
    }
    return padTop + ((maxPrice - price) / priceSpan) * plotH;
  };

  const yTicks: PriceChartYTick[] = priceSpan === 0
    ? [{ y: Number((padTop + plotH / 2).toFixed(1)), label: `${minPrice.toFixed(0)} DT` }]
    : [
        { y: Number(padTop.toFixed(1)), label: `${maxPrice.toFixed(0)} DT` },
        { y: Number((padTop + plotH / 2).toFixed(1)), label: `${((maxPrice + minPrice) / 2).toFixed(0)} DT` },
        { y: Number((padTop + plotH).toFixed(1)), label: `${minPrice.toFixed(0)} DT` }
      ];

  const grouped = new Map<string, { retailerName: string; items: Array<{ ts: number; price: number }> }>();
  for (const entry of valid) {
    const code = (entry.point.retailerCode || entry.point.retailerName || 'STORE').toUpperCase();
    const existing = grouped.get(code);
    if (existing) {
      existing.items.push({ ts: entry.ts, price: entry.point.finalPrice });
    } else {
      grouped.set(code, {
        retailerName: entry.point.retailerName || code,
        items: [{ ts: entry.ts, price: entry.point.finalPrice }]
      });
    }
  }

  const series: PriceChartSeries[] = [];
  for (const [retailerCode, group] of grouped.entries()) {
    const coords = group.items.map(item => ({
      x: Number(mapX(item.ts).toFixed(1)),
      y: Number(mapY(item.price).toFixed(1)),
      price: item.price
    }));

    const points = coords.length === 1
      ? `${padLeft.toFixed(1)},${coords[0].y} ${(padLeft + plotW).toFixed(1)},${coords[0].y}`
      : coords.map(c => `${c.x},${c.y}`).join(' ');

    const last = coords[coords.length - 1];
    const seriesPrices = group.items.map(i => i.price);

    series.push({
      retailerCode,
      retailerName: group.retailerName,
      color: getRetailerChartColor(retailerCode),
      points,
      lastX: coords.length === 1 ? Number((padLeft + plotW).toFixed(1)) : last.x,
      lastY: last.y,
      latestPrice: last.price,
      minPrice: Math.min(...seriesPrices),
      maxPrice: Math.max(...seriesPrices)
    });
  }

  const fmt = new Intl.DateTimeFormat('fr-TN', { day: '2-digit', month: 'short' });
  return {
    hasData: true,
    pointCount: valid.length,
    minPrice,
    maxPrice,
    avgPrice,
    startDateLabel: fmt.format(new Date(minTs)),
    endDateLabel: fmt.format(new Date(maxTs)),
    yTicks,
    series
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
    this.loadPriceHistory(product.id);
  }

  loadPriceHistory(id: number, days?: number): void {
    if (days !== undefined) {
      this.historyDays.set(days);
    }

    this.loadingHistory.set(true);
    this.selectedPriceHistory.set([]);

    this.dal.getPriceHistory$(id, this.historyDays())
      .pipe(finalize(() => this.loadingHistory.set(false)))
      .subscribe({
        next: history => this.selectedPriceHistory.set(history || []),
        error: err => {
          console.error('Error fetching price history:', err);
          this.selectedPriceHistory.set([]);
        }
      });
  }

  closeSelectedProduct(): void {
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

