import { TestBed } from '@angular/core/testing';
import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { AnnouncerService } from '../../core/announcer.service';
import { REQUEST_TIMEOUT_MS, requestTimeoutInterceptor } from '../../core/request-timeout.interceptor';
import { CHECKS_KEY_PREFIX } from './cook-mode';
import { RecipesPage } from './recipes-page';
import { CrawlStatus, DiscoveryRunResult, DiscoveryStatus, RecipeDetail, RecipePage, RecipeSeed, RecipeStats, RecipeSummary } from './recipes.models';

const stats = (activeCrawls: CrawlStatus[] = []): RecipeStats => ({
  totalRecipes: 1, savedRecipes: 0, seeds: 1, activeSeeds: 1, seedsWithErrors: 0, domains: 1,
  lastCrawlUtc: null, crawlIntervalHours: 0, activeCrawls, candidateSeeds: 0, quarantinedSeeds: 0,
});

const discovery = (over: Partial<DiscoveryStatus> = {}): DiscoveryStatus => ({
  isRunning: false, phase: null, lastRunUtc: null, nextRunUtc: null, lastResult: null, rateLimited: false, rateLimitMessage: null,
  usesPublicKey: true, nextQuery: 'cast iron skillet cornbread recipe', nextQueryPage: 1, queryCount: 8,
  sourcesByState: { Candidate: 0, Active: 1, Stale: 0, Quarantined: 0, Retired: 0 },
  autoDiscoveryEnabled: true, autoDiscoverOnStartup: true, discoveryIntervalHours: 6, crawlIntervalHours: 6, linkGraphEnabled: true,
  lastError: null, wibyFallbackEnabled: true,
  ...over,
});

const finished: DiscoveryRunResult = {
  query: 'galette', page: 1, searchResults: 5, pagesInspected: 5, recipesAdmitted: 2, sourcesAdded: 1, sourcesPromoted: 1,
  linkCandidates: 0, candidatesProbed: 0, sourcesRefreshed: 0, healed: 0, quarantined: 0, rateLimited: false, cancelled: false,
  error: null, startedUtc: '2026-01-01T00:00:00Z', finishedUtc: '2026-01-01T00:01:00Z',
  candidatesFound: 5, rejectedByRobots: 0, rejectedNoRecipe: 2, rejectedLowScore: 1, searchError: null, fallback: null, fallbackResults: 0,
};

const seed = (over: Partial<RecipeSeed> = {}): RecipeSeed => ({
  id: 's1', name: 'Quiet kitchen', url: 'https://quiet.example.com/feed.xml', kind: 'RssAtom', isEnabled: true, maxPagesPerCrawl: 25,
  lastCrawledUtc: null, lastError: null, recipeCount: 3, isCrawling: false, state: 'Active', discoveredVia: 'Marginalia',
  domainHost: 'quiet.example.com', consecutiveFailures: 0, nextRetryUtc: null, lastSuccessUtc: null, lastHttpStatus: null,
  avgAntiSeoScore: 81.4, recipesYielded: 3, userPinned: false, stateChangedUtc: null, ...over,
});

const summary: RecipeSummary = {
  id: 'r1', seedId: 's1', title: 'Lentil soup', sourceDomain: 'quiet.example.com', canonicalUrl: 'https://quiet.example.com/soup',
  author: null, publishedUtc: null, crawledUtc: '2026-01-01T00:00:00Z', totalMinutes: 40, hasStructuredJsonLd: true,
  antiSeoScore: 87.5, scriptTagCount: 2, trackerHeuristicHits: 0, externalLinkCount: 1, ingredientCount: 2, instructionCount: 2, isSaved: false,
};

const detail: RecipeDetail = {
  ...summary, prepMinutes: 10, cookMinutes: 30, yieldText: '4 bowls',
  ingredients: ['1 cup lentils', '1 onion'], instructions: ['Soften the onion.', 'Simmer the lentils.'],
  notesText: null, preambleWordCount: 12, textToHtmlRatio: 0.3,
  scoreBreakdown: { score: 87.5, components: [{ key: 'trackers', label: 'Ads and trackers', points: 0, maxPoints: 25, detail: 'None' }] },
};

