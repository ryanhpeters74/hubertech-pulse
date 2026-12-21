import {
  ChangeDetectionStrategy,
  Component,
  DestroyRef,
  ElementRef,
  Injector,
  afterNextRender,
  computed,
  inject,
  viewChild,
} from '@angular/core';
import { DOCUMENT } from '@angular/common';
import { NavigationEnd, Router, RouterLink, RouterLinkActive, RouterOutlet } from '@angular/router';
import { filter } from 'rxjs';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { AnnouncerService } from './core/announcer.service';
import { CommandPaletteService } from './core/command-palette.service';
import { PULSE_MODULES } from './core/pulse-modules';
import { ThemeService } from './core/theme.service';
import { CommandPalette } from './layout/command-palette';

@Component({
  selector: 'app-root',
  imports: [RouterOutlet, RouterLink, RouterLinkActive, CommandPalette],
  templateUrl: './app.html',
  styleUrl: './app.css',
  changeDetection: ChangeDetectionStrategy.OnPush,
  host: {
    '(document:keydown)': 'onDocumentKeydown($event)',
  },
})
export class App {
  private readonly document = inject(DOCUMENT);
  private readonly injector = inject(Injector);
  private readonly mainContent = viewChild.required<ElementRef<HTMLElement>>('mainContent');

  protected readonly theme = inject(ThemeService);
  protected readonly palette = inject(CommandPaletteService);
  protected readonly announcer = inject(AnnouncerService);
  protected readonly modules = PULSE_MODULES;

  protected readonly isApplePlatform = /Mac|iPhone|iPad|iPod/i.test(
    this.document.defaultView?.navigator.platform ?? '',
  );
  protected readonly shortcutLabel = this.isApplePlatform ? '⌘K' : 'Ctrl+K';
  protected readonly nextThemeLabel = computed(() => (this.theme.theme() === 'dark' ? 'Light' : 'Dark'));

  constructor() {
    // After client-side navigation, move focus to the new page's heading so screen-reader and
    // keyboard users land at the start of the new content (the initial load is left alone).
    let isFirstNavigation = true;
    inject(Router)
      .events.pipe(
        filter((e): e is NavigationEnd => e instanceof NavigationEnd),
        takeUntilDestroyed(inject(DestroyRef)),
      )
      .subscribe(() => {
        if (isFirstNavigation) {
          isFirstNavigation = false;
          return;
        }
        afterNextRender(() => this.focusMainHeading(), { injector: this.injector });
      });
  }

  protected onDocumentKeydown(event: KeyboardEvent): void {
    if ((event.ctrlKey || event.metaKey) && !event.altKey && !event.shiftKey && event.key.toLowerCase() === 'k') {
      event.preventDefault();
      this.palette.toggle();
    }
  }

  protected skipToMain(event: Event): void {
    // A bare "#main-content" href would be resolved against <base href="/"> and leave the route.
    event.preventDefault();
    this.focusMainHeading();
  }

  protected toggleTheme(): void {
    const theme = this.theme.toggle();
    this.announcer.announce(`${theme === 'dark' ? 'Dark' : 'Light'} theme enabled`);
  }

  private focusMainHeading(): void {
    const main = this.mainContent().nativeElement;
    const target = main.querySelector<HTMLElement>('h1[tabindex="-1"]') ?? main;
    target.focus({ preventScroll: false });
  }
}
