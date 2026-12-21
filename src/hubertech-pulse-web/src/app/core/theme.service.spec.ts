import { TestBed } from '@angular/core/testing';
import { THEME_STORAGE_KEY, ThemeService } from './theme.service';

function preferColorScheme(scheme: 'dark' | 'light'): void {
  window.matchMedia = ((query: string) =>
    ({ matches: query === `(prefers-color-scheme: ${scheme})`, media: query }) as MediaQueryList) as typeof window.matchMedia;
}

describe('ThemeService', () => {
  const originalMatchMedia = window.matchMedia;

  beforeEach(() => {
    localStorage.clear();
    document.documentElement.removeAttribute('data-theme');
    preferColorScheme('dark');
  });

  afterEach(() => {
    window.matchMedia = originalMatchMedia;
  });

  it('defaults to dark when nothing is stored and the OS prefers dark', () => {
    const service = TestBed.inject(ThemeService);
    TestBed.tick();
    expect(service.theme()).toBe('dark');
    expect(document.documentElement.dataset['theme']).toBe('dark');
  });

  it('follows an OS light preference on first load', () => {
    preferColorScheme('light');
    expect(TestBed.inject(ThemeService).theme()).toBe('light');
  });

  it('prefers a persisted choice over the OS preference', () => {
    preferColorScheme('light');
    localStorage.setItem(THEME_STORAGE_KEY, 'dark');
    expect(TestBed.inject(ThemeService).theme()).toBe('dark');
  });

  it('toggles, applies and persists the theme', () => {
    const service = TestBed.inject(ThemeService);
    expect(service.toggle()).toBe('light');
    TestBed.tick();
    expect(document.documentElement.dataset['theme']).toBe('light');
    expect(localStorage.getItem(THEME_STORAGE_KEY)).toBe('light');
  });
});
