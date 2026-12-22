import { ChangeDetectionStrategy, Component, inject, signal } from '@angular/core';
import { AnnouncerService } from '../../core/announcer.service';
import { errorMessage } from '../../core/api-errors';
import { RfApiService } from './rf-api.service';
import { UNIT_FACTORS, formatMHz, formatRange, toHz } from './rf-math';
import { DIPOLE_BADGES, FrequencyUnit, MODE_BADGES, V3Check } from './rf.models';

@Component({
  selector: 'app-v3-check-panel',
  template: `
    <section class="panel card" aria-labelledby="v3-heading">
      <h2 id="v3-heading">Frequency check: RTL-SDR Blog V3</h2>
      <form class="row" (submit)="check($event)" novalidate>
        <div class="field grow">
          <label for="v3-freq">Frequency</label>
          <input id="v3-freq" class="input num" type="number" inputmode="decimal" min="0" step="any" required
            [value]="value()" (input)="value.set($any($event.target).value)"
            [attr.aria-invalid]="!!error()" [attr.aria-describedby]="error() ? 'v3-error' : null" />
        </div>
        <div class="field">
          <label for="v3-unit">Unit</label>
          <select id="v3-unit" class="input" (change)="unit.set($any($event.target).value)">
            @for (u of units; track u) { <option [value]="u" [selected]="u === unit()">{{ u }}</option> }
          </select>
        </div>
        <button type="submit" class="btn btn--primary">Check</button>
      </form>
      @if (error()) { <p id="v3-error" class="field-error">{{ error() }}</p> }

      @if (result(); as r) {
        <div class="result">
          <p class="verdict">
            <span><span class="num">{{ mhz(r.frequencyHz) }} MHz</span> (<span class="num">{{ r.frequencyHz }}</span> Hz):</span>
            <span class="badge" [class]="badges[r.mode].badge">{{ badges[r.mode].label }}</span>
            @if (modeDetail(r); as detail) { <span class="muted">{{ detail }}</span> }
          </p>
          @if (r.warnings.length) {
            <ul class="advisories" aria-label="Hardware warnings">
              @for (w of r.warnings; track $index) { <li class="advisory advisory--warn"><span aria-hidden="true">⚠ </span>{{ w }}</li> }
            </ul>
          }
          @if (r.notes.length) {
            <ul class="advisories" aria-label="Hardware notes">
              @for (n of r.notes; track $index) { <li class="advisory">{{ n }}</li> }
            </ul>
          }
          <h3 class="sub">Matching Hubertech.SdrSuite modules</h3>
          @if (r.bands.length) {
            <ul class="matches">
              @for (b of r.bands; track b.id) {
                <li>
                  <span class="match__text"><strong>{{ b.moduleName }}</strong>: {{ b.label }} (<span class="num">{{ range(b.startHz, b.endHz) }} MHz</span>, {{ b.modulation }})</span>
                  <span class="badge" [class]="dipole(b.dipoleSuitability)">Dipole: {{ b.dipoleSuitability }}</span>
                  @if (b.notes) { <span class="muted">{{ b.notes }}</span> }
                </li>
              }
            </ul>
          } @else {
            <p class="muted">No module allocation covers this frequency.</p>
          }
        </div>
      }
    </section>
  `,
  styleUrl: './rf-panels.css',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class V3CheckPanel {
  private readonly api = inject(RfApiService);
  private readonly announcer = inject(AnnouncerService);

  protected readonly units = Object.keys(UNIT_FACTORS) as FrequencyUnit[];
  protected readonly badges = MODE_BADGES;
  protected readonly value = signal('144.39');
  protected readonly unit = signal<FrequencyUnit>('MHz');
  protected readonly result = signal<V3Check | null>(null);
  protected readonly error = signal('');
  protected readonly mhz = formatMHz;
  protected readonly range = formatRange;

  /** The server's mode label, unless it only repeats the badge ("Quadrature" / "Quadrature tuner mode"). */
  protected modeDetail(r: V3Check): string | null {
    const label = MODE_BADGES[r.mode].label.toLowerCase();
    return r.modeLabel && !r.modeLabel.toLowerCase().startsWith(label) ? r.modeLabel : null;
  }

  protected dipole(value: string): string {
    return DIPOLE_BADGES[value] ?? 'badge--neutral';
  }

  protected check(event: Event): void {
    event.preventDefault();
    const hz = toHz(this.value(), this.unit());
    if (hz === null) {
      this.error.set('Enter a frequency greater than zero.');
      document.getElementById('v3-freq')?.focus();
      return;
    }
    this.error.set('');
    this.api.v3Check(hz).subscribe({
      next: (r) => {
        this.result.set(r);
        const modules = r.bands.length === 1 ? '1 matching module' : `${r.bands.length} matching modules`;
        this.announcer.announce(`${formatMHz(r.frequencyHz)} MHz: ${MODE_BADGES[r.mode].label}, ${r.warnings.length} warnings, ${modules}.`);
      },
      error: (e: unknown) => this.error.set(errorMessage(e, 'The check failed.')),
    });
  }
}
