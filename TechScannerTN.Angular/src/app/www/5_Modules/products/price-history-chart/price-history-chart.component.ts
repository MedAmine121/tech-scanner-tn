import {
  ChangeDetectionStrategy,
  Component,
  computed,
  input,
  output,
  signal
} from '@angular/core';
import { CommonModule } from '@angular/common';
import {
  PRICE_HISTORY_TIMEFRAMES,
  PriceChartData,
  PriceChartSnapshot,
  buildPriceChartGeometry,
  buildPriceChartSnapshot
} from '../../../4_BLL/product-bll.service';
import { PriceHistoryDto } from '../../../2_Models/products/product-comparison.model';

let nextChartUid = 0;

@Component({
  selector: 'app-price-history-chart',
  standalone: true,
  imports: [CommonModule],
  templateUrl: './price-history-chart.component.html',
  styleUrl: './price-history-chart.component.css',
  changeDetection: ChangeDetectionStrategy.OnPush
})
export class PriceHistoryChartComponent {
  readonly history = input<PriceHistoryDto[]>([]);
  readonly selectedDays = input<number>(30);
  readonly loading = input<boolean>(false);
  readonly productTitle = input<string>('');
  readonly heading = input<string>('02 // HISTORICAL PRICE TELEMETRY');
  readonly compact = input<boolean>(false);
  readonly showTape = input<boolean>(true);

  readonly timeframeChange = output<number>();

  readonly timeframes = PRICE_HISTORY_TIMEFRAMES;
  readonly chartUid = `phc-${++nextChartUid}`;

  readonly chartMode = signal<'step' | 'line'>('step');
  readonly hiddenRetailers = signal<ReadonlySet<string>>(new Set());
  readonly highlightedRetailer = signal<string | null>(null);
  readonly hoveredTs = signal<number | null>(null);

  readonly svgHeight = computed<number>(() => (this.compact() ? 210 : 255));

  readonly chartData = computed<PriceChartData>(() =>
    buildPriceChartGeometry(
      this.history(),
      this.selectedDays(),
      Date.now(),
      760,
      this.svgHeight(),
      this.hiddenRetailers()
    )
  );

  readonly activeSnapshot = computed<PriceChartSnapshot | null>(() => {
    const ts = this.hoveredTs();
    const data = this.chartData();
    if (ts === null || !data.hasData) {
      return null;
    }
    return buildPriceChartSnapshot(data, ts);
  });

  readonly tooltipAlignRight = computed<boolean>(() => {
    const snap = this.activeSnapshot();
    const data = this.chartData();
    return snap !== null && snap.x / data.width > 0.56;
  });

  readonly tooltipLeftPct = computed<number>(() => {
    const snap = this.activeSnapshot();
    const data = this.chartData();
    if (!snap || data.width <= 0) {
      return 0;
    }
    return (snap.x / data.width) * 100;
  });

  readonly filteredTape = computed<PriceHistoryDto[]>(() => {
    const hidden = this.hiddenRetailers();
    const data = this.chartData();
    const allHidden = data.series.length > 0 && data.visibleSeriesCount === 0;
    const entries = this.history().filter(entry => {
      if (allHidden || hidden.size === 0) {
        return true;
      }
      const code = (entry.retailerCode || entry.retailerName || 'STORE').toUpperCase();
      return !hidden.has(code);
    });

    return [...entries].sort(
      (a, b) => new Date(b.recordedAt).getTime() - new Date(a.recordedAt).getTime()
    );
  });

  onSelectTimeframe(days: number): void {
    if (this.selectedDays() === days && !this.loading()) {
      return;
    }
    this.hoveredTs.set(null);
    this.timeframeChange.emit(days);
  }

  setChartMode(mode: 'step' | 'line'): void {
    this.chartMode.set(mode);
  }

  toggleRetailer(retailerCode: string): void {
    const code = retailerCode.toUpperCase();
    this.hiddenRetailers.update(prev => {
      const next = new Set(prev);
      if (next.has(code)) {
        next.delete(code);
      } else {
        next.add(code);
      }
      return next;
    });
    this.hoveredTs.set(null);
  }

  resetVisibleRetailers(): void {
    this.hiddenRetailers.set(new Set());
    this.hoveredTs.set(null);
  }

  onHighlightRetailer(retailerCode: string | null): void {
    this.highlightedRetailer.set(retailerCode ? retailerCode.toUpperCase() : null);
  }

  onChartMouseMove(event: MouseEvent): void {
    this.updateHoveredFromClientX(event.clientX, event.currentTarget as Element | null);
  }

  onChartTouchMove(event: TouchEvent): void {
    const touch = event.touches[0];
    if (!touch) return;
    this.updateHoveredFromClientX(touch.clientX, event.currentTarget as Element | null);
  }

  onChartPointerLeave(): void {
    this.hoveredTs.set(null);
  }

  onPointFocus(ts: number): void {
    this.hoveredTs.set(ts);
  }

  onPointBlur(): void {
    this.hoveredTs.set(null);
  }

  isPointSnapped(ts: number): boolean {
    return this.activeSnapshot()?.ts === ts;
  }

  getStoreBadgeClass(storeCode?: string): string {
    const code = storeCode?.toUpperCase() || '';
    if (code.includes('MYTEK')) return 'store-mytek';
    if (code.includes('TUNISIANET')) return 'store-tunisianet';
    if (code.includes('SPACENET')) return 'store-spacenet';
    return 'store-generic';
  }

  formatDate(dateStr?: string): string {
    if (!dateStr) return '';
    const date = new Date(dateStr);
    if (Number.isNaN(date.getTime())) return '';
    return date.toLocaleDateString('fr-TN', {
      day: '2-digit',
      month: 'short',
      year: 'numeric',
      hour: '2-digit',
      minute: '2-digit'
    });
  }

  formatDeltaPct(pct: number): string {
    const abs = Math.abs(pct).toFixed(1).replace(/\.0$/, '');
    if (pct < -0.05) return `▼ -${abs}%`;
    if (pct > 0.05) return `▲ +${abs}%`;
    return '0%';
  }

  private updateHoveredFromClientX(clientX: number, target: Element | null): void {
    const data = this.chartData();
    if (!data.hasData || data.visibleSeriesCount === 0 || !target) {
      return;
    }

    const rect = target.getBoundingClientRect();
    if (!rect || rect.width <= 0) {
      return;
    }

    const ratio = Math.min(1, Math.max(0, (clientX - rect.left) / rect.width));
    const tsSpan = data.maxTs - data.minTs;
    const targetTs = tsSpan === 0 ? data.minTs : data.minTs + ratio * tsSpan;
    this.hoveredTs.set(targetTs);
  }
}
