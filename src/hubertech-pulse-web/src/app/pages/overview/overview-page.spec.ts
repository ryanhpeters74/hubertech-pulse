import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { OverviewPage } from './overview-page';
import { layoutMetrics } from '../../shared/module-summary-card';

const IDLE_ACTIVITY = { autoDiscoveryEnabled: true, modules: [], updatedUtc: '2026-12-20T12:00:00Z' };

describe('OverviewPage', () => {
  beforeEach(() => {
    TestBed.configureTestingModule({
      imports: [OverviewPage],
      providers: [provideRouter([]), provideHttpClient(), provideHttpClientTesting()],
    });
  });

  it('shows live health and a clean empty state when no modules are registered', async () => {
    const fixture = TestBed.createComponent(OverviewPage);
    const http = TestBed.inject(HttpTestingController);

    http.expectOne('/api/dashboard/summary').flush({ generatedUtc: '2026-12-20T12:00:00Z', moduleCount: 0, modules: [] });
    http.expectOne('/health').flush({
      status: 'Healthy',
      database: { provider: 'SQLite', status: 'Connected' },
      serverTimeUtc: '2026-12-20T12:00:00Z',
    });
    http.expectOne('/api/system/activity').flush(IDLE_ACTIVITY);
    await fixture.whenStable();
    const el: HTMLElement = fixture.nativeElement;

    // Heading order: h1 -> h2 -> h3.
    expect([...el.querySelectorAll('h1, h2, h3')].map((h) => h.tagName)).toEqual(['H1', 'H2', 'H3', 'H2']);
    expect(el.querySelector('.empty-state h3')?.textContent).toContain('No modules connected yet');
    expect(el.querySelector('aside')?.textContent).toContain('Healthy');
    expect(el.querySelector('aside')?.textContent).toContain('2026-12-20 12:00:00 UTC');
    // Last checked uses the same UTC clock as Server time and the card footers.
    expect(el.querySelectorAll('aside time')[1]?.textContent).toMatch(/^\d{2}:\d{2}:\d{2} UTC$/);
    http.verify();
  });

  it('renders a tile per module with a quick-jump link', async () => {
    const fixture = TestBed.createComponent(OverviewPage);
    const http = TestBed.inject(HttpTestingController);

    http.expectOne('/api/dashboard/summary').flush({
      generatedUtc: '2026-12-20T12:00:00Z',
      moduleCount: 1,
      modules: [{
        moduleKey: 'rf', displayName: 'RF', routePath: '/rf', status: 'ok', headline: 'Scanning',
        metrics: [{ label: 'Peak', value: '433.92', unit: 'MHz' }], updatedUtc: '2026-12-20T12:00:00Z',
      }],
    });
    http.expectOne('/health').flush({
      status: 'Healthy', database: { provider: 'SQLite', status: 'Connected' }, serverTimeUtc: '2026-12-20T12:00:00Z',
    });
    http.expectOne('/api/system/activity').flush(IDLE_ACTIVITY);
    await fixture.whenStable();
    const el: HTMLElement = fixture.nativeElement;

    expect(el.querySelector('.bento h3')?.textContent).toBe('RF');
    expect(el.querySelector('.bento a')?.getAttribute('href')).toBe('/rf');
    expect(el.querySelector('.bento data')?.textContent).toBe('433.92');
  });

  it('gives every module an equal tile with the same two-column metric grid', async () => {
    const fixture = TestBed.createComponent(OverviewPage);
    const http = TestBed.inject(HttpTestingController);
    const tile = (moduleKey: string, displayName: string, metrics: { label: string; value: string }[]) => ({
      moduleKey, displayName, routePath: '/' + moduleKey, status: 'ok', headline: displayName,
      metrics, updatedUtc: '2026-12-20T12:00:00Z',
    });

    http.expectOne('/api/dashboard/summary').flush({
      generatedUtc: '2026-12-20T12:00:00Z',
      moduleCount: 3,
      modules: [
        tile('autodesk', 'Autodesk', [{ label: 'Unread', value: '4' }, { label: 'Bookmarked', value: '1' }, { label: 'Active feeds', value: '2' }]),
        tile('recipes', 'Recipes', [
          { label: 'Recipes', value: '5' }, { label: 'Saved', value: '0' }, { label: 'Active seeds', value: '1' },
          { label: 'Crawl', value: 'Idle' }, { label: 'Last crawl', value: 'Never' },
        ]),
        tile('rf', 'RF Bench', [
          { label: 'Captures', value: '3' }, { label: 'Bookmarks', value: '0' }, { label: 'Bands', value: '10' },
          { label: 'Latest capture', value: '2026-12-20 11:58' },
        ]),
      ],
    });
    http.expectOne('/health').flush({
      status: 'Healthy', database: { provider: 'SQLite', status: 'Connected' }, serverTimeUtc: '2026-12-20T12:00:00Z',
    });
    http.expectOne('/api/system/activity').flush(IDLE_ACTIVITY);
    await fixture.whenStable();
    const el: HTMLElement = fixture.nativeElement;

    const items = [...el.querySelectorAll('.bento > li')];
    expect(items).toHaveLength(3);
    // No featured card: every list item is the same plain grid cell.
    expect(items.every((li) => li.className === '')).toBe(true);
    expect(el.querySelectorAll('.bento .tile__metrics')).toHaveLength(3);
    expect([...el.querySelectorAll('.bento .tile__foot a')].map((a) => a.textContent?.trim()))
      .toEqual(['Open Autodesk →', 'Open Recipes →', 'Open RF Bench →']);

    const rf = el.querySelectorAll('.bento .tile')[2];
    expect([...rf.querySelectorAll('.tile__metric dt')].map((dt) => dt.textContent))
      .toEqual(['Captures', 'Bookmarks', 'Bands', 'Latest capture']);
    expect([...rf.querySelectorAll('.tile__metric--wide dt')].map((dt) => dt.textContent)).toEqual(['Bands', 'Latest capture']);
  });
});

