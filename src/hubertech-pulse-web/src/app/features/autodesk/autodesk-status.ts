import { ChangeDetectionStrategy, Component, computed, inject } from '@angular/core';
import { ModuleActivity } from '../../core/api.models';
import { AutodeskStore } from './autodesk-store';

type Tone = 'ok' | 'warning' | 'error' | 'neutral';

interface StatusView {
  tone: Tone;
  running: boolean;
  label: string;
  detail: string;
}

/**
 * Live sync/discovery badge for the Autodesk page head. Reads the store's activity (polled every 3 s only while
 * running). Not a live region itself: the store announces a finished run once, so this never chatters.
 */
@Component({
  selector: 'app-autodesk-status',
  template: `
    @let s = view();
    <p class="status" [title]="s.detail">
      <span class="visually-hidden">Background sync: </span>
      <span class="badge" [class]="'badge badge--' + s.tone">
        <span class="status-dot" [class.status-dot--pulse]="s.running" aria-hidden="true"></span>
        {{ s.label }}
      </span>
      @if (s.detail) { <span class="status__detail">{{ s.detail }}</span> }
    </p>
  `,
  styles: `
    :host { display: block; }
    .status { display: flex; flex-wrap: wrap; align-items: center; gap: var(--space-2); margin: 0; font-size: 0.8125rem; }
    .status__detail { color: var(--color-text-muted); overflow-wrap: anywhere; }
    .status-dot--pulse { animation: status-pulse 1.4s ease-in-out infinite; }
    @keyframes status-pulse { 50% { opacity: 0.35; } }
    @media (prefers-reduced-motion: reduce) { .status-dot--pulse { animation: none; } }
  `,
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class AutodeskStatus {
  private readonly store = inject(AutodeskStore);

  protected readonly view = computed<StatusView>(() => {
    const enabled = this.store.autoDiscoveryEnabled();
    const activity = this.store.activity();
    if (enabled === false) {
      return { tone: 'neutral', running: false, label: 'Automatic sync off', detail: 'Use Sync all or Discover now.' };
    }
    if (!activity) {
      return { tone: 'neutral', running: false, label: enabled === null ? 'Checking…' : 'Waiting to start', detail: '' };
    }
    if (activity.isRunning) {
      return { tone: 'warning', running: true, label: `${activity.phase}…`, detail: counts(activity) };
    }
    if (activity.phase === 'Failed') {
      return { tone: 'error', running: false, label: 'Last run failed', detail: activity.lastMessage ?? '' };
    }
    return { tone: 'ok', running: false, label: 'Up to date', detail: activity.lastMessage ?? '' };
  });
}

export function counts(m: ModuleActivity): string {
  const parts: string[] = [];
  if (m.added) parts.push(`${m.added} new`);
  if (m.discovered) parts.push(`${m.discovered} found`);
  if (m.healed) parts.push(`${m.healed} healed`);
  if (m.quarantined) parts.push(`${m.quarantined} set aside`);
  return parts.join(' · ');
}
