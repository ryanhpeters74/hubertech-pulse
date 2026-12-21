/** Mirrors the /api/autodesk DTOs (camelCase JSON). */

export type SnippetLanguage = 'csharp' | 'powershell' | 'lisp' | 'xml' | 'json' | 'text';
export type FeedSourceKind = 'RssAtom' | 'GitHubReleases' | 'StackExchange';
export type SourceState = 'Active' | 'Candidate' | 'Stale' | 'Quarantined' | 'Retired';
export type DiscoveredVia = 'Seed' | 'GitHubSearch' | 'StackExchange' | 'Marginalia' | 'LinkCrawl' | 'Blogroll' | 'Registry' | 'Manual';
export type OriginChannel = 'RssAtom' | 'GitHubReleasesAtom' | 'StackExchangeApi';
/** The feed's Channel filter (and each item's / source's `channel`). */
export type Channel = 'blogs' | 'stackoverflow' | 'github';

export const SOURCE_STATES: readonly SourceState[] = ['Active', 'Candidate', 'Stale', 'Quarantined', 'Retired'];

export const CHANNELS: readonly { id: Channel | ''; label: string }[] = [
  { id: '', label: 'All' },
  { id: 'blogs', label: 'Blogs & News' },
  { id: 'stackoverflow', label: 'Stack Overflow' },
  { id: 'github', label: 'GitHub Releases' },
];
export type ItemSort = 'newest' | 'oldest' | 'source';

export interface AutodeskConfig {
  products: string[];
  versions: string[];
  topicKeywords: string[];
  languages: SnippetLanguage[];
  sourceKinds: FeedSourceKind[];
  syncIntervalMinutes: number;
}

export interface AutodeskStats {
  unread: number;
  bookmarked: number;
  activeSources: number;
  totalSources: number;
  sourcesWithErrors: number;
  lastSyncUtc: string | null;
  productUnread: { product: string; unread: number }[];
}

export interface FeedSource {
  id: string;
  name: string;
  feedUrl: string;
  kind: FeedSourceKind;
  defaultProductsCsv: string;
  defaultTagsCsv: string;
  isEnabled: boolean;
  lastModifiedUtc: string | null;
  lastSyncedUtc: string | null;
  lastError: string | null;
  itemCount: number;
  state: SourceState;
  consecutiveFailures: number;
  nextRetryUtc: string | null;
  lastSuccessUtc: string | null;
  lastPublishedUtc: string | null;
  lastHttpStatus: number | null;
  qualityScore: number | null;
  userPinned: boolean;
  discoveredVia: DiscoveredVia;
  originChannel: OriginChannel;
  channel: Channel;
  siteRootUrl: string | null;
  stateChangedUtc: string | null;
  healedFromUrl: string | null;
  healedUtc: string | null;
}

/** GET /api/autodesk/discovery: what automatic discovery will do (secrets are never returned). */
export interface DiscoveryStatus {
  autoDiscoveryEnabled: boolean;
  autoDiscoverOnStartup: boolean;
  discoveryIntervalHours: number;
  stackExchangeEnabled: boolean;
  stackExchangeKeyConfigured: boolean;
  stackExchangeTags: string[];
  gitHubEnabled: boolean;
  gitHubTokenConfigured: boolean;
  blogrollEnabled: boolean;
  minKeywordMatches: number;
  isDiscovering: boolean;
  lastDiscoveryUtc: string | null;
}

export interface CreateSourceInput {
  name: string;
  feedUrl: string;
  kind: FeedSourceKind;
  defaultProductsCsv: string;
  defaultTagsCsv: string;
}

export interface UpdateSourceInput {
  name?: string;
  isEnabled?: boolean;
  defaultProductsCsv?: string;
  defaultTagsCsv?: string;
  userPinned?: boolean;
  /** Manual lifecycle override. */
  state?: 'Active' | 'Retired';
}

export interface SyncResult {
  sourceId: string;
  sourceName: string;
  inserted: number;
  updated: number;
  skipped: number;
  notModified: boolean;
  error: string | null;
  healedUrl?: string | null;
  state?: SourceState | null;
}

export interface FeedItem {
  id: string;
  sourceId: string;
  sourceName: string;
  title: string;
  url: string;
  author: string | null;
  publishedUtc: string | null;
  fetchedUtc: string;
  summary: string;
  products: string[];
  versions: string[];
  tags: string[];
  isRead: boolean;
  isBookmarked: boolean;
  channel: Channel;
  /** Stack Overflow questions only. */
  scoreOrVotes: number | null;
  answerCount: number | null;
  isAnswered: boolean | null;
}

export interface ItemPage {
  page: number;
  pageSize: number;
  total: number;
  totalPages: number;
  items: FeedItem[];
}

export interface ItemFilters {
  q: string;
  products: string[];
  versions: string[];
  tags: string[];
  sourceId: string;
  channel: Channel | '';
  unreadOnly: boolean;
  bookmarkedOnly: boolean;
  sort: ItemSort;
  page: number;
}

export const EMPTY_FILTERS: ItemFilters = {
  q: '',
  products: [],
  versions: [],
  tags: [],
  sourceId: '',
  channel: '',
  unreadOnly: false,
  bookmarkedOnly: false,
  sort: 'newest',
  page: 1,
};

export interface Snippet {
  id: string;
  pulseItemId: string | null;
  title: string;
  language: SnippetLanguage;
  code: string;
  products: string[];
  versions: string[];
  notes: string;
  createdUtc: string;
  updatedUtc: string;
}

export interface SnippetInput {
  title: string;
  language: SnippetLanguage;
  code: string;
  products: string[];
  versions: string[];
  notes: string;
  pulseItemId: string | null;
}

/** An editor session: a new snippet (optionally pre-filled from a feed item) or an existing one. */
export interface SnippetDraft {
  id: string | null;
  input: SnippetInput;
}
