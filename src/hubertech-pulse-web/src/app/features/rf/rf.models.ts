export type TunerMode = 'OutOfRange' | 'DirectSampling' | 'Quadrature';
export type FrequencyUnit = 'kHz' | 'MHz' | 'GHz';
export type LogSortField = 'capturedUtc' | 'frequencyHz' | 'moduleName' | 'mode' | 'distanceKm' | 'snrDb';

export interface RfConfig {
  defaultHomeGrid: string | null;
  modules: string[];
  dipoleSuitabilities: string[];
  /** MapLibre style URL; empty = the built-in offline SVG world map. */
  mapStyleUrl?: string;
  liveDiscovery?: boolean;
  tuneModes?: string[];
}

export interface GridPoint {
  locator: string;
  latitude: number;
  longitude: number;
}

export interface GridResult extends GridPoint {
  from: GridPoint | null;
  distanceKm: number | null;
  distanceMi: number | null;
  bearingDeg: number | null;
}

export interface RfBand {
  id: string;
  moduleName: string;
  label: string;
  startHz: number;
  endHz: number;
  modulation: string;
  dipoleSuitability: string;
  notes: string;
}

export interface V3Check {
  frequencyHz: number;
  supported: boolean;
  mode: TunerMode;
  modeLabel: string;
  warnings: string[];
  notes: string[];
  bands: RfBand[];
}

export interface RfLog {
  id: string;
  capturedUtc: string;
  moduleName: string;
  frequencyHz: number;
  mode: string;
  gridLocator: string | null;
  latitude: number | null;
  longitude: number | null;
  distanceKm: number | null;
  bearingDeg: number | null;
  snrDb: number | null;
  callsignOrId: string | null;
  notes: string | null;
  sourceFileName: string | null;
}

export interface RfLogPage {
  page: number;
  pageSize: number;
  total: number;
  totalPages: number;
  items: RfLog[];
}

export interface LogQuery {
  q: string;
  module: string;
  sort: LogSortField;
  dir: 'asc' | 'desc';
  page: number;
}

export interface CreateLogInput {
  capturedUtc: string;
  moduleName: string;
  frequencyHz: number | null;
  mode: string;
  gridLocator: string | null;
  snrDb: number | null;
  callsignOrId: string | null;
  notes: string | null;
}

export interface ImportResult {
  imported: number;
  skipped: number;
  errors: { row: number; message: string }[];
}

export interface RfBookmark {
  id: string;
  name: string;
  url: string;
  frequencyHz: number | null;
  mode: string | null;
  gridLocator: string | null;
  notes: string | null;
  createdUtc: string;
}

export interface CreateBookmarkInput {
  name: string;
  url: string;
  frequencyHz: number | null;
  mode: string | null;
  gridLocator: string | null;
  notes: string | null;
}

export const MODE_BADGES: Record<TunerMode, { label: string; badge: string }> = {
  DirectSampling: { label: 'Direct Sampling', badge: 'badge--warning' },
  Quadrature: { label: 'Quadrature', badge: 'badge--ok' },
  OutOfRange: { label: 'Out of Range', badge: 'badge--error' },
};

export const DIPOLE_BADGES: Record<string, string> = {
  Yes: 'badge--ok',
  'VHF only': 'badge--warning',
  Marginal: 'badge--warning',
  No: 'badge--error',
};

// ------------------------------------------------------------------ Live receivers

export type TuneMode = 'usb' | 'lsb' | 'cw' | 'am' | 'nfm' | 'fm';
export type ReceiverSort = 'latency' | 'uptime' | 'users' | 'name' | 'distance';
export type ReceiverStatus = 'open' | 'full' | 'offline';

