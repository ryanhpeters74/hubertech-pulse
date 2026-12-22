import { Provider } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, TestRequest, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { decodeGrid, formatMHz, greatCircle, isGrid, normalizeGrid, routePath, toHz } from './rf-math';
import { RfPage } from './rf-page';
import { MAPLIBRE_LOADER, MapLibreModule, ReceiverMap } from './receiver-map';
import { HOME_GRID_KEY } from './rf-store';
import { worldPaths, worldProjection } from './world-atlas';
import { project } from './rf-math';
import { AUDIO_CONTEXT_FACTORY, AUDIO_TAG, SPECTRUM_TAG, WEB_SOCKET_FACTORY, parseAudio, parseSpectrum, serializeControl } from './live-stream';
import { GridResult, LiveReceiver, LiveReceiverList, LiveReceiverStats, RfBand, RfConfig, RfLog, RfLogPage, StreamCapabilities, V3Check } from './rf.models';

const config: RfConfig = {
  defaultHomeGrid: 'FN31pr',
  modules: ['APRS Tactical Tracker', 'Hydrogen Line Integrator'],
  dipoleSuitabilities: ['Yes', 'VHF only', 'Marginal', 'No'],
};

const aprs: RfBand = {
  id: 'b1', moduleName: 'APRS Tactical Tracker', label: 'APRS North America', startHz: 144390000, endHz: 144390000,
  modulation: 'AFSK', dipoleSuitability: 'Yes', notes: '',
};

const log: RfLog = {
  id: 'l1', capturedUtc: '2026-05-01T12:00:00Z', moduleName: 'APRS Tactical Tracker', frequencyHz: 144390000, mode: 'NFM',
  gridLocator: 'IO91wm', latitude: 51.52, longitude: -0.125, distanceKm: 5414.7, bearingDeg: 51.2, snrDb: 12, callsignOrId: 'G4ABC-9',
  notes: null, sourceFileName: null,
};

const page = (items: RfLog[]): RfLogPage => ({ page: 1, pageSize: 25, total: items.length, totalPages: 1, items });

const home: GridResult = { locator: 'FN31pr', latitude: 41.729167, longitude: -72.708333, from: null, distanceKm: null, distanceMi: null, bearingDeg: null };

const wait = (ms: number) => new Promise((resolve) => setTimeout(resolve, ms));



const rx = (over: Partial<LiveReceiver>): LiveReceiver => ({
  id: 'r1', name: 'Alpha OpenWebRX', url: 'http://alpha.example.org:8073/', hostname: 'alpha.example.org', port: 8073,
  gridLocator: 'FN31pr', latitude: 41.7, longitude: -72.7, centerFrequencyHz: 15e6, bandwidthHz: 30e6, rangeStartHz: 0, rangeEndHz: 30e6,
  users: 2, maxUsers: 8, isFull: false, software: 'OpenWebRX', backend: null, version: '1.2', antenna: 'Mini-whip', source: 'Registry',
  isOnline: true, latencyMs: 120, uptimePercent: 99.5, lastCheckedUtc: '2026-12-21T12:34:56Z', lastSeenUtc: '2026-12-21T12:34:56Z',
  distanceKm: 12, bearingDeg: 45, deepLinkUrl: 'http://alpha.example.org:8073/', ...over,
});

const receivers: LiveReceiverList = {
  total: 4, matched: 3, fromGrid: 'FN31pr',
  items: [
    rx({}),
    rx({ id: 'r2', name: 'Bravo Kiwi', software: 'KiwiSDR', users: 4, maxUsers: 4, isFull: true, latitude: 51.5, longitude: -0.1, latencyMs: 200 }),
    rx({ id: 'r3', name: 'Charlie WebSDR', software: 'WebSDR', latitude: null, longitude: null, gridLocator: null, antenna: null, distanceKm: null }),
  ],
};

const stats: LiveReceiverStats = {
  total: 4, online: 3, listeners: 8, medianLatencyMs: 120,
  bySoftware: [{ software: 'OpenWebRX', total: 2, online: 1 }, { software: 'KiwiSDR', total: 1, online: 1 }, { software: 'WebSDR', total: 1, online: 1 }],
  lastRegistrySyncUtc: '2026-12-21T12:30:00Z', lastProbeUtc: '2026-12-21T12:34:56Z', isRunning: false, phase: null,
  autoDiscovery: true, lastSyncError: null, registryUrl: 'https://sdr-list.xyz/api/v1/receivers', probeIntervalSeconds: 60,
};

describe('rf-math', () => {
  it('decodes a locator to the center of its square', () => {
    expect(decodeGrid('FN31')).toEqual({ lon: -73, lat: 41.5 });
    const sub = decodeGrid('fn31pr')!;
    expect([sub.lon.toFixed(4), sub.lat.toFixed(4)]).toEqual(['-72.7083', '41.7292']);
    expect(decodeGrid('ZZ99')).toBeNull();
  });

  it('validates and normalizes Maidenhead locators', () => {
    expect(isGrid('fn31PR')).toBe(true);
    expect(isGrid('FN31')).toBe(true);
    expect(isGrid('FN3')).toBe(false);
    expect(isGrid('SS00')).toBe(false);
    expect(isGrid('FN31zz')).toBe(false);
    expect(normalizeGrid(' fn31PR ')).toBe('FN31pr');
  });

  it('converts units to whole Hz and formats MHz', () => {
    expect(toHz('144.39', 'MHz')).toBe(144390000);
    expect(toHz('1.420405751', 'GHz')).toBe(1420405751);
    expect(toHz('500', 'kHz')).toBe(500000);
    expect(toHz('-1', 'MHz')).toBeNull();
    expect(toHz('abc', 'MHz')).toBeNull();
    expect(formatMHz(144390000)).toBe('144.390');
    expect(formatMHz(1420405751)).toBe('1420.405751');
  });

  it.each([
    ['500', 'kHz', 500_000],
    ['0.5', 'kHz', 500],
    ['14074.5', 'kHz', 14_074_500],
    ['7.074', 'MHz', 7_074_000],
    ['14.0705', 'MHz', 14_070_500],
    ['137.9125', 'MHz', 137_912_500],
    ['144.39', 'MHz', 144_390_000],
    ['1090', 'MHz', 1_090_000_000],
    ['1.420405751', 'GHz', 1_420_405_751],
    ['1.766', 'GHz', 1_766_000_000],
    [' 24 ', 'MHz', 24_000_000],
  ] as const)('converts %s %s to exactly %i Hz', (value, unit, hz) => {
    const result = toHz(value, unit);
    expect(result).toBe(hz);
    expect(Number.isInteger(result)).toBe(true);
  });

  it.each([['0', 'MHz'], ['', 'kHz'], ['-5', 'GHz'], ['1e400', 'MHz'], ['12abc', 'MHz']] as const)(
    'rejects %j %s', (value, unit) => expect(toHz(value, unit)).toBeNull());

  it('draws great circles that split at the antimeridian', () => {
    const points = greatCircle({ lat: 0, lon: 0 }, { lat: 0, lon: 90 }, 4);
    expect(points).toHaveLength(5);
    expect(points[2].lon).toBeCloseTo(45, 6);
    expect(points[2].lat).toBeCloseTo(0, 6);
    // Tokyo to Los Angeles crosses 180°, so the path has two subpaths.
    expect(routePath({ lat: 35.7, lon: 139.7 }, { lat: 34.05, lon: -118.24 }).match(/M/g)).toHaveLength(2);
  });
});

