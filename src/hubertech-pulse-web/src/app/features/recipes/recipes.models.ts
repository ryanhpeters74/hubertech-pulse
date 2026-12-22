export type SeedKind = 'RssAtom' | 'Sitemap' | 'SinglePage';
export type SourceState = 'Candidate' | 'Active' | 'Stale' | 'Quarantined' | 'Retired';
export type DiscoveredVia = 'Marginalia' | 'LinkCrawl' | 'OpmlImport' | 'Manual' | string;
export type RecipeSort = 'antiSeo' | 'newest' | 'fastest' | 'obscurity';

export interface RecipeSeed {
  id: string;
  name: string;
  url: string;
  kind: SeedKind;
  isEnabled: boolean;
  maxPagesPerCrawl: number;
  lastCrawledUtc: string | null;
  lastError: string | null;
  recipeCount: number;
  isCrawling: boolean;
  state: SourceState;
  discoveredVia: DiscoveredVia;
  domainHost: string | null;
  consecutiveFailures: number;
  nextRetryUtc: string | null;
  lastSuccessUtc: string | null;
  lastHttpStatus: number | null;
  avgAntiSeoScore: number;
  recipesYielded: number;
  userPinned: boolean;
  stateChangedUtc: string | null;
}

export interface CreateSeedInput {
  name: string;
  url: string;
  kind: SeedKind;
  maxPagesPerCrawl: number;
}

export interface UpdateSeedInput {
  name?: string;
  isEnabled?: boolean;
  maxPagesPerCrawl?: number;
  userPinned?: boolean;
  /** User override: Active (reinstate), Quarantined or Retired. */
  state?: 'Active' | 'Quarantined' | 'Retired';
}

export interface DiscoverInput {
  query?: string;
  page?: number;
  count?: number;
}

export interface DiscoveryRunResult {
  query: string | null;
  page: number;
  searchResults: number;
  pagesInspected: number;
  recipesAdmitted: number;
  sourcesAdded: number;
  sourcesPromoted: number;
  linkCandidates: number;
  candidatesProbed: number;
  sourcesRefreshed: number;
  healed: number;
  quarantined: number;
  rateLimited: boolean;
  cancelled: boolean;
  error: string | null;
  startedUtc: string;
  finishedUtc: string;
  /** Search hits handed to admission (Marginalia plus any Wiby fallback hits). */
  candidatesFound: number;
  rejectedByRobots: number;
  rejectedNoRecipe: number;
  rejectedLowScore: number;
  /** "HTTP 429: QPM Limit Exceeded" style detail of a failed or rate-limited search, if any. */
  searchError: string | null;
  /** 'Wiby' when the keyless fallback was asked, else null. */
  fallback: string | null;
  fallbackResults: number;
}

export interface DiscoveryStatus {
  isRunning: boolean;
  phase: string | null;
  lastRunUtc: string | null;
  nextRunUtc: string | null;
  lastResult: DiscoveryRunResult | null;
  rateLimited: boolean;
  rateLimitMessage: string | null;
  usesPublicKey: boolean;
  nextQuery: string | null;
  nextQueryPage: number;
  queryCount: number;
  sourcesByState: Record<SourceState, number>;
  autoDiscoveryEnabled: boolean;
  autoDiscoverOnStartup: boolean;
  discoveryIntervalHours: number;
  crawlIntervalHours: number;
  linkGraphEnabled: boolean;
  /** The newest search problem (this session's last run, else one stored on a query). */
  lastError: string | null;
  wibyFallbackEnabled: boolean;
}

/** What the inline discovery banner says; null hides it. */
export interface DiscoveryBanner {
  title: string;
  /** Show the "get your own Marginalia key" advice (shared public key only). */
  keyAdvice: boolean;
  rateLimited: boolean;
  error: string | null;
  /** The last run's funnel when it searched and admitted nothing. */
  zeroRun: DiscoveryRunResult | null;
  fallback: string | null;
}

export function discoveryBanner(d: DiscoveryStatus | null): DiscoveryBanner | null {
  if (!d) return null;
  const last = d.lastResult;
  const zeroRun = last && last.query && !last.cancelled && last.recipesAdmitted === 0 ? last : null;
  const error = d.lastError || null;
  if (!d.rateLimited && !error && !zeroRun) return null;
  const fallback = last?.fallback ? `${last.fallback} (keyless fallback) returned ${last.fallbackResults} ${last.fallbackResults === 1 ? 'page' : 'pages'}.` : null;
  return {
    title: d.rateLimited
      ? d.usesPublicKey ? "Marginalia's shared public search key is busy (rate limited)" : 'Marginalia is rate limiting your API key'
      : zeroRun ? `The last discovery run added no recipes for “${zeroRun.query}”` : 'The last web search had a problem',
    keyAdvice: d.rateLimited && d.usesPublicKey,
    rateLimited: d.rateLimited,
    error,
    zeroRun,
    fallback,
  };
}

export interface CrawlStatus {
  seedId: string;
  seedName: string;
  pagesProcessed: number;
  pagesLimit: number;
  inserted: number;
  updated: number;
  skipped: number;
  failed: number;
  startedUtc: string;
  cancelRequested: boolean;
}

export interface CrawlResult {
  seedId: string;
  seedName: string;
  pagesProcessed: number;
  inserted: number;
  updated: number;
  skipped: number;
  failed: number;
  cancelled: boolean;
  lastError: string | null;
}

export interface RecipeStats {
  totalRecipes: number;
  savedRecipes: number;
  seeds: number;
  activeSeeds: number;
  seedsWithErrors: number;
  domains: number;
  lastCrawlUtc: string | null;
  crawlIntervalHours: number;
  activeCrawls: CrawlStatus[];
  candidateSeeds: number;
  quarantinedSeeds: number;
}

