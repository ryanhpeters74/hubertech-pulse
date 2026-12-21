import { ChangeDetectionStrategy, Component, inject, signal } from '@angular/core';
import { takeUntilDestroyed, toObservable } from '@angular/core/rxjs-interop';
import { catchError, combineLatest, map, of, switchMap } from 'rxjs';
import { RfApiService } from './rf-api.service';
import { formatMHz } from './rf-math';
import { RfStore } from './rf-store';
import { DIPOLE_BADGES, RfBand } from './rf.models';

@Component({
  selector: 'app-band-table',
  template: `
    <section id="rf-bands" class="panel card" aria-labelledby="bands-heading" tabindex="-1">
      <h2 id="bands-heading">Band allocations</h2>
      <div class="row">
        <div class="field grow">
          <label for="bands-module">Module</label>
          <select id="bands-module" class="input" [value]="module()" (change)="module.set($any($event.target).value)">
            <option value="">All modules</option>
            @for (m of store.config()?.modules ?? []; track m) { <option [value]="m">{{ m }}</option> }
          </select>
        </div>
        <div class="field grow">
          <label for="bands-dipole">Dipole suitability</label>
          <select id="bands-dipole" class="input" [value]="suitability()" (change)="suitability.set($any($event.target).value)">
            <option value="">Any</option>
            @for (s of store.config()?.dipoleSuitabilities ?? []; track s) { <option [value]="s">{{ s }}</option> }
          </select>
        </div>
      </div>
      @if (error()) { <p class="form-error" role="alert">{{ error() }}</p> }
      <div class="table-wrap" role="region" aria-labelledby="bands-caption" tabindex="0">
        <table class="data-table">
          <caption id="bands-caption">{{ bands().length }} {{ bands().length === 1 ? 'allocation' : 'allocations' }}</caption>
          <thead><tr>
            <th scope="col">Module</th><th scope="col">Label</th><th scope="col" class="num">Start (MHz)</th>
            <th scope="col" class="num">End (MHz)</th><th scope="col">Modulation</th><th scope="col">Dipole</th><th scope="col">Notes</th>
          </tr></thead>
          <tbody>
            @for (b of bands(); track b.id) {
              <tr>
                <td>{{ b.moduleName }}</td><th scope="row">{{ b.label }}</th>
                <td class="num">{{ mhz(b.startHz) }}</td><td class="num">{{ mhz(b.endHz) }}</td>
                <td>{{ b.modulation }}</td>
                <td><span class="badge" [class]="dipole(b.dipoleSuitability)">{{ b.dipoleSuitability }}</span></td>
                <td class="muted">{{ b.notes }}</td>
              </tr>
            } @empty {
              <tr><td colspan="7" class="muted">No allocations match these filters.</td></tr>
            }
          </tbody>
        </table>
      </div>
    </section>
  `,
  styleUrl: './rf-panels.css',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class BandTable {
  protected readonly store = inject(RfStore);
  private readonly api = inject(RfApiService);

  protected readonly module = signal('');
  protected readonly suitability = signal('');
  protected readonly bands = signal<RfBand[]>([]);
  protected readonly error = signal('');
  protected readonly mhz = formatMHz;

  constructor() {
    combineLatest([toObservable(this.module), toObservable(this.suitability)])
      .pipe(
        switchMap(([module, suitability]) =>
          this.api.bands(module, suitability).pipe(
            map((bands) => ({ bands, error: '' })),
            catchError(() => of({ bands: [] as RfBand[], error: 'Band allocations could not be loaded.' })),
          ),
        ),
        takeUntilDestroyed(),
      )
      .subscribe(({ bands, error }) => {
        this.bands.set(bands);
        this.error.set(error);
      });
  }

  protected dipole(value: string): string {
    return DIPOLE_BADGES[value] ?? 'badge--neutral';
  }
}
