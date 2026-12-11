import '@angular/compiler';
import { describe, it, expect, vi } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { PriceHistoryChartComponent } from './price-history-chart.component';
import { PriceHistoryDto } from '../../../2_Models/products/product-comparison.model';

function daysAgoIso(days: number): string {
  return new Date(Date.now() - days * 24 * 60 * 60 * 1000).toISOString();
}

const multiRetailerHistory: PriceHistoryDto[] = [
  {
    id: 1,
    retailerId: 1,
    retailerName: 'MyTek',
    retailerCode: 'MYTEK',
    regularPrice: 1600,
    finalPrice: 1520,
    isInStock: true,
    recordedAt: daysAgoIso(20)
  },
  {
    id: 2,
    retailerId: 1,
    retailerName: 'MyTek',
    retailerCode: 'MYTEK',
    regularPrice: 1600,
    finalPrice: 1440,
    isInStock: true,
    recordedAt: daysAgoIso(4)
  },
  {
    id: 3,
    retailerId: 2,
    retailerName: 'TunisiaNet',
    retailerCode: 'TUNISIANET',
    regularPrice: 1550,
    finalPrice: 1490,
    isInStock: true,
    recordedAt: daysAgoIso(15)
  },
  {
    id: 4,
    retailerId: 3,
    retailerName: 'SpaceNet',
    retailerCode: 'SPACENET',
    regularPrice: 1580,
    finalPrice: 1510,
    isInStock: false,
    recordedAt: daysAgoIso(8)
  }
];

