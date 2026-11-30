export interface IspPlanDto {
  id: number;
  internetProviderId: number;
  providerName: string;
  providerWebsite: string;
  name: string;
  speed: number;
  speedUnit: string;
  price: number;
  currency: string;
  description?: string;
  dataLimit?: string;
  scrapedAt?: string;
}

export interface IspPlansResponse {
  count: number;
  providerCount: number;
  plans: IspPlanDto[];
}
