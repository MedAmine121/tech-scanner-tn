import '@angular/compiler';
import { describe, it, expect } from 'vitest';
import {
  buildPriceChartGeometry,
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
});