export interface LiveReceiver {
  id: string;
  name: string;
  url: string;
  hostname: string;
  port: number;
  gridLocator: string | null;
  latitude: number | null;
  longitude: number | null;
  centerFrequencyHz: number | null;
  bandwidthHz: number | null;
  rangeStartHz: number | null;
  rangeEndHz: number | null;
  users: number;
  maxUsers: number;
  isFull: boolean;
  software: string;
  backend: string | null;
  version: string | null;
  antenna: string | null;
  source: string;
  isOnline: boolean;
  latencyMs: number | null;
  uptimePercent: number | null;
  lastCheckedUtc: string | null;
  lastSeenUtc: string;
  distanceKm: number | null;
  bearingDeg: number | null;
  deepLinkUrl: string;
  /** The API can relay this receiver live (an online UberSDR node, streaming enabled). Confirmed again via capabilities. */
  liveTuning?: boolean;
}

/** GET /api/rf/stream/capabilities */
export interface StreamCapabilities {
  receiverId: string;
  name: string;
  software: string;
  supported: boolean;
  adapterKey: string | null;
  modes: string[];
  reason: string | null;
  maxSessions: number;
  activeSessions: number;
}

export interface LiveReceiverList {
  total: number;
  matched: number;
  fromGrid: string | null;
  items: LiveReceiver[];
}

export interface LiveReceiverStats {
  total: number;
  online: number;
  listeners: number;
  medianLatencyMs: number | null;
  bySoftware: { software: string; total: number; online: number }[];
  lastRegistrySyncUtc: string | null;
  lastProbeUtc: string | null;
  isRunning: boolean;
  phase: string | null;
  autoDiscovery: boolean;
  lastSyncError: string | null;
  registryUrl: string | null;
  probeIntervalSeconds: number;
}

export interface ReceiverQuery {
  q: string;
  freqHz: number | null;
  minHz: number | null;
  maxHz: number | null;
  software: string;
  onlineOnly: boolean;
  hasOpenSlots: boolean;
  sort: ReceiverSort;
  tuneMode: TuneMode | '';
  fromGrid: string | null;
}

export interface BandPreset {
  key: string;
  label: string;
  minHz: number | null;
  maxHz: number | null;
}

/** Band filters; a receiver matches when its tuning range overlaps the band at all. */
export const BAND_PRESETS: BandPreset[] = [
  { key: 'all', label: 'All', minHz: null, maxHz: null },
  { key: 'lf', label: 'VLF/LF', minHz: 3_000, maxHz: 300_000 },
  { key: 'mw', label: 'AM Broadcast', minHz: 530_000, maxHz: 1_710_000 },
  { key: '160m', label: '160m', minHz: 1_800_000, maxHz: 2_000_000 },
  { key: '80m', label: '80m', minHz: 3_500_000, maxHz: 4_000_000 },
  { key: '40m', label: '40m', minHz: 7_000_000, maxHz: 7_300_000 },
  { key: '30m', label: '30m', minHz: 10_100_000, maxHz: 10_150_000 },
  { key: '20m', label: '20m', minHz: 14_000_000, maxHz: 14_350_000 },
  { key: '17m', label: '17m', minHz: 18_068_000, maxHz: 18_168_000 },
  { key: '15m', label: '15m', minHz: 21_000_000, maxHz: 21_450_000 },
  { key: '12m', label: '12m', minHz: 24_890_000, maxHz: 24_990_000 },
  { key: '10m', label: '10m', minHz: 28_000_000, maxHz: 29_700_000 },
  { key: '6m', label: '6m', minHz: 50_000_000, maxHz: 54_000_000 },
  { key: '2m', label: '2m', minHz: 144_000_000, maxHz: 148_000_000 },
  { key: '70cm', label: '70cm', minHz: 420_000_000, maxHz: 450_000_000 },
];

export const TUNE_MODES: TuneMode[] = ['usb', 'lsb', 'cw', 'am', 'nfm', 'fm'];

export const SORT_LABELS: Record<ReceiverSort, string> = {
  latency: 'Fastest response',
  uptime: 'Best 24 h uptime',
  users: 'Most listeners',
  name: 'Name',
  distance: 'Nearest',
};

export function receiverStatus(r: LiveReceiver): ReceiverStatus {
  return !r.isOnline ? 'offline' : r.isFull ? 'full' : 'open';
}

export const STATUS_LABELS: Record<ReceiverStatus, string> = {
  open: 'Online, slots open',
  full: 'Online, full',
  offline: 'Offline',
};
