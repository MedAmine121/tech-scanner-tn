import '@angular/compiler';
import { describe, it, expect } from 'vitest';
import {
  buildPriceChartGeometry,
  buildPriceChartSnapshot,
  buildProductDetailUrl,
  buildProductSlug,
  buildSparklinePoints,
  buildTickerItems,
  normalizeHistoryDays,
  normalizePriceRange,
  parseProductIdParam,
  parseSpecifications
} from './product-bll.service';
import { PriceHistoryDto, ProductComparisonDto } from '../2_Models/products/product-comparison.model';

describe('ProductBLLService live data helpers', () => {
  it('buildSparklinePoints returns flat line when fewer than two recent points exist', () => {
    const now = new Date('2026-11-30T12:00:00Z').getTime();
    const singlePoint: PriceHistoryDto[] = [
      {
        id: 1,
        retailerId: 1,
        retailerName: 'MyTek',
        retailerCode: 'MYTEK',
        regularPrice: 1200,
        finalPrice: 1100,
        isInStock: true,
        recordedAt: '2026-11-29T12:00:00Z'
      }
    ];

    expect(buildSparklinePoints([], 90, now)).toBe('2,12 94,12');
    expect(buildSparklinePoints(singlePoint, 90, now)).toBe('2,12 94,12');
  });

  it('buildSparklinePoints normalizes 90-day prices into 96x24 SVG coordinates', () => {
    const now = new Date('2026-11-30T12:00:00Z').getTime();
    const history: PriceHistoryDto[] = [
      {
        id: 1,
        retailerId: 1,
        retailerName: 'MyTek',
        retailerCode: 'MYTEK',
        regularPrice: 1500,
        finalPrice: 1500,
        isInStock: true,
        recordedAt: '2026-10-01T12:00:00Z'
      },
      {
        id: 2,
        retailerId: 1,
        retailerName: 'MyTek',
        retailerCode: 'MYTEK',
        regularPrice: 1500,
        finalPrice: 1250,
        isInStock: true,
        recordedAt: '2026-11-01T12:00:00Z'
      },
      {
        id: 3,
        retailerId: 1,
        retailerName: 'MyTek',
        retailerCode: 'MYTEK',
        regularPrice: 1500,
        finalPrice: 1000,
        isInStock: true,
        recordedAt: '2026-11-29T12:00:00Z'
      },
      {
        id: 4,
        retailerId: 1,
        retailerName: 'MyTek',
        retailerCode: 'MYTEK',
        regularPrice: 2000,
        finalPrice: 2000,
        isInStock: true,
        recordedAt: '2026-01-01T12:00:00Z' // outside 90-day window
      }
    ];

    expect(buildSparklinePoints(history, 90, now)).toBe('2.0,3.0 48.0,12.0 94.0,21.0');
  });

  it('buildTickerItems formats discount, spread, and all-time-low badges', () => {
    const products: ProductComparisonDto[] = [
      {
        id: 1,
        title: 'MSI GeForce RTX 4060 Ventus',
        normalizedSku: 'RTX4060-MSI',
        cheapestPrice: 1289,
        highestPrice: 1449,
        cheapestRetailerName: 'MyTek',
        cheapestRetailerId: 1,
        historicalLowPrice: 1289,
        historicalHighPrice: 1449,
        isAtHistoricalLow: true,
        offersCount: 2,
        maxSavingsAmount: 160,
        maxSavingsPercentage: 11.04,
        offers: [
          {
            listingId: 10,
            retailerId: 1,
            retailerCode: 'MYTEK',
            retailerName: 'MyTek',
            retailerSku: 'RTX4060-MSI',
            title: 'MSI GeForce RTX 4060',
            productUrl: 'https://mytek.tn/rtx4060',
            regularPrice: 1400,
            finalPrice: 1289,
            discountPercentage: 11,
            isInStock: true,
            isCheapest: true,
            differenceVsCheapest: 0,
            differencePercentage: 0,
            lastScrapedAt: '2026-11-30T10:00:00Z'
          }
        ]
      },
      {
        id: 2,
        title: 'Lenovo IdeaPad Slim 3 15IAU7 Laptop',
        normalizedSku: '82RK009CFE',
        cheapestPrice: 1450,
        highestPrice: 1600,
        cheapestRetailerName: 'TunisiaNet',
        cheapestRetailerId: 2,
        historicalLowPrice: 1450,
        historicalHighPrice: 1600,
        isAtHistoricalLow: true,
        offersCount: 2,
        maxSavingsAmount: 150,
        maxSavingsPercentage: 9.4,
        offers: [
          {
            listingId: 20,
            retailerId: 2,
            retailerCode: 'TUNISIANET',
            retailerName: 'TunisiaNet',
            retailerSku: '82RK009CFE',
            title: 'IdeaPad Slim 3',
            productUrl: 'https://tunisianet.com.tn/ideapad',
            regularPrice: 1450,
            finalPrice: 1450,
            discountPercentage: 0,
            isInStock: true,
            isCheapest: true,
            differenceVsCheapest: 0,
            differencePercentage: 0,
            lastScrapedAt: '2026-11-30T10:00:00Z'
          }
        ]
      }
    ];

    const ticker = buildTickerItems(products);
    expect(ticker).toHaveLength(2);
    expect(ticker[0]).toMatchObject({
      symbol: 'RTX4060-MSI',
      badgeText: '▼ -11%',
      badgeType: 'down',
      retailerCode: 'MYTEK',
      price: 1289
    });
    expect(ticker[1]).toMatchObject({
      symbol: '82RK009CFE',
      badgeText: '▼ -9.4% SPREAD',
      badgeType: 'down',
      retailerCode: 'TUNISIANET',
      price: 1450
    });
  });

  it('normalizePriceRange clamps negatives, preserves nulls, and swaps inverted bounds', () => {
    expect(normalizePriceRange(null, null)).toEqual({ minPrice: null, maxPrice: null });
    expect(normalizePriceRange(-50, 1200)).toEqual({ minPrice: 0, maxPrice: 1200 });
    expect(normalizePriceRange(3000, 1500)).toEqual({ minPrice: 1500, maxPrice: 3000 });
    expect(normalizePriceRange(500, null)).toEqual({ minPrice: 500, maxPrice: null });
  });

  it('parseProductIdParam accepts positive integers and rejects invalid ids', () => {
    expect(parseProductIdParam('42')).toBe(42);
    expect(parseProductIdParam(' 108 ')).toBe(108);
    expect(parseProductIdParam('0')).toBeNull();
    expect(parseProductIdParam('-5')).toBeNull();
    expect(parseProductIdParam('42abc')).toBeNull();
    expect(parseProductIdParam('abc')).toBeNull();
    expect(parseProductIdParam(null)).toBeNull();
  });

  it('normalizeHistoryDays clamps bounds and falls back on invalid values', () => {
    expect(normalizeHistoryDays(undefined)).toBe(30);
    expect(normalizeHistoryDays('')).toBe(30);
    expect(normalizeHistoryDays('abc', 90)).toBe(90);
    expect(normalizeHistoryDays('0', 30)).toBe(30);
    expect(normalizeHistoryDays('7')).toBe(7);
    expect(normalizeHistoryDays(999)).toBe(365);
  });

  it('buildProductSlug and buildProductDetailUrl build shareable deep links', () => {
    expect(buildProductSlug('Lenovo IdeaPad Slim 3 (15IAU7) / 8GB')).toBe('lenovo-ideapad-slim-3-15iau7-8gb');
    expect(buildProductDetailUrl('https://techscanner.tn/', 42, 30, 'Lenovo IdeaPad Slim 3')).toBe(
      'https://techscanner.tn/products/42/lenovo-ideapad-slim-3'
    );
    expect(buildProductDetailUrl('https://techscanner.tn', 42, 90, 'Lenovo IdeaPad Slim 3')).toBe(
      'https://techscanner.tn/products/42/lenovo-ideapad-slim-3?days=90'
    );
    expect(buildProductDetailUrl('https://techscanner.tn', 42, 30)).toBe(
      'https://techscanner.tn/products/42'
    );
  });

  it('parseSpecifications handles JSON objects, arrays, key-value lines, and plain text', () => {
    expect(parseSpecifications('{"CPU":"Ryzen 7","RAM":"16 GB"}')).toEqual([
      { key: 'CPU', value: 'Ryzen 7' },
      { key: 'RAM', value: '16 GB' }
    ]);
    expect(parseSpecifications('GPU: RTX 4060\nVRAM: 8GB')).toEqual([
      { key: 'GPU', value: 'RTX 4060' },
      { key: 'VRAM', value: '8GB' }
    ]);
    expect(parseSpecifications('Compact aluminum chassis')).toEqual([
      { key: 'SPECIFICATIONS', value: 'Compact aluminum chassis' }
    ]);
    expect(parseSpecifications('')).toEqual([]);
  });

  it('buildPriceChartGeometry groups series by retailer and computes min/max/avg stats', () => {
    const now = new Date('2026-11-30T12:00:00Z').getTime();
    const history: PriceHistoryDto[] = [
      {
        id: 1,
        retailerId: 1,
        retailerName: 'MyTek',
        retailerCode: 'MYTEK',
        regularPrice: 1500,
        finalPrice: 1400,
        isInStock: true,
        recordedAt: '2026-11-10T12:00:00Z'
      },
      {
        id: 2,
        retailerId: 1,
        retailerName: 'MyTek',
        retailerCode: 'MYTEK',
        regularPrice: 1500,
        finalPrice: 1200,
        isInStock: true,
        recordedAt: '2026-11-28T12:00:00Z'
      },
      {
        id: 3,
        retailerId: 2,
        retailerName: 'TunisiaNet',
        retailerCode: 'TUNISIANET',
        regularPrice: 1450,
        finalPrice: 1300,
        isInStock: true,
        recordedAt: '2026-11-20T12:00:00Z'
      }
    ];

    const chart = buildPriceChartGeometry(history, 30, now);
    expect(chart.hasData).toBe(true);
    expect(chart.pointCount).toBe(3);
    expect(chart.minPrice).toBe(1200);
    expect(chart.maxPrice).toBe(1400);
    expect(chart.avgPrice).toBe(1300);
    expect(chart.series).toHaveLength(2);
    expect(chart.series.map(s => s.retailerCode)).toEqual(['MYTEK', 'TUNISIANET']);
  });

  it('buildPriceChartGeometry builds stepPath, linePath, trailingTailPath, xTicks, yTicks, and spread across 3 retailers', () => {
    const now = new Date('2026-11-30T12:00:00Z').getTime();
    const history: PriceHistoryDto[] = [
      {
        id: 1,
        retailerId: 1,
        retailerName: 'MyTek',
        retailerCode: 'MYTEK',
        regularPrice: 1600,
        finalPrice: 1500,
        isInStock: true,
        recordedAt: '2026-11-05T12:00:00Z'
      },
      {
        id: 2,
        retailerId: 1,
        retailerName: 'MyTek',
        retailerCode: 'MYTEK',
        regularPrice: 1600,
        finalPrice: 1350,
        isInStock: true,
        recordedAt: '2026-11-20T12:00:00Z'
      },
      {
        id: 3,
        retailerId: 2,
        retailerName: 'TunisiaNet',
        retailerCode: 'TUNISIANET',
        regularPrice: 1550,
        finalPrice: 1450,
        isInStock: true,
        recordedAt: '2026-11-10T12:00:00Z'
      },
      {
        id: 4,
        retailerId: 2,
        retailerName: 'TunisiaNet',
        retailerCode: 'TUNISIANET',
        regularPrice: 1550,
        finalPrice: 1480,
        isInStock: false,
        recordedAt: '2026-11-28T12:00:00Z'
      },
      {
        id: 5,
        retailerId: 3,
        retailerName: 'SpaceNet',
        retailerCode: 'SPACENET',
        regularPrice: 1420,
        finalPrice: 1420,
        isInStock: true,
        recordedAt: '2026-11-15T12:00:00Z'
      }
    ];

    const chart = buildPriceChartGeometry(history, 30, now);
    expect(chart.hasData).toBe(true);
    expect(chart.visibleSeriesCount).toBe(3);
    expect(chart.series.map(s => s.retailerCode)).toEqual(['MYTEK', 'TUNISIANET', 'SPACENET']);
    expect(chart.cheapestRetailerCode).toBe('MYTEK');
    expect(chart.cheapestLatestPrice).toBe(1350);
    expect(chart.spreadAmount).toBe(130);
    expect(chart.xTicks.length).toBeGreaterThanOrEqual(3);
    expect(chart.yTicks).toHaveLength(4);
    expect(new Set(chart.yTicks.map(t => t.label)).size).toBe(4);

    const mytek = chart.series[0];
    expect(mytek.stepPath).toMatch(/^M .+ H .+ V .+$/);
    expect(mytek.linePath).toMatch(/^M .+ L .+$/);
    expect(mytek.trailingTailPath).toMatch(/^M .+ H .+$/);
    expect(mytek.priceChange).toBe(-150);
    expect(mytek.priceChangePercent).toBeCloseTo(-10, 5);
    expect(mytek.isInStock).toBe(true);

    const tunisianet = chart.series[1];
    expect(tunisianet.trailingTailPath).toBe('');
    expect(tunisianet.isInStock).toBe(false);

    const spacenet = chart.series[2];
    expect(spacenet.sampleCount).toBe(1);
    expect(spacenet.trailingTailPath).toMatch(/^M .+ H .+$/);
  });

  it('buildPriceChartGeometry respects hiddenRetailers and handles all-hidden without NaN', () => {
    const now = new Date('2026-11-30T12:00:00Z').getTime();
    const history: PriceHistoryDto[] = [
      {
        id: 1,
        retailerId: 1,
        retailerName: 'MyTek',
        retailerCode: 'MYTEK',
        regularPrice: 1500,
        finalPrice: 1400,
        isInStock: true,
        recordedAt: '2026-11-10T12:00:00Z'
      },
      {
        id: 2,
        retailerId: 2,
        retailerName: 'TunisiaNet',
        retailerCode: 'TUNISIANET',
        regularPrice: 1200,
        finalPrice: 1100,
        isInStock: true,
        recordedAt: '2026-11-20T12:00:00Z'
      }
    ];

    const partial = buildPriceChartGeometry(history, 30, now, 760, 250, new Set(['MYTEK']));
    expect(partial.visibleSeriesCount).toBe(1);
    expect(partial.series[0].visible).toBe(false);
    expect(partial.series[1].visible).toBe(true);
    expect(partial.minPrice).toBe(1100);
    expect(partial.maxPrice).toBe(1100);
    expect(partial.avgPrice).toBe(1100);
    expect(partial.spreadAmount).toBe(0);

    const allHidden = buildPriceChartGeometry(history, 30, now, 760, 250, new Set(['MYTEK', 'TUNISIANET']));
    expect(allHidden.hasData).toBe(true);
    expect(allHidden.visibleSeriesCount).toBe(0);
    expect(allHidden.pointCount).toBe(0);
    expect(Number.isNaN(allHidden.minPrice)).toBe(false);
    expect(allHidden.yTicks.every(t => !Number.isNaN(t.y))).toBe(true);
  });

  it('buildPriceChartGeometry handles single-point and same-timestamp edge cases cleanly', () => {
    const now = new Date('2026-11-30T12:00:00Z').getTime();
    const sameTsHistory: PriceHistoryDto[] = [
      {
        id: 1,
        retailerId: 1,
        retailerName: 'MyTek',
        retailerCode: 'MYTEK',
        regularPrice: 1300,
        finalPrice: 1300,
        isInStock: true,
        recordedAt: '2026-11-25T12:00:00Z'
      },
      {
        id: 2,
        retailerId: 2,
        retailerName: 'TunisiaNet',
        retailerCode: 'TUNISIANET',
        regularPrice: 1300,
        finalPrice: 1300,
        isInStock: true,
        recordedAt: '2026-11-25T12:00:00Z'
      }
    ];

    const chart = buildPriceChartGeometry(sameTsHistory, 30, now);
    expect(chart.hasData).toBe(true);
    expect(chart.xTicks).toHaveLength(1);
    expect(chart.yTicks).toHaveLength(1);
    for (const s of chart.series) {
      expect(Number.isFinite(s.lastX)).toBe(true);
      expect(Number.isFinite(s.lastY)).toBe(true);
      expect(s.dataPoints.every(p => Number.isFinite(p.x) && Number.isFinite(p.y))).toBe(true);
    }
  });

  it('buildPriceChartSnapshot snaps to nearest timestamp, carries forward prices, and marks cheapest', () => {
    const now = new Date('2026-11-30T12:00:00Z').getTime();
    const t1 = '2026-11-05T12:00:00Z';
    const t2 = '2026-11-15T12:00:00Z';
    const t3 = '2026-11-25T12:00:00Z';
    const history: PriceHistoryDto[] = [
      {
        id: 1,
        retailerId: 1,
        retailerName: 'MyTek',
        retailerCode: 'MYTEK',
        regularPrice: 1500,
        finalPrice: 1450,
        isInStock: true,
        recordedAt: t1
      },
      {
        id: 2,
        retailerId: 2,
        retailerName: 'TunisiaNet',
        retailerCode: 'TUNISIANET',
        regularPrice: 1400,
        finalPrice: 1380,
        isInStock: true,
        recordedAt: t2
      },
      {
        id: 3,
        retailerId: 1,
        retailerName: 'MyTek',
        retailerCode: 'MYTEK',
        regularPrice: 1500,
        finalPrice: 1320,
        isInStock: true,
        recordedAt: t3
      }
    ];

    const chart = buildPriceChartGeometry(history, 30, now);
    const snapMid = buildPriceChartSnapshot(chart, new Date(t2).getTime() + 1000);
    expect(snapMid).not.toBeNull();
    expect(snapMid!.ts).toBe(new Date(t2).getTime());
    expect(snapMid!.entries).toHaveLength(2);
    expect(snapMid!.entries[0]).toMatchObject({
      retailerCode: 'TUNISIANET',
      finalPrice: 1380,
      isCarriedForward: false,
      isCheapestAtTimestamp: true
    });
    expect(snapMid!.entries[1]).toMatchObject({
      retailerCode: 'MYTEK',
      finalPrice: 1450,
      isCarriedForward: true,
      isCheapestAtTimestamp: false
    });
  });
});
