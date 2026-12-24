import { DOCUMENT } from '@angular/common';
import { ChangeDetectionStrategy, Component, DestroyRef, ElementRef, computed, inject, output, signal, viewChild } from '@angular/core';
import { Subscription } from 'rxjs';
import { AnnouncerService } from '../../core/announcer.service';
import { errorMessage } from '../../core/api-errors';
import { RecipesApiService } from './recipes-api.service';
import { RecipeDetail } from './recipes.models';

export const CHECKS_KEY_PREFIX = 'hubertech-pulse.recipes.checks.';

const PENALTY_KEYS = ['scripts', 'trackers', 'externalLinks', 'preamble'];

interface Checks {
  ingredients: number[];
  steps: number[];
}

/**
 * Distraction-free, full-height reading view. Text only: no remote images, no markup from the source page.
 * Checkmarks persist per recipe in localStorage; the screen wake lock is offered only where supported.
 */
@Component({
  selector: 'app-cook-mode',
  templateUrl: './cook-mode.html',
  styleUrl: './cook-mode.css',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class CookMode {
  private readonly api = inject(RecipesApiService);
  private readonly announcer = inject(AnnouncerService);
  private readonly document = inject(DOCUMENT);
  private readonly dialog = viewChild.required<ElementRef<HTMLDialogElement>>('dialog');
  private returnFocusTo: HTMLElement | null = null;
  private wakeLock: WakeLockSentinel | null = null;
  private recipeId = '';
  private request: Subscription | null = null;

  /** Emitted after the overlay closes (Escape, Close button). */
  readonly closed = output<void>();
  /** Emitted when the saved state changes, so the list can update its card. */
  readonly savedChange = output<{ id: string; isSaved: boolean }>();

  protected readonly recipe = signal<RecipeDetail | null>(null);
  protected readonly loadError = signal('');
  protected readonly checks = signal<Checks>({ ingredients: [], steps: [] });
  protected readonly wakeLockSupported = typeof navigator !== 'undefined' && 'wakeLock' in navigator;
  protected readonly wakeLockOn = signal(false);
  protected readonly checkedCount = computed(() => this.checks().ingredients.length + this.checks().steps.length);

  constructor() {
    const onVisibility = () => {
      // Browsers release the lock when the tab is hidden; take it back when the cook returns.
      if (this.wakeLockOn() && this.document.visibilityState === 'visible' && !this.wakeLock) void this.acquireWakeLock();
    };
    this.document.addEventListener('visibilitychange', onVisibility);
    inject(DestroyRef).onDestroy(() => {
      this.request?.unsubscribe();
      this.document.removeEventListener('visibilitychange', onVisibility);
      void this.releaseWakeLock();
    });
  }

  open(recipeId: string, trigger?: HTMLElement | null): void {
    this.returnFocusTo = trigger ?? null;
    this.recipeId = recipeId;
    this.checks.set(this.readChecks(recipeId));
    const dialog = this.dialog().nativeElement;
    if (!dialog.open) dialog.showModal();
    this.load();
  }

  /** Loads the open recipe; also the Try again action after a failure. */
  protected load(): void {
    this.request?.unsubscribe();
    this.recipe.set(null);
    this.loadError.set('');
    this.document.getElementById('cook-close')?.focus();

    this.request = this.api.get(this.recipeId).subscribe({
      next: (recipe) => {
        this.recipe.set(recipe);
        this.announcer.announce(`Cook mode: ${recipe.title}`);
        setTimeout(() => this.document.getElementById('cook-title')?.focus());
      },
      error: (error: unknown) => this.loadError.set(errorMessage(error, 'This recipe could not be loaded.')),
    });
  }

  protected close(): void {
    this.dialog().nativeElement.close();
  }

  protected onClose(): void {
    this.request?.unsubscribe();
    void this.releaseWakeLock();
    this.wakeLockOn.set(false);
    const target = this.returnFocusTo;
    this.returnFocusTo = null;
    if (target?.isConnected) setTimeout(() => target.focus());
    this.closed.emit();
  }

  // ------------------------------------------------------------------ Checkmarks

  protected isChecked(list: keyof Checks, index: number): boolean {
    return this.checks()[list].includes(index);
  }

  protected toggle(list: keyof Checks, index: number, event: Event): void {
    const checked = (event.target as HTMLInputElement).checked;
    this.checks.update((c) => {
      const without = c[list].filter((i) => i !== index);
      return { ...c, [list]: checked ? [...without, index].sort((a, b) => a - b) : without };
    });
    this.writeChecks();
  }

  protected resetChecks(): void {
    this.checks.set({ ingredients: [], steps: [] });
    this.writeChecks();
    this.announcer.announce('Checkmarks cleared');
  }

  private readChecks(id: string): Checks {
    try {
      const raw = localStorage.getItem(CHECKS_KEY_PREFIX + id);
      const parsed = raw ? (JSON.parse(raw) as Partial<Checks>) : {};
      const ints = (v: unknown) => (Array.isArray(v) ? v.filter((n): n is number => Number.isInteger(n) && n >= 0) : []);
      return { ingredients: ints(parsed.ingredients), steps: ints(parsed.steps) };
    } catch {
      return { ingredients: [], steps: [] };
    }
  }

  private writeChecks(): void {
    const id = this.recipe()?.id;
    if (!id) return;
    try {
      const c = this.checks();
      if (c.ingredients.length + c.steps.length === 0) localStorage.removeItem(CHECKS_KEY_PREFIX + id);
      else localStorage.setItem(CHECKS_KEY_PREFIX + id, JSON.stringify(c));
    } catch {
      // Storage full or disabled: checkmarks still work for this session.
    }
  }

  // ------------------------------------------------------------------ Save + wake lock

  protected toggleSaved(): void {
    const recipe = this.recipe();
    if (!recipe) return;
    this.api.setSaved(recipe.id, !recipe.isSaved).subscribe({
      next: (updated) => {
        this.recipe.set(updated);
        this.savedChange.emit({ id: updated.id, isSaved: updated.isSaved });
        this.announcer.announce(updated.isSaved ? 'Saved' : 'Removed from saved');
      },
      error: (error: unknown) => this.announcer.announce(errorMessage(error, 'Could not update.')),
    });
  }

  protected async toggleWakeLock(): Promise<void> {
    if (this.wakeLockOn()) {
      this.wakeLockOn.set(false);
      await this.releaseWakeLock();
      this.announcer.announce('Screen may turn off again');
    } else {
      this.wakeLockOn.set(true);
      await this.acquireWakeLock();
    }
  }

  private async acquireWakeLock(): Promise<void> {
    if (!this.wakeLockSupported) return;
    try {
      this.wakeLock = await navigator.wakeLock.request('screen');
      this.wakeLock.addEventListener('release', () => (this.wakeLock = null));
      this.announcer.announce('Screen will stay on');
    } catch {
      this.wakeLockOn.set(false);
      this.announcer.announce('The screen could not be kept on (battery saver or browser policy).');
    }
  }

  private async releaseWakeLock(): Promise<void> {
    const lock = this.wakeLock;
    this.wakeLock = null;
    try {
      await lock?.release();
    } catch {
      // Already released.
    }
  }

  protected isPenalty(key: string): boolean {
    return PENALTY_KEYS.includes(key);
  }

  protected signed(points: number): string {
    return points > 0 ? `+${points}` : points < 0 ? `−${Math.abs(points)}` : '0';
  }
}
