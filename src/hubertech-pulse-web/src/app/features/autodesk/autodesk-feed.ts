import { DatePipe, DOCUMENT } from '@angular/common';
import { ChangeDetectionStrategy, Component, DestroyRef, computed, inject, output, signal } from '@angular/core';
import { takeUntilDestroyed, toObservable } from '@angular/core/rxjs-interop';
import { catchError, debounceTime, distinctUntilChanged, map, of, switchMap, tap } from 'rxjs';
import { AnnouncerService } from '../../core/announcer.service';
import { AutodeskApiService, ITEMS_PAGE_SIZE, errorMessage } from './autodesk-api.service';
import { AutodeskStore } from './autodesk-store';
import { CHANNELS, Channel, EMPTY_FILTERS, FeedItem, ItemFilters, ItemPage, ItemSort } from './autodesk.models';

type Facet = 'products' | 'versions' | 'tags';

const SHORTCUTS_KEY = 'hubertech-pulse.autodesk.shortcuts';
const SAFE_URL = /^https?:\/\//i;

@Component({
  selector: 'app-autodesk-feed',
  imports: [DatePipe],
  templateUrl: './autodesk-feed.html',
  styleUrl: './autodesk-feed.css',
  changeDetection: ChangeDetectionStrategy.OnPush,
  host: { '(document:keydown)': 'onDocumentKeydown($event)' },
})
export class AutodeskFeed {
  protected readonly store = inject(AutodeskStore);
  private readonly api = inject(AutodeskApiService);
  private readonly announcer = inject(AnnouncerService);
  private readonly document = inject(DOCUMENT);

  /** Asks the page to open the Manage Feeds drawer (from the empty state). */
  readonly manageFeeds = output<HTMLElement>();

  protected readonly filters = signal<ItemFilters>(EMPTY_FILTERS);
  protected readonly searchText = signal('');
  protected readonly page = signal<ItemPage | null>(null);
  protected readonly state = signal<'loading' | 'ready' | 'error'>('loading');
  protected readonly loadError = signal('');
  protected readonly activeIndex = signal(-1);
  protected readonly markingAll = signal(false);
  protected readonly shortcutsEnabled = signal(this.readShortcutPreference());

  protected readonly channels = CHANNELS;
  protected readonly items = computed(() => this.page()?.items ?? []);
  /** Sources worth filtering by: those with items, or live ones (not unproven candidates or retired duplicates). */
  protected readonly selectableSources = computed(() =>
    this.store.sources().filter((s) => s.itemCount > 0 || s.state === 'Active' || s.state === 'Stale'),
  );
  protected readonly productUnread = computed(
    () => new Map((this.store.stats()?.productUnread ?? []).map((p) => [p.product, p.unread])),
  );
  protected readonly hasFilters = computed(() => {
    const f = this.filters();
    return !!(f.q || f.products.length || f.versions.length || f.tags.length || f.sourceId || f.channel || f.unreadOnly || f.bookmarkedOnly);
  });
  protected readonly rangeLabel = computed(() => {
    const p = this.page();
    if (!p || p.total === 0) return '';
    const from = (p.page - 1) * p.pageSize + 1;
    return `${from}–${Math.min(p.total, from + p.items.length - 1)} of ${p.total}`;
  });

  constructor() {
    const destroyRef = inject(DestroyRef);

    toObservable(this.searchText)
      .pipe(debounceTime(300), map((q) => q.trim()), distinctUntilChanged(), takeUntilDestroyed(destroyRef))
      .subscribe((q) => this.filters.update((f) => (f.q === q ? f : { ...f, q, page: 1 })));

    let lastAnnounced: ItemFilters | null = null;
    const request = computed(() => ({ filters: this.filters(), version: this.store.itemsVersion() }));
    toObservable(request)
      .pipe(
        tap(() => this.state.set('loading')),
        switchMap(({ filters }) =>
          this.api.items(filters).pipe(
            map((page) => ({ filters, page, error: null as unknown })),
            catchError((error: unknown) => of({ filters, page: null, error })),
          ),
        ),
        takeUntilDestroyed(destroyRef),
      )
      .subscribe(({ filters, page, error }) => {
        if (!page) {
          this.state.set('error');
          this.loadError.set(errorMessage(error, 'Items could not be loaded.'));
          return;
        }
        this.page.set(page);
        this.state.set('ready');
        this.activeIndex.set(-1);
        // Announce counts when the user changed filters, not on background refreshes.
        if (lastAnnounced !== null && lastAnnounced !== filters) {
          this.announcer.announce(`${page.total} ${page.total === 1 ? 'item' : 'items'} found`);
        }
        lastAnnounced = filters;
      });
  }

  // ------------------------------------------------------------------ Filters

  protected onSearch(event: Event): void {
    this.searchText.set((event.target as HTMLInputElement).value);
  }

  protected toggleFacet(facet: Facet, value: string | null): void {
    this.filters.update((f) => {
      const current = f[facet];
      const next = value === null ? [] : current.includes(value) ? current.filter((v) => v !== value) : [...current, value];
      return { ...f, [facet]: next, page: 1 };
    });
  }

  protected isSelected(facet: Facet, value: string): boolean {
    return this.filters()[facet].includes(value);
  }

  protected toggleFlag(flag: 'unreadOnly' | 'bookmarkedOnly'): void {
    this.filters.update((f) => ({ ...f, [flag]: !f[flag], page: 1 }));
  }

