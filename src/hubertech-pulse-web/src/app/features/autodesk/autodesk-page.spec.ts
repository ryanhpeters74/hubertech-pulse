import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { AnnouncerService } from '../../core/announcer.service';
import { AutodeskPage } from './autodesk-page';
import { ActivitySnapshot } from '../../core/api.models';
import { AUTODESK_ACTIVITY_POLL_MS } from './autodesk-store';
import { AutodeskConfig, DiscoveryStatus, FeedItem, FeedSource, ItemPage, Snippet } from './autodesk.models';

const config: AutodeskConfig = {
  products: ['Revit', 'AutoCAD', 'Civil 3D', 'APS', 'General'],
  versions: ['2023', '2024', '2025', '2026', '2027'],
  topicKeywords: ['Transaction', 'WPF'],
  languages: ['csharp', 'powershell', 'lisp', 'xml', 'json', 'text'],
  sourceKinds: ['RssAtom', 'GitHubReleases'],
  syncIntervalMinutes: 30,
};

const item = (id: string, title: string, over: Partial<FeedItem> = {}): FeedItem => ({
  id, sourceId: 's1', sourceName: 'Blog', title, url: `https://blog.example.com/${id}`, author: null,
  publishedUtc: '2025-01-06T10:00:00Z', fetchedUtc: '2025-01-06T10:00:00Z', summary: 'Summary',
  products: ['Revit'], versions: ['2025'], tags: ['Transaction'], isRead: false, isBookmarked: false,
  channel: 'blogs', scoreOrVotes: null, answerCount: null, isAnswered: null, ...over,
});

const source = (over: Partial<FeedSource> = {}): FeedSource => ({
  id: 's1', name: 'Blog', feedUrl: 'https://blog.example.com/feed', kind: 'RssAtom', defaultProductsCsv: '', defaultTagsCsv: '',
  isEnabled: true, lastModifiedUtc: null, lastSyncedUtc: '2025-01-06T12:00:00Z', lastError: 'HTTP 500 Internal Server Error', itemCount: 2,
  state: 'Stale', consecutiveFailures: 3, nextRetryUtc: '2025-01-06T16:00:00Z', lastSuccessUtc: '2025-01-05T12:00:00Z',
  lastPublishedUtc: '2025-01-05T09:00:00Z', lastHttpStatus: 500, qualityScore: 0.9, userPinned: false, discoveredVia: 'Seed',
  originChannel: 'RssAtom', channel: 'blogs', siteRootUrl: 'https://blog.example.com/', stateChangedUtc: null,
  healedFromUrl: 'https://old.example.com/rss', healedUtc: '2025-01-04T08:00:00Z', ...over,
});

const activity = (isRunning: boolean, over: Partial<ActivitySnapshot['modules'][number]> = {}): ActivitySnapshot => ({
  autoDiscoveryEnabled: true,
  updatedUtc: '2025-01-06T12:00:00Z',
  modules: [{
    moduleKey: 'autodesk', isRunning, phase: isRunning ? 'Discovering sources' : 'Idle', discovered: 0, added: 0, healed: 0,
    quarantined: 0, lastMessage: isRunning ? null : 'All feeds are up to date', startedUtc: null, finishedUtc: null, ...over,
  }],
});

const discovery: DiscoveryStatus = {
  autoDiscoveryEnabled: true, autoDiscoverOnStartup: true, discoveryIntervalHours: 6, stackExchangeEnabled: true,
  stackExchangeKeyConfigured: false, stackExchangeTags: ['revit-api', 'autocad'], gitHubEnabled: true, gitHubTokenConfigured: false,
  blogrollEnabled: true, minKeywordMatches: 2, isDiscovering: false, lastDiscoveryUtc: '2025-01-06T06:00:00Z',
};

const page = (items: FeedItem[]): ItemPage => ({ page: 1, pageSize: 30, total: items.length, totalPages: 1, items });

const snippet: Snippet = {
  id: 'n1', pulseItemId: null, title: 'Collector', language: 'csharp', code: 'new FilteredElementCollector(doc)',
  products: ['Revit'], versions: ['2025'], notes: '', createdUtc: '2025-01-01T00:00:00Z', updatedUtc: '2025-01-01T00:00:00Z',
};