describe('RfPage', () => {
  let http: HttpTestingController;

  const pending = (path: string): TestRequest[] => http.match((r) => r.url === path).filter((r) => !r.cancelled);

  /** Waits (up to two seconds) for a debounced request. match() removes what it returns, so the result is kept. */
  const nextRequests = async (path: string): Promise<TestRequest[]> => {
    for (let i = 0; i < 80; i++) {
      const found = pending(path);
      if (found.length > 0) return found;
      await wait(25);
    }
    return [];
  };

  const setup = async () => {
    TestBed.configureTestingModule({
      providers: [provideHttpClient(), provideHttpClientTesting(), provideRouter([])],
    });
    http = TestBed.inject(HttpTestingController);
    const fixture = TestBed.createComponent(RfPage);
    fixture.detectChanges();
    await fixture.whenStable();

    pending('/api/rf/config').forEach((r) => r.flush(config));
    (fixture.nativeElement.querySelector('#rf-tab-bench') as HTMLButtonElement).click();
    fixture.detectChanges();
    await fixture.whenStable();
    pending('/api/rf/receivers/stats').forEach((r) => r.flush(stats));
    pending('/api/rf/bookmarks').forEach((r) => r.flush([]));
    pending('/api/rf/bands').forEach((r) => r.flush([aprs]));
    await wait(260);
    fixture.detectChanges();
    pending('/api/rf/logs').forEach((r) => r.flush(page([log])));
    pending('/api/rf/grid').forEach((r) => r.flush(home));
    pending('/api/rf/receivers').forEach((r) => r.flush(receivers));
    fixture.detectChanges();
    await fixture.whenStable();
    return fixture;
  };

  /** The default view: the Live Receivers tab with its list and telemetry loaded. */
  const setupLive = async (list: LiveReceiverList = receivers, telemetry: LiveReceiverStats = stats, extra: Provider[] = []) => {
    TestBed.configureTestingModule({
      providers: [provideHttpClient(), provideHttpClientTesting(), provideRouter([]), ...extra],
    });
    http = TestBed.inject(HttpTestingController);
    const fixture = TestBed.createComponent(RfPage);
    fixture.detectChanges();
    await fixture.whenStable();
    pending('/api/rf/config').forEach((r) => r.flush(config));
    pending('/api/rf/receivers/stats').forEach((r) => r.flush(telemetry));
    (await nextRequests('/api/rf/receivers')).forEach((r) => r.flush(list));
    fixture.detectChanges();
    await fixture.whenStable();
    return fixture;
  };

  const settle = async (fixture: { detectChanges(): void; whenStable(): Promise<unknown> }) => {
    fixture.detectChanges();
    await fixture.whenStable();
    await wait(260);
    fixture.detectChanges();
  };

  it('opens on Live Receivers with ARIA tabs, telemetry, status cards and a map that mirrors the list', async () => {
    const fixture = await setupLive();
    const el: HTMLElement = fixture.nativeElement;

    const tabs = [...el.querySelectorAll('[role="tab"]')] as HTMLButtonElement[];
    expect(tabs.map((t) => t.textContent!.trim())).toEqual(['Live Receivers', 'Spectrum View', 'V3 Bench & Logs']);
    expect(tabs.map((t) => t.getAttribute('aria-selected'))).toEqual(['true', 'false', 'false']);
    expect(tabs.map((t) => t.tabIndex)).toEqual([0, -1, -1]);
    expect((el.querySelector('#rf-panel-bench') as HTMLElement).hidden).toBe(true);
    expect(el.querySelector('#qth-home')).toBeNull(); // the bench is only built when opened

    const metrics = [...el.querySelectorAll('.metrics dd')].map((d) => d.textContent!.replace(/\s+/g, ' ').trim());
    expect(metrics).toEqual(['3', '8', '120 ms', '12:34:56 UTC']);
    expect(el.querySelector('.live__state')!.textContent).toContain('Live · probes every 60 s');

    const count = el.querySelector('.count')!;
    expect(count.getAttribute('aria-live')).toBe('polite');
    expect(count.textContent!.trim()).toBe('3 receivers match (of 4 known).');

    const cards = [...el.querySelectorAll('.rx')];
    expect(cards.map((c) => c.querySelector('.badge-status')!.textContent!.trim())).toEqual(['Online, slots open', 'Online, full', 'Online, slots open']);
    expect(cards[0].textContent).toContain('0–30 MHz');
    expect(cards[0].textContent).toContain('99.5%');
    expect(cards[0].textContent).toContain('12 km · 45° NE');
    const open = cards[0].querySelector('a') as HTMLAnchorElement;
    expect(open.textContent).toContain('Open Receiver');
    expect([open.getAttribute('href'), open.target, open.rel]).toEqual(['http://alpha.example.org:8073/', '_blank', 'noopener noreferrer']);

    const svg = el.querySelector('svg.world')!;
    expect(svg.getAttribute('role')).toBe('img');
    expect(svg.querySelector('title')!.textContent).toContain('World map of public web receivers');
    expect(svg.querySelector('desc')!.textContent).toContain('2 receivers plotted: 1 online with open slots, 1 online but full, 0 offline. 1 without a location');
    expect(svg.querySelectorAll('circle.pin')).toHaveLength(2);
    expect(svg.querySelectorAll('rect.home')).toHaveLength(1);
    const pinRows = [...el.querySelectorAll('.pin-table tbody th')].map((th) => th.textContent!.trim());
    expect(pinRows).toEqual(['Alpha OpenWebRX', 'Bravo Kiwi']);

    tabs[0].dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowRight', bubbles: true }));
    fixture.detectChanges();
    expect(tabs[1].getAttribute('aria-selected')).toBe('true');
    expect(document.activeElement).toBe(tabs[1]);
    expect((el.querySelector('#rf-panel-live') as HTMLElement).hidden).toBe(true);
  });

  it('sends band, tuning, software, slot and offline filters to the API', async () => {
    const fixture = await setupLive();
    const el: HTMLElement = fixture.nativeElement;
    const last = async () => {
      const reqs = await nextRequests('/api/rf/receivers');
      reqs.forEach((r) => r.flush(receivers));
      return reqs[reqs.length - 1].request.params;
    };

    const bands = [...el.querySelectorAll('.bands .chip')] as HTMLButtonElement[];
    expect(bands.map((b) => b.textContent!.trim())).toEqual(
      ['All', 'VLF/LF', 'AM Broadcast', '160m', '80m', '40m', '30m', '20m', '17m', '15m', '12m', '10m', '6m', '2m', '70cm']);
    bands.find((b) => b.textContent!.trim() === '40m')!.click();
    await settle(fixture);
    let params = await last();
    expect([params.get('minHz'), params.get('maxHz'), params.get('onlineOnly'), params.get('sort'), params.get('fromGrid')])
      .toEqual(['7000000', '7300000', 'true', 'latency', 'FN31pr']);
    expect(bands[5].getAttribute('aria-pressed')).toBe('true');

    const freq = el.querySelector('#rx-freq') as HTMLInputElement;
    freq.value = '7074';
    freq.dispatchEvent(new Event('input'));
    const mode = el.querySelector('#rx-mode') as HTMLSelectElement;
    mode.value = 'usb';
    mode.dispatchEvent(new Event('change'));
    const software = el.querySelector('#rx-software') as HTMLSelectElement;
    expect([...software.options].map((o) => o.value)).toEqual(['', 'OpenWebRX', 'KiwiSDR', 'WebSDR']);
    software.value = 'KiwiSDR';
    software.dispatchEvent(new Event('change'));
    const [openOnly, offline] = [...el.querySelectorAll('.filter-row--checks input')] as HTMLInputElement[];
    openOnly.click();
    offline.click();
    await settle(fixture);
    params = await last();
    expect([params.get('freqHz'), params.get('tuneMode'), params.get('software'), params.get('hasOpenSlots'), params.get('onlineOnly')])
      .toEqual(['7074000', 'usb', 'KiwiSDR', 'true', 'false']);

    freq.value = '-3';
    freq.dispatchEvent(new Event('input'));
    await settle(fixture);
    expect(pending('/api/rf/receivers')).toHaveLength(0); // invalid frequency: no request
    expect(el.querySelector('#rx-freq-error')!.textContent).toContain('greater than zero');
    expect(freq.getAttribute('aria-invalid')).toBe('true');
  });

  it('links pins and cards: hover highlights, a pin click selects the card, details close on Escape with focus restored', async () => {
    const fixture = await setupLive();
    const el: HTMLElement = fixture.nativeElement;
    const cards = () => [...el.querySelectorAll('.rx')] as HTMLElement[];

    cards()[1].dispatchEvent(new MouseEvent('mouseenter'));
    fixture.detectChanges();
    expect(el.querySelector('circle.pin--hovered')!.getAttribute('data-id')).toBe('r2');

    const pin = el.querySelector('circle[data-id="r1"]')!;
    pin.dispatchEvent(new PointerEvent('pointerdown', { bubbles: true, button: 0, clientX: 5, clientY: 5 }));
    pin.dispatchEvent(new PointerEvent('pointerup', { bubbles: true, button: 0, clientX: 5, clientY: 5 }));
    await settle(fixture);
    expect(cards()[0].classList).toContain('rx--selected');
    expect(document.activeElement).toBe(cards()[0].querySelector('.card__title'));

    const title = cards()[1].querySelector('.card__title') as HTMLButtonElement;
    title.click();
    await settle(fixture);
    const heading = el.querySelector('#rx-detail-heading') as HTMLElement;
    expect(heading.textContent).toBe('Bravo Kiwi');
    expect(document.activeElement).toBe(heading);
    expect(title.getAttribute('aria-expanded')).toBe('true');

    heading.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    fixture.detectChanges();
    expect(el.querySelector('#rx-detail-heading')).toBeNull();
    expect(document.activeElement).toBe(title);
  });

  it('saves a receiver as a bookmark using its pre-tuned link', async () => {
    const fixture = await setupLive();
    const el: HTMLElement = fixture.nativeElement;
    const save = [...el.querySelectorAll('.rx')][1].querySelector('.rx__actions button') as HTMLButtonElement;
    expect(save.textContent).toContain('Save Bookmark');
    save.click();

    const req = http.expectOne((r) => r.url === '/api/rf/bookmarks' && r.method === 'POST');
    expect(req.request.body).toEqual({
      name: 'Bravo Kiwi', url: 'http://alpha.example.org:8073/', frequencyHz: 15e6, mode: null, gridLocator: 'FN31pr', notes: 'KiwiSDR · Mini-whip',
    });
  });

  it('opens and bookmarks exactly the pre-tuned link the API built for each receiver', async () => {
    const tuned: LiveReceiverList = {
      total: 3, matched: 3, fromGrid: 'FN31pr',
      items: [
        rx({ deepLinkUrl: 'http://alpha.example.org:8073/#freq=7074000,mod=usb' }),
        rx({ id: 'r2', name: 'Bravo Kiwi', software: 'KiwiSDR', url: 'http://bravo.example.com:8073/', deepLinkUrl: 'http://bravo.example.com:8073/?f=7074.00usb' }),
        rx({ id: 'r3', name: 'Charlie WebSDR', software: 'WebSDR', url: 'http://charlie.example.net:8901/', deepLinkUrl: 'http://charlie.example.net:8901/' }),
      ],
    };
    const fixture = await setupLive(tuned);
    const el: HTMLElement = fixture.nativeElement;
    const cards = [...el.querySelectorAll('.rx')];

    // Shown verbatim: the client never rebuilds or rewrites a receiver link.
    expect(cards.map((c) => (c.querySelector('a') as HTMLAnchorElement).getAttribute('href'))).toEqual(tuned.items.map((r) => r.deepLinkUrl));
    expect(cards.map((c) => c.querySelector('a')!.textContent)).toEqual(tuned.items.map((r) => `Open Receiver ${r.name} (opens in a new tab)`));

    (cards[1].querySelector('.rx__actions button') as HTMLButtonElement).click();
    const req = http.expectOne((r) => r.url === '/api/rf/bookmarks' && r.method === 'POST');
    expect(req.request.body.url).toBe('http://bravo.example.com:8073/?f=7074.00usb');
  });

  it('explains an empty list when automatic discovery is off and starts a refresh on request', async () => {
    const empty: LiveReceiverList = { total: 0, matched: 0, fromGrid: null, items: [] };
    const fixture = await setupLive(empty, { ...stats, total: 0, online: 0, listeners: 0, medianLatencyMs: null, bySoftware: [], lastProbeUtc: null, autoDiscovery: false });
    const el: HTMLElement = fixture.nativeElement;

    expect(el.querySelector('.empty')!.textContent).toContain('Automatic discovery is off');
    expect(el.querySelector('.live__state')!.textContent).toContain('Manual');
    expect([...el.querySelectorAll('.metrics dd')].map((d) => d.textContent!.trim())).toEqual(['0', '0', '—', '—']);

    const refresh = el.querySelector('.live button') as HTMLButtonElement;
    refresh.click();
    http.expectOne((r) => r.url === '/api/rf/receivers/refresh' && r.method === 'POST').flush({ started: true, message: '' });
    fixture.detectChanges();
    expect(refresh.textContent!.trim()).toBe('Refreshing…');
    expect(refresh.disabled).toBe(true);
  });


  beforeEach(() => localStorage.removeItem(HOME_GRID_KEY));
  afterEach(() => localStorage.removeItem(HOME_GRID_KEY));

  it('defaults the home grid from config, plots home and logged points, and mirrors them in a table', async () => {
    const fixture = await setup();
    const el: HTMLElement = fixture.nativeElement;

    expect((el.querySelector('#qth-home') as HTMLInputElement).value).toBe('FN31pr');
    const svg = el.querySelector('svg.map')!;
    expect(svg.getAttribute('role')).toBe('img');
    expect(svg.querySelector('title')?.textContent).toContain('World plot');
    expect(svg.querySelector('desc')?.textContent).toContain('Home at FN31pr');
    expect(svg.querySelector('desc')?.textContent).toContain('1 logged capture plotted');
    expect(svg.querySelectorAll('.map__home')).toHaveLength(1);
    expect(svg.querySelectorAll('.map__log')).toHaveLength(1);
    expect(svg.querySelectorAll('.map__route')).toHaveLength(1);

    const rows = [...el.querySelectorAll('#map-table-caption ~ tbody tr')].map((r) => r.querySelector('th')?.textContent?.trim());
    expect(rows).toEqual(['Home', 'G4ABC-9 (NFM)']);
    expect([...el.querySelectorAll('th')].filter((th) => th.closest('thead')).every((th) => th.getAttribute('scope') === 'col')).toBe(true);
  });

  it('checks a frequency and shows the mode badge, advisories and matching modules', async () => {
    const fixture = await setup();
    const el: HTMLElement = fixture.nativeElement;

    const input = el.querySelector('#v3-freq') as HTMLInputElement;
    input.value = '1.420405751';
    input.dispatchEvent(new Event('input'));
    (el.querySelector('#v3-unit') as HTMLSelectElement).value = 'GHz';
    el.querySelector('#v3-unit')!.dispatchEvent(new Event('change'));
    (el.querySelector('#rf-panel-bench form') as HTMLFormElement).dispatchEvent(new Event('submit'));

    const req = http.expectOne((r) => r.url === '/api/rf/v3-check');
    expect(req.request.params.get('freqHz')).toBe('1420405751');
    const result: V3Check = {
      frequencyHz: 1420405751, supported: true, mode: 'Quadrature', modeLabel: 'Quadrature tuner mode',
      warnings: ['Hydrogen line: use the 4.5 V bias-tee (180 mA max) to power an LNA.'], notes: ['2.4 MSPS'],
      bands: [{ ...aprs, id: 'h1', moduleName: 'Hydrogen Line Integrator', label: '21 cm Hydrogen Line (H1)', startHz: 1420405751, endHz: 1420405751, dipoleSuitability: 'No' }],
    };
    req.flush(result);
    fixture.detectChanges();

    const badge = el.querySelector('#v3-heading ~ .result .badge');
    expect(badge?.textContent?.trim()).toBe('Quadrature');
    expect(el.querySelector('.advisory--warn')?.textContent).toContain('bias-tee');
    expect(el.querySelector('.matches')?.textContent).toContain('Hydrogen Line Integrator');
    expect(el.querySelector('.matches .badge')?.textContent?.trim()).toBe('Dipole: No');
  });

  it('keeps the Unit select in step with the state on load and on change, without repeating the mode name', async () => {
    const fixture = await setup();
    const el: HTMLElement = fixture.nativeElement;
    const unit = el.querySelector('#v3-unit') as HTMLSelectElement;

    // On load the select shows MHz (it used to show kHz while the result line computed in MHz).
    expect(unit.value).toBe('MHz');
    expect(unit.selectedOptions[0].textContent!.trim()).toBe('MHz');

    unit.value = 'kHz';
    unit.dispatchEvent(new Event('change'));
    fixture.detectChanges();
    expect(unit.value).toBe('kHz');
    (el.querySelector('#v3-freq') as HTMLInputElement).value = '144390';
    el.querySelector('#v3-freq')!.dispatchEvent(new Event('input'));
    (el.querySelector('#rf-panel-bench form') as HTMLFormElement).dispatchEvent(new Event('submit'));
    const req = http.expectOne((r) => r.url === '/api/rf/v3-check');
    expect(req.request.params.get('freqHz')).toBe('144390000');
    req.flush({ frequencyHz: 144390000, supported: true, mode: 'Quadrature', modeLabel: 'Quadrature tuner mode', warnings: [], notes: [], bands: [aprs] } satisfies V3Check);
    fixture.detectChanges();

    expect(unit.value).toBe('kHz');
    const verdict = el.querySelector('.verdict')!;
    expect(verdict.textContent!.match(/Quadrature/g)).toHaveLength(1);
    expect(verdict.querySelector('.muted')).toBeNull();
    const match = el.querySelector('.matches li')!;
    expect(match.querySelector('.match__text')!.textContent!.replace(/\s+/g, ' ').trim()).toMatch(/^APRS Tactical Tracker: APRS North America \(144\.390 MHz, \w+\)$/);

    // Direct sampling adds information beyond the badge, so its label stays.
    unit.value = 'MHz';
    unit.dispatchEvent(new Event('change'));
    (el.querySelector('#rf-panel-bench form') as HTMLFormElement).dispatchEvent(new Event('submit'));
    http.expectOne((r) => r.url === '/api/rf/v3-check').flush({ frequencyHz: 7074000, supported: true, mode: 'DirectSampling', modeLabel: 'Q-branch direct sampling', warnings: [], notes: [], bands: [] } satisfies V3Check);
    fixture.detectChanges();
    expect(el.querySelector('.verdict .muted')!.textContent).toBe('Q-branch direct sampling');
  });

  it('draws offline coastlines on the Plot and lines up the grid inputs by their tops', async () => {
    const fixture = await setup();
    const el: HTMLElement = fixture.nativeElement;

    expect(el.querySelectorAll('svg.map .map__land path').length).toBeGreaterThan(150);
    expect(el.querySelector('svg.map .map__borders')!.getAttribute('d')).toMatch(/^M/);
    expect(el.querySelector('#qth-home')!.closest('.row')!.classList).toContain('row--top');
  });

  it('sends integer Hz for the selected kHz, MHz or GHz unit', async () => {
    const fixture = await setup();
    const el: HTMLElement = fixture.nativeElement;
    const input = el.querySelector('#v3-freq') as HTMLInputElement;
    const unit = el.querySelector('#v3-unit') as HTMLSelectElement;
    const form = el.querySelector('#rf-panel-bench form') as HTMLFormElement;

    for (const [value, u, hz] of [['500', 'kHz', '500000'], ['137.9125', 'MHz', '137912500'], ['1.766', 'GHz', '1766000000']]) {
      input.value = value;
      input.dispatchEvent(new Event('input'));
      unit.value = u;
      unit.dispatchEvent(new Event('change'));
      form.dispatchEvent(new Event('submit'));
      const req = http.expectOne((r) => r.url === '/api/rf/v3-check');
      expect(req.request.params.get('freqHz')).toBe(hz);
      req.flush({ frequencyHz: Number(hz), supported: true, mode: 'Quadrature', modeLabel: 'Quadrature tuner mode', warnings: [], notes: [], bands: [] });
    }
  });

  it('rejects an empty frequency without calling the API and focuses the field', async () => {
    const fixture = await setup();
    const el: HTMLElement = fixture.nativeElement;
    const input = el.querySelector('#v3-freq') as HTMLInputElement;
    input.value = '';
    input.dispatchEvent(new Event('input'));
    (el.querySelector('#rf-panel-bench form') as HTMLFormElement).dispatchEvent(new Event('submit'));
    fixture.detectChanges();

    expect(http.match((r) => r.url === '/api/rf/v3-check')).toHaveLength(0);
    expect(el.querySelector('#v3-error')?.textContent).toContain('greater than zero');
    expect(input.getAttribute('aria-invalid')).toBe('true');
  });

  it('sorts the logbook with aria-sort and reports import results politely', async () => {
    const fixture = await setup();
    const el: HTMLElement = fixture.nativeElement;

    const freqHeader = [...el.querySelectorAll('#log-caption ~ thead th')].find((th) => th.textContent?.includes('MHz'))!;
    expect(freqHeader.getAttribute('aria-sort')).toBeNull();
    (freqHeader.querySelector('button') as HTMLButtonElement).click();
    fixture.detectChanges();
    expect(freqHeader.getAttribute('aria-sort')).toBe('ascending');
    await wait(260);
    const sorted = http.expectOne((r) => r.url === '/api/rf/logs');
    expect(sorted.request.params.get('sort')).toBe('frequencyHz');
    expect(sorted.request.params.get('dir')).toBe('asc');
    sorted.flush(page([log]));

    const file = new File(['capturedUtc,moduleName,frequencyHz,mode\n'], 'log.csv', { type: 'text/csv' });
    const fileInput = el.querySelector('#import-file') as HTMLInputElement;
    Object.defineProperty(fileInput, 'files', { value: [file] });
    fileInput.dispatchEvent(new Event('change'));
    fixture.detectChanges();
    (el.querySelector('form[aria-labelledby="import-heading"]') as HTMLFormElement).dispatchEvent(new Event('submit'));

    const upload = http.expectOne((r) => r.url === '/api/rf/logs/import');
    expect(upload.request.params.get('homeGrid')).toBe('FN31pr');
    upload.flush({ imported: 2, skipped: 1, errors: [{ row: 4, message: "frequencyHz: 'x' is not a whole number of Hz." }] });
    fixture.detectChanges();

    const status = el.querySelector('[role="status"]')!;
    expect(status.getAttribute('aria-live')).toBe('polite');
    expect(status.textContent).toContain('2 imported');
    expect(status.textContent).toContain('Row 4');
    await wait(260);
    pending('/api/rf/logs').forEach((r) => r.flush(page([log])));
  });

  it('opens bookmarks in a new tab without leaking the opener or referrer', async () => {
    const fixture = await setup();
    const el: HTMLElement = fixture.nativeElement;
    (el.querySelector('#bm-name') as HTMLInputElement).value = 'Remote';
    el.querySelector('#bm-name')!.dispatchEvent(new Event('input'));
    (el.querySelector('#bm-url') as HTMLInputElement).value = 'https://sdr.example.com/';
    el.querySelector('#bm-url')!.dispatchEvent(new Event('input'));
    (el.querySelector('form[aria-labelledby="bm-form-heading"]') as HTMLFormElement).dispatchEvent(new Event('submit'));

    http.expectOne((r) => r.url === '/api/rf/bookmarks' && r.method === 'POST').flush({
      id: 'k1', name: 'Remote', url: 'https://sdr.example.com/', frequencyHz: null, mode: null, gridLocator: null, notes: null, createdUtc: '2026-01-01T00:00:00Z',
    });
    fixture.detectChanges();

    const link = el.querySelector('#rf-bookmarks a') as HTMLAnchorElement;
    expect(link.getAttribute('href')).toBe('https://sdr.example.com/');
    expect(link.target).toBe('_blank');
    expect(link.rel).toBe('noopener noreferrer');
  });
  // ---------------------------------------------------------------- live tuning

  const uber = (over: Partial<LiveReceiver>) => rx({
    id: 'u1', name: 'K1RA UberSDR', software: 'UberSDR', liveTuning: true, url: 'http://ubersdr.k1ra.example/', deepLinkUrl: 'http://ubersdr.k1ra.example/',
    rangeStartHz: 10_000, rangeEndHz: 30_000_000, ...over,
  });
  const liveList: LiveReceiverList = {
    total: 5, matched: 5, fromGrid: 'FN31pr',
    items: [
      uber({}),
      uber({ id: 'u2', name: 'UberSDR not relayable', liveTuning: false }),
      uber({ id: 'u3', name: 'UberSDR offline', isOnline: false }),
      rx({ id: 'k1', name: 'Kiwi marked relayable', software: 'KiwiSDR', liveTuning: true }),
      rx({ id: 'o1', name: 'Plain OpenWebRX' }),
    ],
  };
  const caps = (over: Partial<StreamCapabilities> = {}): StreamCapabilities => ({
    receiverId: 'u1', name: 'K1RA UberSDR', software: 'UberSDR', supported: true, adapterKey: 'ubersdr',
    modes: ['usb', 'lsb', 'am', 'sam', 'cwu', 'cwl', 'nfm', 'fm'], reason: null, maxSessions: 1, activeSessions: 0, ...over,
  });

  class FakeSocket {
    static OPEN = 1;
    readyState = 0;
    binaryType = 'blob';
    sent: string[] = [];
    closed: { code?: number } | null = null;
    onmessage: ((e: { data: unknown }) => void) | null = null;
    onclose: ((e: unknown) => void) | null = null;
    constructor(readonly url: string) {}
    send(data: string) { this.sent.push(data); }
    close(code?: number) { this.closed = { code }; this.readyState = 3; }
    accept() { this.readyState = 1; }
    receive(data: unknown) { this.onmessage?.({ data }); }
    json(message: object) { this.receive(JSON.stringify(message)); }
    drop() { this.readyState = 3; this.onclose?.({}); }
    sentJson() { return this.sent.map((s) => JSON.parse(s)); }
  }

  class FakeAudioContext {
    state = 'suspended';
    currentTime = 0;
    destination = {};
    closed = false;
    createGain() { return { gain: { value: 1 }, connect: () => undefined }; }
    createBuffer(channels: number, frames: number, rate: number) {
      const data = Array.from({ length: channels }, () => new Float32Array(frames));
      return { duration: frames / rate, getChannelData: (c: number) => data[c] };
    }
    createBufferSource() { return { buffer: null, connect: () => undefined, start: () => undefined }; }
    async resume() { this.state = 'running'; }
    async close() { this.state = 'closed'; this.closed = true; }
  }

  const setupStreaming = async () => {
    const sockets: FakeSocket[] = [];
    const contexts: FakeAudioContext[] = [];
    const fixture = await setupLive(liveList, stats, [
      { provide: WEB_SOCKET_FACTORY, useValue: (url: string) => { const s = new FakeSocket(url); sockets.push(s); return s as unknown as WebSocket; } },
      { provide: AUDIO_CONTEXT_FACTORY, useValue: () => { const c = new FakeAudioContext(); contexts.push(c); return c as unknown as AudioContext; } },
    ]);
    const el: HTMLElement = fixture.nativeElement;
    const render = async () => { fixture.detectChanges(); await fixture.whenStable(); fixture.detectChanges(); };
    const tuneLive = async () => {
      (el.querySelector('#rx-u1 [data-testid="tune-live"]') as HTMLButtonElement).click();
      await render();
      http.expectOne((r) => r.url === '/api/rf/stream/capabilities' && r.params.get('receiverId') === 'u1').flush(caps());
      await wait(0);
      await render();
      const socket = sockets[sockets.length - 1];
      socket.accept();
      socket.json({ type: 'open', receiverId: 'u1', name: 'K1RA UberSDR', software: 'UberSDR', adapterKey: 'ubersdr', modes: caps().modes });
      socket.json({ type: 'status', state: 'connected', detail: null, rxBytesPerSec: 20480, software: 'UberSDR' });
      await render();
      return socket;
    };
    return { fixture, el, sockets, contexts, render, tuneLive };
  };

  it('shows Tune Live only on online UberSDR receivers the API marked relayable, and keeps Open Receiver on every card', async () => {
    const { el } = await setupStreaming();

    const tune = [...el.querySelectorAll('[data-testid="tune-live"]')].map((b) => b.closest('li')!.id);
    expect(tune).toEqual(['rx-u1']);
    const open = [...el.querySelectorAll('.rx__actions a')].map((a) => a.textContent!.trim());
    expect(open).toHaveLength(liveList.items.length);
    expect(open.every((t) => t.startsWith('Open Receiver'))).toBe(true);
  });

  it('Tune Live opens Spectrum View, confirms capabilities, connects and sends tuning commands as JSON', async () => {
    const { el, sockets, tuneLive, render } = await setupStreaming();
    const socket = await tuneLive();

    expect(el.querySelector('#rf-tab-spectrum')!.getAttribute('aria-selected')).toBe('true');
    expect(sockets).toHaveLength(1);
    const url = new URL(socket.url);
    expect(url.pathname).toBe('/api/rf/stream');
    expect(Object.fromEntries(url.searchParams)).toEqual({ receiverId: 'u1', freqHz: '7074000', mode: 'usb', audio: 'false' });
    expect(socket.binaryType).toBe('arraybuffer');
    expect(el.querySelector('[data-testid="source-badge"]')!.textContent).toContain('Live RF');
    const state = el.querySelector('[data-testid="stream-state"]')!;
    expect(state.getAttribute('aria-live')).toBe('polite');
    expect(state.textContent).toContain('Connected');
    expect(state.textContent).toContain('USB · 7.074 MHz');
    expect([...el.querySelectorAll('.sv__readouts dd')].map((d) => d.textContent!.trim())[2]).toBe('20');

    const modes = [...el.querySelectorAll('.sv__modes .chip')] as HTMLButtonElement[];
    expect(modes.map((m) => m.textContent!.trim())).toEqual(['USB', 'LSB', 'AM', 'SAM', 'CWU', 'CWL', 'NFM', 'FM']);
    modes[1].click();
    (el.querySelector('.sv__inline [aria-label="Step size"]')!.parentElement!.querySelectorAll('button')[1] as HTMLButtonElement).click();
    await render();

    expect(socket.sentJson()).toEqual([
      { type: 'setMode', mode: 'lsb' },
      { type: 'setFrequency', frequencyHz: 7_075_000 },
    ]);
    expect(modes[1].getAttribute('aria-pressed')).toBe('true');

    // A spectrum frame from the relay fills the readouts.
    const frame = new ArrayBuffer(24 + 4 * 4);
    const view = new DataView(frame);
    view.setUint8(0, SPECTRUM_TAG);
    view.setUint32(4, 4, true);
    view.setFloat64(8, 7_074_000, true);
    view.setFloat64(16, 400, true);
    [-100, -90, -80, -70].forEach((v, i) => view.setFloat32(24 + i * 4, v, true));
    socket.receive(frame);
    await render();
    expect([...el.querySelectorAll('.sv__readouts dd')].map((d) => d.textContent!.trim())[1]).toBe('4');
  });

  it('Stop, leaving Spectrum View and destroying the page each close the socket', async () => {
    const { fixture, el, tuneLive, render } = await setupStreaming();

    const first = await tuneLive();
    (el.querySelector('[data-testid="stop"]') as HTMLButtonElement).click();
    await render();
    expect(first.closed).toEqual({ code: 1000 });
    expect(el.querySelector('[data-testid="stream-state"]')!.textContent).toContain('Not connected');

    (el.querySelector('#rf-tab-live') as HTMLButtonElement).click();
    await render();
    const second = await tuneLive();
    (el.querySelector('#rf-tab-live') as HTMLButtonElement).click();
    await render();
    expect(second.closed).toEqual({ code: 1000 });

    const third = await tuneLive();
    fixture.destroy();
    expect(third.closed).toEqual({ code: 1000 });
  });

  it('keeps listening across tabs only when asked to', async () => {
    const { el, tuneLive, render } = await setupStreaming();
    const socket = await tuneLive();

    (el.querySelector('.sv__keep input') as HTMLInputElement).click();
    (el.querySelector('#rf-tab-live') as HTMLButtonElement).click();
    await render();

    expect(socket.closed).toBeNull();
  });

  it('badges the Simulated Demo Signal so it is never mistaken for live RF, and opens no socket', async () => {
    const { el, sockets, render } = await setupStreaming();
    (el.querySelector('#rf-tab-spectrum') as HTMLButtonElement).click();
    await render();

    const demo = [...el.querySelectorAll('.sv button')].find((b) => b.textContent!.trim() === 'Simulated Demo Signal') as HTMLButtonElement;
    demo.click();
    await render();

    expect(el.querySelector('[data-testid="source-badge"]')!.textContent).toContain('Simulated Demo Signal');
    expect(el.querySelector('[data-testid="source-badge"]')!.textContent).not.toContain('Live');
    expect(sockets).toHaveLength(0);
    expect(http.match((r) => r.url === '/api/rf/stream/capabilities')).toHaveLength(0);
    expect((el.querySelector('[data-testid="audio-toggle"]') as HTMLButtonElement).disabled).toBe(true);
    await wait(250);
    await render();
    expect(Number([...el.querySelectorAll('.sv__readouts dd')][1].textContent)).toBe(1024);
    (el.querySelector('[data-testid="stop"]') as HTMLButtonElement).click();
  });

  it('creates the AudioContext only from Play Audio, and Mute stops forwarding and releases it', async () => {
    const { el, contexts, tuneLive, render } = await setupStreaming();
    const socket = await tuneLive();
    expect(contexts).toHaveLength(0);

    const toggle = el.querySelector('[data-testid="audio-toggle"]') as HTMLButtonElement;
    expect(toggle.textContent!.trim()).toBe('Play Audio');
    toggle.click();
    await wait(0);
    await render();

    expect(contexts).toHaveLength(1);
    expect(contexts[0].state).toBe('running');
    expect(toggle.textContent!.trim()).toBe('Mute');
    expect(toggle.getAttribute('aria-pressed')).toBe('true');
    expect(el.querySelector('[data-testid="audio-note"]')!.textContent).toContain('Waiting for audio');

    toggle.click();
    await wait(0);
    await render();
    expect(socket.sentJson()).toEqual([{ type: 'setAudioEnabled', enabled: true }, { type: 'setAudioEnabled', enabled: false }]);
    expect(contexts[0].closed).toBe(true);
    expect(toggle.textContent!.trim()).toBe('Play Audio');
  });

  it('shows the unreachable banner with the demo one click away when the relay cannot be reached', async () => {
    const { el, render, sockets } = await setupStreaming();
    (el.querySelector('#rx-u1 [data-testid="tune-live"]') as HTMLButtonElement).click();
    await render();
    http.expectOne((r) => r.url === '/api/rf/stream/capabilities').flush(caps());
    await wait(0);
    sockets[0].drop();
    await render();

    const banner = el.querySelector('.sv .banner')!;
    expect(banner.textContent).toContain('Live tuning is unreachable');
    expect(el.querySelector('[data-testid="stream-state"]')!.textContent).toContain('Offline/Error');
    (banner.querySelector('button') as HTMLButtonElement).click();
    await render();
    expect(el.querySelector('[data-testid="source-badge"]')!.textContent).toContain('Simulated Demo Signal');
    expect(el.querySelector('.sv .banner')).toBeNull();
    (el.querySelector('[data-testid="stop"]') as HTMLButtonElement).click();
  });

  it('reports slot-full and unsupported receivers without opening a socket for the latter', async () => {
    const { el, render, sockets, tuneLive } = await setupStreaming();
    const socket = await tuneLive();
    socket.json({ type: 'status', state: 'slotFull', detail: 'Maximum unique users reached (20 of 20)', rxBytesPerSec: 0, software: 'UberSDR' });
    await render();
    expect(el.querySelector('[data-testid="stream-state"]')!.textContent).toContain('Slot Full');
    expect(el.querySelector('[data-testid="stream-state"]')!.textContent).toContain('Maximum unique users reached');

    (el.querySelector('#rf-tab-live') as HTMLButtonElement).click();
    await render();
    (el.querySelector('#rx-u1 [data-testid="tune-live"]') as HTMLButtonElement).click();
    await render();
    http.expectOne((r) => r.url === '/api/rf/stream/capabilities').flush(caps({ supported: false, reason: 'Live tuning is turned off (RfBench:Streaming:Enabled).', modes: [] }));
    await wait(0);
    await render();
    expect(sockets).toHaveLength(1);
    expect(el.querySelector('[data-testid="stream-state"]')!.textContent).toContain('turned off');
  });
});