const page = (items: RecipeSummary[]): RecipePage => ({ page: 1, pageSize: 30, total: items.length, totalPages: 1, items });
const crawl: CrawlStatus = {
  seedId: 's1', seedName: 'Quiet', pagesProcessed: 3, pagesLimit: 10, inserted: 2, updated: 0, skipped: 1, failed: 0,
  startedUtc: '2026-01-01T00:00:00Z', cancelRequested: false,
};

describe('RecipesPage', () => {
  let http: HttpTestingController;
  let announced: string[];

  beforeAll(() => {
    HTMLDialogElement.prototype.showModal ??= function (this: HTMLDialogElement) { this.setAttribute('open', ''); };
    HTMLDialogElement.prototype.close ??= function (this: HTMLDialogElement) {
      this.removeAttribute('open');
      this.dispatchEvent(new Event('close'));
    };
  });

  beforeEach(() => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    localStorage.clear();
    TestBed.configureTestingModule({ imports: [RecipesPage], providers: [provideRouter([]), provideHttpClient(withInterceptors([requestTimeoutInterceptor])), provideHttpClientTesting()] });
    http = TestBed.inject(HttpTestingController);
    announced = [];
    vi.spyOn(TestBed.inject(AnnouncerService), 'announce').mockImplementation((text: string) => { announced.push(text); });
  });

  afterEach(() => vi.useRealTimers());

  async function render(active: CrawlStatus[] = [], status: DiscoveryStatus = discovery(), seeds: RecipeSeed[] = []) {
    const fixture = TestBed.createComponent(RecipesPage);
    document.body.appendChild(fixture.nativeElement);
    await fixture.whenStable();
    http.expectOne('/api/recipes/stats').flush(stats(active));
    http.expectOne('/api/recipes/seeds').flush(seeds);
    http.expectOne('/api/recipes/discovery-status').flush(status);
    await vi.advanceTimersByTimeAsync(300);
    http.expectOne((r) => r.url === '/api/recipes').flush(page([summary]));
    await fixture.whenStable();
    return { fixture, el: fixture.nativeElement as HTMLElement };
  }

  const key = (target: HTMLElement, k: string) =>
    target.dispatchEvent(new KeyboardEvent('keydown', { key: k, bubbles: true, cancelable: true }));

  it('renders the card with score, JSON-LD badge and a safe source link', async () => {
    const { el } = await render();

    expect(el.querySelector('h1')?.textContent).toContain('Deep Recipes');
    expect(el.querySelector('.score')?.textContent).toContain('88');
    expect(el.querySelector('.recipe__chips')?.textContent).toContain('JSON-LD');
    const source = el.querySelector<HTMLAnchorElement>('.recipe__actions a')!;
    expect(source.target).toBe('_blank');
    expect(source.rel).toBe('noopener noreferrer');
    expect(announced).toContain('1 recipe');
  });

  it('adds ingredient tokens with Enter and comma, removes with Backspace, and filters the list', async () => {
    const { fixture, el } = await render();
    const input = el.querySelector<HTMLInputElement>('#include-ingredients')!;

    input.value = 'garlic';
    key(input, 'Enter');
    input.value = 'lemon, thyme';
    key(input, ',');
    await fixture.whenStable();
    expect([...el.querySelectorAll('.tokens__token > span')].map((t) => t.textContent)).toEqual(['garlic', 'lemon', 'thyme']);

    key(input, 'Backspace');
    await fixture.whenStable();
    expect(announced).toContain('Removed thyme from Include ingredients');

    await vi.advanceTimersByTimeAsync(300);
    const request = http.expectOne((r) => r.url === '/api/recipes');
    expect(request.request.params.get('includeIngredients')).toBe('garlic,lemon');
    request.flush(page([]));

    el.querySelector<HTMLButtonElement>('.tokens__remove')!.click();
    await fixture.whenStable();
    expect(document.activeElement).toBe(input);
  });

  it('shows crawl progress, polls only while crawling, and stops a crawl', async () => {
    const { fixture, el } = await render([crawl]);
    await vi.advanceTimersByTimeAsync(0);
    http.expectOne('/api/recipes/crawl-status').flush([crawl]);
    await fixture.whenStable();

    expect(el.querySelector('.crawl')?.textContent).toContain('3 of 10 pages');
    el.querySelector<HTMLButtonElement>('.crawl button')!.click();
    http.expectOne('/api/recipes/seeds/s1/cancel').flush({ seedId: 's1', cancelRequested: true });
    expect(announced.some((a) => a.startsWith('Stopping the crawl of Quiet'))).toBe(true);

    await vi.advanceTimersByTimeAsync(1500);
    http.expectOne('/api/recipes/crawl-status').flush([]);
    // Crawl over: stats, seeds and list refresh, and polling stops.
    http.expectOne('/api/recipes/stats').flush(stats());
    http.expectOne('/api/recipes/seeds').flush([]);
    await vi.advanceTimersByTimeAsync(5000);
    http.match((r) => r.url === '/api/recipes').filter((r) => !r.cancelled).forEach((r) => r.flush(page([summary])));
    http.expectNone('/api/recipes/crawl-status');
  });

  it('cook mode persists ingredient and step checkmarks separately and Reset clears them', async () => {
    const { fixture, el } = await render();
    const trigger = el.querySelector<HTMLButtonElement>('#cook-r1')!;
    trigger.click();
    http.expectOne('/api/recipes/r1').flush(detail);
    await fixture.whenStable();
    const dialog = el.querySelector<HTMLDialogElement>('dialog.cook')!;
    const boxes = () => [...dialog.querySelectorAll<HTMLInputElement>('.cook__check input')];
    // Two ingredients come first, then the two steps.
    expect(boxes()).toHaveLength(4);

    for (const index of [0, 3]) {
      boxes()[index].checked = true;
      boxes()[index].dispatchEvent(new Event('change'));
    }
    expect(JSON.parse(localStorage.getItem(CHECKS_KEY_PREFIX + 'r1')!)).toEqual({ ingredients: [0], steps: [1] });

    boxes()[0].checked = false;
    boxes()[0].dispatchEvent(new Event('change'));
    expect(JSON.parse(localStorage.getItem(CHECKS_KEY_PREFIX + 'r1')!)).toEqual({ ingredients: [], steps: [1] });

    dialog.close();
    await vi.advanceTimersByTimeAsync(10);
    trigger.click();
    http.expectOne('/api/recipes/r1').flush(detail);
    await fixture.whenStable();
    expect(boxes().map((b) => b.checked)).toEqual([false, false, false, true]);

    [...dialog.querySelectorAll('button')].find((b) => b.textContent?.includes('Reset checkmarks'))!.click();
    await fixture.whenStable();
    expect(localStorage.getItem(CHECKS_KEY_PREFIX + 'r1')).toBeNull();
    expect(boxes().every((b) => !b.checked)).toBe(true);
  });

  it('cook mode persists checkmarks, detects wake lock support, and restores focus on Escape', async () => {
    const { fixture, el } = await render();
    const trigger = el.querySelector<HTMLButtonElement>('#cook-r1')!;
    trigger.focus();
    trigger.click();
    http.expectOne('/api/recipes/r1').flush(detail);
    await fixture.whenStable();

    const dialog = el.querySelector<HTMLDialogElement>('dialog.cook')!;
    expect(dialog.hasAttribute('open')).toBe(true);
    expect(dialog.querySelector('img')).toBeNull();
    const wake = [...dialog.querySelectorAll('button')].find((b) => b.textContent?.includes('Keep screen on'))!;
    expect(wake.disabled).toBe(!('wakeLock' in navigator));

    const box = dialog.querySelectorAll<HTMLInputElement>('.cook__check input')[1];
    box.checked = true;
    box.dispatchEvent(new Event('change'));
    expect(JSON.parse(localStorage.getItem(CHECKS_KEY_PREFIX + 'r1')!)).toEqual({ ingredients: [1], steps: [] });
    expect(dialog.querySelector('details.cook__score')?.textContent).toContain('Ads and trackers');

    dialog.dispatchEvent(new Event('cancel', { cancelable: true }));
    dialog.close();
    await vi.advanceTimersByTimeAsync(10);
    expect(document.activeElement).toBe(trigger);

    // Reopening restores the stored checkmark; Reset clears it.
    trigger.click();
    http.expectOne('/api/recipes/r1').flush(detail);
    await fixture.whenStable();
    expect(dialog.querySelectorAll<HTMLInputElement>('.cook__check input')[1].checked).toBe(true);
    [...dialog.querySelectorAll('button')].find((b) => b.textContent?.includes('Reset checkmarks'))!.click();
    expect(localStorage.getItem(CHECKS_KEY_PREFIX + 'r1')).toBeNull();
  });

  it('cook mode stops waiting for a stuck API, leaves the page usable, and Try again recovers', async () => {
    const { fixture, el } = await render();
    el.querySelector<HTMLButtonElement>('#cook-r1')!.click();
    const stuck = http.expectOne('/api/recipes/r1');
    await vi.advanceTimersByTimeAsync(REQUEST_TIMEOUT_MS + 100);
    await fixture.whenStable();

    const dialog = el.querySelector<HTMLDialogElement>('dialog.cook')!;
    expect(stuck.cancelled).toBe(true);
    expect(dialog.querySelector('[role="alert"]')?.textContent).toContain('took too long');
    expect(el.querySelector('.recipe h3')?.textContent).toContain('Lentil soup');

    [...dialog.querySelectorAll('button')].find((b) => b.textContent?.trim() === 'Try again')!.click();
    http.expectOne('/api/recipes/r1').flush(detail);
    await fixture.whenStable();
    expect(dialog.querySelector('#cook-title')?.textContent).toContain('Lentil soup');
  });

  it('shows recipes when the other recipe APIs fail', async () => {
    const fixture = TestBed.createComponent(RecipesPage);
    await fixture.whenStable();
    for (const path of ['stats', 'seeds', 'discovery-status']) {
      http.expectOne('/api/recipes/' + path).flush(null, { status: 500, statusText: 'Server Error' });
    }
    await vi.advanceTimersByTimeAsync(300);
    http.expectOne((r) => r.url === '/api/recipes').flush(page([summary]));
    await fixture.whenStable();
    expect(fixture.nativeElement.querySelector('.recipe h3')?.textContent).toContain('Lentil soup');
  });

  it('keeps polling after one failed crawl status request', async () => {
    const { fixture } = await render([crawl]);
    await vi.advanceTimersByTimeAsync(0);
    http.expectOne('/api/recipes/crawl-status').flush(null, { status: 500, statusText: 'Server Error' });
    await vi.advanceTimersByTimeAsync(1500);
    http.expectOne('/api/recipes/crawl-status').flush([crawl]);
    fixture.destroy();
  });

  it('opens on recipe cards with the Discover More bar; empty keywords run the automatic rotation', async () => {
    const { fixture, el } = await render();

    expect(el.querySelector('.recipe h3')?.textContent).toContain('Lentil soup');
    expect(el.querySelector('#discover-hint')?.textContent).toContain('cast iron skillet cornbread recipe');
    expect(el.querySelector('.banner')).toBeNull();

    el.querySelector<HTMLFormElement>('form.discover')!.requestSubmit();
    const start = http.expectOne('/api/recipes/discover');
    expect(start.request.method).toBe('POST');
    expect(start.request.body).toEqual({});
    start.flush(discovery({ isRunning: true, phase: 'Searching' }));
    await fixture.whenStable();
    expect(announced).toContain('Searching the web for new recipe sites');
    expect(el.querySelector('#discover-hint')?.textContent).toContain('Searching…');
    expect([...el.querySelectorAll('form.discover button')].map((b) => b.textContent?.trim())).toEqual(['Stop discovery']);

    // Polls while running (stats tick up), then announces the outcome and reloads the cards once.
    await vi.advanceTimersByTimeAsync(2000);
    http.expectOne('/api/recipes/discovery-status').flush(discovery({ isRunning: true, phase: 'Reading pages' }));
    http.expectOne('/api/recipes/stats').flush(stats());
    await vi.advanceTimersByTimeAsync(2000);
    http.expectOne('/api/recipes/discovery-status').flush(discovery({ lastResult: finished, lastRunUtc: finished.finishedUtc }));
    expect(announced).toContain('Discovery finished: 2 new recipes for “galette”, 1 new site.');
    http.expectOne('/api/recipes/stats').flush(stats());
    http.expectOne('/api/recipes/seeds').flush([]);
    await vi.advanceTimersByTimeAsync(300);
    http.match((r) => r.url === '/api/recipes').filter((r) => !r.cancelled).forEach((r) => r.flush(page([summary])));
    await vi.advanceTimersByTimeAsync(5000);
    http.expectNone('/api/recipes/discovery-status');
  });

  it('sends custom keywords and shows the single 503 banner only for the shared public key', async () => {
    const { fixture, el } = await render([], discovery({ rateLimited: true, rateLimitMessage: 'busy' }));

    const banner = el.querySelector('.banner')!;
    expect(banner.textContent).toContain('DeepRecipes__Discovery__ApiKey');
    expect(banner.textContent).toContain('contact@marginalia-search.com');
    expect(el.querySelectorAll('.banner')).toHaveLength(1);

    const input = el.querySelector<HTMLInputElement>('#discover-q')!;
    input.value = '  hand rolled pasta ';
    input.dispatchEvent(new Event('input'));
    el.querySelector<HTMLFormElement>('form.discover')!.requestSubmit();
    expect(http.expectOne('/api/recipes/discover').request.body).toEqual({ query: 'hand rolled pasta' });
    fixture.destroy();
  });

  it('shows no 503 banner while the shared public key is not rate limited', async () => {
    const { el } = await render([], discovery({ rateLimited: false, usesPublicKey: true, rateLimitMessage: null }));
    expect(el.querySelector('.banner')).toBeNull();
    expect(el.textContent).not.toContain('503');
  });

  it('still reports a rate-limited private key, without the get-a-key advice', async () => {
    const { el } = await render([], discovery({ rateLimited: true, usesPublicKey: false }));
    const banner = el.querySelector('[data-testid="discovery-banner"]')!;
    expect(banner.textContent).toContain('Marginalia is rate limiting your API key');
    expect(banner.textContent).not.toContain('contact@marginalia-search.com');
  });

  it('shows the exact search error and the Wiby fallback result', async () => {
    const last = { ...finished, rateLimited: true, recipesAdmitted: 1, fallback: 'Wiby', fallbackResults: 7,
      searchError: 'Marginalia rate limited after 4 attempts: HTTP 429: QPM Limit Exceeded' };
    const { el } = await render([], discovery({ rateLimited: true, lastResult: last, lastError: last.searchError }));

    const banner = el.querySelector('[data-testid="discovery-banner"]')!;
    expect(el.querySelectorAll('.banner')).toHaveLength(1);
    expect(el.querySelector('[data-testid="discovery-error"]')!.textContent).toBe('Marginalia rate limited after 4 attempts: HTTP 429: QPM Limit Exceeded');
    expect(banner.textContent).toContain('Wiby (keyless fallback) returned 7 pages.');
    expect(banner.textContent).toContain('DeepRecipes__Discovery__ApiKey');
    expect(el.querySelector('[data-testid="discovery-funnel"]')).toBeNull();
  });

  it('explains a run that admitted no recipes with its candidate funnel', async () => {
    const empty = { ...finished, query: 'tamales', recipesAdmitted: 0, candidatesFound: 9, pagesInspected: 6, rejectedByRobots: 3, rejectedNoRecipe: 4, rejectedLowScore: 2 };
    const { el } = await render([], discovery({ lastResult: empty }));

    const banner = el.querySelector('[data-testid="discovery-banner"]')!;
    expect(banner.querySelector('.banner__title')!.textContent).toContain('The last discovery run added no recipes for “tamales”');
    expect([...el.querySelectorAll('[data-testid="discovery-funnel"] li')].map((li) => li.textContent!.replace(/\s+/g, ' ').trim())).toEqual([
      '9 candidates found', '6 pages inspected', '3 blocked by robots.txt', '4 without a recipe', '2 below the anti-SEO bar',
    ]);
  });

  it('shows no banner after a clean run that admitted recipes', async () => {
    const { el } = await render([], discovery({ lastResult: finished }));
    expect(el.querySelector('.banner')).toBeNull();
  });

  it('Sources & Health lists lifecycle health in a table with Pin and Reinstate', async () => {
    const quarantined = seed({ id: 's2', name: 'Loud kitchen', state: 'Quarantined', lastError: 'Quarantined: tracker-heavy (7 ad/analytics hits per page).', avgAntiSeoScore: 22 });
    const { fixture, el } = await render([], discovery(), [seed(), quarantined]);
    const trigger = [...el.querySelectorAll<HTMLButtonElement>('.page-head__actions button')].find((b) => b.textContent?.includes('Sources'))!;
    trigger.click();
    http.expectOne('/api/recipes/seeds').flush([seed(), quarantined]);
    http.expectOne('/api/recipes/stats').flush(stats());
    http.expectOne('/api/recipes/discovery-status').flush(discovery());
    await fixture.whenStable();

    const dialog = el.querySelector<HTMLDialogElement>('dialog.drawer')!;
    expect(dialog.querySelector('h2')?.textContent).toContain('Sources & Health');
    const rows = [...dialog.querySelectorAll('table.health tbody tr')];
    // Needs-attention first.
    expect(rows.map((r) => r.querySelector('th .health__name')?.textContent)).toEqual(['Loud kitchen', 'Quiet kitchen']);
    expect(rows[0].textContent).toContain('tracker-heavy');
    expect(rows[1].textContent).toContain('Marginalia search');
    expect(dialog.querySelector('table caption')?.textContent).toContain('all sources');

    const pin = [...rows[1].querySelectorAll('button')].find((b) => b.textContent?.trim().startsWith('Pin'))!;
    expect(pin.getAttribute('aria-pressed')).toBe('false');
    pin.click();
    const pinRequest = http.expectOne('/api/recipes/seeds/s1');
    expect(pinRequest.request.body).toEqual({ userPinned: true });
    pinRequest.flush(seed({ userPinned: true }));
    expect(announced.some((a) => a.startsWith('Pinned Quiet kitchen'))).toBe(true);

    [...rows[0].querySelectorAll('button')].find((b) => b.textContent?.trim().startsWith('Reinstate'))!.click();
    const reinstate = http.expectOne('/api/recipes/seeds/s2');
    expect(reinstate.request.body).toEqual({ state: 'Active' });
    reinstate.flush(seed({ id: 's2', name: 'Loud kitchen' }));
    expect(announced).toContain('Reinstated Loud kitchen; its recipes are shown again');

    // Filter chips narrow the table.
    [...dialog.querySelectorAll<HTMLButtonElement>('.state-filter .chip')].find((c) => c.textContent?.includes('Quarantined'))!.click();
    await fixture.whenStable();
    expect(dialog.querySelectorAll('table.health tbody tr')).toHaveLength(1);
    fixture.destroy();
  });
});
