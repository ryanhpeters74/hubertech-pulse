/** Mirrors the DTOs exposed by Hubertech.Pulse.Api (camelCase JSON). */

export type ModuleSummaryStatus = 'ok' | 'warning' | 'error';

export interface ModuleMetric {
  label: string;
  value: string;
  unit?: string | null;
}

export interface ModuleSummary {
  moduleKey: string;
  displayName: string;
  routePath: string;
  status: ModuleSummaryStatus;
  headline: string;
  metrics: ModuleMetric[];
  updatedUtc: string;
}

export interface DashboardSummary {
  generatedUtc: string;
  moduleCount: number;
  modules: ModuleSummary[];
}

export interface GlobalSearchHit {
  moduleKey: string;
  title: string;
  subtitle?: string | null;
  routePath?: string | null;
  externalUrl?: string | null;
  badge?: string | null;
}

export interface GlobalSearchResponse {
  query: string;
  total: number;
  hits: GlobalSearchHit[];
}

export interface HealthResponse {
  status: 'Healthy' | 'Degraded';
  database: { provider: string; status: 'Connected' | 'Unavailable' };
  serverTimeUtc: string;
}

/** GET /api/system/activity: in-memory state of automatic background discovery / sync. */
export interface ModuleActivity {
  moduleKey: string;
  isRunning: boolean;
  phase: string;
  discovered: number;
  added: number;
  healed: number;
  quarantined: number;
  lastMessage?: string | null;
  startedUtc?: string | null;
  finishedUtc?: string | null;
}

export interface ActivitySnapshot {
  autoDiscoveryEnabled: boolean;
  modules: ModuleActivity[];
  updatedUtc: string;
}
