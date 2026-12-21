import { Injectable, signal } from '@angular/core';

/**
 * Feeds the single polite live region rendered by the app shell.
 * The message is cleared and re-set on the next tick so repeating the same
 * text (e.g. "3 results" twice in a row) is still announced.
 */
@Injectable({ providedIn: 'root' })
export class AnnouncerService {
  private readonly _message = signal('');
  private pending?: ReturnType<typeof setTimeout>;

  readonly message = this._message.asReadonly();

  announce(text: string): void {
    clearTimeout(this.pending);
    this._message.set('');
    this.pending = setTimeout(() => this._message.set(text), 50);
  }
}
