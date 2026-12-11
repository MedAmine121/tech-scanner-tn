import { Component, DestroyRef, OnInit, inject, ChangeDetectionStrategy, signal, computed } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, ParamMap, Router, RouterModule } from '@angular/router';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { NavBarComponent } from '../../shared/nav-bar-component/nav-bar-component';
import { FooterComponent } from '../../shared/footer-component/footer-component';
import { PriceHistoryChartComponent } from '../price-history-chart/price-history-chart.component';
import { ProductBLLService, normalizePriceRange } from '../../../4_BLL/product-bll.service';
import { ProductComparisonDto, RetailerOfferDto } from '../../../2_Models/products/product-comparison.model';

function parseOptionalInt(raw: string | null): number | null {
  if (!raw) return null;
  const parsed = Number.parseInt(raw, 10);
  return Number.isFinite(parsed) ? parsed : null;
}

function parseOptionalFloat(raw: string | null): number | null {
  if (!raw) return null;
  const parsed = Number.parseFloat(raw);
  return Number.isFinite(parsed) && parsed >= 0 ? parsed : null;
}

@Component({
  selector: 'app-products-list',
  standalone: true,
  imports: [CommonModule, FormsModule, RouterModule, NavBarComponent, FooterComponent, PriceHistoryChartComponent],
  templateUrl: './products-list.component.html',
  styleUrl: './products-list.component.css',
  changeDetection: ChangeDetectionStrategy.OnPush
})
export class ProductsListComponent implements OnInit {
  readonly bll = inject(ProductBLLService);
  private readonly route = inject(ActivatedRoute);
  private readonly router = inject(Router);
  private readonly destroyRef = inject(DestroyRef);
  private hasInitializedFromRoute = false;

  readonly searchInput = signal<string>('');
  readonly minPriceInput = signal<number | null>(null);
  readonly maxPriceInput = signal<number | null>(null);

  readonly selectedCategoryKey = computed<string>(() => {
    const id = this.bll.selectedCategoryId();
    if (id !== null) return `id:${id}`;
    const name = this.bll.selectedCategoryName();
    return name ? `name:${name}` : '';
  });

  readonly selectedCategoryLabel = computed<string | null>(() => {
    const id = this.bll.selectedCategoryId();
    if (id !== null) {
      return this.bll.filterOptions()?.categories.find(c => c.id === id)?.name ?? `#${id}`;
    }
    return this.bll.selectedCategoryName();
  });

  readonly selectedBrandLabel = computed<string | null>(() => {
    const id = this.bll.selectedBrandId();
    if (id === null) return null;
    return this.bll.filterOptions()?.brands.find(b => b.id === id)?.name ?? `#${id}`;
  });

  readonly hasActiveFilters = computed<boolean>(() =>
    !!this.bll.searchTerm()
    || this.bll.selectedRetailerId() !== null
    || this.bll.selectedBrandId() !== null
    || this.bll.selectedCategoryId() !== null
    || !!this.bll.selectedCategoryName()
    || this.bll.minPrice() !== null
    || this.bll.maxPrice() !== null
    || this.bll.onlyInStock()
    || this.bll.onlyHistoricalLows()
  );

  ngOnInit(): void {
    this.bll.loadFilterOptions();
    this.bll.loadMarketOverview();

    this.route.queryParamMap
      .pipe(takeUntilDestroyed(this.destroyRef))
      .subscribe(params => this.applyRouteQueryParams(params));
  }

  onSearchSubmit(): void {
    this.bll.setSearch(this.searchInput().trim());
    this.syncQueryParamsToUrl();
  }

  onSearchClear(): void {
    this.searchInput.set('');
    this.bll.setSearch('');
    this.syncQueryParamsToUrl();
  }

  onRetailerFilter(retailerId: number | null): void {
    this.bll.setRetailer(retailerId);
    this.syncQueryParamsToUrl();
  }

  onBrandChange(event: Event): void {
    const select = event.target as HTMLSelectElement;
    const brandId = parseOptionalInt(select.value);
    this.bll.setBrand(brandId);
    this.syncQueryParamsToUrl();
  }

  onClearBrand(): void {
    this.bll.setBrand(null);
    this.syncQueryParamsToUrl();
  }

  onCategoryChange(event: Event): void {
    const select = event.target as HTMLSelectElement;
    const value = select.value;

    if (!value) {
      this.bll.setCategory(null, null);
    } else if (value.startsWith('id:')) {
      const id = parseOptionalInt(value.slice(3));
      const matched = this.bll.filterOptions()?.categories.find(c => c.id === id);
      this.bll.setCategory(id, matched?.name ?? null);
    } else if (value.startsWith('name:')) {
      this.bll.setCategory(null, value.slice(5));
    }

    this.syncQueryParamsToUrl();
  }

  onClearCategory(): void {
    this.bll.setCategory(null, null);
    this.syncQueryParamsToUrl();
  }

  onSortChange(event: Event): void {
    const select = event.target as HTMLSelectElement;
    this.bll.setSortBy(select.value);
    this.syncQueryParamsToUrl();
  }

  onToggleHistoricalLows(): void {
    this.bll.toggleHistoricalLows();
    this.syncQueryParamsToUrl();
  }

  onToggleInStock(): void {
    this.bll.toggleInStock();
    this.syncQueryParamsToUrl();
  }

