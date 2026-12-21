import { ChangeDetectionStrategy, Component, DestroyRef, computed, inject, signal } from '@angular/core';
import { ActivitySnapshot, ModuleActivity } from '../../core/api.models';
import { AnnouncerService } from '../../core/announcer.service';
import { PULSE_MODULES } from '../../core/pulse-modules';
import { PulseApiService } from '../../core/pulse-api.service';

/** Poll cadence while any module reports background work in progress. */
export const ACTIVITY_POLL_MS = 3_000;

interface ActivityPill {
  readonly key: string;
  readonly label: string;
  readonly running: boolean;
  readonly text: string;
  readonly detail: string;
}

/**
 * Compact, non-blocking view of automatic startup discovery / sync. Loads once; polls every 3 s only while a
 * module is running and stops as soon as all are idle. Finishing is announced once through the shared live
 * region, so the strip itself never chatters for screen-reader users.
 */
@Component({
  selector: 'app-activity-strip',
  template: `
    @if (pills().length) {
      <section class="activity" aria-label="Background activity">
        <ul class="activity__list" role="list">
          @for (pill of pills(); track pill.key) {
            <li class="activity__pill" [class.activity__pill--running]="pill.running">
              <span class="status-dot" [class.status-dot--pulse]="pill.running" aria-hidden="true"></span>
              <span class="activity__label">{{ pill.label }}</span>
              <span class="activity__text">{{ pill.text }}</span>
              @if (pill.detail) {
                <span class="activity__detail">{{ pill.detail }}</span>
              }
            </li>
          }
        </ul>
      </section>
    }
  `,
  styleUrl: './activity-strip.css',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class ActivityStrip {
  private readonly api = inject(PulseApiService);
  private readonly announcer = inject(AnnouncerService);

  private readonly snapshot = signal<ActivitySnapshot | null>(null);
  private timer?: ReturnType<typeof setTimeout>;
  private destroyed = false;

  /** True while a poll is scheduled (exposed for tests and debugging). */
  readonly polling = signal(false);

  protected readonly pills = computed<ActivityPill[]>(() => {
    const snapshot = this.snapshot();
    if (!snapshot) return [];
    if (!snapshot.autoDiscoveryEnabled) {
      return [{ key: 'off', label: 'Background sync', running: false, text: 'Automatic discovery is off', detail: '' }];
    }
    return snapshot.modules.map((m) => ({
      key: m.moduleKey,
      label: labelFor(m.moduleKey),
      running: m.isRunning,
      text: m.isRunning ? `${m.phase}…` : (m.lastMessage ?? m.phase),
      detail: counts(m),
    }));
  });

  constructor() {
    inject(DestroyRef).onDestroy(() => {
      this.destroyed = true;
      clearTimeout(this.timer);
    });
    this.load();
  }

  private load(): void {
    this.api.getActivity().subscribe({
      next: (next) => {
        this.announceFinished(this.snapshot(), next);
        this.snapshot.set(next);
        this.schedule(next.modules.some((m) => m.isRunning));
      },
      // The strip is optional: on error it simply stops polling and keeps what it last showed.
      error: () => this.schedule(false),
    });
  }

  private schedule(again: boolean): void {
    clearTimeout(this.timer);
    this.polling.set(again && !this.destroyed);
    if (again && !this.destroyed) {
      this.timer = setTimeout(() => this.load(), ACTIVITY_POLL_MS);
    }
  }

  private announceFinished(previous: ActivitySnapshot | null, next: ActivitySnapshot): void {
    if (!previous) return;
    const finished = next.modules.filter(
      (m) => !m.isRunning && previous.modules.some((p) => p.moduleKey === m.moduleKey && p.isRunning),
    );
    if (finished.length) {
      this.announcer.announce(finished.map((m) => `${labelFor(m.moduleKey)}: ${m.lastMessage ?? 'background sync finished'}.`).join(' '));
    }
  }
}

function labelFor(key: string): string {
  return PULSE_MODULES.find((m) => m.key === key)?.label ?? key;
}

function counts(m: ModuleActivity): string {
  const parts: string[] = [];
  if (m.added) parts.push(`${m.added} new`);
  if (m.discovered) parts.push(`${m.discovered} found`);
  if (m.healed) parts.push(`${m.healed} healed`);
  if (m.quarantined) parts.push(`${m.quarantined} quarantined`);
  return parts.join(' · ');
}
