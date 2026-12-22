import { geoEquirectangular, geoPath } from 'd3-geo';
import type { FeatureCollection, MultiLineString } from 'geojson';
import { feature, mesh } from 'topojson-client';
import type { GeometryCollection, Topology } from 'topojson-specification';
import world from 'world-atlas/countries-110m.json';

/** SVG path data for the offline world layer: filled land (one path per country) and shared land borders. */
export interface WorldPaths {
  land: { id: string; name: string; d: string }[];
  borders: string;
}

/**
 * Plate carrée onto the 360 × 180 box the map pins use (x = lon + 180, y = 90 − lat, see rf-math `project`):
 * one degree is one SVG unit, so scale = 180 / π and the origin is the centre of the box.
 */
export function worldProjection() {
  return geoEquirectangular().scale(180 / Math.PI).translate([180, 90]).precision(0.1);
}

let cached: WorldPaths | null = null;

/**
 * Natural Earth 1:110m countries from the bundled world-atlas package (public domain data, ISC package): decoded once
 * from the static JSON import, so drawing the map makes no network request.
 */
export function worldPaths(): WorldPaths {
  if (cached) return cached;
  const topology = world as unknown as Topology<{ countries: GeometryCollection<{ name: string }> }>;
  const countries = topology.objects.countries;
  const path = geoPath(worldProjection());
  const collection = feature(topology, countries) as FeatureCollection<GeoJSON.Geometry, { name: string }>;
  const land = collection.features
    .map((f, i) => ({ id: String(f.id ?? i), name: f.properties?.name ?? '', d: path(f) ?? '' }))
    .filter((c) => c.d.length > 0);
  const borders = path(mesh(topology, countries, (a, b) => a !== b) as MultiLineString) ?? '';
  cached = { land, borders };
  return cached;
}
