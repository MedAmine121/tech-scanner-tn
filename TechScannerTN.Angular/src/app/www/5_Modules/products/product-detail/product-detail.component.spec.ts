import '@angular/compiler';
import { describe, it, expect, beforeEach, vi } from 'vitest';
import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, Router, convertToParamMap, provideRouter } from '@angular/router';
import { Meta, Title } from '@angular/platform-browser';
import { BehaviorSubject, of, throwError } from 'rxjs';
import { ProductDetailComponent } from './product-detail.component';
import { ProductDALService } from '../../../3_DAL/product-dal.service';
import { ProviderDALService } from '../../../3_DAL/provider-dal.service';
import { NotificationService } from '../../../1_Services/notification.service';
import { UserService } from '../../../1_Services/user.service';
import { ProductComparisonDto, PriceHistoryDto } from '../../../2_Models/products/product-comparison.model';
import { ProductBLLService } from '../../../4_BLL/product-bll.service';

const sampleProduct: ProductComparisonDto = {
  id: 42,
  title: 'Lenovo IdeaPad Slim 3 15IAU7',
  normalizedSku: '82RK009CFE',
  ean: '196800123456',
  brandName: 'Lenovo',
  categoryName: 'Laptops',
  primaryImageUrl: 'https://example.com/ideapad.jpg',
  description: '15.6 inch FHD Intel Core i5 laptop',
  specifications: '{"CPU":"Core i5-1235U","RAM":"8 GB"}',
  cheapestPrice: 1450,
  highestPrice: 1620,
  cheapestRetailerName: 'MyTek',
  cheapestRetailerId: 1,
  historicalLowPrice: 1450,
  historicalHighPrice: 1700,
  isAtHistoricalLow: true,
  offersCount: 2,
  maxSavingsAmount: 170,
  maxSavingsPercentage: 10.49,
  offers: [
    {
      listingId: 100,
      retailerId: 1,
      retailerCode: 'MYTEK',
      retailerName: 'MyTek',
      retailerSku: '82RK009CFE',
      title: 'Lenovo IdeaPad Slim 3',
      productUrl: 'https://www.mytek.tn/ideapad',
      regularPrice: 1550,
      finalPrice: 1450,
      discountPercentage: 6.45,
      isInStock: true,
      isCheapest: true,
      differenceVsCheapest: 0,
      differencePercentage: 0,
      lastScrapedAt: '2026-12-08T10:00:00Z'
    },
    {
      listingId: 101,
      retailerId: 2,
      retailerCode: 'TUNISIANET',
      retailerName: 'TunisiaNet',
      retailerSku: '82RK009CFE',
      title: 'Lenovo IdeaPad Slim 3',
      productUrl: 'https://www.tunisianet.com.tn/ideapad',
      regularPrice: 1620,
      finalPrice: 1620,
      discountPercentage: 0,
      isInStock: true,
      isCheapest: false,
      differenceVsCheapest: 170,
      differencePercentage: 11.72,
      lastScrapedAt: '2026-12-08T10:00:00Z'
    }
  ]
};

const sampleHistory: PriceHistoryDto[] = [
  {
    id: 1,
    retailerId: 1,
    retailerName: 'MyTek',
    retailerCode: 'MYTEK',
    regularPrice: 1550,
    finalPrice: 1500,
    isInStock: true,
    recordedAt: new Date().toISOString()
  },
  {
    id: 2,
    retailerId: 1,
    retailerName: 'MyTek',
    retailerCode: 'MYTEK',
    regularPrice: 1550,
    finalPrice: 1450,
    isInStock: true,
    recordedAt: new Date().toISOString()
  }
];

