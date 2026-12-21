import { HttpClient, HttpParams } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable } from 'rxjs';
import { ActivitySnapshot, DashboardSummary, GlobalSearchResponse, HealthResponse } from './api.models';

@Injectable({ providedIn: 'root' })
export class PulseApiService {
  private readonly http = inject(HttpClient);

  getHealth(): Observable<HealthResponse> {
    return this.http.get<HealthResponse>('/health');
  }

  getDashboardSummary(): Observable<DashboardSummary> {
    return this.http.get<DashboardSummary>('/api/dashboard/summary');
  }

  getActivity(): Observable<ActivitySnapshot> {
    return this.http.get<ActivitySnapshot>('/api/system/activity');
  }

  search(query: string, limit = 20): Observable<GlobalSearchResponse> {
    const params = new HttpParams().set('q', query).set('limit', limit);
    return this.http.get<GlobalSearchResponse>('/api/search', { params });
  }
}
