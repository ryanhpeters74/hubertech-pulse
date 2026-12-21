import { DatePipe, DecimalPipe, DOCUMENT } from '@angular/common';
import { ChangeDetectionStrategy, Component, ElementRef, Injector, afterNextRender, computed, inject, signal, viewChild } from '@angular/core';
import { AnnouncerService } from '../../core/announcer.service';
import { AutodeskApiService, errorMessage, fieldErrors } from './autodesk-api.service';
import { AutodeskStore } from './autodesk-store';
import { Channel, DiscoveredVia, FeedSource, FeedSourceKind, SOURCE_STATES, SourceState, SyncResult } from './autodesk.models';

export const KIND_LABELS: Record<FeedSourceKind, string> = {
  RssAtom: 'RSS / Atom',
  GitHubReleases: 'GitHub Releases (API)',
  StackExchange: 'Stack Exchange API',
};

export const STATE_LABELS: Record<SourceState, string> = {
  Active: 'Active',
  Candidate: 'Candidate',
  Stale: 'Stale',
  Quarantined: 'Quarantined',
  Retired: 'Retired',
};

/** Badge tones: green healthy, amber needs a look, red set aside, grey out of rotation. */
export const STATE_TONES: Record<SourceState, 'ok' | 'warning' | 'error' | 'neutral'> = {
  Active: 'ok',
  Candidate: 'neutral',
  Stale: 'warning',
  Quarantined: 'error',
  Retired: 'neutral',
};

const STATE_HELP: Record<SourceState, string> = {
  Active: 'Synced on schedule.',
  Candidate: 'Found automatically; joins the feed after its content is checked.',
  Stale: 'Failing or quiet; retried with growing delays.',
  Quarantined: 'Set aside (repeated failures or off-topic); retried rarely, retired after 14 days.',
  Retired: 'No longer synced. Its items stay until you delete the source.',
};

const CHANNEL_LABELS: Record<Channel, string> = { blogs: 'Blogs & News', stackoverflow: 'Stack Overflow', github: 'GitHub Releases' };

const VIA_LABELS: Record<DiscoveredVia, string> = {
  Seed: 'built-in',
  GitHubSearch: 'found by GitHub search',
  StackExchange: 'Stack Overflow tag',
  Marginalia: 'found by search',
  LinkCrawl: 'found by link crawl',
  Blogroll: 'found via blog links',
  Registry: 'from a registry',
  Manual: 'added by you',
};

interface SourceForm {
  name: string;
  feedUrl: string;
  kind: FeedSourceKind;
  products: string[];
  tags: string;
}

const EMPTY_FORM: SourceForm = { name: '', feedUrl: '', kind: 'RssAtom', products: [], tags: '' };

export function describeSync(r: SyncResult): string {
  if (r.error) return `${r.sourceName}: failed. ${r.error}`;
  const healed = r.healedUrl ? ` Feed moved; now using ${r.healedUrl}.` : '';
  const state = r.state && r.state !== 'Active' ? ` State: ${r.state}.` : '';
  if (r.notModified) return `${r.sourceName}: no changes since the last sync.${healed}${state}`;
  return `${r.sourceName}: ${r.inserted} new, ${r.updated} updated, ${r.skipped} unchanged.${healed}${state}`;
}

