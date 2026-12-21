import {
  ChangeDetectionStrategy, Component, DestroyRef, ElementRef, afterNextRender, computed, effect, inject, signal, viewChild,
} from '@angular/core';
import { LiveStreamService, STATE_LABELS, SpectrumFrame, StreamState } from './live-stream';
import { formatMHz, formatRange, toHz } from './rf-math';
import { FrequencyUnit } from './rf.models';

const STEPS = [100, 1_000, 5_000, 10_000];
const GOOD: ReadonlySet<StreamState> = new Set(['connected']);
const WAITING: ReadonlySet<StreamState> = new Set(['connecting', 'idle', 'disconnected']);

/**
 * Spectrum View: live spectrum, waterfall and audio from a relayed receiver, or the offline Simulated Demo Signal.
 * Simulated frames are always badged as such. Drawing slows to 2 frames a second under prefers-reduced-motion.
 */
@Component({
  selector: 'app-spectrum-view',
  templateUrl: './spectrum-view.html',
  styleUrl: './spectrum-view.css',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class SpectrumView {
  protected readonly stream = inject(LiveStreamService);
  private readonly canvas = viewChild<ElementRef<HTMLCanvasElement>>('scope');

  protected readonly labels = STATE_LABELS;
  protected readonly steps = STEPS;
  protected readonly step = signal(1_000);
  protected readonly freqText = signal('');
  protected readonly freqUnit = signal<FrequencyUnit>('kHz');
  protected readonly freqError = signal('');
  protected readonly lowText = signal('');
  protected readonly highText = signal('');

  protected readonly tone = computed(() => {
    const state = this.stream.state();
    return GOOD.has(state) ? 'ok' : WAITING.has(state) ? 'neutral' : state === 'slotFull' || state === 'rateLimited' ? 'warning' : 'error';
  });
  protected readonly freqLabel = computed(() => `${formatMHz(this.stream.freqHz())} MHz`);
  protected readonly coverage = computed(() => {
    const r = this.stream.receiver();
    return r?.rangeStartHz != null && r.rangeEndHz != null ? `${formatRange(r.rangeStartHz, r.rangeEndHz)} MHz` : '—';
  });
  protected readonly axis = computed(() => {
    const frame = this.stream.spectrum();
    if (!frame || frame.spanHz <= 0) return null;
    return { left: formatMHz(frame.centerHz - frame.spanHz / 2), center: formatMHz(frame.centerHz), right: formatMHz(frame.centerHz + frame.spanHz / 2) };
  });

  private readonly reducedMotion = typeof matchMedia === 'function' ? matchMedia('(prefers-reduced-motion: reduce)') : null;
  private lastDraw = 0;
  private waterfall: HTMLCanvasElement | null = null;
  private dragging = false;
  private lastDragSend = 0;

  constructor() {
    // Keep the frequency field in step with the tuned frequency, in the chosen unit.
    effect(() => {
      const hz = this.stream.freqHz();
      const unit = this.freqUnit();
      this.freqText.set(String(unit === 'kHz' ? +(hz / 1e3).toFixed(3) : +(hz / 1e6).toFixed(6)));
    });
    effect(() => {
      const pb = this.stream.passband();
      this.lowText.set(String(pb.low));
      this.highText.set(String(pb.high));
    });
    effect(() => {
      const frame = this.stream.spectrum();
      if (frame) this.draw(frame);
      else this.clear();
    });
    afterNextRender(() => this.clear());
    inject(DestroyRef).onDestroy(() => (this.waterfall = null));
  }

  protected tuneFromField(event: Event): void {
    event.preventDefault();
    const hz = toHz(this.freqText(), this.freqUnit());
    if (hz === null) {
      this.freqError.set('Enter a frequency greater than zero.');
      return;
    }
    this.freqError.set('');
    this.stream.setFrequency(hz);
  }

  protected stepBy(direction: number): void {
    this.stream.setFrequency(this.stream.freqHz() + direction * this.step());
  }

  protected applyBandwidth(event: Event): void {
    event.preventDefault();
    const low = Number(this.lowText());
    const high = Number(this.highText());
    if (Number.isFinite(low) && Number.isFinite(high) && low < high) this.stream.setBandwidth(low, high);
  }

  protected onScopeKey(event: KeyboardEvent): void {
    const multiplier = event.key === 'PageUp' || event.key === 'PageDown' ? 10 : 1;
    const direction = event.key === 'ArrowRight' || event.key === 'ArrowUp' || event.key === 'PageUp' ? 1
      : event.key === 'ArrowLeft' || event.key === 'ArrowDown' || event.key === 'PageDown' ? -1 : 0;
    if (!direction) return;
    event.preventDefault();
    this.stream.setFrequency(this.stream.freqHz() + direction * this.step() * multiplier);
  }

  protected onPointerDown(event: PointerEvent): void {
    if (!this.stream.spectrum()) return;
    this.dragging = true;
    (event.target as Element).setPointerCapture?.(event.pointerId);
    this.tuneAt(event, true);
  }

  protected onPointerMove(event: PointerEvent): void {
    if (this.dragging) this.tuneAt(event, false);
  }

  protected onPointerUp(event: PointerEvent): void {
    if (!this.dragging) return;
    this.dragging = false;
    this.tuneAt(event, true);
  }

  /** Click or drag on the scope tunes the passband there; drags send at most ten updates a second. */
  private tuneAt(event: PointerEvent, force: boolean): void {
    const frame = this.stream.spectrum();
    const canvas = this.canvas()?.nativeElement;
    if (!frame || !canvas || frame.spanHz <= 0) return;
    const rect = canvas.getBoundingClientRect();
    if (rect.width <= 0) return;
    const ratio = Math.min(1, Math.max(0, (event.clientX - rect.left) / rect.width));
    const hz = Math.round((frame.centerHz - frame.spanHz / 2 + ratio * frame.spanHz) / 10) * 10;
    const now = performance.now();
    if (!force && now - this.lastDragSend < 100) return;
    this.lastDragSend = now;
    this.stream.setFrequency(hz);
  }

  protected toggleAudio(): void {
    if (this.stream.audioOn()) this.stream.mute();
    else void this.stream.playAudio();
  }

  protected volumeInput(event: Event): void {
    this.stream.setVolume(Number((event.target as HTMLInputElement).value) / 100);
  }

  protected stepLabel(step: number): string {
    return step >= 1000 ? `${step / 1000} kHz` : `${step} Hz`;
  }

  // ---------------------------------------------------------------- drawing

  private clear(): void {
    const canvas = this.canvas()?.nativeElement;
    const context = canvas?.getContext?.('2d');
    if (!canvas || !context) return;
    this.size(canvas);
    context.fillStyle = '#0b1020';
    context.fillRect(0, 0, canvas.width, canvas.height);
    this.waterfall = null;
  }

  private draw(frame: SpectrumFrame): void {
    const now = performance.now();
    if (this.reducedMotion?.matches && now - this.lastDraw < 500) return;
    this.lastDraw = now;
    const canvas = this.canvas()?.nativeElement;
    const context = canvas?.getContext?.('2d');
    if (!canvas || !context || frame.bins.length === 0) return;
    this.size(canvas);
    const width = canvas.width;
    const height = canvas.height;
    const traceHeight = Math.round(height * 0.42);
    const fallHeight = height - traceHeight;

    let lo = Infinity;
    let hi = -Infinity;
    for (const v of frame.bins) {
      if (v < lo) lo = v;
      if (v > hi) hi = v;
    }
    hi = Math.max(hi + 3, lo + 30);
    const level = (v: number) => Math.min(1, Math.max(0, (v - lo) / (hi - lo)));

    // Trace
    context.fillStyle = '#0b1020';
    context.fillRect(0, 0, width, traceHeight);
    this.drawPassband(context, frame, width, traceHeight);
    context.strokeStyle = '#7dd3fc';
    context.lineWidth = Math.max(1, width / 900);
    context.beginPath();
    for (let x = 0; x < width; x++) {
      const v = frame.bins[Math.floor((x / width) * frame.bins.length)];
      const y = traceHeight - 2 - level(v) * (traceHeight - 6);
      if (x === 0) context.moveTo(x, y);
      else context.lineTo(x, y);
    }
    context.stroke();

    // Waterfall: shift down a row, paint the new row on top.
    if (!this.waterfall || this.waterfall.width !== width || this.waterfall.height !== fallHeight) {
      this.waterfall = document.createElement('canvas');
      this.waterfall.width = width;
      this.waterfall.height = Math.max(1, fallHeight);
    }
    const fall = this.waterfall.getContext('2d');
    if (fall) {
      fall.drawImage(this.waterfall, 0, 1);
      const row = fall.createImageData(width, 1);
      for (let x = 0; x < width; x++) {
        const [r, g, b] = heat(level(frame.bins[Math.floor((x / width) * frame.bins.length)]));
        row.data.set([r, g, b, 255], x * 4);
      }
      fall.putImageData(row, 0, 0);
      context.drawImage(this.waterfall, 0, traceHeight);
    }
  }

  private drawPassband(context: CanvasRenderingContext2D, frame: SpectrumFrame, width: number, height: number): void {
    if (frame.spanHz <= 0) return;
    const start = frame.centerHz - frame.spanHz / 2;
    const toX = (hz: number) => ((hz - start) / frame.spanHz) * width;
    const freq = this.stream.freqHz();
    const pb = this.stream.passband();
    context.fillStyle = 'rgba(250, 204, 21, 0.22)';
    context.fillRect(toX(freq + pb.low), 0, Math.max(2, toX(freq + pb.high) - toX(freq + pb.low)), height);
    context.fillStyle = '#facc15';
    context.fillRect(Math.round(toX(freq)), 0, Math.max(1, width / 900), height);
  }

  private size(canvas: HTMLCanvasElement): void {
    const ratio = Math.min(2, window.devicePixelRatio || 1);
    const w = Math.max(1, Math.round(canvas.clientWidth * ratio));
    const h = Math.max(1, Math.round(canvas.clientHeight * ratio));
    if (canvas.width !== w || canvas.height !== h) {
      canvas.width = w;
      canvas.height = h;
    }
  }
}

/** Dark blue → cyan → yellow → red. */
function heat(t: number): [number, number, number] {
  const stops: [number, number, number][] = [[11, 16, 32], [30, 64, 175], [34, 211, 238], [250, 204, 21], [239, 68, 68]];
  const scaled = t * (stops.length - 1);
  const i = Math.min(stops.length - 2, Math.floor(scaled));
  const f = scaled - i;
  const a = stops[i];
  const b = stops[i + 1];
  return [Math.round(a[0] + (b[0] - a[0]) * f), Math.round(a[1] + (b[1] - a[1]) * f), Math.round(a[2] + (b[2] - a[2]) * f)];
}
