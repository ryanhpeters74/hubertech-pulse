import { DestroyRef, Injectable, Injector, computed, inject, signal } from '@angular/core';
import { takeUntilDestroyed, toObservable } from '@angular/core/rxjs-interop';
import { Subject, catchError, debounceTime, merge, of, switchMap } from 'rxjs';
import { AnnouncerService } from '../../core/announcer.service';
import { errorMessage } from '../../core/api-errors';
import { RfApiService } from './rf-api.service';
import { toHz } from './rf-math';
import { RfStore } from './rf-store';
import {
  BAND_PRESETS,
  FrequencyUnit,
  LiveReceiverList,
  LiveReceiverStats,
  ReceiverQuery,
  ReceiverSort,
  TuneMode,
} from './rf.models';

/** How often the open page re-reads the list and stats (the server probes every receiver on its own schedule). */
export const LIVE_POLL_MS = 30_000;
/** Stats polling while a refresh runs. */
export const REFRESH_POLL_MS = 2_000;
export const FILTER_DEBOUNCE_MS = 250;
export const PAGE_STEP = 60;

/** State for the Live Receivers tab: filters, the debounced list, telemetry and live polling. */
@Injectable()
export class ReceiverStore {
  private readonly api = inject(RfApiService);
  private readonly rf = inject(RfStore);
  private readonly announcer = inject(AnnouncerService);
  private readonly destroyRef = inject(DestroyRef);
  private readonly injector = inject(Injector);

  // Filters
  readonly q = signal('');
  readonly band = signal('all');
  readonly freqText = signal('');
  readonly freqUnit = signal<FrequencyUnit>('kHz');
  readonly tuneMode = signal<TuneMode | ''>('');
  readonly software = signal('');
  readonly openOnly = signal(false);
  readonly includeOffline = signal(false);
  readonly sort = signal<ReceiverSort>('latency');

  // Data
  readonly list = signal<LiveReceiverList | null>(null);
  readonly stats = signal<LiveReceiverStats | null>(null);
  readonly loading = signal(true);
  readonly error = signal('');
  readonly refreshing = signal(false);
  readonly shown = signal(PAGE_STEP);

  // Map/list linkage
  readonly selectedId = signal<string | null>(null);
  readonly hoveredId = signal<string | null>(null);

  readonly freqHz = computed(() => (this.freqText().trim() ? toHz(this.freqText(), this.freqUnit()) : null));
  readonly freqError = computed(() => (this.freqText().trim() && this.freqHz() === null ? 'Enter a frequency greater than zero.' : ''));
  readonly bandPreset = computed(() => BAND_PRESETS.find((b) => b.key === this.band()) ?? BAND_PRESETS[0]);
  readonly fromGrid = computed(() => this.rf.validHome());

  readonly query = computed<ReceiverQuery>(() => {
    const band = this.bandPreset();
    return {
      q: this.q(),
      freqHz: this.freqHz(),
      minHz: band.minHz,
      maxHz: band.maxHz,
      software: this.software(),
      onlineOnly: !this.includeOffline(),
      hasOpenSlots: this.openOnly(),
      sort: this.sort() === 'distance' && !this.fromGrid() ? 'latency' : this.sort(),
      tuneMode: this.tuneMode(),
      fromGrid: this.fromGrid(),
    };
  });

  readonly items = computed(() => this.list()?.items ?? []);
  readonly visibleItems = computed(() => this.items().slice(0, this.shown()));
  readonly selected = computed(() => this.items().find((r) => r.id === this.selectedId()) ?? null);
  readonly softwareOptions = computed(() => (this.stats()?.bySoftware ?? []).map((s) => s.software));

  /** Polite summary of the current filter result, announced through an aria-live region. */
  readonly countText = computed(() => {
    const list = this.list();
    if (!list) return this.loading() ? 'Loading receivers…' : '';
    const noun = list.matched === 1 ? 'receiver' : 'receivers';
    return `${list.matched} ${noun} match${list.matched === 1 ? 'es' : ''} (of ${list.total} known).`;
  });

  private readonly reload$ = new Subject<void>();
  private pollTimer: ReturnType<typeof setInterval> | null = null;
  private refreshTimer: ReturnType<typeof setTimeout> | null = null;

  start(): void {
    merge(
      toObservable(this.query, { injector: this.injector }).pipe(debounceTime(FILTER_DEBOUNCE_MS)),
      this.reload$,
    )
      .pipe(
        switchMap(() => {
          if (this.freqError()) return of(null);
          return this.api.receivers(this.query()).pipe(
            catchError((e: unknown) => {
              this.error.set(errorMessage(e, 'Receivers could not be loaded.'));
              return of(null);
            }),
          );
        }),
        takeUntilDestroyed(this.destroyRef),
      )
      .subscribe((list) => {
        this.loading.set(false);
        if (!list) return;
        this.error.set('');
        this.list.set(list);
      });

    this.loadStats();
    this.pollTimer = setInterval(() => {
      if (typeof document !== 'undefined' && document.visibilityState === 'hidden') return;
      this.reload$.next();
      this.loadStats();
    }, LIVE_POLL_MS);
    this.destroyRef.onDestroy(() => {
      if (this.pollTimer) clearInterval(this.pollTimer);
      if (this.refreshTimer) clearTimeout(this.refreshTimer);
    });
  }

  /** Any filter change starts the list from the top again. */
  resetPaging(): void {
    this.shown.set(PAGE_STEP);
  }

  showMore(): void {
    this.shown.update((n) => n + PAGE_STEP);
  }

  /** Makes sure the receiver's card is rendered (for selection from the map). */
  reveal(id: string): void {
    const index = this.items().findIndex((r) => r.id === id);
    if (index >= this.shown()) this.shown.set(Math.ceil((index + 1) / PAGE_STEP) * PAGE_STEP);
  }

  clearFilters(): void {
    this.q.set('');
    this.band.set('all');
    this.freqText.set('');
    this.tuneMode.set('');
    this.software.set('');
    this.openOnly.set(false);
    this.includeOffline.set(false);
    this.resetPaging();
  }

  refresh(): void {
    if (this.refreshing()) return;
    this.refreshing.set(true);
    this.announcer.announce('Refreshing the receiver list.');
    this.api.refreshReceivers().subscribe({
      next: () => this.pollRefresh(),
      error: (e: unknown) => {
        // 409: a refresh is already running (startup or another tab): follow that one instead.
        if ((e as { status?: number })?.status === 409) {
          this.pollRefresh();
          return;
        }
        this.refreshing.set(false);
        this.announcer.announce(errorMessage(e, 'The refresh could not be started.'));
      },
    });
  }

  private pollRefresh(): void {
    this.refreshTimer = setTimeout(() => {
      this.api.receiverStats().subscribe({
        next: (stats) => {
          this.stats.set(stats);
          if (stats.isRunning) {
            this.pollRefresh();
            return;
          }
          this.refreshing.set(false);
          this.reload$.next();
          this.announcer.announce(
            stats.lastSyncError && stats.total === 0
              ? `Refresh finished. ${stats.lastSyncError}`
              : `Refresh finished: ${stats.online} of ${stats.total} receivers online.`,
          );
        },
        error: () => this.refreshing.set(false),
      });
    }, REFRESH_POLL_MS);
  }

  private loadStats(): void {
    this.api.receiverStats().subscribe({
      next: (stats) => {
        this.stats.set(stats);
        // A pass started by the server (launch) or another tab: show progress and reload when it ends.
        if (stats.isRunning && !this.refreshing()) {
          this.refreshing.set(true);
          this.pollRefresh();
        }
      },
      error: () => undefined,
    });
  }
}