@Component({
  selector: 'app-manage-feeds-drawer',
  imports: [DatePipe, DecimalPipe],
  templateUrl: './manage-feeds-drawer.html',
  styleUrl: './manage-feeds-drawer.css',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class ManageFeedsDrawer {
  protected readonly store = inject(AutodeskStore);
  private readonly api = inject(AutodeskApiService);
  private readonly announcer = inject(AnnouncerService);
  private readonly document = inject(DOCUMENT);
  private readonly injector = inject(Injector);
  private readonly dialog = viewChild.required<ElementRef<HTMLDialogElement>>('dialog');
  private returnFocusTo: HTMLElement | null = null;

  protected readonly kinds = KIND_LABELS;
  protected readonly states = SOURCE_STATES;
  protected readonly stateLabels = STATE_LABELS;
  protected readonly stateTones = STATE_TONES;
  protected readonly stateHelp = STATE_HELP;
  protected readonly channelLabels = CHANNEL_LABELS;
  protected readonly viaLabels = VIA_LABELS;

  protected readonly stateFilter = signal<SourceState | ''>('');
  protected readonly stateCounts = computed(() => {
    const counts: Partial<Record<SourceState, number>> = {};
    for (const s of this.store.sources()) counts[s.state] = (counts[s.state] ?? 0) + 1;
    return counts;
  });
  /** Sources needing attention first (Stale, Quarantined, Candidate), then Active, then Retired; by name within. */
  protected readonly visibleSources = computed(() => {
    const filter = this.stateFilter();
    const order: Record<SourceState, number> = { Stale: 0, Quarantined: 1, Candidate: 2, Active: 3, Retired: 4 };
    return this.store.sources()
      .filter((s) => !filter || s.state === filter)
      .sort((a, b) => order[a.state] - order[b.state] || a.name.localeCompare(b.name));
  });
  protected readonly discoveryMessage = signal('');
  protected readonly starting = signal(false);
  protected readonly discoverDisabled = computed(() => this.starting() || !!this.store.activity()?.isRunning);
  protected readonly addOpen = signal(false);
  protected readonly form = signal<SourceForm>({ ...EMPTY_FORM });
  protected readonly errors = signal<Record<string, string>>({});
  protected readonly formError = signal('');
  protected readonly adding = signal(false);

  protected readonly editingId = signal<string | null>(null);
  protected readonly edit = signal<SourceForm>({ ...EMPTY_FORM });
  protected readonly editError = signal('');
  protected readonly busyId = signal<string | null>(null);
  protected readonly confirmingDelete = signal<string | null>(null);
  protected readonly lastResults = signal<Record<string, string>>({});

  open(trigger?: HTMLElement | null): void {
    const active = this.document.activeElement;
    this.returnFocusTo = trigger ?? (active instanceof HTMLElement ? active : null);
    this.store.refreshSources();
    this.store.refreshDiscovery();
    const dialog = this.dialog().nativeElement;
    if (!dialog.open) dialog.showModal();
    this.document.getElementById('feeds-heading')?.focus();
  }

  protected close(): void {
    this.dialog().nativeElement.close();
  }

  /** Runs for every close path (button, Escape, backdrop): restore focus to the trigger. */
  protected onClose(): void {
    this.editingId.set(null);
    this.confirmingDelete.set(null);
    const target = this.returnFocusTo;
    this.returnFocusTo = null;
    if (target?.isConnected) setTimeout(() => target.focus());
  }

  protected onDialogClick(event: MouseEvent): void {
    if (event.target === this.dialog().nativeElement) this.close();
  }

  // ------------------------------------------------------------------ Discovery

  protected discover(): void {
    this.starting.set(true);
    this.store.startDiscovery((message) => {
      this.starting.set(false);
      this.discoveryMessage.set(message);
      this.announcer.announce(message);
    });
  }

  protected onAddToggle(event: Event): void {
    this.addOpen.set((event.target as HTMLDetailsElement).open);
  }

  // ------------------------------------------------------------------ Add

  protected setForm(field: 'name' | 'feedUrl' | 'kind' | 'tags', event: Event, target: 'form' | 'edit' = 'form'): void {
    const value = (event.target as HTMLInputElement | HTMLSelectElement).value;
    (target === 'form' ? this.form : this.edit).update((f) => ({ ...f, [field]: value }));
  }

  protected toggleProduct(product: string, event: Event, target: 'form' | 'edit' = 'form'): void {
    const checked = (event.target as HTMLInputElement).checked;
    (target === 'form' ? this.form : this.edit).update((f) => {
      const products = f.products.filter((p) => p !== product);
      return { ...f, products: checked ? [...products, product] : products };
    });
  }

  protected add(event: Event): void {
    event.preventDefault();
    const f = this.form();
    this.adding.set(true);
    this.api
      .createSource({ name: f.name, feedUrl: f.feedUrl, kind: f.kind, defaultProductsCsv: f.products.join(','), defaultTagsCsv: f.tags })
      .subscribe({
        next: (source) => {
          this.adding.set(false);
          this.form.set({ ...EMPTY_FORM });
          this.errors.set({});
          this.formError.set('');
          this.announcer.announce(`Feed “${source.name}” added. Syncing it now.`);
          this.store.refreshSources();
          this.sync(source);
        },
        error: (error: unknown) => {
          this.adding.set(false);
          const errors = fieldErrors(error);
          this.errors.set(errors);
          this.formError.set(Object.keys(errors).length ? 'Fix the highlighted fields.' : errorMessage(error, 'The feed could not be added.'));
          const first = ['name', 'feedUrl', 'kind', 'defaultProductsCsv', 'defaultTagsCsv'].find((k) => errors[k]);
          this.document.getElementById(first ? `feed-${first}` : 'feed-form-error')?.focus();
        },
      });
  }

  protected describedBy(field: string, hint?: string): string | null {
    const ids = [hint, this.errors()[field] ? `feed-${field}-error` : null].filter(Boolean);
    return ids.length ? ids.join(' ') : null;
  }

  // ------------------------------------------------------------------ Existing feeds

  protected productsOf(source: FeedSource): string[] {
    return source.defaultProductsCsv ? source.defaultProductsCsv.split(',') : [];
  }

  protected startEdit(source: FeedSource): void {
    this.editingId.set(source.id);
    this.editError.set('');
    this.edit.set({ name: source.name, feedUrl: source.feedUrl, kind: source.kind, products: this.productsOf(source), tags: source.defaultTagsCsv });
    afterNextRender(() => this.document.getElementById(`edit-name-${source.id}`)?.focus(), { injector: this.injector });
  }

  protected cancelEdit(source: FeedSource): void {
    this.editingId.set(null);
    afterNextRender(() => this.document.getElementById(`edit-${source.id}`)?.focus(), { injector: this.injector });
  }

  protected saveEdit(source: FeedSource, event: Event): void {
    event.preventDefault();
    const e = this.edit();
    this.busyId.set(source.id);
    this.api.updateSource(source.id, { name: e.name, defaultProductsCsv: e.products.join(','), defaultTagsCsv: e.tags }).subscribe({
      next: (updated) => {
        this.busyId.set(null);
        this.announcer.announce(`Feed “${updated.name}” updated`);
        this.store.invalidate();
        this.cancelEdit(source);
      },
      error: (error: unknown) => {
        this.busyId.set(null);
        this.editError.set(errorMessage(error, 'The feed could not be updated.'));
      },
    });
  }

  protected toggleEnabled(source: FeedSource, event: Event): void {
    const isEnabled = (event.target as HTMLInputElement).checked;
    this.api.updateSource(source.id, { isEnabled }).subscribe({
      next: (updated) => {
        this.announcer.announce(`Feed “${updated.name}” ${updated.isEnabled ? 'enabled' : 'disabled'}`);
        this.store.refreshSources();
        this.store.refreshStats();
      },
      error: (error: unknown) => {
        (event.target as HTMLInputElement).checked = !isEnabled;
        this.announcer.announce(errorMessage(error, 'The feed could not be updated.'));
      },
    });
  }

  protected togglePinned(source: FeedSource, event: Event): void {
    const userPinned = (event.target as HTMLInputElement).checked;
    this.api.updateSource(source.id, { userPinned }).subscribe({
      next: (updated) => {
        this.announcer.announce(userPinned
          ? `“${updated.name}” pinned: it will never be set aside automatically`
          : `“${updated.name}” unpinned`);
        this.store.refreshSources();
      },
      error: (error: unknown) => {
        (event.target as HTMLInputElement).checked = !userPinned;
        this.announcer.announce(errorMessage(error, 'The source could not be updated.'));
      },
    });
  }

  /** Manual lifecycle override: reinstate/approve (Active) or retire. */
  protected setState(source: FeedSource, state: 'Active' | 'Retired'): void {
    this.busyId.set(source.id);
    this.api.updateSource(source.id, { state }).subscribe({
      next: (updated) => {
        this.busyId.set(null);
        const message = state === 'Active'
          ? `“${updated.name}” is active again and will sync on the next pass`
          : `“${updated.name}” retired`;
        this.lastResults.update((r) => ({ ...r, [source.id]: message }));
        this.announcer.announce(message);
        this.store.invalidate();
      },
      error: (error: unknown) => {
        this.busyId.set(null);
        this.announcer.announce(errorMessage(error, 'The source could not be updated.'));
      },
    });
  }

  protected sync(source: FeedSource): void {
    this.busyId.set(source.id);
    this.api.syncSource(source.id).subscribe({
      next: (result) => {
        this.busyId.set(null);
        const message = describeSync(result);
        this.lastResults.update((r) => ({ ...r, [source.id]: message }));
        this.announcer.announce(message);
        this.store.invalidate();
      },
      error: (error: unknown) => {
        this.busyId.set(null);
        const message = `${source.name}: ${errorMessage(error, 'sync failed.')}`;
        this.lastResults.update((r) => ({ ...r, [source.id]: message }));
        this.announcer.announce(message);
      },
    });
  }

  protected remove(source: FeedSource): void {
    if (this.confirmingDelete() !== source.id) {
      this.confirmingDelete.set(source.id);
      this.announcer.announce(`Press Confirm delete to remove “${source.name}” and its ${source.itemCount} items`);
      return;
    }
    this.confirmingDelete.set(null);
    this.api.deleteSource(source.id).subscribe({
      next: () => {
        this.announcer.announce(`Feed “${source.name}” deleted`);
        this.store.invalidate();
        this.document.getElementById('feed-list-heading')?.focus();
      },
      error: (error: unknown) => this.announcer.announce(errorMessage(error, 'The feed could not be deleted.')),
    });
  }
}
