import {
  ChangeDetectionStrategy,
  Component,
  DestroyRef,
  OnDestroy,
  OnInit,
  computed,
  effect,
  inject,
  signal
} from '@angular/core';
import { CommonModule } from '@angular/common';
import { ActivatedRoute, Router, RouterModule } from '@angular/router';
import { Meta, Title } from '@angular/platform-browser';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { combineLatest } from 'rxjs';
import { NavBarComponent } from '../../shared/nav-bar-component/nav-bar-component';
import { FooterComponent } from '../../shared/footer-component/footer-component';
import { NotificationService } from '../../../1_Services/notification.service';
import {
  PriceChartData,
  ProductBLLService,
  ProductSpecEntry,
  buildPriceChartGeometry,
  buildProductDetailUrl,
  normalizeHistoryDays,
  parseProductIdParam,
  parseSpecifications
} from '../../../4_BLL/product-bll.service';
import { PriceHistoryDto, ProductComparisonDto, RetailerOfferDto } from '../../../2_Models/products/product-comparison.model';

const DEFAULT_PAGE_TITLE = 'TechScannerTN - Tech & ISP Price Comparator in Tunisia';

@Component({
  selector: 'app-product-detail',
  standalone: true,
  imports: [CommonModule, RouterModule, NavBarComponent, FooterComponent],
  templateUrl: './product-detail.component.html',
  styleUrl: './product-detail.component.css',
  changeDetection: ChangeDetectionStrategy.OnPush
})
export class ProductDetailComponent implements OnInit, OnDestroy {
  readonly bll = inject(ProductBLLService);
  private readonly route = inject(ActivatedRoute);
  private readonly router = inject(Router);
  private readonly titleService = inject(Title);
  private readonly metaService = inject(Meta);
  private readonly notificationService = inject(NotificationService);
  private readonly destroyRef = inject(DestroyRef);

  readonly historyPresets: readonly number[] = [7, 30, 90, 365];

  readonly activeProductId = signal<number | null>(null);
  readonly linkCopied = signal<boolean>(false);
  readonly skuCopied = signal<boolean>(false);
  readonly canNativeShare = typeof navigator !== 'undefined' && typeof navigator.share === 'function';

  private copyResetTimer: ReturnType<typeof setTimeout> | null = null;
  private skuResetTimer: ReturnType<typeof setTimeout> | null = null;
  private loadedProductId: number | null = null;
  private loadedDays: number | null = null;

  readonly product = this.bll.detailProduct;

  readonly heroImageUrl = computed<string | null>(() => {
    const p = this.product();
    if (!p) return null;
    return p.primaryImageUrl || p.offers.find(o => !!o.imageUrl)?.imageUrl || null;
  });

  readonly primaryOffer = computed<RetailerOfferDto | null>(() => {
    const p = this.product();
    if (!p || p.offers.length === 0) return null;
    return (
      p.offers.find(o => o.isCheapest && o.isInStock)
      || p.offers.find(o => o.isInStock)
      || p.offers.find(o => o.isCheapest)
      || p.offers[0]
    );
  });

  readonly inStockCount = computed<number>(() => {
    const p = this.product();
    return p ? p.offers.filter(o => o.isInStock).length : 0;
  });

  readonly shareableUrl = computed<string>(() => {
    const id = this.activeProductId();
    if (!id) return '';
    const origin = typeof window !== 'undefined' ? window.location.origin : 'https://techscanner.tn';
    return buildProductDetailUrl(origin, id, this.bll.detailHistoryDays(), this.product()?.title);
  });

  readonly chartData = computed<PriceChartData>(() =>
    buildPriceChartGeometry(this.bll.detailPriceHistory(), this.bll.detailHistoryDays())
  );

  readonly chronologicalHistory = computed<PriceHistoryDto[]>(() =>
    [...this.bll.detailPriceHistory()].sort(
      (a, b) => new Date(b.recordedAt).getTime() - new Date(a.recordedAt).getTime()
    )
  );

  readonly parsedSpecs = computed<ProductSpecEntry[]>(() =>
    parseSpecifications(this.product()?.specifications)
  );

  constructor() {
    effect(() => {
      const p = this.bll.detailProduct();
      const notFound = this.bll.detailNotFound();

      if (p) {
        const priceStr = p.cheapestPrice > 0 ? ` — ${p.cheapestPrice.toFixed(3)} DT` : '';
        this.titleService.setTitle(`${p.title}${priceStr} | TechScannerTN`);
        const storePart = p.cheapestRetailerName ? ` at ${p.cheapestRetailerName}` : '';
        this.metaService.updateTag({
          name: 'description',
          content: `Compare ${p.title} across ${p.offersCount} Tunisian tech retailers. Lowest price ${p.cheapestPrice.toFixed(3)} TND${storePart}.`
        });
      } else if (notFound) {
        this.titleService.setTitle('Product Not Found | TechScannerTN');
      }
    });
  }

