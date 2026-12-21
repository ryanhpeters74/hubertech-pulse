import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { DatePipe } from '@angular/common';
import { RouterLink } from '@angular/router';
import { ModuleMetric, ModuleSummary } from '../core/api.models';

const STATUS_LABELS: Record<ModuleSummary['status'], string> = {
  ok: 'Operational',
  warning: 'Needs attention',
  error: 'Unavailable',
};

/** Values longer than this (e.g. "2026-12-21 05:39", "3 running") get a full-width tile. */
const SHORT_VALUE_MAX = 6;

export interface MetricCell {
  readonly metric: ModuleMetric;
  /** Spans both columns of the two-column metric grid. */
  readonly wide: boolean;
}

/**
 * Lays metrics out for a two-column grid: short values pair up first, then long values
 * take full rows. An odd short value out is widened so no row is left half empty.
 */
export function layoutMetrics(metrics: readonly ModuleMetric[]): MetricCell[] {
  const isLong = (m: ModuleMetric) => `${m.value}${m.unit ? ` ${m.unit}` : ''}`.length > SHORT_VALUE_MAX;
  const short = metrics.filter((m) => !isLong(m));
  const long = metrics.filter(isLong);
  return [
    ...short.map((metric, i) => ({ metric, wide: short.length % 2 === 1 && i === short.length - 1 })),
    ...long.map((metric) => ({ metric, wide: true })),
  ];
}

/** One module tile. Renders an h3, so place it inside an h2-headed section. */
@Component({
  selector: 'app-module-summary-card',
  imports: [DatePipe, RouterLink],
  templateUrl: './module-summary-card.html',
  styleUrl: './module-summary-card.css',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class ModuleSummaryCard {
  readonly summary = input.required<ModuleSummary>();
  readonly showLink = input(true);

  protected readonly statusLabel = computed(() => STATUS_LABELS[this.summary().status] ?? this.summary().status);
  protected readonly metricCells = computed(() => layoutMetrics(this.summary().metrics));
}
