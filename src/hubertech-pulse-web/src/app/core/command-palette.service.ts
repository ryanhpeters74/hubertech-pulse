import { DOCUMENT } from '@angular/common';
import { Injectable, inject, signal } from '@angular/core';

/** Open/close state for the global command palette, including focus restoration. */
@Injectable({ providedIn: 'root' })
export class CommandPaletteService {
  private readonly document = inject(DOCUMENT);
  private returnFocusTo: HTMLElement | null = null;

  readonly isOpen = signal(false);

  open(): void {
    if (this.isOpen()) {
      return;
    }
    const active = this.document.activeElement;
    this.returnFocusTo = active instanceof HTMLElement && active !== this.document.body ? active : null;
    this.isOpen.set(true);
  }

  /** @param restoreFocus false when closing because of a navigation that moves focus itself. */
  close(restoreFocus = true): void {
    if (!this.isOpen()) {
      return;
    }
    this.isOpen.set(false);
    const target = this.returnFocusTo;
    this.returnFocusTo = null;
    if (restoreFocus && target?.isConnected) {
      // Defer until the <dialog> has closed so the browser does not move focus afterwards.
      setTimeout(() => target.focus());
    }
  }

  toggle(): void {
    if (this.isOpen()) {
      this.close();
    } else {
      this.open();
    }
  }
}