export interface OpmlImportResult {
  added: number;
  skipped: number;
  rejected: number;
  rejections: { name: string | null; url: string; reason: string }[];
}

export interface RecipeSummary {
  id: string;
  seedId: string;
  title: string;
  sourceDomain: string;
  canonicalUrl: string;
  author: string | null;
  publishedUtc: string | null;
  crawledUtc: string;
  totalMinutes: number | null;
  hasStructuredJsonLd: boolean;
  antiSeoScore: number;
  scriptTagCount: number;
  trackerHeuristicHits: number;
  externalLinkCount: number;
  ingredientCount: number;
  instructionCount: number;
  isSaved: boolean;
}

export interface ScoreComponent {
  key: string;
  label: string;
  points: number;
  maxPoints: number;
  detail: string;
}

export interface RecipeDetail extends Omit<RecipeSummary, 'ingredientCount' | 'instructionCount'> {
  prepMinutes: number | null;
  cookMinutes: number | null;
  yieldText: string | null;
  ingredients: string[];
  instructions: string[];
  notesText: string | null;
  preambleWordCount: number;
  textToHtmlRatio: number;
  scoreBreakdown: { score: number; components: ScoreComponent[] } | null;
}

export interface RecipePage {
  page: number;
  pageSize: number;
  total: number;
  totalPages: number;
  items: RecipeSummary[];
}

export interface RecipeFilters {
  q: string;
  includeIngredients: string[];
  excludeIngredients: string[];
  maxTotalMinutes: number | null;
  jsonLdOnly: boolean;
  minScore: number;
  savedOnly: boolean;
  sort: RecipeSort;
}

export const EMPTY_RECIPE_FILTERS: RecipeFilters = {
  q: '',
  includeIngredients: [],
  excludeIngredients: [],
  maxTotalMinutes: null,
  jsonLdOnly: false,
  minScore: 0,
  savedOnly: false,
  sort: 'antiSeo',
};

export const SEED_KIND_LABELS: Record<SeedKind, string> = {
  RssAtom: 'RSS / Atom feed',
  Sitemap: 'XML sitemap',
  SinglePage: 'Single page',
};

export const SOURCE_STATES: readonly SourceState[] = ['Active', 'Candidate', 'Stale', 'Quarantined', 'Retired'];

export const SOURCE_STATE_LABELS: Record<SourceState, string> = {
  Candidate: 'Candidate',
  Active: 'Active',
  Stale: 'Stale',
  Quarantined: 'Quarantined',
  Retired: 'Retired',
};

export const SOURCE_STATE_TONES: Record<SourceState, 'ok' | 'warning' | 'error' | 'neutral'> = {
  Candidate: 'neutral',
  Active: 'ok',
  Stale: 'warning',
  Quarantined: 'error',
  Retired: 'neutral',
};

export const SOURCE_STATE_HELP: Record<SourceState, string> = {
  Candidate: 'Found by discovery; joins once one of its recipes passes the anti-SEO bar.',
  Active: 'Healthy: recipes are shown and feeds are re-checked on schedule.',
  Stale: 'Failing lately; retried with growing back-off.',
  Quarantined: 'Set aside as bloated or tracker-heavy, or after repeated failures. Its recipes are hidden unless saved.',
  Retired: 'No longer used. Reinstate it to try again.',
};

export const VIA_LABELS: Record<string, string> = {
  Marginalia: 'Marginalia search',
  LinkCrawl: 'Link from a clean site',
  OpmlImport: 'OPML import',
  Manual: 'Added by you',
};

export function describeDiscovery(r: DiscoveryRunResult): string {
  const parts: string[] = [];
  if (r.rateLimited && !r.fallback) parts.push('Marginalia was busy (rate limited), so no new pages were searched');
  else if (r.query) parts.push(`${r.recipesAdmitted} new ${r.recipesAdmitted === 1 ? 'recipe' : 'recipes'} for “${r.query}”`);
  if (r.sourcesAdded) parts.push(`${r.sourcesAdded} new ${r.sourcesAdded === 1 ? 'site' : 'sites'}`);
  if (r.linkCandidates) parts.push(`${r.linkCandidates} queued from links`);
  if (r.sourcesRefreshed) parts.push(`${r.sourcesRefreshed} refreshed`);
  if (r.healed) parts.push(`${r.healed} healed`);
  if (r.quarantined) parts.push(`${r.quarantined} quarantined`);
  const text = parts.length ? parts.join(', ') : 'nothing new';
  if (r.cancelled) return `Discovery stopped: ${text}. Recipes already found are kept.`;
  if (r.error && !r.rateLimited) return `Discovery finished with a problem: ${r.error}`;
  return `Discovery finished: ${text}.`;
}

export const SORT_LABELS: Record<RecipeSort, string> = {
  antiSeo: 'Anti-SEO score',
  newest: 'Newest',
  fastest: 'Fastest',
  obscurity: 'Most obscure site',
};

export function describeCrawl(r: CrawlResult): string {
  const counts = `${r.inserted} new, ${r.updated} updated, ${r.skipped} skipped` + (r.failed ? `, ${r.failed} failed` : '');
  if (r.cancelled) return `Crawl of ${r.seedName} stopped after ${r.pagesProcessed} pages: ${counts}.`;
  if (r.lastError && r.pagesProcessed === 0) return `Crawl of ${r.seedName} failed. ${r.lastError}`;
  return `Crawl of ${r.seedName} finished: ${counts}.`;
}
