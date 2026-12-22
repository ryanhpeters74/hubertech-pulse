import {
  ChangeDetectionStrategy,
  Component,
  DestroyRef,
  ElementRef,
  InjectionToken,
  computed,
  effect,
  inject,
  input,
  output,
  signal,
  viewChild,
} from '@angular/core';
import { project } from './rf-math';
import { worldPaths } from './world-atlas';
import { LiveReceiver, ReceiverStatus, STATUS_LABELS, receiverStatus } from './rf.models';

interface Pin {
  id: string;
  name: string;
  status: ReceiverStatus;
  x: number;
  y: number;
  lat: number;
  lon: number;
  grid: string | null;
}

/** Minimal surface of a MapLibre map used here (kept local so the library stays a lazy chunk). */
interface MapLike {
  on(type: string, layerOrListener: unknown, listener?: unknown): void;
  getSource(id: string): { setData(data: unknown): void } | undefined;
  setFilter(layer: string, filter: unknown): void;
  getCanvas(): HTMLCanvasElement;
  remove(): void;
}

const LATS = [-60, -30, 0, 30, 60];
const LONS = [-150, -120, -90, -60, -30, 0, 30, 60, 90, 120, 150];
const MAX_ZOOM = 8;
export const MAP_LOAD_TIMEOUT_MS = 8000;

/** The parts of the MapLibre module this component uses. A type-only import: the library stays a lazy chunk. */
export type MapLibreModule = Pick<typeof import('maplibre-gl'), 'Map' | 'setWorkerUrl'>;

/** Loads MapLibre on demand. Replaceable in tests (a failing loader, or a fake map that errors or loads). */
export const MAPLIBRE_LOADER = new InjectionToken<() => Promise<MapLibreModule>>('MAPLIBRE_LOADER', {
  providedIn: 'root',
  factory: () => () => import('maplibre-gl').then(({ Map, setWorkerUrl }) => ({ Map, setWorkerUrl })),
});

/**
 * Receiver map. With no style URL (the default) it is an offline SVG world map (bundled Natural Earth coastlines and borders plus a graticule): zero external requests. With
 * <c>RfBench:MapStyleUrl</c> set, MapLibre is loaded on demand; any load error or timeout falls back to the SVG.
 * Pins are pointer shortcuts only: every pin is also a card in the list and a row in the table under the map.
 */
