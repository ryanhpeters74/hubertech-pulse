import { Injectable, inject, signal } from '@angular/core';
import { RfApiService } from './rf-api.service';
import { isGrid, normalizeGrid } from './rf-math';
import { GridResult, RfConfig, RfLog } from './rf.models';

export const HOME_GRID_KEY = 'hubertech-pulse.rf.homeGrid';

/** Page-scoped RfBench state shared by the calculator, the plot and the logbook. */
@Injectable()
export class RfStore {
  private readonly api = inject(RfApiService);

  readonly config = signal<RfConfig | null>(null);
  /** The user's home locator: localStorage first, then RfBench:HomeGrid from the API. */
  readonly homeGrid = signal<string>(readStoredHome());
  readonly home = signal<GridResult | null>(null);
  readonly target = signal<GridResult | null>(null);
  /** Log rows currently shown in the logbook; the plot draws the ones that have a locator. */
  readonly plottedLogs = signal<RfLog[]>([]);
  /** Bumped when a bookmark is saved elsewhere (the Live Receivers tab) so the bookmarks panel reloads. */
  readonly bookmarksChanged = signal(0);

  load(): void {
    this.api.config().subscribe({
      next: (config) => {
        this.config.set(config);
        if (!this.homeGrid() && config.defaultHomeGrid) this.homeGrid.set(config.defaultHomeGrid);
      },
      error: () => this.config.set({ defaultHomeGrid: null, modules: [], dipoleSuitabilities: [] }),
    });
  }

  /** The home grid if it is valid, for API calls that compute distance and bearing. */
  validHome(): string | null {
    const home = this.homeGrid();
    return isGrid(home) ? normalizeGrid(home) : null;
  }

  setHomeGrid(value: string): void {
    this.homeGrid.set(value);
    try {
      if (isGrid(value)) localStorage.setItem(HOME_GRID_KEY, normalizeGrid(value));
      else if (!value.trim()) localStorage.removeItem(HOME_GRID_KEY);
    } catch {
      // Storage disabled: the value still applies for this visit.
    }
  }
}

function readStoredHome(): string {
  try {
    const stored = localStorage.getItem(HOME_GRID_KEY);
    return stored && isGrid(stored) ? stored : '';
  } catch {
    return '';
  }
}
