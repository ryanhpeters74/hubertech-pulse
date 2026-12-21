import { HttpClient, HttpParams } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable } from 'rxjs';
import {
  AutodeskConfig,
  AutodeskStats,
  CreateSourceInput,
  DiscoveryStatus,
  FeedItem,
  FeedSource,
  ItemFilters,
  ItemPage,
  Snippet,
  SnippetInput,
  SyncResult,
  UpdateSourceInput,
} from './autodesk.models';

const BASE = '/api/autodesk';
export const ITEMS_PAGE_SIZE = 30;

@Injectable({ providedIn: 'root' })
export class AutodeskApiService {
  private readonly http = inject(HttpClient);

  config(): Observable<AutodeskConfig> {
    return this.http.get<AutodeskConfig>(`${BASE}/config`);
  }

  stats(): Observable<AutodeskStats> {
    return this.http.get<AutodeskStats>(`${BASE}/stats`);
  }

  sources(): Observable<FeedSource[]> {
    return this.http.get<FeedSource[]>(`${BASE}/sources`);
  }

  createSource(input: CreateSourceInput): Observable<FeedSource> {
    return this.http.post<FeedSource>(`${BASE}/sources`, input);
  }

  updateSource(id: string, input: UpdateSourceInput): Observable<FeedSource> {
    return this.http.patch<FeedSource>(`${BASE}/sources/${encodeURIComponent(id)}`, input);
  }

  deleteSource(id: string): Observable<void> {
    return this.http.delete<void>(`${BASE}/sources/${encodeURIComponent(id)}`);
  }

  syncSource(id: string): Observable<SyncResult> {
    return this.http.post<SyncResult>(`${BASE}/sources/${encodeURIComponent(id)}/sync`, null);
  }

  syncAll(): Observable<SyncResult[]> {
    return this.http.post<SyncResult[]>(`${BASE}/sync`, null);
  }

  discoveryStatus(): Observable<DiscoveryStatus> {
    return this.http.get<DiscoveryStatus>(`${BASE}/discovery`);
  }

  /** Starts a discovery pass in the background (202); progress shows in /api/system/activity. */
  discover(): Observable<void> {
    return this.http.post<void>(`${BASE}/discover`, null);
  }

  items(filters: ItemFilters): Observable<ItemPage> {
    return this.http.get<ItemPage>(`${BASE}/items`, {
      params: filterParams(filters)
        .set('sort', filters.sort)
        .set('page', filters.page)
        .set('pageSize', ITEMS_PAGE_SIZE),
    });
  }

  updateItem(id: string, changes: { isRead?: boolean; isBookmarked?: boolean }): Observable<FeedItem> {
    return this.http.patch<FeedItem>(`${BASE}/items/${encodeURIComponent(id)}`, changes);
  }

  markAllRead(filters: ItemFilters): Observable<{ updated: number }> {
    return this.http.post<{ updated: number }>(`${BASE}/items/mark-all-read`, null, { params: filterParams(filters) });
  }

  snippets(product: string, language: string): Observable<Snippet[]> {
    let params = new HttpParams();
    if (product) params = params.set('product', product);
    if (language) params = params.set('language', language);
    return this.http.get<Snippet[]>(`${BASE}/snippets`, { params });
  }

  createSnippet(input: SnippetInput): Observable<Snippet> {
    return this.http.post<Snippet>(`${BASE}/snippets`, input);
  }

  updateSnippet(id: string, input: SnippetInput): Observable<Snippet> {
    return this.http.put<Snippet>(`${BASE}/snippets/${encodeURIComponent(id)}`, input);
  }

  deleteSnippet(id: string): Observable<void> {
    return this.http.delete<void>(`${BASE}/snippets/${encodeURIComponent(id)}`);
  }
}

function filterParams(f: ItemFilters): HttpParams {
  let params = new HttpParams();
  if (f.q.trim()) params = params.set('q', f.q.trim());
  if (f.products.length) params = params.set('product', f.products.join(','));
  if (f.versions.length) params = params.set('version', f.versions.join(','));
  if (f.tags.length) params = params.set('tag', f.tags.join(','));
  if (f.sourceId) params = params.set('sourceId', f.sourceId);
  if (f.channel) params = params.set('channel', f.channel);
  if (f.unreadOnly) params = params.set('unreadOnly', true);
  if (f.bookmarkedOnly) params = params.set('bookmarkedOnly', true);
  return params;
}

/** A readable message from an API error (ProblemDetails or network failure). */

export { errorMessage, fieldErrors } from '../../core/api-errors';
