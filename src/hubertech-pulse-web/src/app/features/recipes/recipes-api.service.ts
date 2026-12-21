import { HttpClient, HttpParams } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable } from 'rxjs';
import {
  CrawlResult,
  CrawlStatus,
  CreateSeedInput,
  DiscoverInput,
  DiscoveryStatus,
  OpmlImportResult,
  RecipeDetail,
  RecipeFilters,
  RecipePage,
  RecipeSeed,
  RecipeStats,
  UpdateSeedInput,
} from './recipes.models';

const BASE = '/api/recipes';
export const RECIPES_PAGE_SIZE = 30;

const id = (value: string) => encodeURIComponent(value);

@Injectable({ providedIn: 'root' })
export class RecipesApiService {
  private readonly http = inject(HttpClient);

  stats(): Observable<RecipeStats> {
    return this.http.get<RecipeStats>(`${BASE}/stats`);
  }

  seeds(): Observable<RecipeSeed[]> {
    return this.http.get<RecipeSeed[]>(`${BASE}/seeds`);
  }

  createSeed(input: CreateSeedInput): Observable<RecipeSeed> {
    return this.http.post<RecipeSeed>(`${BASE}/seeds`, input);
  }

  updateSeed(seedId: string, input: UpdateSeedInput): Observable<RecipeSeed> {
    return this.http.patch<RecipeSeed>(`${BASE}/seeds/${id(seedId)}`, input);
  }

  deleteSeed(seedId: string): Observable<void> {
    return this.http.delete<void>(`${BASE}/seeds/${id(seedId)}`);
  }

  importOpml(file: File): Observable<OpmlImportResult> {
    const form = new FormData();
    form.append('file', file, file.name);
    return this.http.post<OpmlImportResult>(`${BASE}/seeds/import-opml`, form);
  }

  /** Resolves when the crawl ends (it keeps running server-side if this request is abandoned). */
  crawl(seedId: string): Observable<CrawlResult> {
    return this.http.post<CrawlResult>(`${BASE}/seeds/${id(seedId)}/crawl`, null);
  }

  cancel(seedId: string): Observable<unknown> {
    return this.http.post(`${BASE}/seeds/${id(seedId)}/cancel`, null);
  }

  /** Starts a discovery run (202). No query = the next query in the automatic rotation. */
  discover(input: DiscoverInput = {}): Observable<DiscoveryStatus> {
    return this.http.post<DiscoveryStatus>(`${BASE}/discover`, input);
  }

  cancelDiscovery(): Observable<unknown> {
    return this.http.post(`${BASE}/discover/cancel`, null);
  }

  discoveryStatus(): Observable<DiscoveryStatus> {
    return this.http.get<DiscoveryStatus>(`${BASE}/discovery-status`);
  }

  crawlStatus(): Observable<CrawlStatus[]> {
    return this.http.get<CrawlStatus[]>(`${BASE}/crawl-status`);
  }

  recalculate(): Observable<{ updated: number }> {
    return this.http.post<{ updated: number }>(`${BASE}/recalculate-scores`, null);
  }

  list(filters: RecipeFilters, page: number): Observable<RecipePage> {
    let params = new HttpParams().set('sort', filters.sort).set('page', page).set('pageSize', RECIPES_PAGE_SIZE);
    if (filters.q.trim()) params = params.set('q', filters.q.trim());
    if (filters.includeIngredients.length) params = params.set('includeIngredients', filters.includeIngredients.join(','));
    if (filters.excludeIngredients.length) params = params.set('excludeIngredients', filters.excludeIngredients.join(','));
    if (filters.maxTotalMinutes) params = params.set('maxTotalMinutes', filters.maxTotalMinutes);
    if (filters.jsonLdOnly) params = params.set('jsonLdOnly', true);
    if (filters.minScore > 0) params = params.set('minScore', filters.minScore);
    if (filters.savedOnly) params = params.set('savedOnly', true);
    return this.http.get<RecipePage>(BASE, { params });
  }

  get(recipeId: string): Observable<RecipeDetail> {
    return this.http.get<RecipeDetail>(`${BASE}/${id(recipeId)}`);
  }

  setSaved(recipeId: string, isSaved: boolean): Observable<RecipeDetail> {
    return this.http.patch<RecipeDetail>(`${BASE}/${id(recipeId)}`, { isSaved });
  }
}