describe('OverviewPage timestamps', () => {
  it('formats every overview timestamp in UTC and labels it, whatever offset the server sent', async () => {
    TestBed.configureTestingModule({
      imports: [OverviewPage],
      providers: [provideRouter([]), provideHttpClient(), provideHttpClientTesting()],
    });
    const fixture = TestBed.createComponent(OverviewPage);
    const http = TestBed.inject(HttpTestingController);
    const tile = (moduleKey: string, updatedUtc: string) => ({
      moduleKey, displayName: moduleKey, routePath: '/' + moduleKey, status: 'ok', headline: moduleKey, updatedUtc,
      metrics: [{ label: 'Last crawl', value: '2026-12-20 11:58', unit: 'UTC' }],
    });

    http.expectOne('/api/dashboard/summary').flush({
      generatedUtc: '2026-12-20T12:00:00Z', moduleCount: 3,
      // The same instant, written three ways: every card must show 10:04:03 UTC.
      modules: [tile('autodesk', '2026-12-20T10:04:03Z'), tile('recipes', '2026-12-20T05:04:03-05:00'), tile('rf', '2026-12-20T11:04:03+01:00')],
    });
    http.expectOne('/health').flush({
      status: 'Healthy', database: { provider: 'SQLite', status: 'Connected' }, serverTimeUtc: '2026-12-20T13:04:03+01:00',
    });
    http.expectOne('/api/system/activity').flush(IDLE_ACTIVITY);
    await fixture.whenStable();
    const el: HTMLElement = fixture.nativeElement;

    const cardTimes = [...el.querySelectorAll('.bento time')].map((t) => t.textContent!.trim());
    expect(cardTimes).toEqual(['10:04:03 UTC', '10:04:03 UTC', '10:04:03 UTC']);
    expect(el.querySelector('aside time')!.textContent).toBe('2026-12-20 12:04:03 UTC');
    // Every visible time on the page carries the UTC label: no mix of local and UTC clocks.
    expect([...el.querySelectorAll('time')].every((t) => t.textContent!.trim().endsWith('UTC'))).toBe(true);
    // Date metrics come from the server already in UTC and carry the UTC unit next to the value.
    expect([...el.querySelectorAll('.bento .tile__metric')].map((m) =>
      [m.querySelector('dt')!.textContent, m.querySelector('.tile__value')!.textContent, m.querySelector('.tile__unit')!.textContent]))
      .toEqual(Array(3).fill(['Last crawl', '2026-12-20 11:58', 'UTC']));
  });
});

describe('layoutMetrics', () => {
  const m = (label: string, value: string, unit?: string) => ({ label, value, unit });

  it('pairs short values and leaves no half-empty row', () => {
    const cells = layoutMetrics([m('A', '1'), m('B', '2'), m('C', 'Idle'), m('D', 'Never'), m('E', '12')]);
    expect(cells.map((c) => [c.metric.label, c.wide])).toEqual([['A', false], ['B', false], ['C', false], ['D', false], ['E', true]]);
  });

  it('moves long values after the short ones and gives them a full row', () => {
    const cells = layoutMetrics([m('Last', '2026-12-21 05:39'), m('A', '1'), m('Crawl', '2 running'), m('B', '2')]);
    expect(cells.map((c) => [c.metric.label, c.wide])).toEqual([['A', false], ['B', false], ['Last', true], ['Crawl', true]]);
  });

  it('counts the unit towards the value length', () => {
    expect(layoutMetrics([m('Peak', '433.92', 'MHz')])[0].wide).toBe(true);
    expect(layoutMetrics([m('A', '1'), m('B', '2', 'dB')]).every((c) => !c.wide)).toBe(true);
  });
});
