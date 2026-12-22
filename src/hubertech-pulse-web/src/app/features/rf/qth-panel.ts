import { ChangeDetectionStrategy, Component, computed, inject, signal } from '@angular/core';
import { takeUntilDestroyed, toObservable } from '@angular/core/rxjs-interop';
import { catchError, debounceTime, distinctUntilChanged, of, switchMap } from 'rxjs';
import { AnnouncerService } from '../../core/announcer.service';
import { RfApiService } from './rf-api.service';
import { isGrid, normalizeGrid } from './rf-math';
import { RfStore } from './rf-store';
import { GridResult } from './rf.models';

/** Home/target Maidenhead calculator. Results update as you type and feed the plot. */
@Component({
  selector: 'app-qth-panel',
  template: `
    <section class="panel card" aria-labelledby="qth-heading">
      <h2 id="qth-heading">QTH calculator</h2>
      <div class="row row--top">
        <div class="field grow">
          <label for="qth-home">Home grid</label>
          <input id="qth-home" class="input mono" autocomplete="off" spellcheck="false" maxlength="6" placeholder="FN31pr"
            [value]="store.homeGrid()" (input)="store.setHomeGrid($any($event.target).value)"
            [attr.aria-invalid]="homeInvalid()" aria-describedby="qth-home-hint" />
          <p id="qth-home-hint" class="hint" [class.field-error]="homeInvalid()">
            {{ homeInvalid() ? 'Use 4 or 6 characters, e.g. FN31 or FN31pr.' : 'Saved in this browser.' }}
          </p>
        </div>
        <div class="field grow">
          <label for="qth-target">Target grid</label>
          <input id="qth-target" class="input mono" autocomplete="off" spellcheck="false" maxlength="6" placeholder="IO91wm"
            [value]="targetGrid()" (input)="targetGrid.set($any($event.target).value)"
            [attr.aria-invalid]="targetInvalid()" [attr.aria-describedby]="targetInvalid() ? 'qth-target-error' : null" />
          @if (targetInvalid()) { <p id="qth-target-error" class="field-error">Use 4 or 6 characters, e.g. IO91 or IO91wm.</p> }
        </div>
      </div>

      <dl class="facts" aria-live="polite">
        <div><dt>Home</dt><dd class="num">{{ store.home() ? coords(store.home()!) : '—' }}</dd></div>
        <div><dt>Target</dt><dd class="num">{{ store.target() ? coords(store.target()!) : '—' }}</dd></div>
        <div><dt>Distance</dt><dd class="num">
          @if (store.target()?.distanceKm != null) { {{ store.target()!.distanceKm }} km / {{ store.target()!.distanceMi }} mi } @else { — }
        </dd></div>
        <div><dt>Bearing</dt><dd class="num">
          @if (store.target()?.bearingDeg != null) { {{ store.target()!.bearingDeg }}° } @else { — }
        </dd></div>
      </dl>
    </section>
  `,
  styleUrl: './rf-panels.css',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class QthPanel {
  protected readonly store = inject(RfStore);
  private readonly api = inject(RfApiService);
  private readonly announcer = inject(AnnouncerService);

  protected readonly targetGrid = signal('');
  protected readonly homeInvalid = computed(() => !!this.store.homeGrid().trim() && !isGrid(this.store.homeGrid()));
  protected readonly targetInvalid = computed(() => !!this.targetGrid().trim() && !isGrid(this.targetGrid()));

  constructor() {
    const home = computed(() => this.store.validHome());
    toObservable(home)
      .pipe(
        debounceTime(200),
        distinctUntilChanged(),
        switchMap((grid) => (grid ? this.api.grid(grid).pipe(catchError(() => of(null))) : of(null))),
        takeUntilDestroyed(),
      )
      .subscribe((result) => this.store.home.set(result));

    const request = computed(() => ({ target: isGrid(this.targetGrid()) ? normalizeGrid(this.targetGrid()) : null, home: home() }));
    toObservable(request)
      .pipe(
        debounceTime(250),
        distinctUntilChanged((a, b) => a.target === b.target && a.home === b.home),
        switchMap(({ target, home: from }) => (target ? this.api.grid(target, from).pipe(catchError(() => of(null))) : of(null))),
        takeUntilDestroyed(),
      )
      .subscribe((result) => {
        this.store.target.set(result);
        if (result?.distanceKm != null) {
          this.announcer.announce(`${result.locator}: ${result.distanceKm} kilometres at ${result.bearingDeg} degrees`);
        }
      });
  }

  protected coords(p: GridResult): string {
    const lat = `${Math.abs(p.latitude).toFixed(3)}°${p.latitude >= 0 ? 'N' : 'S'}`;
    const lon = `${Math.abs(p.longitude).toFixed(3)}°${p.longitude >= 0 ? 'E' : 'W'}`;
    return `${p.locator} · ${lat} ${lon}`;
  }
}
