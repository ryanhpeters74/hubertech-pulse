import { DatePipe, DecimalPipe, DOCUMENT } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, inject, signal, viewChild } from '@angular/core';
import { takeUntilDestroyed, toObservable } from '@angular/core/rxjs-interop';
import { ActivatedRoute, Router } from '@angular/router';
import { catchError, debounceTime, map, of, switchMap, tap } from 'rxjs';
import { AnnouncerService } from '../../core/announcer.service';
import { errorMessage } from '../../core/api-errors';
import { CookMode } from './cook-mode';
import { IngredientTokens } from './ingredient-tokens';
import { ManageSeedsDrawer } from './manage-seeds-drawer';
import { RecipesApiService } from './recipes-api.service';
import { RecipesStore } from './recipes-store';
import { EMPTY_RECIPE_FILTERS, RecipeFilters, RecipePage, RecipeSort, RecipeSummary, SORT_LABELS } from './recipes.models';

export const TIME_OPTIONS: readonly { value: number | null; label: string }[] = [
  { value: null, label: 'Any' },
  { value: 30, label: '30 minutes or less' },
  { value: 60, label: '60 minutes or less' },
  { value: 120, label: '120 minutes or less' },
];

@Component({
  selector: 'app-recipes-page',
  imports: [DatePipe, DecimalPipe, IngredientTokens, ManageSeedsDrawer, CookMode],
  templateUrl: './recipes-page.html',
  styleUrl: './recipes-page.css',
  changeDetection: ChangeDetectionStrategy.OnPush,
  providers: [RecipesStore],
})
export class RecipesPage {
  protected readonly store = inject(RecipesStore);
  private readonly api = inject(RecipesApiService);
  private readonly announcer = inject(AnnouncerService);
  private readonly document = inject(DOCUMENT);
  private readonly router = inject(Router);
  private readonly drawer = viewChild.required(ManageSeedsDrawer);
  private readonly cookMode = viewChild.required(CookMode);
  /** Set when the page was opened at /recipes/:id (e.g. from the command palette). */
  private readonly deepLinkId = inject(ActivatedRoute).snapshot.paramMap.get('id');

  protected readonly timeOptions = TIME_OPTIONS;
  protected readonly sortLabels = SORT_LABELS;
  protected readonly sortKeys = Object.keys(SORT_LABELS) as RecipeSort[];
  protected readonly filters = signal<RecipeFilters>({ ...EMPTY_RECIPE_FILTERS });
  protected readonly page = signal(1);
  protected readonly result = signal<RecipePage | null>(null);
  protected readonly loadError = signal('');
  protected readonly loading = signal(true);
  protected readonly discoverQuery = signal('');
  protected readonly hasFilters = computed(() => JSON.stringify(this.filters()) !== JSON.stringify(EMPTY_RECIPE_FILTERS));

  constructor() {
    this.store.load();

    const request = computed(() => ({ filters: this.filters(), page: this.page(), version: this.store.recipesVersion() }));
    let lastAnnounced = '';
    toObservable(request)
      .pipe(
        debounceTime(250),
        tap(() => this.loading.set(true)),
        switchMap(({ filters, page }) =>
          this.api.list(filters, page).pipe(
            map((result) => ({ result, error: '' })),
            catchError((error: unknown) => of({ result: null, error: errorMessage(error, 'Recipes could not be loaded.') })),
          ),
        ),
        takeUntilDestroyed(),
      )
      .subscribe(({ result, error }) => {
        this.loading.set(false);
        this.result.set(result);
        this.loadError.set(error);
        const summary = result ? this.countText(result) : error;
        if (summary !== lastAnnounced) {
          lastAnnounced = summary;
          this.announcer.announce(summary);
        }
      });

    if (this.deepLinkId) {
      const id = this.deepLinkId;
      setTimeout(() => this.cookMode().open(id, null));
    }
  }

  protected countText(page: RecipePage): string {
    if (page.total === 0) return this.hasFilters() ? 'No recipes match these filters.' : 'No recipes yet.';
    return `${page.total} ${page.total === 1 ? 'recipe' : 'recipes'}` + (page.totalPages > 1 ? `, page ${page.page} of ${page.totalPages}` : '');
  }

  // ------------------------------------------------------------------ Filters

  protected patch(change: Partial<RecipeFilters>): void {
    this.filters.update((f) => ({ ...f, ...change }));
    this.page.set(1);
  }

  protected onText(event: Event): void {
    this.patch({ q: (event.target as HTMLInputElement).value });
  }

  protected onTime(event: Event): void {
    const value = (event.target as HTMLSelectElement).value;
    this.patch({ maxTotalMinutes: value ? Number(value) : null });
  }

  protected onSort(event: Event): void {
    this.patch({ sort: (event.target as HTMLSelectElement).value as RecipeSort });
  }

  protected onScore(event: Event): void {
    this.patch({ minScore: Number((event.target as HTMLInputElement).value) });
  }

  protected onCheck(field: 'jsonLdOnly' | 'savedOnly', event: Event): void {
    this.patch({ [field]: (event.target as HTMLInputElement).checked });
  }

  protected resetFilters(): void {
    this.filters.set({ ...EMPTY_RECIPE_FILTERS });
    this.page.set(1);
    this.announcer.announce('Filters reset');
  }

  protected goToPage(page: number): void {
    this.page.set(page);
    setTimeout(() => this.document.getElementById('recipes-results-heading')?.focus());
  }

  // ------------------------------------------------------------------ Actions

  protected openDrawer(trigger: HTMLElement): void {
    this.drawer().open(trigger);
  }

  protected openCook(recipe: RecipeSummary, trigger: HTMLElement): void {
    this.cookMode().open(recipe.id, trigger);
  }

  protected onCookClosed(): void {
    if (this.deepLinkId) {
      void this.router.navigateByUrl('/recipes');
    }
  }

  protected onSavedChange(change: { id: string; isSaved: boolean }): void {
    this.result.update((r) => r && { ...r, items: r.items.map((i) => (i.id === change.id ? { ...i, isSaved: change.isSaved } : i)) });
    this.store.refreshStats();
  }

  protected toggleSaved(recipe: RecipeSummary): void {
    this.api.setSaved(recipe.id, !recipe.isSaved).subscribe({
      next: (updated) => {
        this.onSavedChange({ id: updated.id, isSaved: updated.isSaved });
        this.announcer.announce(updated.isSaved ? `Saved ${updated.title}` : `Removed ${updated.title} from saved`);
      },
      error: (error: unknown) => this.announcer.announce(errorMessage(error, 'Could not update.')),
    });
  }

  protected onDiscoverInput(event: Event): void {
    this.discoverQuery.set((event.target as HTMLInputElement).value);
  }

  /** Empty keywords run the next query in the automatic rotation. */
  protected discover(event: Event): void {
    event.preventDefault();
    if (this.store.isDiscovering()) return;
    this.store.startDiscovery(this.discoverQuery());
  }

  protected stopDiscovery(): void {
    this.store.stopDiscovery();
  }

  protected stopCrawl(seedId: string, seedName: string): void {
    this.store.stopCrawl(seedId, seedName);
  }
}