describe('ProductDetailComponent', () => {
  let paramMap$: BehaviorSubject<ReturnType<typeof convertToParamMap>>;
  let queryParamMap$: BehaviorSubject<ReturnType<typeof convertToParamMap>>;
  let productDalMock: {
    getProductDetails$: ReturnType<typeof vi.fn>;
    getPriceHistory$: ReturnType<typeof vi.fn>;
    getPriceDrops$: ReturnType<typeof vi.fn>;
    getProducts$: ReturnType<typeof vi.fn>;
  };
  let notificationMock: {
    showSuccessToast: ReturnType<typeof vi.fn>;
    showWarningToast: ReturnType<typeof vi.fn>;
    showInfoToast: ReturnType<typeof vi.fn>;
    showErrorToast: ReturnType<typeof vi.fn>;
  };

  beforeEach(() => {
    paramMap$ = new BehaviorSubject(convertToParamMap({ id: '42' }));
    queryParamMap$ = new BehaviorSubject(convertToParamMap({ days: '90' }));

    productDalMock = {
      getProductDetails$: vi.fn().mockReturnValue(of(sampleProduct)),
      getPriceHistory$: vi.fn().mockReturnValue(of(sampleHistory)),
      getPriceDrops$: vi.fn().mockReturnValue(of([])),
      getProducts$: vi.fn().mockReturnValue(of({ items: [], totalCount: 0, page: 1, pageSize: 12, totalPages: 0 }))
    };

    notificationMock = {
      showSuccessToast: vi.fn(),
      showWarningToast: vi.fn(),
      showInfoToast: vi.fn(),
      showErrorToast: vi.fn()
    };

    TestBed.configureTestingModule({
      imports: [ProductDetailComponent],
      providers: [
        provideRouter([]),
        {
          provide: ActivatedRoute,
          useValue: {
            paramMap: paramMap$.asObservable(),
            queryParamMap: queryParamMap$.asObservable()
          }
        },
        { provide: ProductDALService, useValue: productDalMock },
        {
          provide: ProviderDALService,
          useValue: { getAllPlans$: vi.fn().mockReturnValue(of({ plans: [], providerCount: 0 })) }
        },
        { provide: NotificationService, useValue: notificationMock },
        {
          provide: UserService,
          useValue: {
            isAuthenticated: () => false,
            user: () => null,
            userDisplayName: () => '',
            userInitials: () => '',
            fetchCurrentUser: vi.fn()
          }
        }
      ]
    });
  });

  it('loads deep-linked product and price history from route params and updates page title', () => {
    const fixture = TestBed.createComponent(ProductDetailComponent);
    const titleService = TestBed.inject(Title);
    const bll = TestBed.inject(ProductBLLService);
    fixture.detectChanges();

    expect(productDalMock.getProductDetails$).toHaveBeenCalledWith(42);
    expect(productDalMock.getPriceHistory$).toHaveBeenCalledWith(42, 90);
    expect(bll.detailProduct()?.id).toBe(42);
    expect(bll.detailHistoryDays()).toBe(90);
    expect(titleService.getTitle()).toContain('Lenovo IdeaPad Slim 3 15IAU7');
    expect(fixture.componentInstance.parsedSpecs()).toEqual([
      { key: 'CPU', value: 'Core i5-1235U' },
      { key: 'RAM', value: '8 GB' }
    ]);

    fixture.destroy();
  });

  it('marks not-found state without API call when route id is invalid', () => {
    paramMap$.next(convertToParamMap({ id: 'invalid-id' }));
    const fixture = TestBed.createComponent(ProductDetailComponent);
    const bll = TestBed.inject(ProductBLLService);
    fixture.detectChanges();

    expect(productDalMock.getProductDetails$).not.toHaveBeenCalled();
    expect(bll.detailNotFound()).toBe(true);
    expect(bll.detailProduct()).toBeNull();

    fixture.destroy();
  });

  it('marks not-found state when API returns 404', () => {
    productDalMock.getProductDetails$.mockReturnValue(throwError(() => ({ status: 404 })));
    const fixture = TestBed.createComponent(ProductDetailComponent);
    const bll = TestBed.inject(ProductBLLService);
    fixture.detectChanges();

    expect(bll.detailNotFound()).toBe(true);
    expect(bll.detailError()).toBeNull();

    fixture.destroy();
  });

  it('updates history timeframe and syncs days query param', () => {
    const fixture = TestBed.createComponent(ProductDetailComponent);
    const router = TestBed.inject(Router);
    const navigateSpy = vi.spyOn(router, 'navigate').mockResolvedValue(true);
    fixture.detectChanges();

    fixture.componentInstance.onSelectHistoryDays(365);

    expect(productDalMock.getPriceHistory$).toHaveBeenCalledWith(42, 365);
    expect(navigateSpy).toHaveBeenCalledWith(
      [],
      expect.objectContaining({
        queryParams: { days: 365 },
        queryParamsHandling: 'merge',
        replaceUrl: true
      })
    );

    fixture.destroy();
  });

  it('triggers getPriceHistory$ and syncs query params when clicking timeframe button in chart component', () => {
    const fixture = TestBed.createComponent(ProductDetailComponent);
    const router = TestBed.inject(Router);
    const navigateSpy = vi.spyOn(router, 'navigate').mockResolvedValue(true);
    fixture.detectChanges();

    const tabButtons = Array.from(
      fixture.nativeElement.querySelectorAll('.phc-tab-btn')
    ) as HTMLButtonElement[];
    const sixMonthsBtn = tabButtons.find(btn => btn.textContent?.includes('6M'));
    expect(sixMonthsBtn).toBeDefined();

    sixMonthsBtn!.click();
    fixture.detectChanges();

    expect(productDalMock.getPriceHistory$).toHaveBeenCalledWith(42, 180);
    expect(navigateSpy).toHaveBeenCalledWith(
      [],
      expect.objectContaining({
        queryParams: { days: 180 },
        queryParamsHandling: 'merge',
        replaceUrl: true
      })
    );

    fixture.destroy();
  });
});
