import { DatePipe, DecimalPipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, ElementRef, computed, inject, signal, viewChild } from '@angular/core';
import { takeUntilDestroyed, toObservable } from '@angular/core/rxjs-interop';
import { Subject, catchError, debounceTime, distinctUntilChanged, map, merge, of, switchMap } from 'rxjs';
import { AnnouncerService } from '../../core/announcer.service';
import { errorMessage, fieldErrors } from '../../core/api-errors';
import { RfApiService } from './rf-api.service';
import { formatMHz, isGrid, normalizeGrid, toHz } from './rf-math';
import { RfStore } from './rf-store';
import { ImportResult, LogQuery, LogSortField, RfLog } from './rf.models';

interface LogForm {
  capturedUtc: string;
  frequencyMHz: string;
  moduleName: string;
  mode: string;
  gridLocator: string;
  snrDb: string;
  callsignOrId: string;
  notes: string;
}

const COLUMNS: { field: LogSortField; label: string; numeric: boolean }[] = [
  { field: 'capturedUtc', label: 'Captured (UTC)', numeric: true },
  { field: 'frequencyHz', label: 'MHz', numeric: true },
  { field: 'moduleName', label: 'Module', numeric: false },
  { field: 'mode', label: 'Mode', numeric: false },
  { field: 'distanceKm', label: 'Distance (km)', numeric: true },
  { field: 'snrDb', label: 'SNR (dB)', numeric: true },
];

const FIELD_IDS: Record<string, string> = {
  capturedUtc: 'log-when', frequencyHz: 'log-freq', moduleName: 'log-mod', mode: 'log-mode', gridLocator: 'log-grid', snrDb: 'log-snr',
};

/** Current UTC time as a datetime-local value (the form is in UTC, not local time). */
function utcNowInput(): string {
  return new Date().toISOString().slice(0, 19);
}

const emptyForm = (): LogForm => ({
  capturedUtc: utcNowInput(), frequencyMHz: '', moduleName: '', mode: '', gridLocator: '', snrDb: '', callsignOrId: '', notes: '',
});

