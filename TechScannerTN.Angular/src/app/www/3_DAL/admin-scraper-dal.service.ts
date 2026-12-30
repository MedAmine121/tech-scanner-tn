import { Injectable, inject } from '@angular/core';
import { Observable } from 'rxjs';
import { ApiService } from '../1_Services/api.service';
import {
  ScraperMonitorOverviewDto,
  ScrapeSessionHistoryDto,
  TriggerScrapeResponse
} from '../2_Models/dtos/scraper-monitor.dto';

@Injectable({
  providedIn: 'root'
})
export class AdminScraperDALService {
  private readonly api = inject(ApiService);

  getLiveStatus(): Observable<ScraperMonitorOverviewDto> {
    return this.api.GetRaw$<ScraperMonitorOverviewDto>('api/admin/scrapers/live');
  }

  getRecentSessions(limit = 30): Observable<ScrapeSessionHistoryDto[]> {
    return this.api.GetRaw$<ScrapeSessionHistoryDto[]>('api/analytics/scrapers', { limit });
  }

  triggerScrape(retailerCode?: string): Observable<TriggerScrapeResponse> {
    return this.api.PostRaw$<TriggerScrapeResponse>(
      'api/admin/scrapers/run',
      null,
      retailerCode ? { retailerCode } : undefined
    );
  }
}
