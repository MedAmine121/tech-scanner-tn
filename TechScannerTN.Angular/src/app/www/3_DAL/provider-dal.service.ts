import { Injectable, inject } from '@angular/core';
import { Observable } from 'rxjs';
import { ApiService } from '../1_Services/api.service';
import { IspPlansResponse } from '../2_Models/providers/internet-provider.model';

@Injectable({
  providedIn: 'root'
})
export class ProviderDALService {
  private api = inject(ApiService);

  getAllPlans$(): Observable<IspPlansResponse> {
    return this.api.GetRaw$<IspPlansResponse>('api/providers/plans');
  }
}
