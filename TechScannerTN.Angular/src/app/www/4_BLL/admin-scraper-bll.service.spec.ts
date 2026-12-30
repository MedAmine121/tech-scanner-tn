import '@angular/compiler';
import { describe, it, expect, vi } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { signal } from '@angular/core';
import { HttpErrorResponse } from '@angular/common/http';
import { of, throwError } from 'rxjs';
import { AdminScraperBLLService } from './admin-scraper-bll.service';
import { AdminScraperDALService } from '../3_DAL/admin-scraper-dal.service';
import { ScraperMonitorHubService, MonitorConnectionState } from '../1_Services/scraper-monitor-hub.service';
import { NotificationService } from '../1_Services/notification.service';
import {
  ScraperMonitorOverviewDto,
  ScrapeSessionHistoryDto,
  TriggerScrapeResponse
} from '../2_Models/dtos/scraper-monitor.dto';

function makeOverview(version: number, completed: number, total: number, ingested: number): ScraperMonitorOverviewDto {
  return {
    version,
    serverTimeUtc: '2026-12-30T22:00:00Z',
    activeCount: completed < total ? 1 : 0,
    totalCount: 1,
    totalItemsIngested: ingested,
    totalPriceChanges: 2,
    totalCategoriesCompleted: completed,
    totalCategoriesToCrawl: total,
    tasks: [
      {
        retailerCode: 'MYTEK',
        providerName: 'MyTek',
        sessionId: 10,
        status: completed < total ? 'ScrapingCategories' : 'Completed',
        startedAtUtc: '2026-12-30T21:55:00Z',
        finishedAtUtc: completed < total ? null : '2026-12-30T22:00:00Z',
        lastUpdatedUtc: '2026-12-30T22:00:00Z',
        elapsedSeconds: 300,
        totalCategoriesDiscovered: 20,
        totalCategoriesToCrawl: total,
        categoriesCompleted: completed,
        categoriesFailed: 0,
        pagesFetched: 12,
        emptyProductPages: 0,
        activeCategoriesCount: completed < total ? 1 : 0,
        currentCategories: completed < total ? ['Laptops'] : [],
        itemsDiscovered: ingested,
        itemsIngested: ingested,
        itemsNew: 4,
        itemsUpdated: ingested - 4,
        priceChanges: 2,
        progressPercentage: total > 0 ? Math.round((completed / total) * 1000) / 10 : 0,
        lastError: null,
        statusMessage: 'Crawling',
        isRunning: completed < total
      }
    ],
    recentEvents: []
  };
}

describe('AdminScraperBLLService', () => {
  function setup(restOverview: ScraperMonitorOverviewDto, sessions: ScrapeSessionHistoryDto[] = []) {
    const latestOverview = signal<ScraperMonitorOverviewDto | null>(null);
    const connectionState = signal<MonitorConnectionState>('disconnected');
    const lastError = signal<string | null>(null);

    const triggerResponse: TriggerScrapeResponse = {
      started: true,
      message: 'Started scrape session for MyTek.',
      triggeredRetailers: ['MYTEK']
    };

    const mockDal = {
      getLiveStatus: vi.fn(() => of(restOverview)),
      getRecentSessions: vi.fn(() => of(sessions)),
      triggerScrape: vi.fn(() => of(triggerResponse))
    };

    const mockHub = {
      latestOverview,
      connectionState,
      lastError,
      connect: vi.fn(() => {
        connectionState.set('connected');
        return Promise.resolve();
      }),
      disconnect: vi.fn(() => {
        connectionState.set('disconnected');
        return Promise.resolve();
      }),
      requestSnapshot: vi.fn(() => Promise.resolve())
    };

    const mockNotifications = {
      showSuccessToast: vi.fn(),
      showWarningToast: vi.fn(),
      showErrorToast: vi.fn(),
      showInfoToast: vi.fn()
    };

    TestBed.configureTestingModule({
      providers: [
        AdminScraperBLLService,
        { provide: AdminScraperDALService, useValue: mockDal },
        { provide: ScraperMonitorHubService, useValue: mockHub },
        { provide: NotificationService, useValue: mockNotifications }
      ]
    });

    return {
      bll: TestBed.inject(AdminScraperBLLService),
      mockDal,
      mockHub,
      mockNotifications
    };
  }

  it('prefers newer SignalR snapshot over older REST snapshot', () => {
    const { bll, mockHub } = setup(makeOverview(2, 2, 10, 20));
    bll.startMonitoring();

    expect(bll.overview()?.version).toBe(2);
    expect(bll.overallProgress()).toBe(20);
    expect(bll.totalIngested()).toBe(20);

    // Older WS snapshot should not overwrite newer REST snapshot
    mockHub.latestOverview.set(makeOverview(1, 1, 10, 10));
    expect(bll.overview()?.version).toBe(2);

    // Newer WS snapshot replaces REST snapshot
    mockHub.latestOverview.set(makeOverview(5, 5, 10, 50));
    expect(bll.overview()?.version).toBe(5);
    expect(bll.overallProgress()).toBe(50);
    expect(bll.totalIngested()).toBe(50);
    expect(bll.activeCount()).toBe(1);
  });

  it('disconnects hub on stopMonitoring and refreshes via hub when connected', () => {
    const { bll, mockDal, mockHub } = setup(makeOverview(1, 10, 10, 100));
    bll.startMonitoring();

    expect(mockDal.getLiveStatus).toHaveBeenCalledTimes(1);
    expect(mockDal.getRecentSessions).toHaveBeenCalledTimes(1);
    expect(mockHub.connect).toHaveBeenCalledTimes(1);

    mockHub.connectionState.set('connected');
    bll.refreshAll();
    expect(mockHub.requestSnapshot).toHaveBeenCalledTimes(1);

    bll.stopMonitoring();
    expect(mockHub.disconnect).toHaveBeenCalledTimes(1);
  });

  it('triggers manual scrape session and notifies on success', () => {
    const { bll, mockDal, mockNotifications } = setup(makeOverview(1, 10, 10, 100));

    bll.triggerScrapeSession();

    expect(mockDal.triggerScrape).toHaveBeenCalledWith();
    expect(mockNotifications.showSuccessToast).toHaveBeenCalledWith('Started scrape session for MyTek.');
    expect(bll.triggering()).toBe(false);
  });

  it('shows warning toast when manual trigger returns 409 conflict', () => {
    const { bll, mockDal, mockNotifications } = setup(makeOverview(1, 5, 10, 50));
    mockDal.triggerScrape.mockReturnValueOnce(
      throwError(() => new HttpErrorResponse({
        status: 409,
        error: { message: 'MyTek scraper is already running.' }
      }))
    );

    bll.triggerRetailerScrape('MYTEK');

    expect(mockDal.triggerScrape).toHaveBeenCalledWith('MYTEK');
    expect(mockNotifications.showWarningToast).toHaveBeenCalledWith('MyTek scraper is already running.');
    expect(bll.triggeringRetailer()).toBeNull();
  });
});
