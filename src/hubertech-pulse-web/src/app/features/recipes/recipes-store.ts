import { DestroyRef, Injectable, computed, inject, signal } from '@angular/core';
import { EMPTY, Subscription, catchError, switchMap, timer } from 'rxjs';
import { AnnouncerService } from '../../core/announcer.service';
import { errorMessage } from '../../core/api-errors';
import { RecipesApiService } from './recipes-api.service';
import { CrawlStatus, DiscoverInput, DiscoveryStatus, RecipeSeed, RecipeStats, describeCrawl, describeDiscovery, discoveryBanner } from './recipes.models';

export const CRAWL_POLL_MS = 1500;
export const DISCOVERY_POLL_MS = 2000;

/** Page-scoped state for DeepRecipes: stats, sources, live crawl progress and web discovery. */
@Injectable()
export class RecipesStore {
  private readonly api = inject(RecipesApiService);
  private readonly announcer = inject(AnnouncerService);

  readonly stats = signal<RecipeStats | null>(null);
  readonly seeds = signal<RecipeSeed[]>([]);
  readonly crawls = signal<CrawlStatus[]>([]);
  /** Bumped whenever stored recipes may have changed, so the list reloads. */
  readonly recipesVersion = signal(0);
  readonly isCrawling = computed(() => this.crawls().length > 0);
  readonly discovery = signal<DiscoveryStatus | null>(null);
  readonly isDiscovering = computed(() => this.discovery()?.isRunning ?? false);
  /** Inline discovery banner: rate limiting (key advice for the shared public key), the last search error, or a run that admitted nothing. */
  readonly banner = computed(() => discoveryBanner(this.discovery()));
  /** Sources that need a look: enabled ones with errors, plus quarantined ones. */
  readonly attentionCount = computed(() => {
    const s = this.stats();
    return s ? s.seedsWithErrors + s.quarantinedSeeds : 0;
  });

  private poll: Subscription | null = null;
  private discoveryPoll: Subscription | null = null;
  private lastProgress = '';
  private lastDiscoveryRun = '';

  constructor() {
    inject(DestroyRef).onDestroy(() => {
      this.poll?.unsubscribe();
      this.discoveryPoll?.unsubscribe();
    });
  }

  load(): void {
    this.refreshStats();
    this.refreshSeeds();
    this.refreshDiscovery();
  }

  refreshDiscovery(): void {
    this.api.discoveryStatus().subscribe({
      next: (status) => {
        this.lastDiscoveryRun = status.lastResult?.finishedUtc ?? '';
        this.discovery.set(status);
        if (status.isRunning) this.pollWhileDiscovering();
      },
      error: () => this.discovery.set(null),
    });
  }

  /** Starts a discovery run; empty keywords use the automatic query rotation. */
  startDiscovery(query: string): void {
    const input: DiscoverInput = query.trim() ? { query: query.trim() } : {};
    this.api.discover(input).subscribe({
      next: (status) => {
        this.discovery.set(status);
        this.announcer.announce(input.query ? `Searching the web for “${input.query}”` : 'Searching the web for new recipe sites');
        this.pollWhileDiscovering();
      },
      error: (error: unknown) => this.announcer.announce(errorMessage(error, 'Discovery could not start.')),
    });
  }

  stopDiscovery(): void {
    this.api.cancelDiscovery().subscribe({
      next: () => this.announcer.announce('Stopping discovery. Recipes already found are kept.'),
      error: () => this.announcer.announce('Discovery has already finished.'),
    });
  }

  /** Polls discovery status only while a run is going. */
  pollWhileDiscovering(): void {
    if (this.discoveryPoll) return;
    this.discoveryPoll = timer(DISCOVERY_POLL_MS, DISCOVERY_POLL_MS)
      // One failed poll is skipped; the next one picks the run up again.
      .pipe(switchMap(() => this.api.discoveryStatus().pipe(catchError(() => EMPTY))))
      .subscribe({
        next: (status) => {
          this.discovery.set(status);
          if (status.isRunning) {
            // Counts tick up live; the card list reloads once at the end, so it is not re-announced every poll.
            this.refreshStats();
          } else {
            this.stopDiscoveryPolling();
            const finished = status.lastResult;
            if (finished && finished.finishedUtc !== this.lastDiscoveryRun) {
              this.lastDiscoveryRun = finished.finishedUtc;
              this.announcer.announce(describeDiscovery(finished));
            }
            this.invalidate();
          }
        },
      });
  }

  private stopDiscoveryPolling(): void {
    this.discoveryPoll?.unsubscribe();
    this.discoveryPoll = null;
  }

  refreshStats(): void {
    this.api.stats().subscribe({
      next: (stats) => {
        this.stats.set(stats);
        this.crawls.set(stats.activeCrawls);
        if (stats.activeCrawls.length) this.pollWhileCrawling();
      },
      error: () => this.stats.set(null),
    });
  }

  refreshSeeds(): void {
    this.api.seeds().subscribe({ next: (seeds) => this.seeds.set(seeds), error: () => undefined });
  }

  invalidate(): void {
    this.refreshStats();
    this.refreshSeeds();
    this.recipesVersion.update((v) => v + 1);
  }

  /** Polls crawl status only while at least one crawl is running. */
  pollWhileCrawling(): void {
    if (this.poll) return;
    this.poll = timer(0, CRAWL_POLL_MS)
      .pipe(switchMap(() => this.api.crawlStatus().pipe(catchError(() => EMPTY))))
      .subscribe({
        next: (crawls) => {
          this.crawls.set(crawls);
          const progress = crawls.map((c) => `${c.seedId}:${c.inserted + c.updated}`).join('|');
          if (progress !== this.lastProgress) {
            this.lastProgress = progress;
            this.recipesVersion.update((v) => v + 1);
          }
          if (crawls.length === 0) this.stopPolling();
        },
      });
  }

  private stopPolling(): void {
    this.poll?.unsubscribe();
    this.poll = null;
    this.lastProgress = '';
    this.invalidate();
  }

  startCrawl(seed: RecipeSeed): void {
    this.announcer.announce(`Crawl of ${seed.name} started`);
    this.seeds.update((list) => list.map((s) => (s.id === seed.id ? { ...s, isCrawling: true } : s)));
    this.api.crawl(seed.id).subscribe({
      next: (result) => {
        this.announcer.announce(describeCrawl(result));
        this.invalidate();
      },
      error: (error: unknown) => {
        this.announcer.announce(`${seed.name}: ${errorMessage(error, 'the crawl could not start.')}`);
        this.invalidate();
      },
    });
    // Give the server a moment to register the crawl before the first status poll.
    setTimeout(() => this.pollWhileCrawling(), 300);
  }

  stopCrawl(seedId: string, seedName: string): void {
    this.api.cancel(seedId).subscribe({
      next: () => {
        this.announcer.announce(`Stopping the crawl of ${seedName}. Recipes already fetched are kept.`);
        this.crawls.update((list) => list.map((c) => (c.seedId === seedId ? { ...c, cancelRequested: true } : c)));
      },
      error: () => this.announcer.announce(`The crawl of ${seedName} has already finished.`),
    });
  }
}
