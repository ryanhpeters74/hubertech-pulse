import {
  ChangeDetectionStrategy,
  Component,
  DestroyRef,
  ElementRef,
  computed,
  effect,
  inject,
  signal,
  viewChild,
} from '@angular/core';
import { DOCUMENT } from '@angular/common';
import { takeUntilDestroyed, toObservable } from '@angular/core/rxjs-interop';
import { Router } from '@angular/router';
import { catchError, debounceTime, distinctUntilChanged, map, of, switchMap, tap } from 'rxjs';
import { GlobalSearchHit } from '../core/api.models';
import { AnnouncerService } from '../core/announcer.service';
import { CommandPaletteService } from '../core/command-palette.service';
import { PULSE_MODULES } from '../core/pulse-modules';
import { PulseApiService } from '../core/pulse-api.service';

export interface PaletteItem {
  id: string;
  title: string;
  subtitle: string | null;
  badge: string;
  routePath: string | null;
  externalUrl: string | null;
}

type SearchState = 'idle' | 'loading' | 'ready' | 'error';

const SEARCH_DEBOUNCE_MS = 200;
const SAFE_EXTERNAL_URL = /^https?:\/\//i;

const NAVIGATION_ITEMS: readonly PaletteItem[] = [
  { key: 'overview', label: 'Overview', path: '/', description: 'Dashboard overview' },
  ...PULSE_MODULES,
].map((m) => ({
  id: `nav-${m.key}`,
  title: `Go to ${m.label}`,
  subtitle: m.description,
  badge: 'Page',
  routePath: m.path,
  externalUrl: null,
}));

@Component({
  selector: 'app-command-palette',
  templateUrl: './command-palette.html',
  styleUrl: './command-palette.css',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class CommandPalette {
  private readonly api = inject(PulseApiService);
  private readonly router = inject(Router);
  private readonly announcer = inject(AnnouncerService);
  private readonly document = inject(DOCUMENT);
  protected readonly palette = inject(CommandPaletteService);

  private readonly dialog = viewChild.required<ElementRef<HTMLDialogElement>>('dialog');
  private readonly input = viewChild.required<ElementRef<HTMLInputElement>>('input');
  private readonly listbox = viewChild<ElementRef<HTMLUListElement>>('listbox');

  protected readonly query = signal('');
  protected readonly searchState = signal<SearchState>('idle');
  private readonly remoteHits = signal<GlobalSearchHit[]>([]);
  protected readonly activeIndex = signal(0);

  private readonly trimmedQuery = computed(() => this.query().trim());

  private readonly navigationMatches = computed(() => {
    const q = this.trimmedQuery().toLowerCase();
    return q
      ? NAVIGATION_ITEMS.filter((i) => `${i.title} ${i.subtitle ?? ''}`.toLowerCase().includes(q))
      : NAVIGATION_ITEMS;
  });

  protected readonly items = computed<PaletteItem[]>(() => [
    ...this.navigationMatches(),
    ...this.remoteHits().map((hit, index) => ({
      id: `hit-${index}`,
      title: hit.title,
      subtitle: hit.subtitle ?? null,
      badge: hit.badge || hit.moduleKey,
      routePath: hit.routePath ?? null,
      externalUrl: hit.externalUrl && SAFE_EXTERNAL_URL.test(hit.externalUrl) ? hit.externalUrl : null,
    })),
  ]);

  protected readonly activeItem = computed(() => this.items()[this.activeIndex()] ?? null);

  constructor() {
    // Keep the native <dialog> in step with the service state.
    effect(() => {
      const dialog = this.dialog().nativeElement;
      if (this.palette.isOpen() && !dialog.open) {
        this.reset();
        dialog.showModal();
        this.input().nativeElement.focus();
      } else if (!this.palette.isOpen() && dialog.open) {
        dialog.close();
      }
    });

    // Keep the active option visible while arrowing through a long list.
    effect(() => {
      const index = this.activeIndex();
      this.listbox()?.nativeElement.querySelector(`[data-index="${index}"]`)?.scrollIntoView({ block: 'nearest' });
    });

    toObservable(this.trimmedQuery)
      .pipe(
        debounceTime(SEARCH_DEBOUNCE_MS),
        distinctUntilChanged(),
        tap((q) => this.searchState.set(q ? 'loading' : 'idle')),
        switchMap((q) =>
          q
            ? this.api.search(q).pipe(
                map((response) => ({ ok: true, hits: response.hits })),
                catchError(() => of({ ok: false, hits: [] as GlobalSearchHit[] })),
              )
            : of({ ok: true, hits: [] as GlobalSearchHit[] }),
        ),
        takeUntilDestroyed(inject(DestroyRef)),
      )
      .subscribe(({ ok, hits }) => {
        this.remoteHits.set(hits);
        this.activeIndex.set(0);
        if (!this.trimmedQuery()) {
          this.searchState.set('idle');
          return;
        }
        this.searchState.set(ok ? 'ready' : 'error');
        const count = this.items().length;
        this.announcer.announce(
          ok
            ? `${count} ${count === 1 ? 'result' : 'results'}`
            : `Search is unavailable. ${count} page ${count === 1 ? 'shortcut' : 'shortcuts'} shown.`,
        );
      });
  }

  protected onInput(event: Event): void {
    this.query.set((event.target as HTMLInputElement).value);
    this.activeIndex.set(0);
  }

  protected onInputKeydown(event: KeyboardEvent): void {
    const count = this.items().length;
    switch (event.key) {
      case 'ArrowDown':
        event.preventDefault();
        if (count) this.activeIndex.update((i) => (i + 1) % count);
        break;
      case 'ArrowUp':
        event.preventDefault();
        if (count) this.activeIndex.update((i) => (i - 1 + count) % count);
        break;
      case 'PageDown':
        event.preventDefault();
        if (count) this.activeIndex.set(count - 1);
        break;
      case 'PageUp':
        event.preventDefault();
        if (count) this.activeIndex.set(0);
        break;
      case 'Enter': {
        event.preventDefault();
        const item = this.activeItem();
        if (item) this.activate(item);
        break;
      }
    }
  }

  /** Escape fires the dialog's cancel event; route it through the service so focus is restored. */
  protected onCancel(event: Event): void {
    event.preventDefault();
    this.palette.close();
  }

  /** Covers closes the service did not initiate (e.g. form method="dialog"). */
  protected onClose(): void {
    this.palette.close();
  }

  protected onDialogClick(event: MouseEvent): void {
    // Clicks on the ::backdrop are reported with the dialog itself as the target.
    if (event.target === this.dialog().nativeElement) {
      this.palette.close();
    }
  }

  protected activate(item: PaletteItem): void {
    if (item.routePath) {
      this.palette.close(false);
      void this.router.navigateByUrl(item.routePath);
    } else if (item.externalUrl) {
      this.document.defaultView?.open(item.externalUrl, '_blank', 'noopener,noreferrer');
      this.palette.close();
    }
  }

  protected optionId(index: number): string {
    return `palette-option-${index}`;
  }

  private reset(): void {
    this.query.set('');
    this.remoteHits.set([]);
    this.activeIndex.set(0);
    this.searchState.set('idle');
    this.input().nativeElement.value = '';
  }
}
