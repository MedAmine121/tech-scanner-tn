import { Injectable, computed, inject, signal } from '@angular/core';
import { HttpErrorResponse } from '@angular/common/http';
import { finalize } from 'rxjs';
import { AdminScraperDALService } from '../3_DAL/admin-scraper-dal.service';
import { ScraperMonitorHubService } from '../1_Services/scraper-monitor-hub.service';
import { NotificationService } from '../1_Services/notification.service';
import {
  ScraperMonitorEvent,
  ScraperMonitorOverviewDto,
  ScraperTaskSnapshot,
  ScrapeSessionHistoryDto,
  TriggerScrapeResponse
} from '../2_Models/dtos/scraper-monitor.dto';

@Injectable({
  providedIn: 'root'
})
export class AdminScraperBLLService {
  private readonly dal = inject(AdminScraperDALService);
  private readonly hub = inject(ScraperMonitorHubService);
  private readonly notifications = inject(NotificationService);

  private readonly fallbackOverview = signal<ScraperMonitorOverviewDto | null>(null);
  private readonly _recentSessions = signal<ScrapeSessionHistoryDto[]>([]);
  private readonly _loadingInitial = signal<boolean>(false);
  private readonly _loadingSessions = signal<boolean>(false);
  private readonly _triggering = signal<boolean>(false);
  private readonly _triggeringRetailer = signal<string | null>(null);
  private readonly _sessionsError = signal<string | null>(null);

  readonly connectionState = this.hub.connectionState;
  readonly connectionError = this.hub.lastError;
  readonly recentSessions = this._recentSessions.asReadonly();
  readonly loadingInitial = this._loadingInitial.asReadonly();
  readonly loadingSessions = this._loadingSessions.asReadonly();
  readonly triggering = this._triggering.asReadonly();
  readonly triggeringRetailer = this._triggeringRetailer.asReadonly();
  readonly sessionsError = this._sessionsError.asReadonly();

  readonly overview = computed<ScraperMonitorOverviewDto | null>(() => {
    const live = this.hub.latestOverview();
    const rest = this.fallbackOverview();
    if (!live) return rest;
    if (!rest) return live;
    return live.version >= rest.version ? live : rest;
  });

  readonly tasks = computed<ScraperTaskSnapshot[]>(() => this.overview()?.tasks ?? []);
  readonly events = computed<ScraperMonitorEvent[]>(() => this.overview()?.recentEvents ?? []);
  readonly activeCount = computed<number>(() => this.overview()?.activeCount ?? 0);
  readonly totalCount = computed<number>(() => this.overview()?.totalCount ?? 0);
  readonly totalIngested = computed<number>(() => this.overview()?.totalItemsIngested ?? 0);
  readonly totalPriceChanges = computed<number>(() => this.overview()?.totalPriceChanges ?? 0);
  readonly serverTimeUtc = computed<string | null>(() => this.overview()?.serverTimeUtc ?? null);

  readonly overallProgress = computed<number>(() => {
    const current = this.overview();
    if (!current || current.tasks.length === 0) {
      return 0;
    }
    const crawlTotal = current.totalCategoriesToCrawl;
    if (crawlTotal > 0) {
      const done = current.tasks.reduce((sum, t) => sum + t.categoriesCompleted + t.categoriesFailed, 0);
      return Math.min(100, Math.round((done / crawlTotal) * 1000) / 10);
    }
    const avg = current.tasks.reduce((sum, t) => sum + t.progressPercentage, 0) / current.tasks.length;
    return Math.round(avg * 10) / 10;
  });

  startMonitoring(): void {
    this.loadLiveSnapshot();
    this.loadRecentSessions();
    void this.hub.connect();
  }

  stopMonitoring(): void {
    void this.hub.disconnect();
  }

  refreshAll(): void {
    this.loadLiveSnapshot();
    this.loadRecentSessions();
    if (this.connectionState() === 'connected') {
      void this.hub.requestSnapshot();
    } else {
      void this.hub.connect();
    }
  }

  loadLiveSnapshot(): void {
    this._loadingInitial.set(true);
    this.dal
      .getLiveStatus()
      .pipe(finalize(() => this._loadingInitial.set(false)))
      .subscribe({
        next: (snapshot) => {
          this.fallbackOverview.set(snapshot);
        },
        error: () => {
          // HTTP interceptor handles auth errors; SignalR state shows connectivity.
        }
      });
  }

  loadRecentSessions(limit = 30): void {
    this._loadingSessions.set(true);
    this._sessionsError.set(null);
    this.dal
      .getRecentSessions(limit)
      .pipe(finalize(() => this._loadingSessions.set(false)))
      .subscribe({
        next: (sessions) => {
          this._recentSessions.set(sessions ?? []);
        },
        error: () => {
          this._sessionsError.set('Failed to load historical scrape sessions.');
        }
      });
  }

  triggerScrapeSession(): void {
    if (this._triggering()) {
      return;
    }

    this._triggering.set(true);
    this.dal
      .triggerScrape()
      .pipe(finalize(() => this._triggering.set(false)))
      .subscribe({
        next: (res: TriggerScrapeResponse) => {
          this.notifications.showSuccessToast(res.message || 'Scrape session started.');
          this.refreshAll();
        },
        error: (err: HttpErrorResponse) => {
          this.handleTriggerError(err);
        }
      });
  }

  triggerRetailerScrape(retailerCode: string): void {
    if (this._triggering() || this._triggeringRetailer() === retailerCode) {
      return;
    }

    this._triggeringRetailer.set(retailerCode);
    this.dal
      .triggerScrape(retailerCode)
      .pipe(finalize(() => this._triggeringRetailer.set(null)))
      .subscribe({
        next: (res: TriggerScrapeResponse) => {
          this.notifications.showSuccessToast(res.message || `Started ${retailerCode} scrape.`);
          this.refreshAll();
        },
        error: (err: HttpErrorResponse) => {
          this.handleTriggerError(err);
        }
      });
  }

  private handleTriggerError(err: HttpErrorResponse): void {
    const serverMessage = err?.error?.message;
    if (err.status === 409) {
      this.notifications.showWarningToast(serverMessage || 'Scrape session is already running.');
      return;
    }
    if (err.status === 401 || err.status === 403) {
      return;
    }
    this.notifications.showErrorToast(serverMessage || 'Failed to start scrape session.');
  }
}