  onApplyPriceFilter(): void {
    const normalized = normalizePriceRange(this.minPriceInput(), this.maxPriceInput());
    this.minPriceInput.set(normalized.minPrice);
    this.maxPriceInput.set(normalized.maxPrice);
    this.bll.setPriceRange(normalized.minPrice, normalized.maxPrice);
    this.syncQueryParamsToUrl();
  }

  onClearPriceFilter(): void {
    this.minPriceInput.set(null);
    this.maxPriceInput.set(null);
    this.bll.setPriceRange(null, null);
    this.syncQueryParamsToUrl();
  }

  onResetAllFilters(): void {
    this.searchInput.set('');
    this.minPriceInput.set(null);
    this.maxPriceInput.set(null);
    this.bll.resetFilters();
    this.syncQueryParamsToUrl();
  }

  onPageChange(targetPage: number): void {
    if (targetPage >= 1 && targetPage <= this.bll.totalPages()) {
      this.bll.loadProducts(targetPage);
      this.syncQueryParamsToUrl();
      window.scrollTo({ top: 300, behavior: 'smooth' });
    }
  }

  onSelectModalHistoryDays(days: number): void {
    const selected = this.bll.selectedProduct();
    if (!selected) return;
    this.bll.loadPriceHistory(selected.id, days);
  }

  private applyRouteQueryParams(params: ParamMap): void {
    const searchTerm = params.get('q')?.trim() ?? '';
    const brandId = parseOptionalInt(params.get('brandId'));
    const categoryId = parseOptionalInt(params.get('categoryId'));
    const categoryName = categoryId === null ? (params.get('category')?.trim() || null) : null;
    const retailerId = parseOptionalInt(params.get('retailerId'));
    const normalizedPrice = normalizePriceRange(
      parseOptionalFloat(params.get('minPrice')),
      parseOptionalFloat(params.get('maxPrice'))
    );
    const onlyInStock = params.get('inStock') === 'true';
    const onlyHistoricalLows = params.get('low') === 'true';
    const sortBy = params.get('sort')?.trim() || 'cheapest';
    const page = Math.max(1, parseOptionalInt(params.get('page')) ?? 1);

    const isSameState = this.hasInitializedFromRoute
      && this.bll.searchTerm() === searchTerm
      && this.bll.selectedBrandId() === brandId
      && this.bll.selectedCategoryId() === categoryId
      && (categoryId !== null || this.bll.selectedCategoryName() === categoryName)
      && this.bll.selectedRetailerId() === retailerId
      && this.bll.minPrice() === normalizedPrice.minPrice
      && this.bll.maxPrice() === normalizedPrice.maxPrice
      && this.bll.onlyInStock() === onlyInStock
      && this.bll.onlyHistoricalLows() === onlyHistoricalLows
      && this.bll.sortBy() === sortBy
      && this.bll.page() === page;

    if (isSameState) {
      return;
    }

    this.hasInitializedFromRoute = true;
    this.searchInput.set(searchTerm);
    this.minPriceInput.set(normalizedPrice.minPrice);
    this.maxPriceInput.set(normalizedPrice.maxPrice);

    this.bll.applyFiltersState({
      searchTerm,
      brandId,
      categoryId,
      categoryName,
      retailerId,
      minPrice: normalizedPrice.minPrice,
      maxPrice: normalizedPrice.maxPrice,
      onlyInStock,
      onlyHistoricalLows,
      sortBy,
      page
    });
  }

  private syncQueryParamsToUrl(): void {
    const queryParams: Record<string, string | number | null> = {
      q: this.bll.searchTerm() || null,
      brandId: this.bll.selectedBrandId(),
      categoryId: this.bll.selectedCategoryId(),
      category: this.bll.selectedCategoryId() === null ? (this.bll.selectedCategoryName() || null) : null,
      retailerId: this.bll.selectedRetailerId(),
      minPrice: this.bll.minPrice(),
      maxPrice: this.bll.maxPrice(),
      inStock: this.bll.onlyInStock() ? 'true' : null,
      low: this.bll.onlyHistoricalLows() ? 'true' : null,
      sort: this.bll.sortBy() !== 'cheapest' ? this.bll.sortBy() : null,
      page: this.bll.page() > 1 ? this.bll.page() : null
    };

    this.router.navigate([], {
      relativeTo: this.route,
      queryParams,
      replaceUrl: true
    });
  }

  getStoreBadgeClass(storeCode?: string): string {
    const code = storeCode?.toUpperCase() || '';
    if (code.includes('MYTEK')) return 'store-mytek';
    if (code.includes('TUNISIANET')) return 'store-tunisianet';
    if (code.includes('SPACENET')) return 'store-spacenet';
    return 'store-generic';
  }

  getStoreDisplayName(code?: string): string {
    const c = code?.toUpperCase() || '';
    if (c.includes('MYTEK')) return 'MyTek';
    if (c.includes('TUNISIANET')) return 'TunisiaNet';
    if (c.includes('SPACENET')) return 'SpaceNet';
    return code || 'Store';
  }

  getLowestOffer(product: ProductComparisonDto): RetailerOfferDto | undefined {
    return product.offers.find(o => o.isCheapest) || product.offers[0];
  }

  formatDate(dateStr?: string): string {
    if (!dateStr) return '';
    const date = new Date(dateStr);
    return date.toLocaleDateString('fr-TN', { day: '2-digit', month: 'short', hour: '2-digit', minute: '2-digit' });
  }
}

