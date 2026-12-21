import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { App } from './app';
import { CommandPaletteService } from './core/command-palette.service';
import { THEME_STORAGE_KEY, ThemeService } from './core/theme.service';
import { routes } from './app.routes';

describe('App shell', () => {
  beforeAll(() => {
    // jsdom does not implement the modal dialog API.
    HTMLDialogElement.prototype.showModal ??= function (this: HTMLDialogElement) {
      this.setAttribute('open', '');
    };
    HTMLDialogElement.prototype.close ??= function (this: HTMLDialogElement) {
      this.removeAttribute('open');
      this.dispatchEvent(new Event('close'));
    };
    Element.prototype.scrollIntoView ??= function () {};
  });

  beforeEach(() => {
    TestBed.configureTestingModule({
      imports: [App],
      providers: [provideRouter(routes), provideHttpClient(), provideHttpClientTesting()],
    });
  });

  afterEach(() => TestBed.inject(HttpTestingController).verify({ ignoreCancelled: true }));

  it('renders landmarks, skip link, primary navigation and a polite live region', async () => {
    const fixture = TestBed.createComponent(App);
    await fixture.whenStable();
    const el: HTMLElement = fixture.nativeElement;

    const skip = el.querySelector<HTMLAnchorElement>('a.skip-link');
    expect(skip?.textContent?.trim()).toBe('Skip to main content');
    expect(skip?.getAttribute('href')).toBe('#main-content');

    expect(el.querySelector('header')).not.toBeNull();
    expect(el.querySelector('main#main-content')).not.toBeNull();
    const navLinks = [...el.querySelectorAll('nav[aria-label="Primary"] a')].map((a) => a.textContent?.trim());
    expect(navLinks).toEqual(['Overview', 'Autodesk', 'Recipes', 'RF Bench']);

    const live = el.querySelector('[aria-live="polite"]');
    expect(live?.getAttribute('role')).toBe('status');
  });

  it('opens the command palette with Ctrl+K and returns focus on Escape', async () => {
    const fixture = TestBed.createComponent(App);
    await fixture.whenStable();
    const el: HTMLElement = fixture.nativeElement;
    const palette = TestBed.inject(CommandPaletteService);

    const trigger = el.querySelector<HTMLButtonElement>('.palette-trigger')!;
    trigger.focus();

    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'k', ctrlKey: true, bubbles: true }));
    await fixture.whenStable();
    expect(palette.isOpen()).toBe(true);
    const input = el.querySelector<HTMLInputElement>('#palette-input')!;
    expect(document.activeElement).toBe(input);
    expect(input.getAttribute('role')).toBe('combobox');

    // Page shortcuts are listed before any query; arrow keys move the active option.
    const options = () => [...el.querySelectorAll('[role="option"]')];
    expect(options().length).toBe(4);
    input.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowDown', bubbles: true }));
    await fixture.whenStable();
    expect(options()[1].getAttribute('aria-selected')).toBe('true');
    expect(input.getAttribute('aria-activedescendant')).toBe(options()[1].id);

    el.querySelector('dialog')!.dispatchEvent(new Event('cancel', { cancelable: true }));
    await fixture.whenStable();
    await new Promise((resolve) => setTimeout(resolve));
    expect(palette.isOpen()).toBe(false);
    expect(document.activeElement).toBe(trigger);
  });

  it('the header theme button updates the root theme attribute and persists the choice', async () => {
    localStorage.removeItem(THEME_STORAGE_KEY);
    const fixture = TestBed.createComponent(App);
    await fixture.whenStable();
    const el: HTMLElement = fixture.nativeElement;
    const before = TestBed.inject(ThemeService).theme();
    const button = [...el.querySelectorAll<HTMLButtonElement>('header button')].find((b) => b.textContent?.includes('Switch to'))!;

    button.click();
    await fixture.whenStable();
    const after = before === 'dark' ? 'light' : 'dark';
    expect(document.documentElement.dataset['theme']).toBe(after);
    expect(localStorage.getItem(THEME_STORAGE_KEY)).toBe(after);
    expect(button.textContent).toContain(before === 'dark' ? 'Dark' : 'Light');

    button.click();
    await fixture.whenStable();
    expect(document.documentElement.dataset['theme']).toBe(before);
    expect(localStorage.getItem(THEME_STORAGE_KEY)).toBe(before);
    localStorage.removeItem(THEME_STORAGE_KEY);
  });

  it('palette queries /api/search, keeps focus in the input while arrowing, and Escape returns focus', async () => {
    const fixture = TestBed.createComponent(App);
    await fixture.whenStable();
    const el: HTMLElement = fixture.nativeElement;
    const http = TestBed.inject(HttpTestingController);
    const trigger = el.querySelector<HTMLButtonElement>('.palette-trigger')!;
    trigger.focus();

    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'k', ctrlKey: true, bubbles: true }));
    await fixture.whenStable();
    const input = el.querySelector<HTMLInputElement>('#palette-input')!;
    expect(document.activeElement).toBe(input);

    input.value = 'aurora';
    input.dispatchEvent(new Event('input'));
    await new Promise((resolve) => setTimeout(resolve, 260));
    const req = http.expectOne((r) => r.url === '/api/search');
    expect(req.request.params.get('q')).toBe('aurora');
    req.flush({
      query: 'aurora', total: 3, hits: [
        { moduleKey: 'autodesk', title: 'Aurora add-in', routePath: '/autodesk', badge: 'Item' },
        { moduleKey: 'recipes', title: 'Aurora lentil soup', routePath: '/recipes/r1', badge: 'Recipe' },
        { moduleKey: 'rf', title: 'K1ABC', routePath: '/rf#rf-logbook', badge: 'Log' },
      ],
    });
    await fixture.whenStable();
    const titles = [...el.querySelectorAll('[role="option"] .palette__option-title')].map((t) => t.textContent?.trim());
    expect(titles).toEqual(expect.arrayContaining(['Aurora add-in', 'Aurora lentil soup', 'K1ABC']));

    input.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowDown', bubbles: true }));
    await fixture.whenStable();
    expect(document.activeElement).toBe(input);
    expect(input.getAttribute('aria-activedescendant')).toBe(el.querySelector('[role="option"][aria-selected="true"]')!.id);

    // A browser answers Escape in a modal dialog with a cancelable "cancel" event; jsdom does not, so emulate it.
    const escape = new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true });
    input.dispatchEvent(escape);
    if (!escape.defaultPrevented) el.querySelector('dialog')!.dispatchEvent(new Event('cancel', { cancelable: true }));
    await fixture.whenStable();
    await new Promise((resolve) => setTimeout(resolve));
    expect(TestBed.inject(CommandPaletteService).isOpen()).toBe(false);
    expect(el.querySelector('dialog')!.hasAttribute('open')).toBe(false);
    expect(document.activeElement).toBe(trigger);
  });
});
