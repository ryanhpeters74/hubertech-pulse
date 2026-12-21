import { ChangeDetectionStrategy, Component, computed, inject, input, signal } from '@angular/core';
import { RouterLink } from '@angular/router';
import { ModuleSummary } from '../../core/api.models';
import { PulseModule } from '../../core/pulse-modules';
import { PulseApiService } from '../../core/pulse-api.service';
import { ModuleSummaryCard } from '../../shared/module-summary-card';

/**
 * Route host for a feature module (/rf). It shows the module's live summary
 * when its API provider is registered, and a clear "not connected" state until then.
 */
@Component({
  selector: 'app-module-host-page',
  imports: [RouterLink, ModuleSummaryCard],
  templateUrl: './module-host-page.html',
  styleUrl: './module-host-page.css',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class ModuleHostPage {
  /** Bound from route data via withComponentInputBinding(). */
  readonly module = input.required<PulseModule>();

  private readonly modules = signal<ModuleSummary[]>([]);
  protected readonly state = signal<'loading' | 'ready' | 'error'>('loading');

  protected readonly summary = computed(
    () => this.modules().find((m) => m.moduleKey === this.module().key) ?? null,
  );

  constructor() {
    this.load();
  }

  protected load(): void {
    this.state.set('loading');
    inject(PulseApiService)
      .getDashboardSummary()
      .subscribe({
        next: (summary) => {
          this.modules.set(summary.modules);
          this.state.set('ready');
        },
        error: () => this.state.set('error'),
      });
  }
}