  ngOnInit(): void {
    combineLatest([this.route.paramMap, this.route.queryParamMap])
      .pipe(takeUntilDestroyed(this.destroyRef))
      .subscribe(([params, queryParams]) => {
        const parsedId = parseProductIdParam(params.get('id'));
        const days = normalizeHistoryDays(queryParams.get('days'), 30);

        this.activeProductId.set(parsedId);

        if (parsedId === null) {
          this.loadedProductId = null;
          this.loadedDays = days;
          this.bll.loadProductDetail(-1, days);
          return;
        }

        if (this.loadedProductId !== parsedId) {
          this.loadedProductId = parsedId;
          this.loadedDays = days;
          this.bll.loadProductDetail(parsedId, days);
        } else if (this.loadedDays !== days) {
          this.loadedDays = days;
          this.bll.loadDetailPriceHistory(parsedId, days);
        }
      });
  }

  ngOnDestroy(): void {
    if (this.copyResetTimer) {
      clearTimeout(this.copyResetTimer);
    }
    if (this.skuResetTimer) {
      clearTimeout(this.skuResetTimer);
    }
    this.titleService.setTitle(DEFAULT_PAGE_TITLE);
    this.bll.clearProductDetail();
  }

  onSelectHistoryDays(days: number): void {
    const id = this.activeProductId();
    const normalized = normalizeHistoryDays(days, 30);
    if (!id) return;

    this.loadedDays = normalized;
    this.bll.loadDetailPriceHistory(id, normalized);

    this.router.navigate([], {
      relativeTo: this.route,
      queryParams: { days: normalized === 30 ? null : normalized },
      queryParamsHandling: 'merge',
      replaceUrl: true
    });
  }

  onRetry(): void {
    const id = this.activeProductId();
    if (id) {
      this.bll.loadProductDetail(id, this.bll.detailHistoryDays());
    }
  }

  async onCopyShareLink(): Promise<void> {
    const url = this.shareableUrl() || (typeof window !== 'undefined' ? window.location.href : '');
    if (!url) return;

    const copied = await this.writeClipboard(url);
    if (copied) {
      this.linkCopied.set(true);
      if (this.copyResetTimer) clearTimeout(this.copyResetTimer);
      this.copyResetTimer = setTimeout(() => this.linkCopied.set(false), 2500);
      this.notificationService.showSuccessToast('Deep link copied — ready to share or bookmark.', 'Link Copied');
    } else {
      this.notificationService.showWarningToast('Copy the URL directly from your browser address bar.', 'Clipboard Unavailable');
    }
  }

  async onCopySku(sku: string): Promise<void> {
    const copied = await this.writeClipboard(sku);
    if (copied) {
      this.skuCopied.set(true);
      if (this.skuResetTimer) clearTimeout(this.skuResetTimer);
      this.skuResetTimer = setTimeout(() => this.skuCopied.set(false), 2000);
      this.notificationService.showInfoToast(`SKU ${sku} copied.`, 'SKU Copied');
    }
  }

  async onNativeShare(product: ProductComparisonDto): Promise<void> {
    if (!this.canNativeShare) {
      await this.onCopyShareLink();
      return;
    }

    const url = this.shareableUrl();
    try {
      await navigator.share({
        title: `${product.title} — ${product.cheapestPrice.toFixed(3)} DT`,
        text: `Compare ${product.title} across ${product.offersCount} Tunisian retailers on TechScannerTN.`,
        url
      });
    } catch {
      // User cancelled native share sheet; no error toast required
    }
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

  private async writeClipboard(text: string): Promise<boolean> {
    try {
      if (typeof navigator !== 'undefined' && navigator.clipboard?.writeText) {
        await navigator.clipboard.writeText(text);
        return true;
      }
    } catch {
      // Fallback below
    }

    if (typeof document === 'undefined') {
      return false;
    }

    try {
      const textarea = document.createElement('textarea');
      textarea.value = text;
      textarea.style.position = 'fixed';
      textarea.style.opacity = '0';
      document.body.appendChild(textarea);
      textarea.select();
      const ok = document.execCommand('copy');
      document.body.removeChild(textarea);
      return ok;
    } catch {
      return false;
    }
  }
}
