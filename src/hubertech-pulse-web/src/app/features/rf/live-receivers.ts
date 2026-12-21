import { ChangeDetectionStrategy, Component, ElementRef, Injector, OnInit, afterNextRender, computed, inject, output, signal } from '@angular/core';
import { AnnouncerService } from '../../core/announcer.service';
import { errorMessage } from '../../core/api-errors';
import { ReceiverMap } from './receiver-map';
import { ReceiverStore } from './receiver-store';
import { RfApiService } from './rf-api.service';
import { decodeGrid } from './rf-math';
import { RfStore } from './rf-store';
import {
  BAND_PRESETS,
  FrequencyUnit,
  LiveReceiver,
  ReceiverSort,
  SORT_LABELS,
  STATUS_LABELS,
  TUNE_MODES,
  TuneMode,
  receiverStatus,
} from './rf.models';

type Layout = 'split' | 'map' | 'list';
const COMPASS = ['N', 'NE', 'E', 'SE', 'S', 'SW', 'W', 'NW'];

/**
 * Live WebSDR explorer: telemetry, filters, a map and the receiver list side by side. Receiver pages open in a new tab;
 * Pulse never streams their audio.
 */
@Component({
  selector: 'app-live-receivers',
  imports: [ReceiverMap],
  providers: [ReceiverStore],
  templateUrl: './live-receivers.html',
  styleUrls: ['./live-receivers.css', './receiver-cards.css'],
  changeDetection: ChangeDetectionStrategy.OnPush,
  host: { '(keydown.escape)': 'closeDetail()' },
})
export class LiveReceivers implements OnInit {
  /** Emitted by Tune Live; the RF Bench page opens Spectrum View and connects. */
  readonly tuneLive = output<LiveReceiver>();
  protected readonly store = inject(ReceiverStore);
  private readonly rf = inject(RfStore);
  private readonly api = inject(RfApiService);
  private readonly announcer = inject(AnnouncerService);
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);

  protected readonly bands = BAND_PRESETS;
  protected readonly modes = TUNE_MODES;
  protected readonly sortLabels = SORT_LABELS;
  protected readonly statusLabels = STATUS_LABELS;
  protected readonly status = receiverStatus;
  protected readonly layout = signal<Layout>('split');
  protected readonly detailId = signal<string | null>(null);
  protected readonly saving = signal<string | null>(null);
  private readonly injector = inject(Injector);
  private opener: HTMLElement | null = null;

  protected readonly sorts = computed<ReceiverSort[]>(() =>
    (['latency', 'uptime', 'users', 'name', 'distance'] as ReceiverSort[]).filter((s) => s !== 'distance' || !!this.store.fromGrid()));
  protected readonly detail = computed(() => this.store.items().find((r) => r.id === this.detailId()) ?? null);
  protected readonly styleUrl = computed(() => this.rf.config()?.mapStyleUrl ?? '');
  protected readonly homePoint = computed(() => {
    const locator = this.store.fromGrid();
    const p = decodeGrid(locator);
    return p && locator ? { lat: p.lat, lon: p.lon, locator } : null;
  });
  protected readonly lastProbe = computed(() => utcTime(this.store.stats()?.lastProbeUtc ?? null));
  protected readonly liveLabel = computed(() => {
    const stats = this.store.stats();
    if (this.store.refreshing()) return stats?.phase ? `${stats.phase}…` : 'Refreshing…';
    if (!stats) return 'Connecting…';
    return stats.autoDiscovery ? `Live · probes every ${stats.probeIntervalSeconds} s` : 'Manual · automatic discovery is off';
  });

  ngOnInit(): void {
    this.store.start();
  }

  // ---------------------------------------------------------------- Filters

  protected setBand(key: string): void {
    this.store.band.set(key);
    this.store.resetPaging();
  }

  protected setText(value: string): void {
    this.store.q.set(value);
    this.store.resetPaging();
  }

  protected setFreq(value: string): void {
    this.store.freqText.set(value);
    this.store.resetPaging();
  }

  protected setUnit(value: string): void {
    this.store.freqUnit.set(value as FrequencyUnit);
  }

  protected setMode(value: string): void {
    this.store.tuneMode.set(value as TuneMode | '');
  }

  protected setSoftware(value: string): void {
    this.store.software.set(value);
    this.store.resetPaging();
  }

  protected setSort(value: string): void {
    this.store.sort.set(value as ReceiverSort);
  }

  protected toggle(flag: 'openOnly' | 'includeOffline', checked: boolean): void {
    this.store[flag].set(checked);
    this.store.resetPaging();
  }

  // ---------------------------------------------------------------- Map ↔ list

  /** From a map pin or the pin table: select it, render its card and scroll it into view. */
  protected pickFromMap(id: string): void {
    this.store.selectedId.set(id);
    this.store.reveal(id);
    if (this.layout() === 'map') this.layout.set('split');
    afterNextRender(() => {
      const card = this.host.nativeElement.ownerDocument.getElementById(`rx-${id}`);
      if (!card) return;
      card.scrollIntoView?.({ block: 'nearest', behavior: prefersReducedMotion() ? 'auto' : 'smooth' });
      card.querySelector<HTMLElement>('.card__title')?.focus({ preventScroll: true });
    }, { injector: this.injector });
  }

  protected openDetail(r: LiveReceiver, event: Event): void {
    this.opener = event.currentTarget as HTMLElement;
    this.store.selectedId.set(r.id);
    this.detailId.set(r.id);
    afterNextRender(() => this.host.nativeElement.querySelector<HTMLElement>('#rx-detail-heading')?.focus(), { injector: this.injector });
  }

  /** Escape or the Close button: closes the details and returns focus to whatever opened them. */
  protected closeDetail(): void {
    if (!this.detailId()) return;
    this.detailId.set(null);
    const opener = this.opener;
    this.opener = null;
    if (opener?.isConnected) opener.focus();
  }

  // ---------------------------------------------------------------- Actions

  /** Only online UberSDR receivers the API marked as relayable get Tune Live; Open Receiver stays on every card. */
  protected canTuneLive(r: LiveReceiver): boolean {
    return !!r.liveTuning && r.isOnline && /ubersdr/i.test(r.software);
  }

  protected saveBookmark(r: LiveReceiver): void {
    if (this.saving()) return;
    this.saving.set(r.id);
    const mode = this.store.tuneMode();
    this.api
      .createBookmark({
        name: r.name.slice(0, 200),
        url: r.deepLinkUrl,
        frequencyHz: this.store.freqHz() ?? r.centerFrequencyHz,
        mode: this.store.freqHz() && mode ? mode.toUpperCase() : null,
        gridLocator: r.gridLocator,
        notes: [r.software, r.antenna].filter(Boolean).join(' · ') || null,
      })
      .subscribe({
        next: (b) => {
          this.saving.set(null);
          this.rf.bookmarksChanged.update((n) => n + 1);
          this.announcer.announce(`Bookmark ${b.name} saved. Find it under V3 Bench & Logs.`);
        },
        error: (e: unknown) => {
          this.saving.set(null);
          this.announcer.announce(errorMessage(e, `${r.name} could not be bookmarked.`));
        },
      });
  }

  // ---------------------------------------------------------------- Formatting

  protected range(r: LiveReceiver): string {
    return r.rangeStartHz != null && r.rangeEndHz != null ? `${mhz(r.rangeStartHz)}–${mhz(r.rangeEndHz)} MHz` : 'Unknown';
  }

  protected load(r: LiveReceiver): number {
    return r.maxUsers > 0 ? Math.min(100, Math.round((r.users / r.maxUsers) * 100)) : 0;
  }

  protected distance(r: LiveReceiver): string | null {
    if (r.distanceKm == null) return null;
    const bearing = r.bearingDeg ?? 0;
    return `${r.distanceKm.toLocaleString('en-US')} km · ${bearing}° ${COMPASS[Math.round(bearing / 45) % 8]}`;
  }

  protected utc(value: string | null): string {
    return utcTime(value);
  }
}

function mhz(hz: number): string {
  return String(Math.round(hz / 1e3) / 1e3);
}

function utcTime(value: string | null): string {
  if (!value) return '—';
  const d = new Date(value);
  return Number.isNaN(d.getTime()) ? '—' : `${d.toISOString().slice(11, 19)} UTC`;
}

function prefersReducedMotion(): boolean {
  return typeof matchMedia === 'function' && matchMedia('(prefers-reduced-motion: reduce)').matches;
}
