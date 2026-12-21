import { HttpClient, HttpParams } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable } from 'rxjs';
import {
  CreateBookmarkInput,
  CreateLogInput,
  GridResult,
  ImportResult,
  LiveReceiverList,
  LiveReceiverStats,
  LogQuery,
  ReceiverQuery,
  RfBand,
  RfBookmark,
  RfConfig,
  RfLog,
  RfLogPage,
  StreamCapabilities,
  V3Check,
} from './rf.models';

const BASE = '/api/rf';
export const LOGS_PAGE_SIZE = 25;

/** Every call stays on the local API. Receiver pages open in the browser; only the loopback live-tuning relay streams. */
@Injectable({ providedIn: 'root' })
export class RfApiService {
  private readonly http = inject(HttpClient);

  streamCapabilities(receiverId: string): Observable<StreamCapabilities> {
    return this.http.get<StreamCapabilities>(`${BASE}/stream/capabilities`, { params: { receiverId } });
  }

  config(): Observable<RfConfig> {
    return this.http.get<RfConfig>(`${BASE}/config`);
  }

  grid(locator: string, from?: string | null): Observable<GridResult> {
    let params = new HttpParams().set('locator', locator);
    if (from) params = params.set('from', from);
    return this.http.get<GridResult>(`${BASE}/grid`, { params });
  }

  v3Check(freqHz: number): Observable<V3Check> {
    return this.http.get<V3Check>(`${BASE}/v3-check`, { params: { freqHz } });
  }

  bands(module: string, suitability: string): Observable<RfBand[]> {
    let params = new HttpParams();
    if (module) params = params.set('module', module);
    if (suitability) params = params.set('suitability', suitability);
    return this.http.get<RfBand[]>(`${BASE}/bands`, { params });
  }

  logs(query: LogQuery): Observable<RfLogPage> {
    let params = new HttpParams()
      .set('sort', query.sort)
      .set('dir', query.dir)
      .set('page', query.page)
      .set('pageSize', LOGS_PAGE_SIZE);
    if (query.q.trim()) params = params.set('q', query.q.trim());
    if (query.module) params = params.set('module', query.module);
    return this.http.get<RfLogPage>(`${BASE}/logs`, { params });
  }

  createLog(input: CreateLogInput, homeGrid: string | null): Observable<RfLog> {
    return this.http.post<RfLog>(`${BASE}/logs`, input, { params: homeGrid ? { homeGrid } : {} });
  }

  deleteLog(id: string): Observable<void> {
    return this.http.delete<void>(`${BASE}/logs/${encodeURIComponent(id)}`);
  }

  importLogs(file: File, homeGrid: string | null): Observable<ImportResult> {
    const form = new FormData();
    form.append('file', file, file.name);
    return this.http.post<ImportResult>(`${BASE}/logs/import`, form, { params: homeGrid ? { homeGrid } : {} });
  }

  bookmarks(): Observable<RfBookmark[]> {
    return this.http.get<RfBookmark[]>(`${BASE}/bookmarks`);
  }

  createBookmark(input: CreateBookmarkInput): Observable<RfBookmark> {
    return this.http.post<RfBookmark>(`${BASE}/bookmarks`, input);
  }

  deleteBookmark(id: string): Observable<void> {
    return this.http.delete<void>(`${BASE}/bookmarks/${encodeURIComponent(id)}`);
  }

  receivers(query: ReceiverQuery): Observable<LiveReceiverList> {
    let params = new HttpParams().set('sort', query.sort).set('onlineOnly', query.onlineOnly).set('hasOpenSlots', query.hasOpenSlots);
    if (query.q.trim()) params = params.set('q', query.q.trim());
    if (query.freqHz) params = params.set('freqHz', query.freqHz);
    if (query.minHz != null) params = params.set('minHz', query.minHz);
    if (query.maxHz != null) params = params.set('maxHz', query.maxHz);
    if (query.software) params = params.set('software', query.software);
    if (query.tuneMode) params = params.set('tuneMode', query.tuneMode);
    if (query.fromGrid) params = params.set('fromGrid', query.fromGrid);
    return this.http.get<LiveReceiverList>(`${BASE}/receivers`, { params });
  }

  receiverStats(): Observable<LiveReceiverStats> {
    return this.http.get<LiveReceiverStats>(`${BASE}/receivers/stats`);
  }

  refreshReceivers(): Observable<{ started: boolean; message: string }> {
    return this.http.post<{ started: boolean; message: string }>(`${BASE}/receivers/refresh`, null);
  }
}
