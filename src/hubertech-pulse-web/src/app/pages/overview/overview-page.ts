import { ChangeDetectionStrategy, Component, DestroyRef, computed, inject, signal } from '@angular/core';
import { DatePipe } from '@angular/common';
import { RouterLink } from '@angular/router';
import { DashboardSummary, HealthResponse } from '../../core/api.models';
import { AnnouncerService } from '../../core/announcer.service';
import { PULSE_MODULES } from '../../core/pulse-modules';
import { PulseApiService } from '../../core/pulse-api.service';
import { ModuleSummaryCard } from '../../shared/module-summary-card';
import { ActivityStrip } from './activity-strip';

type LoadState = 'loading' | 'ready' | 'error';

const HEALTH_POLL_MS = 30_000;

@Component({
  selector: 'app-overview-page',
  imports: [DatePipe, RouterLink, ModuleSummaryCard, ActivityStrip],
  templateUrl: './overview-page.html',
  styleUrl: './overview-page.css',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class OverviewPage {
  private readonly api = inject(PulseApiService);
  private readonly announcer = inject(AnnouncerService);

  protected readonly plannedModules = PULSE_MODULES;

  protected readonly summary = signal<DashboardSummary | null>(null);
  protected readonly summaryState = signal<LoadState>('loading');

  protected readonly health = signal<HealthResponse | null>(null);
  protected readonly healthState = signal<LoadState>('loading');
  protected readonly lastChecked = signal<Date | null>(null);

  protected readonly modules = computed(() => this.summary()?.modules ?? []);

  protected readonly apiStatus = computed(() => {
    if (this.healthState() === 'error') return { label: 'Unreachable', tone: 'error' };
    const health = this.health();
    if (!health) return { label: 'Checking…', tone: 'neutral' };
    return health.status === 'Healthy'
      ? { label: 'Healthy', tone: 'ok' }
      : { label: 'Degraded', tone: 'warning' };
  });

  constructor() {
    this.loadSummary();
    this.refreshHealth();

    const timer = setInterval(() => this.refreshHealth(), HEALTH_POLL_MS);
    inject(DestroyRef).onDestroy(() => clearInterval(timer));
  }

  protected loadSummary(announce = false): void {
    this.summaryState.set('loading');
    this.api.getDashboardSummary().subscribe({
      next: (summary) => {
        this.summary.set(summary);
        this.summaryState.set('ready');
        if (announce) {
          this.announcer.announce(
            `Dashboard synced. ${summary.moduleCount} ${summary.moduleCount === 1 ? 'module' : 'modules'} connected.`,
          );
        }
      },
      error: () => {
        this.summaryState.set('error');
        if (announce) this.announcer.announce('Dashboard sync failed.');
      },
    });
  }

  protected refreshHealth(announce = false): void {
    const previous = this.apiStatus().label;
    this.api.getHealth().subscribe({
      next: (health) => {
        this.health.set(health);
        this.healthState.set('ready');
        this.afterHealthCheck(previous, announce);
      },
      error: () => {
        this.healthState.set('error');
        this.afterHealthCheck(previous, announce);
      },
    });
  }

  private afterHealthCheck(previousLabel: string, announce: boolean): void {
    this.lastChecked.set(new Date());
    const current = this.apiStatus().label;
    // Background polls stay silent unless the status actually changed.
    if (announce) {
      this.announcer.announce(`System status updated: API ${current}.`);
    } else if (previousLabel !== 'Checking…' && previousLabel !== current) {
      this.announcer.announce(`API status changed to ${current}.`);
    }
  }
}