describe('ReceiverMap', () => {
  const STYLE = 'https://tiles.example.com/style.json';

  /** Stands in for maplibre-gl's Map: records listeners so a test can fire 'load' or 'error'. */
  class FakeMap {
    static last: FakeMap | null = null;
    readonly listeners = new Map<string, () => void>();
    removed = false;
    constructor(readonly options: { container: HTMLElement; style: string }) { FakeMap.last = this; }
    on(type: string, layerOrListener: unknown, listener?: unknown) {
      if (typeof layerOrListener === 'function' && listener === undefined) this.listeners.set(type, layerOrListener as () => void);
    }
    fire(type: string) { this.listeners.get(type)?.(); }
    getSource() { return { setData: () => undefined }; }
    setFilter() { return undefined; }
    getCanvas() { return document.createElement('canvas'); }
    addSource() { return undefined; }
    addLayer() { return undefined; }
    remove() { this.removed = true; }
  }

  const fakeLibrary = { Map: FakeMap, setWorkerUrl: vi.fn() } as unknown as MapLibreModule;

  const mount = async (styleUrl: string, loader: () => Promise<MapLibreModule>) => {
    FakeMap.last = null;
    TestBed.configureTestingModule({ imports: [ReceiverMap], providers: [{ provide: MAPLIBRE_LOADER, useValue: loader }] });
    const fixture = TestBed.createComponent(ReceiverMap);
    fixture.componentRef.setInput('receivers', receivers.items);
    fixture.componentRef.setInput('styleUrl', styleUrl);
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
    return { fixture, el: fixture.nativeElement as HTMLElement };
  };

  const notes = (el: HTMLElement) => [...el.querySelectorAll('.map-note')].map((p) => p.textContent!.trim());

  it('draws the offline SVG and never loads the library when no style URL is set', async () => {
    const loader = vi.fn(async () => fakeLibrary);
    const fetchSpy = vi.spyOn(globalThis, 'fetch');
    const { el } = await mount('', loader);

    // Bundled coastlines: land and borders are drawn under the pins without any request.
    expect(el.querySelectorAll('svg.world .land path').length).toBeGreaterThan(150);
    expect(el.querySelector('svg.world path.borders')!.getAttribute('d')!.length).toBeGreaterThan(1000);
    expect(el.querySelector('svg.world .land')!.getAttribute('aria-hidden')).toBe('true');
    expect(fetchSpy).not.toHaveBeenCalled();
    fetchSpy.mockRestore();

    expect(loader).not.toHaveBeenCalled();
    expect(el.querySelector('svg.world')).not.toBeNull();
    expect(el.querySelectorAll('svg.world circle.pin')).toHaveLength(2);
    expect(el.querySelector('.gl')).toBeNull();
    expect(notes(el)).toEqual([]);
  });

  it('falls back to the SVG with a notice when the library cannot be loaded', async () => {
    const { el } = await mount(STYLE, () => Promise.reject(new Error('chunk failed')));

    expect(el.querySelector('svg.world')).not.toBeNull();
    expect(notes(el)).toEqual(['The map library could not be loaded. Showing the built-in world map instead.']);
    expect((el.querySelector('button[aria-label="Zoom in"]') as HTMLButtonElement).disabled).toBe(false);
  });

  it('falls back to the SVG when the style fails, and switches to MapLibre when it loads', async () => {
    const failing = await mount(STYLE, async () => fakeLibrary);
    const broken = FakeMap.last!;
    expect(broken.options.style).toBe(STYLE);
    expect(notes(failing.el)).toEqual(['Loading the map…']);
    broken.fire('error');
    failing.fixture.detectChanges();
    expect(broken.removed).toBe(true);
    expect(failing.el.querySelector('svg.world')).not.toBeNull();
    expect(notes(failing.el)).toEqual(['The map style could not be loaded. Showing the built-in world map instead.']);
    failing.fixture.destroy();
    TestBed.resetTestingModule();

    const working = await mount(STYLE, async () => fakeLibrary);
    FakeMap.last!.fire('load');
    working.fixture.detectChanges();
    expect(working.el.querySelector('svg.world')).toBeNull();
    expect(working.el.querySelector('.gl')!.classList).not.toContain('gl--hidden');
    expect(notes(working.el)).toEqual([]);
    // The pin table under the map still lists every placed receiver for keyboard and screen reader users.
    expect([...working.el.querySelectorAll('.pin-table tbody th')].map((th) => th.textContent!.trim())).toEqual(['Alpha OpenWebRX', 'Bravo Kiwi']);
  });
});

