import { ChangeDetectionStrategy, Component, computed, inject } from '@angular/core';
import { project, routePath } from './rf-math';
import { RfStore } from './rf-store';
import { worldPaths } from './world-atlas';

interface PlotPoint {
  key: string;
  kind: 'home' | 'target' | 'log';
  label: string;
  locator: string;
  lat: number;
  lon: number;
  x: number;
  y: number;
  distanceKm: number | null;
  bearingDeg: number | null;
}

const LATS = [-60, -30, 0, 30, 60];
const LONS = [-150, -120, -90, -60, -30, 0, 30, 60, 90, 120, 150];

/**
 * Offline equirectangular plot: bundled Natural Earth coastlines and borders, graticule, home QTH, the calculator target and logged locators, with great-circle
 * routes from home. Nothing is fetched (no tiles, no map library); the table below repeats every plotted point.
 */
@Component({
  selector: 'app-rf-map',
  template: `
    <section class="panel card" aria-labelledby="map-heading">
      <h2 id="map-heading">Plot</h2>
      <svg class="map" viewBox="0 0 360 180" role="img" aria-labelledby="map-title map-desc" focusable="false">
        <title id="map-title">World plot of home, target and logged grid squares</title>
        <desc id="map-desc">{{ description() }}</desc>
        <rect class="map__sea" x="0" y="0" width="360" height="180" />
        <g class="map__land" aria-hidden="true">@for (c of world.land; track c.id) { <path [attr.d]="c.d" /> }</g>
        <path class="map__borders" aria-hidden="true" [attr.d]="world.borders" />
        @for (lat of lats; track lat) { <line class="map__grid" [class.map__grid--major]="lat === 0" x1="0" x2="360" [attr.y1]="90 - lat" [attr.y2]="90 - lat" /> }
        @for (lon of lons; track lon) { <line class="map__grid" [class.map__grid--major]="lon === 0" y1="0" y2="180" [attr.x1]="lon + 180" [attr.x2]="lon + 180" /> }
        @for (route of routes(); track route.key) { <path class="map__route" [class.map__route--target]="route.target" [attr.d]="route.d" /> }
        @for (p of points(); track p.key) {
          @switch (p.kind) {
            @case ('home') { <rect class="map__home" [attr.x]="p.x - 2.6" [attr.y]="p.y - 2.6" width="5.2" height="5.2" /> }
            @case ('target') { <path class="map__target" [attr.d]="diamond(p)" /> }
            @default { <circle class="map__log" [attr.cx]="p.x" [attr.cy]="p.y" r="1.8" /> }
          }
        }
      </svg>
      <ul class="legend" aria-hidden="true">
        <li><svg viewBox="0 0 10 10"><rect class="map__home" x="2" y="2" width="6" height="6" /></svg>Home</li>
        <li><svg viewBox="0 0 10 10"><path class="map__target" d="M5 1 L9 5 L5 9 L1 5 Z" /></svg>Target</li>
        <li><svg viewBox="0 0 10 10"><circle class="map__log" cx="5" cy="5" r="3" /></svg>Logged capture</li>
      </ul>

      <div class="table-wrap" role="region" aria-labelledby="map-table-caption" tabindex="0">
        <table class="data-table">
          <caption id="map-table-caption">Plotted points ({{ points().length }})</caption>
          <thead><tr>
            <th scope="col">Point</th><th scope="col">Locator</th><th scope="col" class="num">Latitude</th>
            <th scope="col" class="num">Longitude</th><th scope="col" class="num">Distance (km)</th><th scope="col" class="num">Bearing (°)</th>
          </tr></thead>
          <tbody>
            @for (p of points(); track p.key) {
              <tr>
                <th scope="row">{{ p.label }}</th><td class="mono">{{ p.locator }}</td>
                <td class="num">{{ p.lat.toFixed(4) }}</td><td class="num">{{ p.lon.toFixed(4) }}</td>
                <td class="num">{{ p.distanceKm ?? '—' }}</td><td class="num">{{ p.bearingDeg ?? '—' }}</td>
              </tr>
            } @empty {
              <tr><td colspan="6" class="muted">Enter a home grid, a target grid, or log captures with a locator.</td></tr>
            }
          </tbody>
        </table>
      </div>
    </section>
  `,
  styleUrls: ['./rf-panels.css', './rf-map.css'],
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class RfMap {
  private readonly store = inject(RfStore);
  protected readonly lats = LATS;
  protected readonly lons = LONS;
  protected readonly world = worldPaths();

  protected readonly points = computed<PlotPoint[]>(() => {
    const points: PlotPoint[] = [];
    const add = (key: string, kind: PlotPoint['kind'], label: string, locator: string, lat: number, lon: number, distanceKm: number | null, bearingDeg: number | null) =>
      points.push({ key, kind, label, locator, lat, lon, ...project({ lat, lon }), distanceKm, bearingDeg });

    const home = this.store.home();
    if (home) add('home', 'home', 'Home', home.locator, home.latitude, home.longitude, null, null);
    const target = this.store.target();
    if (target) add('target', 'target', 'Target', target.locator, target.latitude, target.longitude, target.distanceKm, target.bearingDeg);
    for (const log of this.store.plottedLogs()) {
      if (log.latitude == null || log.longitude == null || !log.gridLocator) continue;
      const label = `${log.callsignOrId ?? log.moduleName} (${log.mode})`;
      // Distance/bearing are recomputed against the current home only in the calculator; logs keep what was stored.
      add(`log-${log.id}`, 'log', label, log.gridLocator, log.latitude, log.longitude,
        log.distanceKm == null ? null : Math.round(log.distanceKm * 10) / 10, log.bearingDeg == null ? null : Math.round(log.bearingDeg * 10) / 10);
    }
    return points;
  });

  protected readonly routes = computed(() => {
    const home = this.points().find((p) => p.kind === 'home');
    if (!home) return [];
    return this.points()
      .filter((p) => p.kind !== 'home')
      .map((p) => ({ key: p.key, target: p.kind === 'target', d: routePath({ lat: home.lat, lon: home.lon }, { lat: p.lat, lon: p.lon }) }));
  });

  protected readonly description = computed(() => {
    const pts = this.points();
    if (pts.length === 0) return 'Empty graticule. No points are plotted yet.';
    const home = pts.find((p) => p.kind === 'home');
    const target = pts.find((p) => p.kind === 'target');
    const logs = pts.filter((p) => p.kind === 'log').length;
    const parts = [
      home ? `Home at ${home.locator}.` : 'No home grid set.',
      target ? `Target ${target.locator}${target.distanceKm != null ? `, ${target.distanceKm} km at ${target.bearingDeg}°` : ''}.` : '',
      `${logs} logged ${logs === 1 ? 'capture' : 'captures'} plotted.`,
      home && pts.length > 1 ? 'Great-circle routes are drawn from home. The table below lists every point.' : 'The table below lists every point.',
    ];
    return parts.filter(Boolean).join(' ');
  });

  protected diamond(p: PlotPoint): string {
    const r = 3.4;
    return `M${p.x} ${p.y - r} L${p.x + r} ${p.y} L${p.x} ${p.y + r} L${p.x - r} ${p.y} Z`;
  }
}
