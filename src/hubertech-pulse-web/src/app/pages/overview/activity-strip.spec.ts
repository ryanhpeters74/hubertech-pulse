import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ActivitySnapshot, ModuleActivity } from '../../core/api.models';
import { AnnouncerService } from '../../core/announcer.service';
import { ACTIVITY_POLL_MS, ActivityStrip } from './activity-strip';

const URL = '/api/system/activity';

function module(overrides: Partial<ModuleActivity> = {}): ModuleActivity {
  return {
    moduleKey: 'autodesk', isRunning: false, phase: 'Idle', discovered: 0, added: 0, healed: 0, quarantined: 0,
    lastMessage: null, startedUtc: '2026-12-21T10:00:00Z', finishedUtc: null, ...overrides,
  };
}

function snapshot(modules: ModuleActivity[], autoDiscoveryEnabled = true): ActivitySnapshot {
  return { autoDiscoveryEnabled, modules, updatedUtc: '2026-12-21T10:00:00Z' };
}

describe('ActivityStrip', () => {
  let http: HttpTestingController;

  beforeEach(() => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    TestBed.configureTestingModule({
      imports: [ActivityStrip],
      providers: [provideHttpClient(), provideHttpClientTesting()],
    });
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => {
    vi.useRealTimers();
    http.verify();
  });

  async function render() {
    const fixture = TestBed.createComponent(ActivityStrip);
    await fixture.whenStable();
    return fixture;
  }

  it('polls every 3 s while a module is running and stops once all are idle', async () => {
    const fixture = await render();
    const el: HTMLElement = fixture.nativeElement;
    const announce = vi.spyOn(TestBed.inject(AnnouncerService), 'announce');

    http.expectOne(URL).flush(snapshot([module({ isRunning: true, phase: 'Syncing feeds', added: 2, healed: 1 })]));
    await fixture.whenStable();
    expect(fixture.componentInstance.polling()).toBe(true);
    expect(el.querySelector('.activity__pill--running')?.textContent).toContain('Syncing feeds…');
    expect(el.querySelector('.activity__detail')?.textContent).toBe('2 new · 1 healed');
    expect(el.querySelector('section')?.getAttribute('aria-label')).toBe('Background activity');

    // Nothing is requested before the interval elapses.
    await vi.advanceTimersByTimeAsync(ACTIVITY_POLL_MS - 500);
    http.expectNone(URL);
    await vi.advanceTimersByTimeAsync(500);
    http.expectOne(URL).flush(snapshot([module({ isRunning: true, phase: 'Recovering moved feeds', added: 3 })]));
    await fixture.whenStable();
    expect(el.textContent).toContain('Recovering moved feeds…');

    await vi.advanceTimersByTimeAsync(ACTIVITY_POLL_MS);
    http.expectOne(URL).flush(snapshot([module({ lastMessage: 'Synced 1 feed: 3 new items, 0 failed', added: 3 })]));
    await fixture.whenStable();
    expect(fixture.componentInstance.polling()).toBe(false);
    expect(el.querySelector('.activity__pill--running')).toBeNull();
    expect(el.textContent).toContain('Synced 1 feed: 3 new items, 0 failed');
    expect(announce).toHaveBeenCalledWith('Autodesk: Synced 1 feed: 3 new items, 0 failed.');

    // Idle: no further requests, however long the page stays open.
    await vi.advanceTimersByTimeAsync(ACTIVITY_POLL_MS * 10);
    http.expectNone(URL);
  });

  it('loads once and never polls when nothing is running', async () => {
    const fixture = await render();

    http.expectOne(URL).flush(snapshot([module({ moduleKey: 'recipes', lastMessage: 'All seeds are up to date' })]));
    await fixture.whenStable();

    expect(fixture.componentInstance.polling()).toBe(false);
    expect((fixture.nativeElement as HTMLElement).textContent).toContain('Recipes');
    await vi.advanceTimersByTimeAsync(ACTIVITY_POLL_MS * 5);
    http.expectNone(URL);
  });

  it('says so when automatic discovery is switched off', async () => {
    const fixture = await render();

    http.expectOne(URL).flush(snapshot([], false));
    await fixture.whenStable();

    expect((fixture.nativeElement as HTMLElement).textContent).toContain('Automatic discovery is off');
    expect(fixture.componentInstance.polling()).toBe(false);
  });

  it('renders nothing when no module has reported yet', async () => {
    const fixture = await render();

    http.expectOne(URL).flush(snapshot([]));
    await fixture.whenStable();

    expect((fixture.nativeElement as HTMLElement).querySelector('section')).toBeNull();
  });

  it('stops quietly when the endpoint fails', async () => {
    const fixture = await render();

    http.expectOne(URL).flush('down', { status: 503, statusText: 'Service Unavailable' });
    await fixture.whenStable();

    expect(fixture.componentInstance.polling()).toBe(false);
    await vi.advanceTimersByTimeAsync(ACTIVITY_POLL_MS * 3);
    http.expectNone(URL);
  });

  it('stops polling when destroyed', async () => {
    const fixture = await render();
    http.expectOne(URL).flush(snapshot([module({ isRunning: true, phase: 'Syncing feeds' })]));
    await fixture.whenStable();

    fixture.destroy();
    await vi.advanceTimersByTimeAsync(ACTIVITY_POLL_MS * 3);

    http.expectNone(URL);
  });
});
