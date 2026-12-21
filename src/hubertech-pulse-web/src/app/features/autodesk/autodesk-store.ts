import { DestroyRef, Injectable, inject, signal } from '@angular/core';
import { ModuleActivity } from '../../core/api.models';
import { AnnouncerService } from '../../core/announcer.service';
import { PulseApiService } from '../../core/pulse-api.service';
import { AutodeskApiService, errorMessage } from './autodesk-api.service';
import { AutodeskConfig, AutodeskStats, DiscoveryStatus, FeedItem, FeedSource, SnippetDraft } from './autodesk.models';

/** Poll cadence for /api/system/activity while Autodesk background work is running (same as the Overview strip). */
export const AUTODESK_ACTIVITY_POLL_MS = 3_000;
export const AUTODESK_MODULE_KEY = 'autodesk';

export type AutodeskTab = 'feed' | 'snippets';

/** State shared by the Autodesk page, its panels and the feed drawer. Provided per page instance. */
@Injectable()
export class AutodeskStore {
  private readonly api = inject(AutodeskApiService);
  private readonly announcer = inject(AnnouncerService);
  private readonly pulseApi = inject(PulseApiService);
  private pollTimer?: ReturnType<typeof setTimeout>;
  private destroyed = false;

  readonly config = signal<AutodeskConfig | null>(null);
  readonly configError = signal(false);
  readonly stats = signal<AutodeskStats | null>(null);
  readonly sources = signal<FeedSource[]>([]);
  readonly activeTab = signal<AutodeskTab>('feed');

  /** Bumped whenever stored items change outside the feed list (sync, feed edits), to trigger a reload. */
  readonly itemsVersion = signal(0);

  /** Set by "Save Snippet" in the feed; consumed by the snippets panel. */
  readonly pendingSnippet = signal<SnippetDraft | null>(null);

  /** Autodesk background sync/discovery as reported by /api/system/activity (null until loaded or never run). */
  readonly activity = signal<ModuleActivity | null>(null);
  /** False when the AutoDiscovery kill switch is off; null until known. */
  readonly autoDiscoveryEnabled = signal<boolean | null>(null);
  readonly discovery = signal<DiscoveryStatus | null>(null);
  /** True while a poll is scheduled (exposed for tests). */
  readonly polling = signal(false);

  constructor() {
    inject(DestroyRef).onDestroy(() => {
      this.destroyed = true;
      clearTimeout(this.pollTimer);
    });
  }

  load(): void {
    this.api.config().subscribe({
      next: (config) => this.config.set(config),
      error: () => this.configError.set(true),
    });
    this.refreshStats();
    this.refreshSources();
    this.refreshActivity();
    this.refreshDiscovery();
  }

  refreshDiscovery(): void {
    this.api.discoveryStatus().subscribe({ next: (status) => this.discovery.set(status), error: () => undefined });
  }

  /**
   * Loads the module's activity, then polls only while it is running. When a run finishes, the items, counts and
   * sources are refreshed and the outcome is announced once.
   */
  refreshActivity(): void {
    this.pulseApi.getActivity().subscribe({
      next: (snapshot) => {
        const previous = this.activity();
        const next = snapshot.modules.find((m) => m.moduleKey === AUTODESK_MODULE_KEY) ?? null;
        this.autoDiscoveryEnabled.set(snapshot.autoDiscoveryEnabled);
        this.activity.set(next);
        if (previous?.isRunning && next && !next.isRunning) {
          this.announcer.announce(`Autodesk Pulse: ${next.lastMessage ?? 'background work finished'}.`);
          this.invalidate();
          this.refreshDiscovery();
        }
        this.schedulePoll(!!next?.isRunning);
      },
      error: () => this.schedulePoll(false),
    });
  }

  /** POST /discover; progress then shows through the activity badge. Resolves to a message for the caller. */
  startDiscovery(done: (message: string) => void): void {
    this.api.discover().subscribe({
      next: () => {
        done('Discovery started. New sources appear in Sources & Health as they are checked.');
        this.refreshActivity();
      },
      error: (error: unknown) => {
        done(errorMessage(error, 'Discovery could not be started.'));
        this.refreshActivity();
      },
    });
  }

  private schedulePoll(again: boolean): void {
    clearTimeout(this.pollTimer);
    const poll = again && !this.destroyed;
    this.polling.set(poll);
    if (poll) this.pollTimer = setTimeout(() => this.refreshActivity(), AUTODESK_ACTIVITY_POLL_MS);
  }

  refreshStats(): void {
    this.api.stats().subscribe({ next: (stats) => this.stats.set(stats), error: () => undefined });
  }

  refreshSources(): void {
    this.api.sources().subscribe({ next: (sources) => this.sources.set(sources), error: () => undefined });
  }

  /** After sync or feed changes: refresh counts, sources and the visible list. */
  invalidate(): void {
    this.refreshStats();
    this.refreshSources();
    this.itemsVersion.update((v) => v + 1);
  }

  saveSnippetFrom(item: FeedItem): void {
    this.pendingSnippet.set({
      id: null,
      input: {
        title: item.title.slice(0, 200),
        language: 'csharp',
        code: '',
        products: item.products.filter((p) => this.config()?.products.includes(p) ?? true),
        versions: [...item.versions],
        notes: item.url,
        pulseItemId: item.id,
      },
    });
    this.activeTab.set('snippets');
    this.announcer.announce(`New snippet from “${item.title}”. Paste the code, then save.`);
  }
}
