export type ScraperTaskStatus =
  | 'Idle'
  | 'Starting'
  | 'DiscoveringCategories'
  | 'ScrapingCategories'
  | 'DeactivatingStale'
  | 'Completed'
  | 'CompletedWithErrors'
  | 'Failed'
  | 'Cancelled'
  | 'Skipped';

export interface ScraperTaskSnapshot {
  retailerCode: string;
  providerName: string;
  sessionId: number | null;
  status: ScraperTaskStatus;
  startedAtUtc: string | null;
  finishedAtUtc: string | null;
  lastUpdatedUtc: string;
  elapsedSeconds: number | null;
  totalCategoriesDiscovered: number;
  totalCategoriesToCrawl: number;
  categoriesCompleted: number;
  categoriesFailed: number;
  pagesFetched: number;
  emptyProductPages: number;
  activeCategoriesCount: number;
  currentCategories: string[];
  itemsDiscovered: number;
  itemsIngested: number;
  itemsNew: number;
  itemsUpdated: number;
  priceChanges: number;
  progressPercentage: number;
  lastError: string | null;
  statusMessage: string | null;
  isRunning: boolean;
}

export interface ScraperMonitorEvent {
  sequence: number;
  timestampUtc: string;
  retailerCode: string;
  level: string;
  message: string;
}

export interface ScraperMonitorOverviewDto {
  version: number;
  serverTimeUtc: string;
  activeCount: number;
  totalCount: number;
  totalItemsIngested: number;
  totalPriceChanges: number;
  totalCategoriesCompleted: number;
  totalCategoriesToCrawl: number;
  tasks: ScraperTaskSnapshot[];
  recentEvents: ScraperMonitorEvent[];
}

export interface ScrapeSessionHistoryDto {
  id: number;
  retailerCode: string;
  retailerName: string;
  startedAt: string;
  finishedAt: string | null;
  durationSeconds: number | null;
  status: string;
  itemsScraped: number;
  itemsUpdated: number;
  newItemsCount: number;
  priceChangesCount: number;
  errorMessage: string | null;
}

export interface TriggerScrapeResponse {
  started: boolean;
  message: string;
  triggeredRetailers: string[];
}
