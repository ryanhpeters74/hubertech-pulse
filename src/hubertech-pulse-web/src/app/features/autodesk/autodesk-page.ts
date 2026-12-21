import { DatePipe, DOCUMENT } from '@angular/common';
import { ChangeDetectionStrategy, Component, computed, inject, signal, viewChild } from '@angular/core';
import { AnnouncerService } from '../../core/announcer.service';
import { AutodeskApiService, errorMessage } from './autodesk-api.service';
import { AutodeskFeed } from './autodesk-feed';
import { AutodeskSnippets } from './autodesk-snippets';
import { AutodeskStatus } from './autodesk-status';
import { AutodeskStore, AutodeskTab } from './autodesk-store';
import { ManageFeedsDrawer, describeSync } from './manage-feeds-drawer';

const TABS: readonly { id: AutodeskTab; label: string }[] = [
  { id: 'feed', label: 'Feed' },
  { id: 'snippets', label: 'Snippets' },
];

@Component({
  selector: 'app-autodesk-page',
  imports: [DatePipe, AutodeskFeed, AutodeskSnippets, AutodeskStatus, ManageFeedsDrawer],
  templateUrl: './autodesk-page.html',
  styleUrl: './autodesk-page.css',
  changeDetection: ChangeDetectionStrategy.OnPush,
  providers: [AutodeskStore],
})
export class AutodeskPage {
  protected readonly store = inject(AutodeskStore);
  private readonly api = inject(AutodeskApiService);
  private readonly announcer = inject(AnnouncerService);
  private readonly document = inject(DOCUMENT);
  private readonly drawer = viewChild.required(ManageFeedsDrawer);

  protected readonly tabs = TABS;
  protected readonly syncing = signal(false);
  protected readonly syncSummary = signal<string[]>([]);
  protected readonly stats = computed(() => this.store.stats());

  constructor() {
    this.store.load();
  }

  protected openDrawer(trigger: HTMLElement): void {
    this.drawer().open(trigger);
  }

  protected syncAll(): void {
    this.syncing.set(true);
    this.syncSummary.set([]);
    this.api.syncAll().subscribe({
      next: (results) => {
        this.syncing.set(false);
        const added = results.reduce((n, r) => n + r.inserted, 0);
        const updated = results.reduce((n, r) => n + r.updated, 0);
        const failed = results.filter((r) => r.error).length;
        const headline = results.length === 0
          ? 'No enabled feeds to sync.'
          : `Synced ${results.length} ${results.length === 1 ? 'feed' : 'feeds'}: ${added} new, ${updated} updated` +
            (failed ? `, ${failed} failed.` : '.');
        this.syncSummary.set([headline, ...results.filter((r) => r.error).map(describeSync)]);
        this.announcer.announce(headline);
        this.store.invalidate();
      },
      error: (error: unknown) => {
        this.syncing.set(false);
        const message = errorMessage(error, 'Sync failed.');
        this.syncSummary.set([message]);
        this.announcer.announce(message);
      },
    });
  }

  protected selectTab(tab: AutodeskTab): void {
    this.store.activeTab.set(tab);
  }

  /** WAI-ARIA tabs: arrows/Home/End move focus and activate (automatic activation). */
  protected onTabKeydown(event: KeyboardEvent, index: number): void {
    const last = this.tabs.length - 1;
    const next =
      event.key === 'ArrowRight' ? (index === last ? 0 : index + 1)
      : event.key === 'ArrowLeft' ? (index === 0 ? last : index - 1)
      : event.key === 'Home' ? 0
      : event.key === 'End' ? last
      : -1;
    if (next < 0) return;
    event.preventDefault();
    this.selectTab(this.tabs[next].id);
    this.document.getElementById(`autodesk-tab-${this.tabs[next].id}`)?.focus();
  }
}