describe('live-stream wire format', () => {
  it('parses tagged spectrum and audio frames and serializes controls', () => {
    const spectrum = new ArrayBuffer(24 + 8);
    const sv = new DataView(spectrum);
    sv.setUint8(0, SPECTRUM_TAG);
    sv.setUint32(4, 2, true);
    sv.setFloat64(8, 14_074_000, true);
    sv.setFloat64(16, 200, true);
    sv.setFloat32(24, -110, true);
    sv.setFloat32(28, -60.5, true);
    expect(parseSpectrum(spectrum)).toEqual({ centerHz: 14_074_000, spanHz: 200, bins: new Float32Array([-110, -60.5]) });

    const audio = new ArrayBuffer(8 + 4);
    const av = new DataView(audio);
    av.setUint8(0, AUDIO_TAG);
    av.setUint16(2, 1, true);
    av.setUint32(4, 12_000, true);
    av.setInt16(8, 1, true);
    av.setInt16(10, -2, true);
    expect(parseAudio(audio)).toEqual({ sampleRate: 12_000, channels: 1, pcm: new Int16Array([1, -2]) });
    expect(parseSpectrum(audio)).toBeNull();

    expect(serializeControl({ type: 'setBandwidth', low: -2700, high: -50 })).toBe('{"type":"setBandwidth","low":-2700,"high":-50}');
    expect(serializeControl({ type: 'setAudioEnabled', enabled: true })).toBe('{"type":"setAudioEnabled","enabled":true}');
  });
});

describe('world-atlas offline layer', () => {
  it('decodes bundled Natural Earth countries onto the same 360 x 180 box as the pins', () => {
    const world = worldPaths();

    expect(world.land.length).toBeGreaterThan(150);
    expect(world.land.every((c) => c.d.startsWith('M'))).toBe(true);
    expect(world.land.map((c) => c.name)).toContain('Australia');
    expect(world.borders.startsWith('M')).toBe(true);
    expect(worldPaths()).toBe(world);

    const projection = worldProjection();
    for (const [lon, lat] of [[-74.006, 40.7128], [151.2093, -33.8688], [0, 0], [-180, 90], [180, -90]]) {
      const [x, y] = projection([lon, lat])!;
      const pin = project({ lat, lon });
      expect(x).toBeCloseTo(pin.x, 6);
      expect(y).toBeCloseTo(pin.y, 6);
    }
    const bounds = world.land.flatMap((c) => [...c.d.matchAll(/-?\d+(?:\.\d+)?/g)].map((m) => Number(m[0])));
    expect(Math.min(...bounds)).toBeGreaterThanOrEqual(0);
    expect(Math.max(...bounds)).toBeLessThanOrEqual(360);
  });
});