  protected setChannel(channel: Channel | ''): void {
    this.filters.update((f) => (f.channel === channel ? f : { ...f, channel, page: 1 }));
  }

  protected channelLabel(channel: Channel): string {
    return channel === 'stackoverflow' ? 'Stack Overflow' : channel === 'github' ? 'GitHub release' : 'Blog';
  }

  protected plural(count: number, one: string, many: string): string {
    return Math.abs(count) === 1 ? one : many;
  }

  protected setSource(event: Event): void {
    const sourceId = (event.target as HTMLSelectElement).value;
    this.filters.update((f) => ({ ...f, sourceId, page: 1 }));
  }

  protected setSort(event: Event): void {
    const sort = (event.target as HTMLSelectElement).value as ItemSort;
    this.filters.update((f) => ({ ...f, sort, page: 1 }));
  }

  protected clearFilters(): void {
    this.searchText.set('');
    this.filters.set({ ...EMPTY_FILTERS, sort: this.filters().sort });
  }

  protected goToPage(page: number): void {
    this.filters.update((f) => ({ ...f, page }));
    this.document.getElementById('autodesk-results-heading')?.focus();
  }

  protected markFilteredRead(): void {
    this.markingAll.set(true);
    this.api.markAllRead(this.filters()).subscribe({
      next: ({ updated }) => {
        this.markingAll.set(false);
        this.announcer.announce(`Marked ${updated} ${updated === 1 ? 'item' : 'items'} as read`);
        this.store.invalidate();
      },
      error: (error: unknown) => {
        this.markingAll.set(false);
        this.announcer.announce(errorMessage(error, 'Could not mark items as read.'));
      },
    });
  }

  // ------------------------------------------------------------------ Item actions

  protected toggleRead(item: FeedItem): void {
    this.update(item, { isRead: !item.isRead }, item.isRead ? 'Marked as unread' : 'Marked as read');
  }

  protected toggleBookmark(item: FeedItem): void {
    this.update(item, { isBookmarked: !item.isBookmarked }, item.isBookmarked ? 'Bookmark removed' : 'Bookmarked');
  }

  /** Opening an item (link click or "o") marks it read. */
  protected onOpened(item: FeedItem): void {
    if (!item.isRead) {
      this.update(item, { isRead: true }, null);
    }
  }

  protected saveSnippet(item: FeedItem): void {
    this.store.saveSnippetFrom(item);
  }

  private update(item: FeedItem, changes: { isRead?: boolean; isBookmarked?: boolean }, announcement: string | null): void {
    this.replace({ ...item, ...changes }); // optimistic
    this.api.updateItem(item.id, changes).subscribe({
      next: (updated) => {
        this.replace(updated);
        if (announcement) this.announcer.announce(announcement);
        this.store.refreshStats();
      },
      error: (error: unknown) => {
        this.replace(item);
        this.announcer.announce(errorMessage(error, 'The item could not be updated.'));
      },
    });
  }

  private replace(item: FeedItem): void {
    this.page.update((p) => p && { ...p, items: p.items.map((i) => (i.id === item.id ? item : i)) });
  }

  // ------------------------------------------------------------------ Keyboard shortcuts

  protected setShortcuts(event: Event): void {
    const enabled = (event.target as HTMLInputElement).checked;
    this.shortcutsEnabled.set(enabled);
    try {
      this.document.defaultView?.localStorage.setItem(SHORTCUTS_KEY, String(enabled));
    } catch {
      // Preference simply isn't persisted.
    }
  }

  protected onDocumentKeydown(event: KeyboardEvent): void {
    if (!this.shortcutsEnabled() || this.store.activeTab() !== 'feed') return;
    if (event.defaultPrevented || event.ctrlKey || event.metaKey || event.altKey || event.shiftKey) return;
    const target = event.target as HTMLElement | null;
    if (target?.closest('input, textarea, select, [contenteditable]:not([contenteditable="false"])')) return;
    if (this.document.querySelector('dialog[open]')) return;

    const items = this.items();
    if (!items.length || !['j', 'k', 'm', 'b', 'o'].includes(event.key)) return;
    event.preventDefault();

    if (event.key === 'j' || event.key === 'k') {
      this.move(event.key === 'j' ? 1 : -1);
      return;
    }

    const active = items[this.activeIndex()];
    if (!active) {
      this.announcer.announce('Press j to select an item first');
      return;
    }
    if (event.key === 'm') this.toggleRead(active);
    if (event.key === 'b') this.toggleBookmark(active);
    if (event.key === 'o' && SAFE_URL.test(active.url)) {
      this.document.defaultView?.open(active.url, '_blank', 'noopener,noreferrer');
      this.onOpened(active);
    }
  }

  private move(delta: number): void {
    const count = this.items().length;
    const current = this.activeIndex();
    const next = current < 0 ? (delta > 0 ? 0 : count - 1) : Math.min(count - 1, Math.max(0, current + delta));
    this.activeIndex.set(next);
    this.document.getElementById(this.linkId(this.items()[next]))?.focus();
  }

  protected linkId(item: FeedItem): string {
    return `autodesk-item-${item.id}`;
  }

  private readShortcutPreference(): boolean {
    try {
      return this.document.defaultView?.localStorage.getItem(SHORTCUTS_KEY) !== 'false';
    } catch {
      return true;
    }
  }

  protected readonly pageSize = ITEMS_PAGE_SIZE;
}
