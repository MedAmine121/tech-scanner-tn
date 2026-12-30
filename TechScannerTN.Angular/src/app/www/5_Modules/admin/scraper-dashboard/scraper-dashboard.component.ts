import { ChangeDetectionStrategy, Component, OnDestroy, OnInit, computed, inject } from '@angular/core';
import { CommonModule } from '@angular/common';
import { RouterModule } from '@angular/router';
import { AdminScraperBLLService } from '../../../4_BLL/admin-scraper-bll.service';
import { ScraperTaskStatus } from '../../../2_Models/dtos/scraper-monitor.dto';
import { NavBarComponent } from '../../shared/nav-bar-component/nav-bar-component';
import { FooterComponent } from '../../shared/footer-component/footer-component';

@Component({
  selector: 'app-scraper-dashboard',
  standalone: true,
  imports: [CommonModule, RouterModule, NavBarComponent, FooterComponent],
  templateUrl: './scraper-dashboard.component.html',
  styleUrl: './scraper-dashboard.component.css',
  changeDetection: ChangeDetectionStrategy.OnPush
})
export class ScraperDashboardComponent implements OnInit, OnDestroy {
  readonly bll = inject(AdminScraperBLLService);

  readonly connectionLabel = computed<string>(() => {
    switch (this.bll.connectionState()) {
      case 'connected':
        return 'WS // LIVE';
      case 'connecting':
        return 'WS // CONNECTING';
      case 'reconnecting':
        return 'WS // RECONNECTING';
      case 'error':
        return 'WS // ERROR';
      default:
        return 'WS // OFFLINE';
    }
  });

  ngOnInit(): void {
    this.bll.startMonitoring();
  }

  ngOnDestroy(): void {
    this.bll.stopMonitoring();
  }

  onRefresh(): void {
    this.bll.refreshAll();
  }

  onRunAll(): void {
    this.bll.triggerScrapeSession();
  }

  onRunRetailer(retailerCode: string): void {
    this.bll.triggerRetailerScrape(retailerCode);
  }

  formatDuration(seconds: number | null | undefined): string {
    if (seconds === null || seconds === undefined || Number.isNaN(seconds)) {
      return '--';
    }
    const total = Math.max(0, Math.floor(seconds));
    const hrs = Math.floor(total / 3600);
    const mins = Math.floor((total % 3600) / 60);
    const secs = total % 60;
    if (hrs > 0) {
      return `${hrs}h ${mins}m ${secs}s`;
    }
    if (mins > 0) {
      return `${mins}m ${secs}s`;
    }
    return `${secs}s`;
  }

  statusClass(status: ScraperTaskStatus | string): string {
    switch (status) {
      case 'Starting':
      case 'DiscoveringCategories':
      case 'ScrapingCategories':
      case 'DeactivatingStale':
      case 'Running':
        return 'status-running';
      case 'Completed':
        return 'status-completed';
      case 'CompletedWithErrors':
      case 'Partial':
      case 'Cancelled':
        return 'status-warning';
      case 'Failed':
        return 'status-failed';
      case 'Skipped':
        return 'status-muted';
      default:
        return 'status-idle';
    }
  }

  eventLevelClass(level: string): string {
    switch (level?.toUpperCase()) {
      case 'ERROR':
        return 'event-error';
      case 'WARN':
      case 'WARNING':
        return 'event-warn';
      default:
        return 'event-info';
    }
  }
}
