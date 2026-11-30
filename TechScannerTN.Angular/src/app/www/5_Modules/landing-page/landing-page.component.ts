import { Component, OnInit, inject, signal, computed, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { RouterModule } from '@angular/router';
import { BaseComponent } from '../shared/base-component/base-component';
import { NavBarComponent } from '../shared/nav-bar-component/nav-bar-component';
import { FooterComponent } from '../shared/footer-component/footer-component';
import { ProductBLLService } from '../../4_BLL/product-bll.service';
import { ProductComparisonDto, RetailerOfferDto } from '../../2_Models/products/product-comparison.model';
import { IspPlanDto } from '../../2_Models/providers/internet-provider.model';

type DealFilterTab = 'all' | 'multi-store' | 'all-time-low';

@Component({
  selector: 'app-landing-page',
  standalone: true,
  imports: [CommonModule, FormsModule, RouterModule, NavBarComponent, FooterComponent],
  templateUrl: './landing-page.component.html',
  styleUrl: './landing-page.component.css',
  changeDetection: ChangeDetectionStrategy.OnPush
})
export class LandingPageComponent extends BaseComponent implements OnInit {
  readonly productBll = inject(ProductBLLService);
  readonly isAuth = computed<boolean>(() => this.userService.isAuthenticated());

  readonly heroSearchQuery = signal<string>('');
  readonly activeDealTab = signal<DealFilterTab>('all');

  readonly marketOverview = this.productBll.marketOverview;
  readonly ispPlans = computed<IspPlanDto[]>(() => this.productBll.ispPlans().slice(0, 4));
  readonly ispProviderCount = this.productBll.ispProviderCount;

  readonly retailerCodesLabel = computed<string>(() => {
    const stats = this.marketOverview()?.retailerStats ?? [];
    if (stats.length === 0) {
      return 'MYTEK · TUNISIANET · SPACENET';
    }
    return stats.map(s => s.retailerCode.toUpperCase()).join(' · ');
  });

  readonly ispProviderNamesLabel = computed<string>(() => {
    const names = [...new Set(this.productBll.ispPlans().map(p => p.providerName.toUpperCase()).filter(Boolean))];
    return names.length > 0 ? names.join(' · ') : 'TUNISIAN ISP TELECOM FEED';
  });

  readonly filteredDeals = computed<ProductComparisonDto[]>(() => {
    const tab = this.activeDealTab();
    const deals = this.productBll.featuredDeals();

    let filtered = deals;
    if (tab === 'multi-store') {
      filtered = deals.filter(d => d.offersCount > 1);
    } else if (tab === 'all-time-low') {
      filtered = deals.filter(d => d.isAtHistoricalLow);
    }

    return filtered.slice(0, 4);
  });

  readonly canonicalTapeItems = computed<ProductComparisonDto[]>(() => {
    const drops = this.productBll.priceDrops();
    const source = drops.length > 0 ? drops : this.productBll.featuredDeals();
    return source.slice(0, 6);
  });

  ngOnInit(): void {
    this.productBll.loadLandingData();
  }

  setDealTab(tab: DealFilterTab): void {
    this.activeDealTab.set(tab);
  }

  onHeroSearch(): void {
    const query = this.heroSearchQuery().trim();
    this.router.navigate(['/products'], query ? { queryParams: { q: query } } : undefined);
  }

  getDealBadgeText(product: ProductComparisonDto): string {
    if (product.maxSavingsAmount > 0) {
      return `SAVE ${Math.round(product.maxSavingsAmount)} TND`;
    }
    const cheapest = product.offers.find(o => o.isCheapest) || product.offers[0];
    if (cheapest && cheapest.discountPercentage > 0) {
      return `-${Math.round(cheapest.discountPercentage)}% OFF`;
    }
    if (product.isAtHistoricalLow) {
      return 'ALL-TIME LOW';
    }
    return `${product.offersCount} ${product.offersCount === 1 ? 'OFFER' : 'OFFERS'}`;
  }

  getOfferDeltaText(offer: RetailerOfferDto): string {
    if (offer.isCheapest) {
      return 'LOWEST';
    }
    return `+${Math.round(offer.differenceVsCheapest)}`;
  }

  getSparklinePoints(productId: number): string {
    return this.productBll.sparklineByProductId()[productId] || '2,12 94,12';
  }
}
