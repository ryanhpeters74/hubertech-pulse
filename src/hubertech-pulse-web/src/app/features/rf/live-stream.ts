import { DestroyRef, Injectable, InjectionToken, computed, inject, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { RfApiService } from './rf-api.service';
import { LiveReceiver } from './rf.models';

// ---------------------------------------------------------------- wire protocol (see RfStreamEndpoints.cs)

export type StreamState =
  | 'idle' | 'connecting' | 'connected' | 'slotFull' | 'authRequired' | 'rateLimited' | 'refused'
  | 'offline' | 'unsupported' | 'error' | 'disconnected';

export const STATE_LABELS: Record<StreamState, string> = {
  idle: 'Not connected',
  connecting: 'Connecting',
  connected: 'Connected',
  slotFull: 'Slot Full',
  authRequired: 'Auth Required',
  rateLimited: 'Rate Limited',
  refused: 'Refused',
  offline: 'Offline/Error',
  unsupported: 'Not Supported',
  error: 'Offline/Error',
  disconnected: 'Disconnected',
};

export const SPECTRUM_TAG = 0x01;
export const AUDIO_TAG = 0x02;
const SPECTRUM_HEADER = 24;
const AUDIO_HEADER = 8;
const KEEPALIVE_MS = 30_000;

export interface SpectrumFrame {
  centerHz: number;
  spanHz: number;
  /** dB per bin, ascending frequency. */
  bins: Float32Array;
}

export interface AudioChunk {
  sampleRate: number;
  channels: number;
  pcm: Int16Array;
}

export type StreamControl =
  | { type: 'setFrequency'; frequencyHz: number }
  | { type: 'setMode'; mode: string }
  | { type: 'setBandwidth'; low: number; high: number }
  | { type: 'setAudioEnabled'; enabled: boolean }
  | { type: 'keepalive' };

export function serializeControl(control: StreamControl): string {
  return JSON.stringify(control);
}

/** Binary 0x01: u32 bins at 4, f64 center at 8, f64 span at 16, f32 bins from 24 (little-endian). */
export function parseSpectrum(buffer: ArrayBuffer): SpectrumFrame | null {
  if (buffer.byteLength < SPECTRUM_HEADER) return null;
  const view = new DataView(buffer);
  if (view.getUint8(0) !== SPECTRUM_TAG) return null;
  const count = view.getUint32(4, true);
  if (buffer.byteLength < SPECTRUM_HEADER + count * 4) return null;
  const bins = new Float32Array(count);
  for (let i = 0; i < count; i++) bins[i] = view.getFloat32(SPECTRUM_HEADER + i * 4, true);
  return { centerHz: view.getFloat64(8, true), spanHz: view.getFloat64(16, true), bins };
}

/** Binary 0x02: u16 channels at 2, u32 sample rate at 4, s16le PCM from 8. */
export function parseAudio(buffer: ArrayBuffer): AudioChunk | null {
  if (buffer.byteLength < AUDIO_HEADER) return null;
  const view = new DataView(buffer);
  if (view.getUint8(0) !== AUDIO_TAG) return null;
  const channels = view.getUint16(2, true);
  const sampleRate = view.getUint32(4, true);
  const count = Math.floor((buffer.byteLength - AUDIO_HEADER) / 2);
  const pcm = new Int16Array(count);
  for (let i = 0; i < count; i++) pcm[i] = view.getInt16(AUDIO_HEADER + i * 2, true);
  return channels >= 1 && sampleRate > 0 ? { sampleRate, channels, pcm } : null;
}

export function streamUrl(location: Pick<Location, 'protocol' | 'host'>, receiverId: string, freqHz: number, mode: string, audio: boolean): string {
  const scheme = location.protocol === 'https:' ? 'wss' : 'ws';
  const query = new URLSearchParams({ receiverId, freqHz: String(Math.round(freqHz)), mode, audio: String(audio) });
  return `${scheme}://${location.host}/api/rf/stream?${query}`;
}

// ---------------------------------------------------------------- seams for tests

/** Opens the relay socket. Replaced in tests. */
export const WEB_SOCKET_FACTORY = new InjectionToken<(url: string) => WebSocket>('WEB_SOCKET_FACTORY', {
  providedIn: 'root',
  factory: () => (url: string) => new WebSocket(url),
});

/** Creates the AudioContext, only ever from a user gesture. Replaced in tests. */
export const AUDIO_CONTEXT_FACTORY = new InjectionToken<() => AudioContext>('AUDIO_CONTEXT_FACTORY', {
  providedIn: 'root',
  factory: () => () => new AudioContext(),
});

// ---------------------------------------------------------------- audio

/**
 * Plays s16le chunks through Web Audio with a small jitter buffer: playback starts 200 ms behind the first chunk,
 * and if it falls more than 1.5 s behind (a stalled tab), chunks are dropped until it catches up.
 */
export class AudioPlayer {
  private context: AudioContext | null = null;
  private gain: GainNode | null = null;
  private playhead = 0;
  private volume = 0.8;

  constructor(private readonly create: () => AudioContext) {}

  get running(): boolean {
    return this.context?.state === 'running';
  }

  /** Must be called from a click. Resolves false when the browser keeps audio blocked. */
  async start(): Promise<boolean> {
    if (!this.context) {
      this.context = this.create();
      this.gain = this.context.createGain();
      this.gain.gain.value = this.volume;
      this.gain.connect(this.context.destination);
    }
    try {
      await this.context.resume();
    } catch {
      return false;
    }
    return this.context.state === 'running';
  }

  setVolume(volume: number): void {
    this.volume = Math.min(1, Math.max(0, volume));
    if (this.gain) this.gain.gain.value = this.volume;
  }

  push(chunk: AudioChunk): void {
    const context = this.context;
    if (!context || !this.gain || context.state !== 'running' || chunk.pcm.length === 0) return;
    const frames = Math.floor(chunk.pcm.length / chunk.channels);
    if (frames === 0) return;
    const buffer = context.createBuffer(chunk.channels, frames, chunk.sampleRate);
    for (let ch = 0; ch < chunk.channels; ch++) {
      const data = buffer.getChannelData(ch);
      for (let i = 0; i < frames; i++) data[i] = chunk.pcm[i * chunk.channels + ch] / 32768;
    }
    const now = context.currentTime;
    if (this.playhead < now + 0.02) this.playhead = now + 0.2;
    if (this.playhead > now + 1.5) return;
    const source = context.createBufferSource();
    source.buffer = buffer;
    source.connect(this.gain);
    source.start(this.playhead);
    this.playhead += buffer.duration;
  }

  async close(): Promise<void> {
    const context = this.context;
    this.context = null;
    this.gain = null;
    this.playhead = 0;
    if (context && context.state !== 'closed') {
      try {
        await context.close();
      } catch {
        // Already closing.
      }
    }
  }
}

// ---------------------------------------------------------------- simulated source

/** A deterministic, offline HF band: a noise floor, a few carriers, a drifting SSB voice and a CW keyer. */
export function demoFrame(centerHz: number, spanHz: number, bins: number, tick: number): SpectrumFrame {
  const out = new Float32Array(bins);
  const start = centerHz - spanHz / 2;
  const carriers = [
    { hz: 7_030_000, db: -62, width: 60 },
    { hz: 7_074_000, db: -70, width: 1600 },
    { hz: 7_150_000 + Math.sin(tick / 40) * 800, db: -58, width: 2400 },
    { hz: 7_200_000, db: -55, width: 6000 },
  ];
  let seed = (tick * 9301 + 49297) % 233280;
  for (let i = 0; i < bins; i++) {
    seed = (seed * 9301 + 49297) % 233280;
    const hz = start + ((i + 0.5) / bins) * spanHz;
    let db = -118 + (seed / 233280) * 8;
    for (const c of carriers) {
      const keyed = c.width === 60 ? (Math.floor(tick / 3) % 4 !== 0 ? 1 : 0) : 1;
      const d = Math.abs(hz - c.hz) / c.width;
      if (d < 1 && keyed) db = Math.max(db, c.db - d * 20 + (seed / 233280) * 4);
    }
    out[i] = db;
  }
  return { centerHz, spanHz, bins: out };
}

export const DEMO_MODES = ['usb', 'lsb', 'am', 'cwu', 'cwl', 'nfm'];
const DEMO_SPAN = 400_000;
const DEMO_BINS = 1024;

// ---------------------------------------------------------------- service

export type StreamSource = 'none' | 'live' | 'demo';

/**
 * One live session at a time, owned by the RF Bench page. Every exit path (Stop, switching receiver, leaving the
 * page, closing the tab) closes the socket and the AudioContext, so the volunteer receiver's slot is freed at once.
 */
@Injectable()
export class LiveStreamService {
  private readonly api = inject(RfApiService);
  private readonly openSocket = inject(WEB_SOCKET_FACTORY);
  private readonly player = new AudioPlayer(inject(AUDIO_CONTEXT_FACTORY));

  readonly source = signal<StreamSource>('none');
  readonly receiver = signal<LiveReceiver | null>(null);
  readonly state = signal<StreamState>('idle');
  readonly detail = signal<string | null>(null);
  readonly modes = signal<string[]>([]);
  readonly freqHz = signal(7_074_000);
  readonly mode = signal('usb');
  readonly passband = signal<{ low: number; high: number }>({ low: 50, high: 2700 });
  readonly spectrum = signal<SpectrumFrame | null>(null);
  readonly fps = signal(0);
  readonly kBps = signal(0);
  readonly audioFormat = signal<{ sampleRate: number; channels: number } | null>(null);
  readonly audioOn = signal(false);
  readonly audioNote = signal<string | null>(null);
  readonly volume = signal(0.8);
  readonly keepListening = signal(false);
  readonly unreachable = signal(false);

  readonly active = computed(() => this.source() !== 'none');
  readonly binCount = computed(() => this.spectrum()?.bins.length ?? 0);

  private socket: WebSocket | null = null;
  private opened = false;
  private frames = 0;
  private generation = 0;
  private timers: ReturnType<typeof setInterval>[] = [];
  private readonly onUnload = () => this.stop();

  constructor() {
    inject(DestroyRef).onDestroy(() => {
      this.stop();
      window.removeEventListener('pagehide', this.onUnload);
      window.removeEventListener('beforeunload', this.onUnload);
    });
    window.addEventListener('pagehide', this.onUnload);
    window.addEventListener('beforeunload', this.onUnload);
  }

  /** Confirms the receiver with the API, then opens the relay. Any running session is stopped first. */
  async connect(receiver: LiveReceiver, freqHz?: number): Promise<void> {
    this.stop();
    const generation = this.generation;
    this.unreachable.set(false);
    this.source.set('live');
    this.receiver.set(receiver);
    this.setState('connecting', `Checking ${receiver.name}…`);
    this.freqHz.set(this.startFrequency(receiver, freqHz));

    let modes: string[];
    try {
      const caps = await firstValueFrom(this.api.streamCapabilities(receiver.id));
      if (generation !== this.generation) return;
      if (!caps.supported) {
        this.setState('unsupported', caps.reason ?? 'Live tuning is not available for this receiver.');
        return;
      }
      modes = caps.modes;
    } catch {
      if (generation !== this.generation) return;
      this.unreachable.set(true);
      this.setState('offline', 'The local API could not be reached, so live tuning is unavailable. The Simulated Demo Signal works offline.');
      return;
    }

    this.modes.set(modes);
    if (!modes.includes(this.mode())) this.mode.set(modes[0] ?? 'usb');
    this.passband.set(defaultPassband(this.mode()));
    this.open(receiver, generation);
  }

  startDemo(): void {
    this.stop();
    this.unreachable.set(false);
    this.receiver.set(null);
    this.source.set('demo');
    this.modes.set(DEMO_MODES);
    if (!DEMO_MODES.includes(this.mode())) this.mode.set('usb');
    this.passband.set(defaultPassband(this.mode()));
    if (this.freqHz() < 7_000_000 || this.freqHz() > 7_300_000) this.freqHz.set(7_074_000);
    this.setState('connected', null);
    this.audioNote.set('The simulated signal has no audio.');
    let tick = 0;
    this.timers.push(setInterval(() => {
      this.frames++;
      this.spectrum.set(demoFrame(this.freqHz(), DEMO_SPAN, DEMO_BINS, tick++));
    }, 100));
    this.timers.push(setInterval(() => this.sample(), 1000));
  }

  /** Closes the socket and the AudioContext. Safe to call repeatedly. */
  stop(): void {
    this.generation++;
    for (const t of this.timers) clearInterval(t);
    this.timers = [];
    const socket = this.socket;
    this.socket = null;
    if (socket && socket.readyState !== WebSocket.CLOSED && socket.readyState !== WebSocket.CLOSING) {
      socket.close(1000, 'stopped');
    }
    void this.player.close();
    const wasActive = this.source() !== 'none';
    this.source.set('none');
    this.opened = false;
    this.spectrum.set(null);
    this.audioOn.set(false);
    this.audioFormat.set(null);
    this.audioNote.set(null);
    this.fps.set(0);
    this.kBps.set(0);
    if (wasActive) this.setState('idle', null);
  }

  setFrequency(hz: number): void {
    const rounded = Math.round(hz);
    if (!(rounded > 0)) return;
    this.freqHz.set(rounded);
    this.send({ type: 'setFrequency', frequencyHz: rounded });
  }

  setMode(mode: string): void {
    if (!this.modes().includes(mode)) return;
    this.mode.set(mode);
    this.passband.set(defaultPassband(mode));
    this.send({ type: 'setMode', mode });
  }

  setBandwidth(low: number, high: number): void {
    if (!(low < high)) return;
    this.passband.set({ low: Math.round(low), high: Math.round(high) });
    this.send({ type: 'setBandwidth', low: Math.round(low), high: Math.round(high) });
  }

  /** User gesture: starts Web Audio and asks the relay to forward audio. */
  async playAudio(): Promise<void> {
    if (this.source() === 'demo') {
      this.audioNote.set('The simulated signal has no audio.');
      return;
    }
    if (this.source() !== 'live') return;
    const ok = await this.player.start();
    if (!ok) {
      this.audioNote.set('Your browser blocked audio playback. Press Play Audio again to allow it.');
      return;
    }
    this.audioOn.set(true);
    this.audioNote.set(this.audioFormat() ? null : 'Waiting for audio from the station…');
    this.send({ type: 'setAudioEnabled', enabled: true });
  }

  mute(): void {
    this.audioOn.set(false);
    this.send({ type: 'setAudioEnabled', enabled: false });
    void this.player.close();
  }

  setVolume(volume: number): void {
    this.volume.set(volume);
    this.player.setVolume(volume);
  }

  private open(receiver: LiveReceiver, generation: number): void {
    let socket: WebSocket;
    try {
      socket = this.openSocket(streamUrl(window.location, receiver.id, this.freqHz(), this.mode(), false));
    } catch {
      this.unreachable.set(true);
      this.setState('offline', 'Live tuning could not start. The Simulated Demo Signal works offline.');
      return;
    }
    socket.binaryType = 'arraybuffer';
    this.socket = socket;
    socket.onmessage = (event: MessageEvent) => {
      if (generation !== this.generation) return;
      if (typeof event.data === 'string') this.onJson(event.data);
      else if (event.data instanceof ArrayBuffer) this.onBinary(event.data);
    };
    socket.onclose = () => {
      if (generation !== this.generation) return;
      this.socket = null;
      for (const t of this.timers) clearInterval(t);
      this.timers = [];
      void this.player.close();
      this.audioOn.set(false);
      const state = this.state();
      if (!this.opened && (state === 'connecting' || state === 'connected')) {
        this.unreachable.set(true);
        this.setState('offline', 'The live relay or the receiver could not be reached. The Simulated Demo Signal works offline.');
      } else if (state === 'connecting' || state === 'connected') {
        this.setState('disconnected', 'The connection closed.');
      }
    };
    this.timers.push(setInterval(() => this.send({ type: 'keepalive' }), KEEPALIVE_MS));
    this.timers.push(setInterval(() => this.sample(), 1000));
  }

  private onJson(text: string): void {
    let message: Record<string, unknown>;
    try {
      message = JSON.parse(text) as Record<string, unknown>;
    } catch {
      return;
    }
    switch (message['type']) {
      case 'open':
        this.opened = true;
        this.unreachable.set(false);
        if (Array.isArray(message['modes'])) this.modes.set(message['modes'] as string[]);
        break;
      case 'status': {
        const state = message['state'] as StreamState;
        const detail = (message['detail'] as string | null) ?? null;
        if (state === 'connected') {
          this.kBps.set(Math.round(((message['rxBytesPerSec'] as number) ?? 0) / 102.4) / 10);
          if (this.state() !== 'connected') this.setState('connected', null);
        } else {
          this.setState(state, detail);
        }
        break;
      }
      case 'tuned':
        this.freqHz.set(message['freqHz'] as number);
        this.mode.set(message['mode'] as string);
        this.passband.set({ low: message['low'] as number, high: message['high'] as number });
        break;
      case 'audioFormat':
        this.audioFormat.set({ sampleRate: message['sampleRate'] as number, channels: message['channels'] as number });
        if (this.audioOn()) this.audioNote.set(null);
        break;
    }
  }

  private onBinary(buffer: ArrayBuffer): void {
    const tag = new Uint8Array(buffer, 0, 1)[0];
    if (tag === SPECTRUM_TAG) {
      const frame = parseSpectrum(buffer);
      if (frame) {
        this.frames++;
        this.spectrum.set(frame);
      }
    } else if (tag === AUDIO_TAG && this.audioOn()) {
      const chunk = parseAudio(buffer);
      if (chunk) this.player.push(chunk);
    }
  }

  private sample(): void {
    this.fps.set(this.frames);
    this.frames = 0;
  }

  private send(control: StreamControl): void {
    if (this.socket?.readyState === WebSocket.OPEN) this.socket.send(serializeControl(control));
  }

  /** The Spectrum View status bar is the polite live region that announces these. */
  private setState(state: StreamState, detail: string | null): void {
    this.state.set(state);
    this.detail.set(detail);
  }

  private startFrequency(receiver: LiveReceiver, requested?: number): number {
    const lo = receiver.rangeStartHz ?? 0;
    const hi = receiver.rangeEndHz ?? Number.MAX_SAFE_INTEGER;
    for (const candidate of [requested, this.freqHz(), 7_074_000, 14_074_000]) {
      if (candidate && candidate >= lo && candidate <= hi) return candidate;
    }
    return Math.round((lo + Math.min(hi, lo + 2_000_000)) / 2);
  }
}

export function defaultPassband(mode: string): { low: number; high: number } {
  switch (mode) {
    case 'usb': return { low: 50, high: 2700 };
    case 'lsb': return { low: -2700, high: -50 };
    case 'am': case 'sam': return { low: -5000, high: 5000 };
    case 'cwu': case 'cwl': return { low: -200, high: 200 };
    case 'fm': return { low: -8000, high: 8000 };
    case 'nfm': return { low: -5000, high: 5000 };
    default: return { low: 50, high: 3000 };
  }
}
