import { FrequencyUnit } from './rf.models';

/** 4- or 6-character Maidenhead locator (fields A–R, squares 0–9, subsquares a–x), case-insensitive. */
export const GRID_PATTERN = /^[A-Ra-r]{2}[0-9]{2}([A-Xa-x]{2})?$/;

export const UNIT_FACTORS: Record<FrequencyUnit, number> = { kHz: 1e3, MHz: 1e6, GHz: 1e9 };

export function isGrid(value: string | null | undefined): boolean {
  return !!value && GRID_PATTERN.test(value.trim());
}

/** Canonical display form: FN31pr. */
export function normalizeGrid(value: string): string {
  const v = value.trim();
  return v.slice(0, 4).toUpperCase() + v.slice(4).toLowerCase();
}

/** Integer Hz, or null when the value is not a positive finite number. */
export function toHz(value: number | string, unit: FrequencyUnit): number | null {
  const n = typeof value === 'number' ? value : Number(String(value).trim());
  if (!Number.isFinite(n) || n <= 0) return null;
  return Math.round(n * UNIT_FACTORS[unit]);
}

/** MHz with at least three decimals and no trailing zeros beyond that: 144.390, 1420.405751. */
export function formatMHz(hz: number): string {
  const fixed = (hz / 1e6).toFixed(6);
  return fixed.replace(/(\.\d{3}\d*?)0+$/, '$1');
}

export function formatRange(startHz: number, endHz: number): string {
  return startHz === endHz ? formatMHz(startHz) : `${formatMHz(startHz)}–${formatMHz(endHz)}`;
}

// ------------------------------------------------------------------ Plotting

export interface LonLat {
  lon: number;
  lat: number;
}

const rad = (d: number) => (d * Math.PI) / 180;
const deg = (r: number) => (r * 180) / Math.PI;

/** Points along the great circle from a to b (spherical linear interpolation of unit vectors). */
export function greatCircle(a: LonLat, b: LonLat, steps = 64): LonLat[] {
  const toVec = (p: LonLat) => [Math.cos(rad(p.lat)) * Math.cos(rad(p.lon)), Math.cos(rad(p.lat)) * Math.sin(rad(p.lon)), Math.sin(rad(p.lat))];
  const va = toVec(a);
  const vb = toVec(b);
  const dot = Math.min(1, Math.max(-1, va[0] * vb[0] + va[1] * vb[1] + va[2] * vb[2]));
  const omega = Math.acos(dot);
  if (omega < 1e-9 || Math.abs(omega - Math.PI) < 1e-9) return [a, b]; // same point, or antipodal (no unique path)

  const points: LonLat[] = [];
  for (let i = 0; i <= steps; i++) {
    const t = i / steps;
    const s1 = Math.sin((1 - t) * omega) / Math.sin(omega);
    const s2 = Math.sin(t * omega) / Math.sin(omega);
    const x = s1 * va[0] + s2 * vb[0];
    const y = s1 * va[1] + s2 * vb[1];
    const z = s1 * va[2] + s2 * vb[2];
    points.push({ lon: deg(Math.atan2(y, x)), lat: deg(Math.atan2(z, Math.hypot(x, y))) });
  }
  return points;
}

/** Equirectangular projection into a 360 × 180 viewBox. */
export function project(p: LonLat): { x: number; y: number } {
  return { x: p.lon + 180, y: 90 - p.lat };
}

/** SVG path data for a great-circle route, broken where it crosses the antimeridian. */
export function routePath(a: LonLat, b: LonLat): string {
  const segments: LonLat[][] = [[]];
  let previous: LonLat | null = null;
  for (const point of greatCircle(a, b)) {
    if (previous && Math.abs(point.lon - previous.lon) > 180) segments.push([]);
    segments[segments.length - 1].push(point);
    previous = point;
  }
  return segments
    .filter((s) => s.length > 1)
    .map((s) => s.map((p, i) => {
      const { x, y } = project(p);
      return `${i === 0 ? 'M' : 'L'}${x.toFixed(2)} ${y.toFixed(2)}`;
    }).join(' '))
    .join(' ');
}

/** Center of a 4- or 6-character Maidenhead locator, or null when it is not valid. */
export function decodeGrid(value: string | null | undefined): LonLat | null {
  if (!isGrid(value)) return null;
  const g = normalizeGrid(value!);
  const A = 'A'.charCodeAt(0);
  const a = 'a'.charCodeAt(0);
  let lon = (g.charCodeAt(0) - A) * 20 - 180 + Number(g[2]) * 2;
  let lat = (g.charCodeAt(1) - A) * 10 - 90 + Number(g[3]);
  if (g.length === 6) {
    lon += ((g.charCodeAt(4) - a) + 0.5) * (2 / 24);
    lat += ((g.charCodeAt(5) - a) + 0.5) * (1 / 24);
  } else {
    lon += 1;
    lat += 0.5;
  }
  return { lon, lat };
}