describe('AutodeskPage', () => {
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
    localStorage.clear();
    TestBed.configureTestingModule({
      imports: [AutodeskPage],
      providers: [provideRouter([]), provideHttpClient(), provideHttpClientTesting()],
    });
    http = TestBed.inject(HttpTestingController);
    announced = [];
    vi.spyOn(TestBed.inject(AnnouncerService), 'announce').mockImplementation((text: string) => { announced.push(text); });
  });

  afterEach(() => vi.useRealTimers());

  async function render(items: FeedItem[] = [item('a', 'First post'), item('b', 'Second post')], snapshot = activity(false)) {
    const fixture = TestBed.createComponent(AutodeskPage);
    document.body.appendChild(fixture.nativeElement);
    await fixture.whenStable();
    http.expectOne('/api/autodesk/config').flush(config);
    http.expectOne('/api/autodesk/stats').flush({
      unread: 2, bookmarked: 0, activeSources: 1, totalSources: 1, sourcesWithErrors: 0,
      lastSyncUtc: '2025-01-06T12:00:00Z', productUnread: [{ product: 'Revit', unread: 2 }],
    });
    http.expectOne('/api/autodesk/sources').flush([source()]);
    http.expectOne('/api/system/activity').flush(snapshot);
    http.expectOne('/api/autodesk/discovery').flush(discovery);
    await fixture.whenStable();
    http.expectOne((r) => r.url === '/api/autodesk/items').flush(page(items));
    http.expectOne((r) => r.url === '/api/autodesk/snippets').flush([snippet]);
    await fixture.whenStable();
    return { fixture, el: fixture.nativeElement as HTMLElement };
  }

  const key = (k: string, target: EventTarget = document.body) =>
    target.dispatchEvent(new KeyboardEvent('keydown', { key: k, bubbles: true, cancelable: true }));

  it('renders stats, the rolling-window note, product chips and accessible items', async () => {
    const { el } = await render();

    expect(el.querySelector('h1')?.textContent).toContain('Autodesk Pulse');
    expect(el.querySelector('.stats')?.textContent).toContain("can't be recovered");
    const chips = [...el.querySelectorAll('fieldset legend')].map((l) => l.textContent?.trim());
    expect(chips).toContain('Product');
    const link = el.querySelector<HTMLAnchorElement>('.item__title a')!;
    expect(link.target).toBe('_blank');
    expect(link.rel).toBe('noopener noreferrer');
    expect(link.textContent).toContain('Unread:');
    expect(el.querySelector('time.num')).not.toBeNull();
  });

  it('j/k move the active item, m and b toggle state, and typing in inputs is ignored', async () => {
    const { fixture, el } = await render();

    key('j');
    await fixture.whenStable();
    expect(document.activeElement?.id).toBe('autodesk-item-a');
    key('j');
    await fixture.whenStable();
    expect(document.activeElement?.id).toBe('autodesk-item-b');
    key('k');
    await fixture.whenStable();
    expect(el.querySelectorAll('.item')[0].classList).toContain('is-active');

    key('m');
    const read = http.expectOne('/api/autodesk/items/a');
    expect(read.request.method).toBe('PATCH');
    expect(read.request.body).toEqual({ isRead: true });
    read.flush(item('a', 'First post', { isRead: true }));
    http.expectOne('/api/autodesk/stats').flush({ unread: 1, bookmarked: 0, activeSources: 1, totalSources: 1, sourcesWithErrors: 0, lastSyncUtc: null, productUnread: [] });

    key('b');
    http.expectOne('/api/autodesk/items/a').flush(item('a', 'First post', { isRead: true, isBookmarked: true }));
    http.expectOne('/api/autodesk/stats').flush({ unread: 1, bookmarked: 1, activeSources: 1, totalSources: 1, sourcesWithErrors: 0, lastSyncUtc: null, productUnread: [] });
    await fixture.whenStable();
    expect(announced).toContain('Marked as read');
    expect(announced).toContain('Bookmarked');
    expect(el.querySelector('.item button[aria-pressed="true"]')).not.toBeNull();

    const search = el.querySelector<HTMLInputElement>('#autodesk-q')!;
    search.focus();
    key('m', search);
    http.expectNone('/api/autodesk/items/a');
  });

  it('j, k, m, b and o are ignored when typed inside input, textarea or select', async () => {
    const { fixture, el } = await render();
    const open = vi.spyOn(window, 'open').mockImplementation(() => null);
    const fields = [document.createElement('input'), document.createElement('textarea'), document.createElement('select')];
    const host = el.querySelector('main, section, div')!;
    for (const field of fields) host.appendChild(field);

    for (const field of fields) {
      field.focus();
      for (const k of ['j', 'k', 'm', 'b', 'o']) key(k, field);
      await fixture.whenStable();
    }

    http.expectNone((r) => r.url.startsWith('/api/autodesk/items/'));
    expect(el.querySelector('.item.is-active')).toBeNull();
    expect(open).not.toHaveBeenCalled();
    expect(announced).toEqual([]);

    // The same keys on the page body do act, so the guard (not a dead handler) is what stopped them.
    document.body.focus();
    key('j');
    await fixture.whenStable();
    expect(document.activeElement?.id).toBe('autodesk-item-a');
    fields.forEach((f) => f.remove());
    open.mockRestore();
  });

  it('shortcuts can be turned off (WCAG 2.1.4)', async () => {
    const { fixture, el } = await render();
    const toggle = el.querySelector<HTMLInputElement>('.shortcuts input[type="checkbox"]')!;
    toggle.checked = false;
    toggle.dispatchEvent(new Event('change'));
    await fixture.whenStable();

    key('j');
    expect(document.activeElement?.id).not.toBe('autodesk-item-a');
    expect(localStorage.getItem('hubertech-pulse.autodesk.shortcuts')).toBe('false');
  });

  it('opens Sources & Health with state, healing and error details, and restores focus on Escape', async () => {
    const { fixture, el } = await render();
    const trigger = [...el.querySelectorAll<HTMLButtonElement>('.page-head__actions button')].find((b) => b.textContent?.includes('Sources & Health'))!;
    trigger.focus();
    trigger.click();
    http.expectOne('/api/autodesk/sources').flush([
      source(),
      source({ id: 's2', name: 'Candidate repo', state: 'Candidate', discoveredVia: 'GitHubSearch', channel: 'github', lastError: null, healedFromUrl: null }),
    ]);
    http.expectOne('/api/autodesk/discovery').flush(discovery);
    await fixture.whenStable();

    const dialog = el.querySelector('dialog')!;
    expect(dialog.hasAttribute('open')).toBe(true);
    expect(dialog.querySelector('h2')?.textContent).toContain('Sources & Health');
    const first = dialog.querySelector('.source')!;
    expect(first.querySelector('.badge--warning')?.textContent).toContain('Stale');
    expect(first.querySelector('.source__healed')?.textContent).toContain('https://old.example.com/rss');
    expect(first.querySelector('.source__error')?.textContent).toContain('HTTP 500');
    expect(first.textContent).toContain('90%');
    const chips = [...dialog.querySelectorAll('.state-filter .chip')].map((c) => c.textContent?.replace(/\s+/g, ' ').trim());
    expect(chips).toEqual(['All 2', 'Candidate 1', 'Stale 1']);
    expect(dialog.textContent).toContain('no API key');

    // Escape: the browser fires cancel, then closes the dialog (which fires close).
    dialog.dispatchEvent(new Event('cancel', { cancelable: true }));
    dialog.close();
    await new Promise((resolve) => setTimeout(resolve));
    expect(document.activeElement).toBe(trigger);
  });

  it('copies snippet code and announces "Copied"', async () => {
    const writeText = vi.fn().mockResolvedValue(undefined);
    Object.defineProperty(navigator, 'clipboard', { value: { writeText }, configurable: true });
    const { fixture, el } = await render();

    const tab = el.querySelector<HTMLButtonElement>('#autodesk-tab-feed')!;
    tab.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowRight', bubbles: true }));
    await fixture.whenStable();
    expect(el.querySelector('#autodesk-tab-snippets')?.getAttribute('aria-selected')).toBe('true');
    expect(el.querySelector<HTMLElement>('#autodesk-panel-feed')!.hidden).toBe(true);

    const copy = [...el.querySelectorAll<HTMLButtonElement>('.snippet button')].find((b) => b.textContent?.includes('Copy'))!;
    copy.click();
    await new Promise((resolve) => setTimeout(resolve));
    expect(writeText).toHaveBeenCalledWith('new FilteredElementCollector(doc)');
    expect(announced).toContain('Copied');
    expect(el.querySelector('.snippet__code')?.textContent).toBe('new FilteredElementCollector(doc)');
  });
});

