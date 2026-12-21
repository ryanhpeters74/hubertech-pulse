import { DOCUMENT } from '@angular/common';
import { Injectable, effect, inject, signal } from '@angular/core';

export type Theme = 'dark' | 'light';

export const THEME_STORAGE_KEY = 'hubertech-pulse.theme';

/**
 * Theme state. On first visit the OS preference (prefers-color-scheme) wins; once the user
 * toggles, the explicit choice is persisted in localStorage and used from then on.
 * index.html applies the same logic inline before first paint to avoid a theme flash.
 */
@Injectable({ providedIn: 'root' })
export class ThemeService {
  private readonly document = inject(DOCUMENT);
  private readonly window = this.document.defaultView;

  readonly theme = signal<Theme>(this.resolveInitialTheme());

  constructor() {
    effect(() => {
      this.document.documentElement.dataset['theme'] = this.theme();
    });
  }

  toggle(): Theme {
    const next: Theme = this.theme() === 'dark' ? 'light' : 'dark';
    this.theme.set(next);
    try {
      this.window?.localStorage.setItem(THEME_STORAGE_KEY, next);
    } catch {
      // Storage can be unavailable (private mode, disabled cookies); the in-memory theme still applies.
    }
    return next;
  }

  private resolveInitialTheme(): Theme {
    try {
      const stored = this.window?.localStorage.getItem(THEME_STORAGE_KEY);
      if (stored === 'dark' || stored === 'light') {
        return stored;
      }
    } catch {
      // Fall through to the OS preference.
    }
    return this.window?.matchMedia?.('(prefers-color-scheme: light)').matches ? 'light' : 'dark';
  }
}
