import { DatePipe, DOCUMENT } from '@angular/common';
import { ChangeDetectionStrategy, Component, DestroyRef, Injector, afterNextRender, computed, effect, inject, signal } from '@angular/core';
import { takeUntilDestroyed, toObservable } from '@angular/core/rxjs-interop';
import { catchError, map, of, switchMap, tap } from 'rxjs';
import { AnnouncerService } from '../../core/announcer.service';
import { AutodeskApiService, errorMessage, fieldErrors } from './autodesk-api.service';
import { AutodeskStore } from './autodesk-store';
import { Snippet, SnippetDraft, SnippetInput, SnippetLanguage } from './autodesk.models';

export const LANGUAGE_LABELS: Record<SnippetLanguage, string> = {
  csharp: 'C#',
  powershell: 'PowerShell',
  lisp: 'AutoLISP',
  xml: 'XML',
  json: 'JSON',
  text: 'Plain text',
};

@Component({
  selector: 'app-autodesk-snippets',
  imports: [DatePipe],
  templateUrl: './autodesk-snippets.html',
  styleUrl: './autodesk-snippets.css',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class AutodeskSnippets {
  protected readonly store = inject(AutodeskStore);
  private readonly api = inject(AutodeskApiService);
  private readonly announcer = inject(AnnouncerService);
  private readonly document = inject(DOCUMENT);
  private readonly injector = inject(Injector);

  protected readonly labels = LANGUAGE_LABELS;
  protected readonly productFilter = signal('');
  protected readonly languageFilter = signal('');
  private readonly reload = signal(0);

  protected readonly snippets = signal<Snippet[]>([]);
  protected readonly state = signal<'loading' | 'ready' | 'error'>('loading');

  protected readonly draft = signal<SnippetDraft | null>(null);
  protected readonly errors = signal<Record<string, string>>({});
  protected readonly formError = signal('');
  protected readonly saving = signal(false);
  protected readonly confirmingDelete = signal<string | null>(null);

  protected readonly languages = computed(() => this.store.config()?.languages ?? (Object.keys(LANGUAGE_LABELS) as SnippetLanguage[]));

  constructor() {
    const request = computed(() => ({ product: this.productFilter(), language: this.languageFilter(), n: this.reload() }));
    toObservable(request)
      .pipe(
        tap(() => this.state.set('loading')),
        switchMap(({ product, language }) =>
          this.api.snippets(product, language).pipe(
            map((list) => ({ list, ok: true })),
            catchError(() => of({ list: [] as Snippet[], ok: false })),
          ),
        ),
        takeUntilDestroyed(inject(DestroyRef)),
      )
      .subscribe(({ list, ok }) => {
        this.snippets.set(list);
        this.state.set(ok ? 'ready' : 'error');
      });

    // "Save Snippet" from the feed hands over a pre-filled draft.
    effect(() => {
      const pending = this.store.pendingSnippet();
      if (pending) {
        this.store.pendingSnippet.set(null);
        this.openEditor(pending, 'snippet-code');
      }
    });
  }

  protected setFilter(which: 'product' | 'language', event: Event): void {
    const value = (event.target as HTMLSelectElement).value;
    (which === 'product' ? this.productFilter : this.languageFilter).set(value);
  }

  protected newSnippet(): void {
    this.openEditor(
      { id: null, input: { title: '', language: 'csharp', code: '', products: [], versions: [], notes: '', pulseItemId: null } },
      'snippet-title',
    );
  }

  protected edit(snippet: Snippet): void {
    const { id, title, language, code, products, versions, notes, pulseItemId } = snippet;
    this.openEditor({ id, input: { title, language, code, products, versions, notes, pulseItemId } }, 'snippet-title');
  }

  private openEditor(draft: SnippetDraft, focusId: string): void {
    this.draft.set(structuredClone(draft));
    this.errors.set({});
    this.formError.set('');
    afterNextRender(() => this.document.getElementById(focusId)?.focus(), { injector: this.injector });
  }

  protected cancel(): void {
    const editingId = this.draft()?.id;
    this.draft.set(null);
    afterNextRender(
      () => (this.document.getElementById(editingId ? `snippet-edit-${editingId}` : 'snippet-new') as HTMLElement | null)?.focus(),
      { injector: this.injector },
    );
  }

  protected setField(field: 'title' | 'code' | 'notes' | 'language', event: Event): void {
    const value = (event.target as HTMLInputElement | HTMLTextAreaElement | HTMLSelectElement).value;
    this.draft.update((d) => d && { ...d, input: { ...d.input, [field]: value } });
  }

  protected toggleList(field: 'products' | 'versions', value: string, event: Event): void {
    const checked = (event.target as HTMLInputElement).checked;
    this.draft.update((d) => {
      if (!d) return d;
      const list = d.input[field].filter((v) => v !== value);
      return { ...d, input: { ...d.input, [field]: checked ? [...list, value] : list } };
    });
  }

  protected save(event: Event): void {
    event.preventDefault();
    const draft = this.draft();
    if (!draft) return;

    this.saving.set(true);
    const input: SnippetInput = draft.input;
    const request = draft.id ? this.api.updateSnippet(draft.id, input) : this.api.createSnippet(input);
    request.subscribe({
      next: (saved) => {
        this.saving.set(false);
        this.draft.set(null);
        this.announcer.announce(`Snippet “${saved.title}” saved`);
        this.reload.update((n) => n + 1);
        afterNextRender(() => this.document.getElementById(`snippet-${saved.id}`)?.focus(), { injector: this.injector });
      },
      error: (error: unknown) => {
        this.saving.set(false);
        const errors = fieldErrors(error);
        this.errors.set(errors);
        this.formError.set(Object.keys(errors).length ? 'Fix the highlighted fields.' : errorMessage(error, 'The snippet could not be saved.'));
        const firstField = ['title', 'language', 'code', 'products', 'versions', 'notes'].find((f) => errors[f]);
        if (firstField) this.document.getElementById(`snippet-${firstField}`)?.focus();
      },
    });
  }

  protected async copy(snippet: Snippet): Promise<void> {
    try {
      await this.document.defaultView!.navigator.clipboard.writeText(snippet.code);
      this.announcer.announce('Copied');
    } catch {
      this.announcer.announce('Copy failed. Select the code and copy it manually.');
    }
  }

  protected remove(snippet: Snippet): void {
    if (this.confirmingDelete() !== snippet.id) {
      this.confirmingDelete.set(snippet.id);
      this.announcer.announce(`Press Confirm delete to remove “${snippet.title}”`);
      return;
    }
    this.confirmingDelete.set(null);
    this.api.deleteSnippet(snippet.id).subscribe({
      next: () => {
        this.announcer.announce(`Snippet “${snippet.title}” deleted`);
        this.reload.update((n) => n + 1);
        afterNextRender(() => this.document.getElementById('snippet-new')?.focus(), { injector: this.injector });
      },
      error: (error: unknown) => this.announcer.announce(errorMessage(error, 'The snippet could not be deleted.')),
    });
  }

  protected describedBy(field: string, hint?: string): string | null {
    const ids = [hint, this.errors()[field] ? `snippet-${field}-error` : null].filter(Boolean);
    return ids.length ? ids.join(' ') : null;
  }
}