describe('AutodeskPage discovery features', () => {
  let http: HttpTestingController;
  let announced: string[];

  beforeAll(() => {
    HTMLDialogElement.prototype.showModal ??= function (this: HTMLDialogElement) { this.setAttribute('open', ''); };
  });

  beforeEach(() => {
    localStorage.clear();
    TestBed.configureTestingModule({
      imports: [AutodeskPage],
      providers: [provideRouter([]), provideHttpClient(), provideHttpClientTesting()],
    });
    http = TestBed.inject(HttpTestingController);
    announced = [];
    vi.spyOn(TestBed.inject(AnnouncerService), 'announce').mockImplementation((text: string) => { announced.push(text); });
  });

  afterEach(() => {
    vi.useRealTimers();
    http.verify();
  });

  async function render(items: FeedItem[], snapshot: ActivitySnapshot) {
    const fixture = TestBed.createComponent(AutodeskPage);
    document.body.appendChild(fixture.nativeElement);
    await fixture.whenStable();
    http.expectOne('/api/autodesk/config').flush(config);
    http.expectOne('/api/autodesk/stats').flush({ unread: 3, bookmarked: 1, activeSources: 1, totalSources: 1, sourcesWithErrors: 0, lastSyncUtc: null, productUnread: [] });
    http.expectOne('/api/autodesk/sources').flush([source({ lastError: null, state: 'Active' })]);
    http.expectOne('/api/system/activity').flush(snapshot);
    http.expectOne('/api/autodesk/discovery').flush(discovery);
    await fixture.whenStable();
    http.expectOne((r) => r.url === '/api/autodesk/items').flush(page(items));
    http.expectOne((r) => r.url === '/api/autodesk/snippets').flush([]);
    await fixture.whenStable();
    return { fixture, el: fixture.nativeElement as HTMLElement };
  }

  it('shows Stack Overflow vote, answer and answered badges on Q&A cards', async () => {
    const { el } = await render([
      item('q', 'How do I use FilteredElementCollector?', { channel: 'stackoverflow', scoreOrVotes: 1, answerCount: 3, isAnswered: true, sourceName: 'Stack Overflow [revit-api]' }),
      item('u', 'Unanswered jig question', { channel: 'stackoverflow', scoreOrVotes: 0, answerCount: 0, isAnswered: false }),
      item('b', 'Blog post'),
    ], activity(false));

    const cards = [...el.querySelectorAll('.item')];
    const qa = cards[0].querySelector('.qa')!;
    expect(qa.getAttribute('aria-label')).toBe('Question stats');
    expect(qa.textContent?.replace(/\s+/g, ' ')).toContain('1 vote');
    expect(qa.textContent?.replace(/\s+/g, ' ')).toContain('3 answers');
    expect(qa.querySelector('.badge--ok')?.textContent).toContain('Answered');
    // The channel is not repeated when the source name already says it.
    expect(cards[0].querySelector('.item__meta')?.textContent).not.toMatch(/Stack Overflow\s*·\s*Stack Overflow/);
    expect(cards[0].querySelector('.item__channel')?.textContent).toBe('Stack Overflow [revit-api]');
    expect(cards[1].querySelector('.item__channel')?.textContent).toBe('Stack Overflow');
    expect(cards[1].querySelector('.badge--neutral')?.textContent).toContain('Unanswered');
    expect(cards[2].querySelector('.qa')).toBeNull();
    expect(cards[2].querySelector('.item__channel')?.textContent).toBe('Blog');
  });

  it('Channel, Unread and Bookmarked chips filter the unified feed', async () => {
    const { fixture, el } = await render([item('a', 'Post')], activity(false));
    const chip = (label: string) => [...el.querySelectorAll<HTMLButtonElement>('.toolbar .chip')].find((c) => c.textContent?.includes(label))!;

    expect(chip('All').getAttribute('aria-pressed')).toBe('true');
    chip('Stack Overflow').click();
    await fixture.whenStable();
    const so = http.expectOne((r) => r.url === '/api/autodesk/items');
    expect(so.request.params.get('channel')).toBe('stackoverflow');
    so.flush(page([]));
    await fixture.whenStable();
    expect(chip('Stack Overflow').getAttribute('aria-pressed')).toBe('true');

    chip('Unread').click();
    await fixture.whenStable();
    const unread = http.expectOne((r) => r.url === '/api/autodesk/items');
    expect(unread.request.params.get('unreadOnly')).toBe('true');
    expect(unread.request.params.get('channel')).toBe('stackoverflow');
    unread.flush(page([]));

    chip('Bookmarked').click();
    await fixture.whenStable();
    const bookmarked = http.expectOne((r) => r.url === '/api/autodesk/items');
    expect(bookmarked.request.params.get('bookmarkedOnly')).toBe('true');
    bookmarked.flush(page([]));
    await fixture.whenStable();
    expect(chip('Bookmarked').getAttribute('aria-pressed')).toBe('true');
  });

  it('the status badge polls while discovery runs, then refreshes the feed and announces once', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    const { fixture, el } = await render([item('a', 'Post')], activity(true, { discovered: 4, added: 2 }));

    const badge = () => el.querySelector('app-autodesk-status')!;
    expect(badge().querySelector('.badge--warning')?.textContent).toContain('Discovering sources…');
    expect(badge().textContent).toContain('2 new · 4 found');

    await vi.advanceTimersByTimeAsync(AUTODESK_ACTIVITY_POLL_MS + 500);
    http.expectOne('/api/system/activity').flush(activity(false, { lastMessage: 'Discovery: 5 new questions, 4 new sources found, 2 added', added: 7 }));
    await fixture.whenStable();

    // Finished: the list, counts, sources and discovery status reload; no further polling.
    http.expectOne('/api/autodesk/stats').flush({ unread: 5, bookmarked: 1, activeSources: 3, totalSources: 3, sourcesWithErrors: 0, lastSyncUtc: null, productUnread: [] });
    http.expectOne('/api/autodesk/sources').flush([source({ lastError: null, state: 'Active' })]);
    http.expectOne('/api/autodesk/discovery').flush(discovery);
    await fixture.whenStable();
    http.expectOne((r) => r.url === '/api/autodesk/items').flush(page([item('a', 'Post')]));
    await fixture.whenStable();

    expect(badge().querySelector('.badge--ok')?.textContent).toContain('Up to date');
    expect(announced).toEqual(['Autodesk Pulse: Discovery: 5 new questions, 4 new sources found, 2 added.']);
    await vi.advanceTimersByTimeAsync(AUTODESK_ACTIVITY_POLL_MS * 2);
    http.expectNone('/api/system/activity');
  });

  it('shows when automatic sync is switched off', async () => {
    const { el } = await render([], { autoDiscoveryEnabled: false, updatedUtc: '2025-01-06T12:00:00Z', modules: [] });
    expect(el.querySelector('app-autodesk-status .badge')?.textContent).toContain('Automatic sync off');
  });

  it('Discover now starts discovery, and Pin / Reinstate update the source', async () => {
    const { fixture, el } = await render([item('a', 'Post')], activity(false));
    const open = [...el.querySelectorAll<HTMLButtonElement>('.page-head__actions button')].find((b) => b.textContent?.includes('Sources & Health'))!;
    open.click();
    http.expectOne('/api/autodesk/sources').flush([source({ state: 'Quarantined', lastError: 'Off-topic: 0 of 5 items mention Autodesk products or topics (needs 2).' })]);
    http.expectOne('/api/autodesk/discovery').flush(discovery);
    await fixture.whenStable();
    const dialog = el.querySelector('dialog')!;
    const button = (label: string) => [...dialog.querySelectorAll<HTMLButtonElement>('button')].find((b) => b.textContent?.includes(label))!;

    button('Discover now').click();
    const discover = http.expectOne('/api/autodesk/discover');
    expect(discover.request.method).toBe('POST');
    discover.flush(null, { status: 202, statusText: 'Accepted' });
    http.expectOne('/api/system/activity').flush(activity(true));
    await fixture.whenStable();
    expect(announced[0]).toContain('Discovery started');
    expect(button('Running…').disabled).toBe(true);

    const pin = dialog.querySelector<HTMLInputElement>('.source__actions input[type=checkbox]')!;
    pin.checked = true;
    pin.dispatchEvent(new Event('change'));
    const patch = http.expectOne('/api/autodesk/sources/s1');
    expect(patch.request.method).toBe('PATCH');
    expect(patch.request.body).toEqual({ userPinned: true });
    patch.flush(source({ userPinned: true }));
    http.expectOne('/api/autodesk/sources').flush([source({ userPinned: true, state: 'Quarantined' })]);
    await fixture.whenStable();
    expect(dialog.querySelector('.source__badges')?.textContent).toContain('Pinned');

    button('Reinstate').click();
    const reinstate = http.expectOne('/api/autodesk/sources/s1');
    expect(reinstate.request.body).toEqual({ state: 'Active' });
    reinstate.flush(source({ state: 'Active', userPinned: true }));
    http.expectOne('/api/autodesk/stats').flush({ unread: 1, bookmarked: 0, activeSources: 1, totalSources: 1, sourcesWithErrors: 0, lastSyncUtc: null, productUnread: [] });
    http.expectOne('/api/autodesk/sources').flush([source({ state: 'Active', userPinned: true, lastError: null })]);
    await fixture.whenStable();
    http.expectOne((r) => r.url === '/api/autodesk/items').flush(page([]));
    await fixture.whenStable();
    expect(announced).toContain('“Blog” is active again and will sync on the next pass');
    // The follow-up activity poll (3 s) is cancelled when the page is destroyed at teardown.
  });
});
