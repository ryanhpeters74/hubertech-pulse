import { ChangeDetectionStrategy, Component, Injector, OnInit, afterNextRender, inject, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { ActivatedRoute } from '@angular/router';
import { BandTable } from './band-table';
import { BookmarksPanel } from './bookmarks-panel';
import { LiveReceivers } from './live-receivers';
import { Logbook } from './logbook';
import { QthPanel } from './qth-panel';
import { RfMap } from './rf-map';
import { RfStore } from './rf-store';
import { V3CheckPanel } from './v3-check-panel';

export type RfTab = 'live' | 'bench';
const TABS: RfTab[] = ['live', 'bench'];

/**
 * RF Bench. "Live Receivers" (default) explores public web receivers; "V3 Bench & Logs" holds the offline RTL-SDR Blog V3
 * tools. Each tab is created the first time it is opened and then kept, so switching back keeps its state.
 */
@Component({
  selector: 'app-rf-page',
  imports: [LiveReceivers, V3CheckPanel, QthPanel, RfMap, BandTable, Logbook, BookmarksPanel],
  providers: [RfStore],
  template: `
    <header class="page-head">
      <h1>RF Bench</h1>
      <p class="muted">Find a public web receiver that is up, has a free slot and covers your band, then open it pre-tuned. The V3 bench tools and your logbook are on the second tab.</p>
    </header>

    <div class="tabs" role="tablist" aria-label="RF Bench views">
      @for (t of tabs; track t) {
        <button type="button" role="tab" class="tab" [id]="'rf-tab-' + t" [attr.aria-controls]="'rf-panel-' + t"
          [attr.aria-selected]="tab() === t" [tabIndex]="tab() === t ? 0 : -1" (click)="select(t)" (keydown)="onTabKey($event)">
          {{ t === 'live' ? 'Live Receivers' : 'V3 Bench & Logs' }}
        </button>
      }
    </div>

    <div id="rf-panel-live" role="tabpanel" aria-labelledby="rf-tab-live" tabindex="0" [hidden]="tab() !== 'live'">
      @if (opened().has('live')) { <app-live-receivers /> }
    </div>
    <div id="rf-panel-bench" role="tabpanel" aria-labelledby="rf-tab-bench" tabindex="0" [hidden]="tab() !== 'bench'">
      @if (opened().has('bench')) {
        <div class="grid">
          <app-v3-check-panel />
          <app-qth-panel />
          <app-rf-map class="wide" />
          <app-band-table class="wide" />
          <app-logbook class="wide" />
          <app-bookmarks-panel class="wide" />
        </div>
      }
    </div>
  `,
  styles: `
    :host { display: grid; gap: var(--space-5); min-width: 0; }
    .page-head { display: grid; gap: var(--space-2); }
    .page-head p { margin: 0; max-width: 70ch; }
    .tabs { display: flex; gap: var(--space-1); border-bottom: 1px solid var(--color-border-strong); overflow-x: auto; }
    .tab {
      min-height: 2.75rem; padding: var(--space-2) var(--space-4); border: 0; border-bottom: 3px solid transparent;
      margin-bottom: -1px; background: none; color: var(--color-text-muted); font: inherit; font-weight: 600; cursor: pointer; white-space: nowrap;
    }
    .tab:hover { color: var(--color-text); }
    .tab[aria-selected='true'] { color: var(--color-text); border-bottom-color: var(--color-accent); }
    .tab:focus-visible { outline: 3px solid var(--color-focus); outline-offset: -3px; }
    [role='tabpanel'] { min-width: 0; }
    [role='tabpanel']:focus-visible { outline: 3px solid var(--color-focus); outline-offset: 4px; }
    .grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(min(100%, 26rem), 1fr)); gap: var(--space-5); align-items: start; }
    .wide { grid-column: 1 / -1; }
  `,
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class RfPage implements OnInit {
  private readonly store = inject(RfStore);
  private readonly injector = inject(Injector);
  protected readonly tabs = TABS;
  protected readonly tab = signal<RfTab>('live');
  protected readonly opened = signal<ReadonlySet<RfTab>>(new Set(['live']));

  constructor() {
    // Search results link to /rf#rf-bands, /rf#rf-logbook…: open the bench tab and move focus there.
    inject(ActivatedRoute).fragment.pipe(takeUntilDestroyed()).subscribe((fragment) => {
      if (!fragment?.startsWith('rf-')) return;
      this.select('bench');
      afterNextRender(() => {
        const target = document.getElementById(fragment);
        target?.scrollIntoView({ block: 'start' });
        target?.focus({ preventScroll: true });
      }, { injector: this.injector });
    });
  }

  ngOnInit(): void {
    this.store.load();
  }

  protected select(tab: RfTab): void {
    this.tab.set(tab);
    if (!this.opened().has(tab)) this.opened.update((s) => new Set([...s, tab]));
  }

  /** WAI-ARIA tabs: arrows, Home and End move between tabs and activate them. */
  protected onTabKey(event: KeyboardEvent): void {
    const index = TABS.indexOf(this.tab());
    const next =
      event.key === 'ArrowRight' ? TABS[(index + 1) % TABS.length]
      : event.key === 'ArrowLeft' ? TABS[(index - 1 + TABS.length) % TABS.length]
      : event.key === 'Home' ? TABS[0]
      : event.key === 'End' ? TABS[TABS.length - 1]
      : null;
    if (!next) return;
    event.preventDefault();
    this.select(next);
    document.getElementById(`rf-tab-${next}`)?.focus();
  }
}
