import { Component, OnInit, HostListener, signal, computed, inject, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { RouterModule } from '@angular/router';
import { BaseComponent } from '../base-component/base-component';
import { ProductBLLService, TickerItem, buildTickerItems } from '../../../4_BLL/product-bll.service';

@Component({
  selector: 'app-nav-bar',
  standalone: true,
  imports: [CommonModule, RouterModule],
  templateUrl: './nav-bar-component.html',
  styleUrl: './nav-bar-component.css',
  changeDetection: ChangeDetectionStrategy.OnPush
})
export class NavBarComponent extends BaseComponent implements OnInit {
  private readonly productBll = inject(ProductBLLService);

  readonly isMenuOpen = signal<boolean>(false);
  readonly showUserDropdown = signal<boolean>(false);

  readonly isAuth = computed<boolean>(() => this.userService.isAuthenticated());
  readonly isAdmin = computed<boolean>(() => this.userService.user()?.role === 1);
  readonly currentUser = computed(() => this.userService.user());
  readonly userDisplayName = computed<string>(() => this.userService.userDisplayName());
  readonly userInitials = computed<string>(() => this.userService.userInitials());

  readonly isTickerLoading = computed<boolean>(
    () => this.productBll.loadingPriceDrops() || this.productBll.loadingFeaturedDeals()
  );

  readonly tickerItems = computed<TickerItem[]>(() => {
    const drops = this.productBll.priceDrops();
    const source = drops.length > 0 ? drops : this.productBll.featuredDeals();
    return buildTickerItems(source).slice(0, 12);
  });

  readonly tickerLoopItems = computed<TickerItem[]>(() => {
    const items = this.tickerItems();
    return items.length > 0 ? [...items, ...items] : [];
  });

  ngOnInit(): void {
    if (this.isAuth() && !this.currentUser()) {
      this.userService.fetchCurrentUser();
    }
    this.productBll.loadPriceDrops(12);
    this.productBll.loadFeaturedDeals(12);
  }

  toggleMenu(): void {
    this.isMenuOpen.update(v => !v);
  }

  toggleUserDropdown(event: Event): void {
    event.stopPropagation();
    this.showUserDropdown.update(v => !v);
  }

  closeUserDropdown(): void {
    this.showUserDropdown.set(false);
  }

  @HostListener('document:click')
  onDocumentClick(): void {
    this.closeUserDropdown();
  }

  onLogout(): void {
    this.closeUserDropdown();
    this.redirectTo(['/logout']);
  }
}