@Component({
  selector: 'app-receiver-map',
  templateUrl: './receiver-map.html',
  styleUrl: './receiver-map.css',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class ReceiverMap {
  readonly receivers = input.required<LiveReceiver[]>();
  readonly selectedId = input<string | null>(null);
  readonly hoveredId = input<string | null>(null);
  readonly styleUrl = input('');
  readonly home = input<{ lat: number; lon: number; locator: string } | null>(null);
  readonly pick = output<string>();
  readonly hover = output<string | null>();

  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  private readonly loadLibrary = inject(MAPLIBRE_LOADER);
  private readonly glContainer = viewChild<ElementRef<HTMLDivElement>>('gl');

  protected readonly lats = LATS;
  protected readonly lons = LONS;
  /** Bundled Natural Earth land and borders (no tile or network request). */
  protected readonly world = worldPaths();
  protected readonly statusLabels = STATUS_LABELS;
  /** 'svg' until MapLibre has loaded its style; back to 'svg' on any failure. */
  protected readonly engine = signal<'svg' | 'loading' | 'maplibre'>('svg');
  protected readonly notice = signal('');
  protected readonly zoom = signal(1);
  protected readonly center = signal({ x: 180, y: 90 });

  private map: MapLike | null = null;
  private drag: { x: number; y: number; cx: number; cy: number; moved: boolean } | null = null;

  protected readonly pins = computed<Pin[]>(() =>
    this.receivers()
      .filter((r) => r.latitude != null && r.longitude != null)
      .map((r) => ({
        id: r.id, name: r.name, status: receiverStatus(r), grid: r.gridLocator,
        lat: r.latitude!, lon: r.longitude!, ...project({ lat: r.latitude!, lon: r.longitude! }),
      })),
  );

  protected readonly unplaced = computed(() => this.receivers().length - this.pins().length);
  protected readonly homePin = computed(() => {
    const h = this.home();
    return h ? { ...project({ lat: h.lat, lon: h.lon }), locator: h.locator } : null;
  });
  /** Selected and hovered pins are drawn last so they sit on top. */
  protected readonly orderedPins = computed(() => {
    const sel = this.selectedId();
    const hov = this.hoveredId();
    const rank = (p: Pin) => (p.id === sel ? 2 : p.id === hov ? 1 : 0);
    return [...this.pins()].sort((a, b) => rank(a) - rank(b));
  });

  protected readonly viewBox = computed(() => {
    const k = this.zoom();
    const { x, y } = this.center();
    return `${(x - 180 / k).toFixed(3)} ${(y - 90 / k).toFixed(3)} ${(360 / k).toFixed(3)} ${(180 / k).toFixed(3)}`;
  });
  protected readonly pinRadius = computed(() => 2.4 / Math.sqrt(this.zoom()));

  protected readonly description = computed(() => {
    const pins = this.pins();
    const count = (s: ReceiverStatus) => pins.filter((p) => p.status === s).length;
    const parts = [
      `${pins.length} receivers plotted: ${count('open')} online with open slots, ${count('full')} online but full, ${count('offline')} offline.`,
      this.unplaced() > 0 ? `${this.unplaced()} without a location are listed only.` : '',
      this.home() ? `Home at ${this.home()!.locator}.` : '',
      'Every pin is also listed in the receiver list and in the table below the map.',
    ];
    return parts.filter(Boolean).join(' ');
  });

  constructor() {
    effect(() => {
      const url = this.styleUrl();
      if (url && !this.map && this.engine() === 'svg' && !this.notice()) void this.loadMapLibre(url);
    });
    effect(() => {
      const features = this.pins();
      this.map?.getSource('receivers')?.setData(toGeoJson(features));
    });
    effect(() => {
      const ids = [this.selectedId(), this.hoveredId()].filter((v): v is string => !!v);
      this.map?.setFilter('receivers-active', ['in', ['get', 'id'], ['literal', ids]]);
    });
    inject(DestroyRef).onDestroy(() => this.map?.remove());
  }

  // ---------------------------------------------------------------- SVG interaction

  protected zoomBy(factor: number): void {
    this.zoom.update((k) => Math.min(MAX_ZOOM, Math.max(1, k * factor)));
    this.clampCenter();
  }

  protected resetView(): void {
    this.zoom.set(1);
    this.center.set({ x: 180, y: 90 });
  }

  protected onWheel(event: WheelEvent): void {
    event.preventDefault();
    this.zoomBy(event.deltaY < 0 ? 1.25 : 0.8);
  }

  protected onPointerDown(event: PointerEvent): void {
    if (event.button !== 0) return;
    const { x, y } = this.center();
    this.drag = { x: event.clientX, y: event.clientY, cx: x, cy: y, moved: false };
  }

  protected onPointerMove(event: PointerEvent, svg: Element): void {
    if (!this.drag) return;
    const dx = event.clientX - this.drag.x;
    const dy = event.clientY - this.drag.y;
    if (!this.drag.moved && Math.hypot(dx, dy) < 4) return;
    if (!this.drag.moved) (svg as SVGSVGElement).setPointerCapture?.(event.pointerId);
    this.drag.moved = true;
    const unitsPerPx = 360 / this.zoom() / (svg.clientWidth || 360);
    this.center.set({ x: this.drag.cx - dx * unitsPerPx, y: this.drag.cy - dy * unitsPerPx });
    this.clampCenter();
  }

  protected onPointerUp(event: PointerEvent): void {
    const drag = this.drag;
    this.drag = null;
    if (drag?.moved) return;
    const id = (event.target as Element | null)?.closest?.('[data-id]')?.getAttribute('data-id');
    if (id) this.pick.emit(id);
  }

  protected onPinHover(event: MouseEvent): void {
    const id = (event.target as Element | null)?.closest?.('[data-id]')?.getAttribute('data-id') ?? null;
    this.hover.emit(id);
  }

  private clampCenter(): void {
    const k = this.zoom();
    const halfW = 180 / k;
    const halfH = 90 / k;
    this.center.update(({ x, y }) => ({
      x: Math.min(360 - halfW, Math.max(halfW, x)),
      y: Math.min(180 - halfH, Math.max(halfH, y)),
    }));
  }

  // ---------------------------------------------------------------- MapLibre (optional)

  private async loadMapLibre(styleUrl: string): Promise<void> {
    this.engine.set('loading');
    const fail = (reason: string) => {
      this.map?.remove();
      this.map = null;
      this.engine.set('svg');
      this.notice.set(`${reason} Showing the built-in world map instead.`);
    };
    try {
      ensureStylesheet('vendor/maplibre/maplibre-gl.css');
      const lib = await this.loadLibrary();
      lib.setWorkerUrl(new URL('vendor/maplibre/maplibre-gl-worker.mjs', document.baseURI).href);
      const container = this.glContainer()?.nativeElement;
      if (!container) {
        fail('The map could not be created.');
        return;
      }
      const map = new lib.Map({ container, style: styleUrl, center: [0, 20], zoom: 1, attributionControl: { compact: true } });
      this.map = map as unknown as MapLike;
      let loaded = false;
      const timer = setTimeout(() => { if (!loaded) fail('The map style did not load in time.'); }, MAP_LOAD_TIMEOUT_MS);
      map.on('error', () => { if (!loaded) { clearTimeout(timer); fail('The map style could not be loaded.'); } });
      map.on('load', () => {
        loaded = true;
        clearTimeout(timer);
        this.addLayers(map as unknown as MapLike & { addSource(id: string, s: unknown): void; addLayer(l: unknown): void });
        this.engine.set('maplibre');
      });
    } catch {
      fail('The map library could not be loaded.');
    }
  }

  private addLayers(map: MapLike & { addSource(id: string, s: unknown): void; addLayer(l: unknown): void }): void {
    const css = getComputedStyle(this.host.nativeElement);
    const color = (name: string, fallback: string) => css.getPropertyValue(name).trim() || fallback;
    map.addSource('receivers', { type: 'geojson', data: toGeoJson(this.pins()) });
    const statusColor = ['match', ['get', 'status'],
      'open', color('--color-success', '#10b981'), 'full', color('--color-warning', '#f59e0b'), color('--color-text-muted', '#94a3b8')];
    map.addLayer({ id: 'receivers', type: 'circle', source: 'receivers',
      paint: { 'circle-radius': 4, 'circle-color': statusColor, 'circle-stroke-width': 1, 'circle-stroke-color': color('--color-surface', '#131a26') } });
    map.addLayer({ id: 'receivers-active', type: 'circle', source: 'receivers', filter: ['in', ['get', 'id'], ['literal', []]],
      paint: { 'circle-radius': 8, 'circle-color': statusColor, 'circle-stroke-width': 3, 'circle-stroke-color': color('--color-text', '#e2e8f0') } });
    map.on('click', 'receivers', (e: { features?: { properties?: { id?: string } }[] }) => {
      const id = e.features?.[0]?.properties?.id;
      if (id) this.pick.emit(id);
    });
    map.on('mouseenter', 'receivers', (e: { features?: { properties?: { id?: string } }[] }) => {
      map.getCanvas().style.cursor = 'pointer';
      this.hover.emit(e.features?.[0]?.properties?.id ?? null);
    });
    map.on('mouseleave', 'receivers', () => {
      map.getCanvas().style.cursor = '';
      this.hover.emit(null);
    });
  }
}

function toGeoJson(pins: Pin[]): unknown {
  return {
    type: 'FeatureCollection',
    features: pins.map((p) => ({
      type: 'Feature',
      geometry: { type: 'Point', coordinates: [p.lon, p.lat] },
      properties: { id: p.id, name: p.name, status: p.status },
    })),
  };
}

function ensureStylesheet(href: string): void {
  if (document.querySelector(`link[data-maplibre]`)) return;
  const link = document.createElement('link');
  link.rel = 'stylesheet';
  link.href = href;
  link.setAttribute('data-maplibre', '');
  document.head.appendChild(link);
}
