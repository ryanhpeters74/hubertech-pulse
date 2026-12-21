import { DatePipe, DecimalPipe, DOCUMENT } from '@angular/common';
import { ChangeDetectionStrategy, Component, ElementRef, computed, inject, signal, viewChild } from '@angular/core';
import { AnnouncerService } from '../../core/announcer.service';
import { errorMessage, fieldErrors } from '../../core/api-errors';
import { RecipesApiService } from './recipes-api.service';
import { RecipesStore } from './recipes-store';
import {
  OpmlImportResult,
  RecipeSeed,
  SEED_KIND_LABELS,
  SOURCE_STATE_HELP,
  SOURCE_STATE_LABELS,
  SOURCE_STATE_TONES,
  SOURCE_STATES,
  SeedKind,
  SourceState,
  UpdateSeedInput,
  VIA_LABELS,
} from './recipes.models';

interface SeedForm {
  name: string;
  url: string;
  kind: SeedKind;
  maxPagesPerCrawl: number;
}

const EMPTY_FORM: SeedForm = { name: '', url: '', kind: 'RssAtom', maxPagesPerCrawl: 25 };
export const MAX_PAGES_CAP = 100;

@Component({
  selector: 'app-manage-seeds-drawer',
  imports: [DatePipe, DecimalPipe],
  templateUrl: './manage-seeds-drawer.html',
  styleUrl: './manage-seeds-drawer.css',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
/** Sources &amp; Health: lifecycle table with pin and state overrides, manual sources, OPML import, maintenance. */
export class ManageSeedsDrawer {
  protected readonly store = inject(RecipesStore);
  private readonly api = inject(RecipesApiService);
  private readonly announcer = inject(AnnouncerService);
  private readonly document = inject(DOCUMENT);
  private readonly dialog = viewChild.required<ElementRef<HTMLDialogElement>>('dialog');
  private readonly opmlFile = viewChild.required<ElementRef<HTMLInputElement>>('opmlFile');
  private returnFocusTo: HTMLElement | null = null;

  protected readonly kinds = SEED_KIND_LABELS;
  protected readonly kindKeys = Object.keys(SEED_KIND_LABELS) as SeedKind[];
  protected readonly maxCap = MAX_PAGES_CAP;
  protected readonly form = signal<SeedForm>({ ...EMPTY_FORM });
  protected readonly errors = signal<Record<string, string>>({});
  protected readonly formError = signal('');
  protected readonly adding = signal(false);
  protected readonly importing = signal(false);
  protected readonly importResult = signal<OpmlImportResult | null>(null);
  protected readonly importError = signal('');
  protected readonly pageDrafts = signal<Record<string, string>>({});
  protected readonly pageErrors = signal<Record<string, string>>({});
  protected readonly confirmingDelete = signal<string | null>(null);
  protected readonly addOpen = signal(false);
  protected readonly recalculating = signal(false);

  protected readonly states = SOURCE_STATES;
  protected readonly stateLabels = SOURCE_STATE_LABELS;
  protected readonly stateTones = SOURCE_STATE_TONES;
  protected readonly stateHelp = SOURCE_STATE_HELP;
  protected readonly stateFilter = signal<SourceState | ''>('');
  protected readonly stateCounts = computed(() => {
    const counts: Partial<Record<SourceState, number>> = {};
    for (const seed of this.store.seeds()) counts[seed.state] = (counts[seed.state] ?? 0) + 1;
    return counts;
  });
  /** Needs-attention first (quarantined, stale), then active, candidates and retired; by name within each. */
  protected readonly visibleSeeds = computed(() => {
    const filter = this.stateFilter();
    const order: SourceState[] = ['Quarantined', 'Stale', 'Active', 'Candidate', 'Retired'];
    return this.store.seeds()
      .filter((s) => !filter || s.state === filter)
      .slice()
      .sort((a, b) => order.indexOf(a.state) - order.indexOf(b.state) || a.name.localeCompare(b.name));
  });
  protected readonly captionText = computed(() => {
    const filter = this.stateFilter();
    return filter ? `Source health: ${SOURCE_STATE_LABELS[filter]} sources` : 'Source health: all sources';
  });

  protected viaLabel(seed: RecipeSeed): string {
    return VIA_LABELS[seed.discoveredVia] ?? seed.discoveredVia;
  }

  protected onAddToggle(event: Event): void {
    this.addOpen.set((event.target as HTMLDetailsElement).open);
  }

  open(trigger?: HTMLElement | null): void {
    const active = this.document.activeElement;
    this.returnFocusTo = trigger ?? (active instanceof HTMLElement ? active : null);
    this.store.refreshSeeds();
    this.store.refreshStats();
    this.store.refreshDiscovery();
    const dialog = this.dialog().nativeElement;
    if (!dialog.open) dialog.showModal();
    this.document.getElementById('seeds-heading')?.focus();
  }

  protected close(): void {
    this.dialog().nativeElement.close();
  }

  protected onClose(): void {
    this.confirmingDelete.set(null);
    const target = this.returnFocusTo;
    this.returnFocusTo = null;
    if (target?.isConnected) setTimeout(() => target.focus());
  }

  protected onDialogClick(event: MouseEvent): void {
    if (event.target === this.dialog().nativeElement) this.close();
  }

  protected setField(field: keyof SeedForm, event: Event): void {
    const raw = (event.target as HTMLInputElement | HTMLSelectElement).value;
    this.form.update((f) => ({ ...f, [field]: field === 'maxPagesPerCrawl' ? Number(raw) : raw }));
  }

  protected describedBy(field: string, hint?: string): string | null {
    const ids = [hint, this.errors()[field] ? `seed-${field}-error` : null].filter(Boolean);
    return ids.length ? ids.join(' ') : null;
  }

  protected add(event: Event): void {
    event.preventDefault();
    this.adding.set(true);
    this.api.createSeed(this.form()).subscribe({
      next: (seed) => {
        this.adding.set(false);
        this.form.set({ ...EMPTY_FORM });
        this.errors.set({});
        this.formError.set('');
        this.announcer.announce(`Source “${seed.name}” added. Use Crawl now to fetch its recipes.`);
        this.store.invalidate();
      },
      error: (error: unknown) => {
        this.adding.set(false);
        const errors = fieldErrors(error);
        this.errors.set(errors);
        this.formError.set(Object.keys(errors).length ? 'Fix the highlighted fields.' : errorMessage(error, 'The source could not be added.'));
        const first = ['name', 'url', 'kind', 'maxPagesPerCrawl'].find((k) => errors[k]);
        this.document.getElementById(first ? `seed-${first}` : 'seed-form-error')?.focus();
      },
    });
  }

  protected importOpml(event: Event): void {
    event.preventDefault();
    const file = this.opmlFile().nativeElement.files?.[0];
    this.importResult.set(null);
    if (!file) {
      this.importError.set('Choose an OPML file first.');
      this.opmlFile().nativeElement.focus();
      return;
    }
    this.importError.set('');
    this.importing.set(true);
    this.api.importOpml(file).subscribe({
      next: (result) => {
        this.importing.set(false);
        this.importResult.set(result);
        this.opmlFile().nativeElement.value = '';
        this.announcer.announce(`OPML import: ${result.added} added, ${result.skipped} already present, ${result.rejected} rejected.`);
        this.store.invalidate();
      },
      error: (error: unknown) => {
        this.importing.set(false);
        this.importError.set(errorMessage(error, 'The OPML file could not be imported.'));
      },
    });
  }

  protected toggleEnabled(seed: RecipeSeed, event: Event): void {
    const isEnabled = (event.target as HTMLInputElement).checked;
    this.api.updateSeed(seed.id, { isEnabled }).subscribe({
      next: (updated) => {
        this.announcer.announce(`Source “${updated.name}” ${updated.isEnabled ? 'enabled' : 'disabled'}`);
        this.store.refreshSeeds();
        this.store.refreshStats();
      },
      error: (error: unknown) => {
        (event.target as HTMLInputElement).checked = !isEnabled;
        this.announcer.announce(errorMessage(error, 'The source could not be updated.'));
      },
    });
  }

  protected setPagesDraft(seed: RecipeSeed, event: Event): void {
    const value = (event.target as HTMLInputElement).value;
    this.pageDrafts.update((d) => ({ ...d, [seed.id]: value }));
  }

  protected saveMaxPages(seed: RecipeSeed, event: Event): void {
    event.preventDefault();
    const raw = this.pageDrafts()[seed.id] ?? String(seed.maxPagesPerCrawl);
    const value = Number(raw);
    if (!Number.isInteger(value) || value < 1 || value > MAX_PAGES_CAP) {
      this.pageErrors.update((e) => ({ ...e, [seed.id]: `Enter a whole number from 1 to ${MAX_PAGES_CAP}.` }));
      this.document.getElementById(`pages-${seed.id}`)?.focus();
      return;
    }
    this.api.updateSeed(seed.id, { maxPagesPerCrawl: value }).subscribe({
      next: (updated) => {
        this.pageErrors.update((e) => ({ ...e, [seed.id]: '' }));
        this.announcer.announce(`${updated.name} now crawls up to ${updated.maxPagesPerCrawl} pages`);
        this.store.refreshSeeds();
      },
      error: (error: unknown) =>
        this.pageErrors.update((e) => ({ ...e, [seed.id]: errorMessage(error, 'Could not save.') })),
    });
  }

  protected togglePin(seed: RecipeSeed): void {
    this.patch(seed, { userPinned: !seed.userPinned }, (u) => u.userPinned
      ? `Pinned ${u.name}: it will never be quarantined or retired automatically`
      : `Unpinned ${u.name}`);
  }

  protected setState(seed: RecipeSeed, state: 'Active' | 'Quarantined'): void {
    this.patch(seed, { state }, (u) => state === 'Active'
      ? `Reinstated ${u.name}; its recipes are shown again`
      : `Quarantined ${u.name}; its unsaved recipes are hidden`);
  }

  private patch(seed: RecipeSeed, input: UpdateSeedInput, describe: (updated: RecipeSeed) => string): void {
    this.api.updateSeed(seed.id, input).subscribe({
      next: (updated) => {
        this.announcer.announce(describe(updated));
        this.store.invalidate();
      },
      error: (error: unknown) => this.announcer.announce(errorMessage(error, 'The source could not be updated.')),
    });
  }

  protected recalculate(): void {
    this.recalculating.set(true);
    this.api.recalculate().subscribe({
      next: ({ updated }) => {
        this.recalculating.set(false);
        this.announcer.announce(`Recalculated scores for ${updated} recipes`);
        this.store.invalidate();
      },
      error: (error: unknown) => {
        this.recalculating.set(false);
        this.announcer.announce(errorMessage(error, 'Scores could not be recalculated.'));
      },
    });
  }

  protected crawl(seed: RecipeSeed): void {
    this.store.startCrawl(seed);
  }

  protected stop(seed: RecipeSeed): void {
    this.store.stopCrawl(seed.id, seed.name);
  }

  protected remove(seed: RecipeSeed): void {
    if (this.confirmingDelete() !== seed.id) {
      this.confirmingDelete.set(seed.id);
      this.announcer.announce(`Press Confirm delete to remove “${seed.name}” and its ${seed.recipeCount} recipes`);
      return;
    }
    this.confirmingDelete.set(null);
    this.api.deleteSeed(seed.id).subscribe({
      next: () => {
        this.announcer.announce(`Source “${seed.name}” deleted`);
        this.store.invalidate();
        this.document.getElementById('seed-list-heading')?.focus();
      },
      error: (error: unknown) => this.announcer.announce(errorMessage(error, 'The source could not be deleted.')),
    });
  }
}
