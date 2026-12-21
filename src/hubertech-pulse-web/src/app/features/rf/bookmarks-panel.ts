import { ChangeDetectionStrategy, Component, effect, inject, signal } from '@angular/core';
import { AnnouncerService } from '../../core/announcer.service';
import { errorMessage, fieldErrors } from '../../core/api-errors';
import { RfApiService } from './rf-api.service';
import { RfStore } from './rf-store';
import { formatMHz, isGrid, normalizeGrid, toHz } from './rf-math';
import { RfBookmark } from './rf.models';

/** Station bookmarks. The server validates each URL on save and never fetches it; links open in a new tab. */
@Component({
  selector: 'app-bookmarks-panel',
  template: `
    <section id="rf-bookmarks" class="panel card" aria-labelledby="bm-heading">
      <h2 id="bm-heading" tabindex="-1">Station bookmarks</h2>
      <ul class="list" aria-label="Saved stations">
        @for (b of bookmarks(); track b.id) {
          <li>
            <span>
              <a [href]="b.url" target="_blank" rel="noopener noreferrer">{{ b.name }}<span class="visually-hidden"> (opens in a new tab)</span></a>
              @if (b.frequencyHz) { <span class="num muted"> {{ mhz(b.frequencyHz) }} MHz</span> }
              @if (b.mode) { <span class="muted"> {{ b.mode }}</span> }
              @if (b.gridLocator) { <span class="mono muted"> {{ b.gridLocator }}</span> }
              @if (b.notes) { <br /><span class="muted">{{ b.notes }}</span> }
            </span>
            <button type="button" class="btn btn--small btn--danger" (click)="remove(b)">Delete<span class="visually-hidden"> {{ b.name }}</span></button>
          </li>
        } @empty {
          <li class="muted">No bookmarks yet.</li>
        }
      </ul>

      <form class="stack" (submit)="save($event)" novalidate aria-labelledby="bm-form-heading">
        <h3 id="bm-form-heading" class="sub">Add a bookmark</h3>
        <div class="row">
          <div class="field grow">
            <label for="bm-name">Name</label>
            <input id="bm-name" class="input" required maxlength="200" [value]="name()" (input)="name.set($any($event.target).value)"
              [attr.aria-invalid]="!!errors()['name']" [attr.aria-describedby]="errors()['name'] ? 'bm-name-error' : null" />
            @if (errors()['name']) { <p id="bm-name-error" class="field-error">{{ errors()['name'] }}</p> }
          </div>
          <div class="field grow">
            <label for="bm-url">URL</label>
            <input id="bm-url" class="input" type="url" required inputmode="url" placeholder="https://" [value]="url()" (input)="url.set($any($event.target).value)"
              [attr.aria-invalid]="!!errors()['url']" [attr.aria-describedby]="errors()['url'] ? 'bm-url-error' : null" />
            @if (errors()['url']) { <p id="bm-url-error" class="field-error">{{ errors()['url'] }}</p> }
          </div>
        </div>
        <div class="row">
          <div class="field grow">
            <label for="bm-freq">Frequency (MHz, optional)</label>
            <input id="bm-freq" class="input num" type="number" min="0" step="any" [value]="freq()" (input)="freq.set($any($event.target).value)"
              [attr.aria-invalid]="!!errors()['frequencyHz']" [attr.aria-describedby]="errors()['frequencyHz'] ? 'bm-freq-error' : null" />
            @if (errors()['frequencyHz']) { <p id="bm-freq-error" class="field-error">{{ errors()['frequencyHz'] }}</p> }
          </div>
          <div class="field grow">
            <label for="bm-mode">Mode (optional)</label>
            <input id="bm-mode" class="input" maxlength="100" [value]="mode()" (input)="mode.set($any($event.target).value)" />
          </div>
          <div class="field grow">
            <label for="bm-grid">Grid (optional)</label>
            <input id="bm-grid" class="input mono" maxlength="6" [value]="grid()" (input)="grid.set($any($event.target).value)"
              [attr.aria-invalid]="!!errors()['gridLocator']" [attr.aria-describedby]="errors()['gridLocator'] ? 'bm-grid-error' : null" />
            @if (errors()['gridLocator']) { <p id="bm-grid-error" class="field-error">{{ errors()['gridLocator'] }}</p> }
          </div>
        </div>
        <div class="field">
          <label for="bm-notes">Notes (optional)</label>
          <input id="bm-notes" class="input" maxlength="2000" [value]="notes()" (input)="notes.set($any($event.target).value)" />
        </div>
        @if (formError()) { <p class="form-error" role="alert">{{ formError() }}</p> }
        <p class="hint">The address is checked when saved and is only ever opened by your browser.</p>
        <div><button type="submit" class="btn btn--primary" [disabled]="saving()">Save bookmark</button></div>
      </form>
    </section>
  `,
  styleUrl: './rf-panels.css',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class BookmarksPanel {
  private readonly api = inject(RfApiService);
  private readonly announcer = inject(AnnouncerService);

  protected readonly bookmarks = signal<RfBookmark[]>([]);
  protected readonly name = signal('');
  protected readonly url = signal('');
  protected readonly freq = signal('');
  protected readonly mode = signal('');
  protected readonly grid = signal('');
  protected readonly notes = signal('');
  protected readonly errors = signal<Record<string, string>>({});
  protected readonly formError = signal('');
  protected readonly saving = signal(false);
  protected readonly mhz = formatMHz;

  constructor() {
    const store = inject(RfStore);
    // Loads on creation and again whenever another part of the page saves a bookmark.
    effect(() => {
      store.bookmarksChanged();
      this.load();
    });
  }

  private load(): void {
    this.api.bookmarks().subscribe({
      next: (list) => this.bookmarks.set(list),
      error: () => this.formError.set('Bookmarks could not be loaded.'),
    });
  }

  protected save(event: Event): void {
    event.preventDefault();
    const errors: Record<string, string> = {};
    if (!this.name().trim()) errors['name'] = 'Name is required.';
    if (!this.url().trim()) errors['url'] = 'URL is required.';
    const hz = this.freq().trim() ? toHz(this.freq(), 'MHz') : null;
    if (this.freq().trim() && hz === null) errors['frequencyHz'] = 'Enter a frequency greater than zero.';
    if (this.grid().trim() && !isGrid(this.grid())) errors['gridLocator'] = 'Use 4 or 6 characters, e.g. FN31pr.';
    if (this.showErrors(errors)) return;

    this.saving.set(true);
    this.formError.set('');
    this.api
      .createBookmark({
        name: this.name().trim(),
        url: this.url().trim(),
        frequencyHz: hz,
        mode: this.mode().trim() || null,
        gridLocator: this.grid().trim() ? normalizeGrid(this.grid()) : null,
        notes: this.notes().trim() || null,
      })
      .subscribe({
        next: (created) => {
          this.saving.set(false);
          this.bookmarks.update((list) => [...list, created].sort((a, b) => a.name.localeCompare(b.name)));
          for (const s of [this.name, this.url, this.freq, this.mode, this.grid, this.notes]) s.set('');
          this.errors.set({});
          this.announcer.announce(`Bookmark ${created.name} saved.`);
          document.getElementById('bm-name')?.focus();
        },
        error: (e: unknown) => {
          this.saving.set(false);
          const server = fieldErrors(e);
          if (!this.showErrors(server)) this.formError.set(errorMessage(e, 'The bookmark could not be saved.'));
        },
      });
  }

  protected remove(bookmark: RfBookmark): void {
    this.api.deleteBookmark(bookmark.id).subscribe({
      next: () => {
        this.bookmarks.update((list) => list.filter((b) => b.id !== bookmark.id));
        this.announcer.announce(`Bookmark ${bookmark.name} deleted.`);
        document.getElementById('bm-heading')?.focus();
      },
      error: (e: unknown) => this.formError.set(errorMessage(e, 'The bookmark could not be deleted.')),
    });
  }

  /** Shows field errors and focuses the first invalid field; returns whether there were any. */
  private showErrors(errors: Record<string, string>): boolean {
    this.errors.set(errors);
    const ids: Record<string, string> = { name: 'bm-name', url: 'bm-url', frequencyHz: 'bm-freq', gridLocator: 'bm-grid' };
    const first = Object.keys(ids).find((k) => errors[k]);
    if (first) document.getElementById(ids[first])?.focus();
    return Object.keys(errors).length > 0;
  }
}