@Component({
  selector: 'app-logbook',
  imports: [DatePipe, DecimalPipe],
  templateUrl: './logbook.html',
  styleUrls: ['./rf-panels.css', './logbook.css'],
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class Logbook {
  protected readonly store = inject(RfStore);
  private readonly api = inject(RfApiService);
  private readonly announcer = inject(AnnouncerService);
  private readonly fileInput = viewChild<ElementRef<HTMLInputElement>>('fileInput');
  private readonly reload$ = new Subject<void>();

  protected readonly columns = COLUMNS;
  protected readonly mhz = formatMHz;
  protected readonly query = signal<LogQuery>({ q: '', module: '', sort: 'capturedUtc', dir: 'desc', page: 1 });
  protected readonly logs = signal<RfLog[]>([]);
  protected readonly total = signal(0);
  protected readonly totalPages = signal(0);
  protected readonly loadError = signal('');

  protected readonly form = signal<LogForm>(emptyForm());
  protected readonly errors = signal<Record<string, string>>({});
  protected readonly formError = signal('');
  protected readonly saving = signal(false);

  protected readonly file = signal<File | null>(null);
  protected readonly importing = signal(false);
  protected readonly importResult = signal<ImportResult | null>(null);
  protected readonly importError = signal('');

  protected readonly sortLabel = computed(() => COLUMNS.find((c) => c.field === this.query().sort)?.label ?? '');

  constructor() {
    const queries = toObservable(this.query).pipe(
      debounceTime(200),
      distinctUntilChanged((a, b) => JSON.stringify(a) === JSON.stringify(b)),
    );
    merge(queries, this.reload$.pipe(map(() => this.query())))
      .pipe(
        switchMap((q) =>
          this.api.logs(q).pipe(
            map((page) => ({ page, error: '' })),
            catchError(() => of({ page: null, error: 'The logbook could not be loaded.' })),
          ),
        ),
        takeUntilDestroyed(),
      )
      .subscribe(({ page, error }) => {
        this.loadError.set(error);
        if (!page) return;
        this.logs.set(page.items);
        this.total.set(page.total);
        this.totalPages.set(page.totalPages);
        this.store.plottedLogs.set(page.items);
      });
  }

  protected setFilter(key: 'q' | 'module', value: string): void {
    this.query.update((q) => ({ ...q, [key]: value, page: 1 }));
  }

  protected sortBy(field: LogSortField): void {
    this.query.update((q) => ({
      ...q,
      sort: field,
      dir: q.sort === field ? (q.dir === 'asc' ? 'desc' : 'asc') : field === 'capturedUtc' ? 'desc' : 'asc',
      page: 1,
    }));
    const q = this.query();
    this.announcer.announce(`Sorted by ${this.sortLabel()}, ${q.dir === 'asc' ? 'ascending' : 'descending'}.`);
  }

  protected ariaSort(field: LogSortField): 'ascending' | 'descending' | null {
    const q = this.query();
    return q.sort === field ? (q.dir === 'asc' ? 'ascending' : 'descending') : null;
  }

  protected sortArrow(field: LogSortField): string {
    const q = this.query();
    return q.sort !== field ? '' : q.dir === 'asc' ? ' ▲' : ' ▼';
  }

  protected goTo(page: number): void {
    this.query.update((q) => ({ ...q, page }));
    document.getElementById('log-caption')?.closest<HTMLElement>('.table-wrap')?.focus();
  }

  protected setField(key: keyof LogForm, value: string): void {
    this.form.update((f) => ({ ...f, [key]: value }));
  }

  protected add(event: Event): void {
    event.preventDefault();
    const f = this.form();
    const errors: Record<string, string> = {};
    const captured = f.capturedUtc ? new Date(`${f.capturedUtc}Z`) : null;
    if (!captured || Number.isNaN(captured.getTime())) errors['capturedUtc'] = 'Enter the capture time in UTC.';
    const hz = toHz(f.frequencyMHz, 'MHz');
    if (hz === null) errors['frequencyHz'] = 'Enter a frequency greater than zero.';
    if (!f.moduleName.trim()) errors['moduleName'] = 'Module is required.';
    if (!f.mode.trim()) errors['mode'] = 'Mode is required.';
    if (f.gridLocator.trim() && !isGrid(f.gridLocator)) errors['gridLocator'] = 'Use 4 or 6 characters, e.g. FN31pr.';
    const snr = f.snrDb.trim() ? Number(f.snrDb) : null;
    if (snr !== null && !Number.isFinite(snr)) errors['snrDb'] = 'SNR must be a number.';
    if (this.showErrors(errors)) return;

    this.saving.set(true);
    this.formError.set('');
    this.api
      .createLog(
        {
          capturedUtc: captured!.toISOString(),
          moduleName: f.moduleName.trim(),
          frequencyHz: hz,
          mode: f.mode.trim(),
          gridLocator: f.gridLocator.trim() ? normalizeGrid(f.gridLocator) : null,
          snrDb: snr,
          callsignOrId: f.callsignOrId.trim() || null,
          notes: f.notes.trim() || null,
        },
        this.store.validHome(),
      )
      .subscribe({
        next: (created) => {
          this.saving.set(false);
          this.errors.set({});
          this.form.set({ ...emptyForm(), moduleName: f.moduleName, mode: f.mode });
          this.reload$.next();
          this.announcer.announce(`Capture on ${formatMHz(created.frequencyHz)} MHz logged.`);
          document.getElementById('log-freq')?.focus();
        },
        error: (e: unknown) => {
          this.saving.set(false);
          if (!this.showErrors(fieldErrors(e))) this.formError.set(errorMessage(e, 'The capture could not be saved.'));
        },
      });
  }

  protected remove(log: RfLog): void {
    this.api.deleteLog(log.id).subscribe({
      next: () => {
        this.reload$.next();
        this.announcer.announce(`Capture on ${formatMHz(log.frequencyHz)} MHz deleted.`);
        document.getElementById('rf-logbook')?.focus();
      },
      error: (e: unknown) => this.loadError.set(errorMessage(e, 'The capture could not be deleted.')),
    });
  }

  protected import(event: Event): void {
    event.preventDefault();
    const file = this.file();
    if (!file) return;
    this.importing.set(true);
    this.importError.set('');
    this.importResult.set(null);
    this.api.importLogs(file, this.store.validHome()).subscribe({
      next: (result) => {
        this.importing.set(false);
        this.importResult.set(result);
        this.file.set(null);
        const input = this.fileInput()?.nativeElement;
        if (input) input.value = '';
        this.reload$.next();
      },
      error: (e: unknown) => {
        this.importing.set(false);
        this.importError.set(errorMessage(e, 'The file could not be imported.'));
      },
    });
  }

  private showErrors(errors: Record<string, string>): boolean {
    this.errors.set(errors);
    const first = Object.keys(FIELD_IDS).find((k) => errors[k]);
    if (first) document.getElementById(FIELD_IDS[first])?.focus();
    return Object.keys(errors).length > 0;
  }
}