describe('PriceHistoryChartComponent', () => {
  it('renders timeframe selector buttons, highlights active preset, and emits timeframeChange', () => {
    TestBed.configureTestingModule({
      imports: [PriceHistoryChartComponent]
    });

    const fixture = TestBed.createComponent(PriceHistoryChartComponent);
    fixture.componentRef.setInput('history', multiRetailerHistory);
    fixture.componentRef.setInput('selectedDays', 30);
    fixture.detectChanges();

    const emitSpy = vi.fn();
    fixture.componentInstance.timeframeChange.subscribe(emitSpy);

    const buttons = Array.from(
      fixture.nativeElement.querySelectorAll('.phc-tab-btn')
    ) as HTMLButtonElement[];
    expect(buttons.map(b => b.textContent?.trim())).toEqual(['[7D]', '[30D]', '[90D]', '[6M]', '[1Y]']);

    const activeBtn = buttons.find(b => b.classList.contains('active'));
    expect(activeBtn?.textContent?.trim()).toBe('[30D]');

    buttons[3].click(); // [6M] -> 180 days
    expect(emitSpy).toHaveBeenCalledWith(180);

    fixture.destroy();
  });

  it('renders separate SVG series and legend pills for MYTEK, TUNISIANET, and SPACENET', () => {
    TestBed.configureTestingModule({
      imports: [PriceHistoryChartComponent]
    });

    const fixture = TestBed.createComponent(PriceHistoryChartComponent);
    fixture.componentRef.setInput('history', multiRetailerHistory);
    fixture.componentRef.setInput('selectedDays', 30);
    fixture.detectChanges();

    const groups = Array.from(
      fixture.nativeElement.querySelectorAll('g.phc-series-group')
    ) as SVGGElement[];
    expect(groups.map(g => g.getAttribute('data-retailer'))).toEqual(['MYTEK', 'TUNISIANET', 'SPACENET']);

    const pills = Array.from(
      fixture.nativeElement.querySelectorAll('.phc-legend-pill')
    ) as HTMLButtonElement[];
    expect(pills).toHaveLength(3);
    expect(pills.map(p => p.getAttribute('aria-pressed'))).toEqual(['true', 'true', 'true']);

    fixture.destroy();
  });

  it('toggles retailer visibility on legend pill click and restores all via [SHOW_ALL]', () => {
    TestBed.configureTestingModule({
      imports: [PriceHistoryChartComponent]
    });

    const fixture = TestBed.createComponent(PriceHistoryChartComponent);
    fixture.componentRef.setInput('history', multiRetailerHistory);
    fixture.componentRef.setInput('selectedDays', 30);
    fixture.detectChanges();

    const getPills = () =>
      Array.from(fixture.nativeElement.querySelectorAll('.phc-legend-pill')) as HTMLButtonElement[];

    getPills()[0].click(); // Hide MYTEK
    fixture.detectChanges();

    expect(getPills()[0].getAttribute('aria-pressed')).toBe('false');
    expect(getPills()[0].classList.contains('hidden-series')).toBe(true);
    expect(fixture.nativeElement.querySelectorAll('g.phc-series-group')).toHaveLength(2);

    const resetBtn = fixture.nativeElement.querySelector('.phc-reset-btn') as HTMLButtonElement;
    expect(resetBtn).not.toBeNull();
    resetBtn.click();
    fixture.detectChanges();

    expect(getPills()[0].getAttribute('aria-pressed')).toBe('true');
    expect(fixture.nativeElement.querySelectorAll('g.phc-series-group')).toHaveLength(3);
    expect(fixture.nativeElement.querySelector('.phc-reset-btn')).toBeNull();

    fixture.destroy();
  });

  it('switches between STEP and LINE plot modes', () => {
    TestBed.configureTestingModule({
      imports: [PriceHistoryChartComponent]
    });

    const fixture = TestBed.createComponent(PriceHistoryChartComponent);
    fixture.componentRef.setInput('history', multiRetailerHistory);
    fixture.componentRef.setInput('selectedDays', 30);
    fixture.detectChanges();

    const mytekPathBefore = fixture.nativeElement
      .querySelector('g[data-retailer="MYTEK"] path.phc-series-path')
      ?.getAttribute('d');
    expect(mytekPathBefore).toContain('H ');

    const modeButtons = Array.from(
      fixture.nativeElement.querySelectorAll('.phc-ctrl-btn')
    ) as HTMLButtonElement[];
    modeButtons[1].click(); // [LINE]
    fixture.detectChanges();

    const mytekPathAfter = fixture.nativeElement
      .querySelector('g[data-retailer="MYTEK"] path.phc-series-path')
      ?.getAttribute('d');
    expect(mytekPathAfter).toContain('L ');

    fixture.destroy();
  });

  it('shows interactive multi-retailer tooltip on point focus and clears on pointer leave', () => {
    TestBed.configureTestingModule({
      imports: [PriceHistoryChartComponent]
    });

    const fixture = TestBed.createComponent(PriceHistoryChartComponent);
    fixture.componentRef.setInput('history', multiRetailerHistory);
    fixture.componentRef.setInput('selectedDays', 30);
    fixture.detectChanges();

    const dots = Array.from(
      fixture.nativeElement.querySelectorAll('circle.phc-point-dot')
    ) as SVGCircleElement[];
    expect(dots.length).toBeGreaterThan(0);

    // Focus the latest MyTek dot (4 days ago, after TunisiaNet and SpaceNet points)
    const mytekDots = Array.from(
      fixture.nativeElement.querySelectorAll('g[data-retailer="MYTEK"] circle.phc-point-dot')
    ) as SVGCircleElement[];
    mytekDots[1].dispatchEvent(new FocusEvent('focus'));
    fixture.detectChanges();

    const tooltip = fixture.nativeElement.querySelector('.phc-tooltip') as HTMLElement;
    expect(tooltip).not.toBeNull();
    expect(tooltip.textContent).toContain('MyTek');
    expect(tooltip.textContent).toContain('TunisiaNet');
    expect(tooltip.textContent).toContain('SpaceNet');
    expect(tooltip.textContent).toContain('LOW');

    const hitArea = fixture.nativeElement.querySelector('.phc-hit-area') as SVGRectElement;
    hitArea.dispatchEvent(new MouseEvent('mouseleave'));
    fixture.detectChanges();

    expect(fixture.nativeElement.querySelector('.phc-tooltip')).toBeNull();

    fixture.destroy();
  });

  it('renders loading and empty states cleanly', () => {
    TestBed.configureTestingModule({
      imports: [PriceHistoryChartComponent]
    });

    const fixture = TestBed.createComponent(PriceHistoryChartComponent);
    fixture.componentRef.setInput('history', []);
    fixture.componentRef.setInput('selectedDays', 90);
    fixture.componentRef.setInput('loading', true);
    fixture.detectChanges();

    expect(fixture.nativeElement.querySelector('.phc-empty-box')?.textContent).toContain(
      'SYNCING 90-DAY PRICE TELEMETRY'
    );

    fixture.componentRef.setInput('loading', false);
    fixture.detectChanges();

    expect(fixture.nativeElement.querySelector('.phc-empty-box')?.textContent).toContain(
      'NO HISTORICAL PRICE CHANGES RECORDED IN THE LAST 90 DAYS'
    );

    fixture.destroy();
  });
});
