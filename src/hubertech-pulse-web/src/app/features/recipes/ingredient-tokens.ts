import { ChangeDetectionStrategy, Component, ElementRef, inject, input, model, viewChild } from '@angular/core';
import { AnnouncerService } from '../../core/announcer.service';

export const MAX_TOKENS = 20;

/**
 * Keyboard-operable token input: Enter or comma adds the typed ingredient, Backspace in an empty field removes the
 * last token, and every token has its own labelled remove button.
 */
@Component({
  selector: 'app-ingredient-tokens',
  template: `
    <div class="tokens">
      <label class="field-label" [for]="inputId()">{{ label() }}</label>
      @if (tokens().length) {
        <ul class="tokens__list" [attr.aria-label]="label() + ' added'">
          @for (token of tokens(); track token) {
            <li class="tokens__token">
              <span>{{ token }}</span>
              <button type="button" class="tokens__remove" (click)="remove(token)">
                <span aria-hidden="true">×</span><span class="visually-hidden">Remove {{ token }}</span>
              </button>
            </li>
          }
        </ul>
      }
      <input #field class="input" type="text" autocomplete="off" spellcheck="false" maxlength="100"
        [id]="inputId()" [attr.aria-describedby]="inputId() + '-hint'" [placeholder]="placeholder()"
        (keydown)="onKeydown($event)" (blur)="commit()" />
      <p class="hint" [id]="inputId() + '-hint'">Press Enter or comma to add. Backspace in the empty field removes the last one.</p>
    </div>
  `,
  styles: `
    .tokens { display: grid; gap: var(--space-2); }
    .tokens__list { display: flex; flex-wrap: wrap; gap: var(--space-2); margin: 0; padding: 0; list-style: none; }
    .tokens__token {
      display: inline-flex; align-items: center; gap: var(--space-1);
      padding-inline-start: var(--space-3); border: 1px solid var(--color-border-strong);
      border-radius: 999px; background: var(--color-surface); font-size: 0.875rem;
    }
    .tokens__remove {
      display: inline-grid; place-items: center; min-width: 2rem; min-height: 2rem;
      border: 0; border-radius: 999px; background: transparent; color: var(--color-text); cursor: pointer;
    }
    .tokens__remove:hover { background: var(--color-accent-soft); }
    @media (pointer: coarse) { .tokens__remove { min-width: var(--touch-target); min-height: var(--touch-target); } }
  `,
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class IngredientTokens {
  private readonly announcer = inject(AnnouncerService);
  private readonly field = viewChild.required<ElementRef<HTMLInputElement>>('field');

  readonly label = input.required<string>();
  readonly inputId = input.required<string>();
  readonly placeholder = input('e.g. garlic');
  readonly tokens = model<string[]>([]);

  protected onKeydown(event: KeyboardEvent): void {
    const el = this.field().nativeElement;
    if (event.key === 'Enter' || event.key === ',') {
      event.preventDefault();
      this.commit();
    } else if (event.key === 'Backspace' && el.value === '' && this.tokens().length) {
      event.preventDefault();
      this.remove(this.tokens()[this.tokens().length - 1]);
    }
  }

  /** Adds whatever is typed (comma-separated values become several tokens). */
  commit(): void {
    const el = this.field().nativeElement;
    const values = el.value.split(',').map((v) => v.trim()).filter(Boolean);
    el.value = '';
    const added: string[] = [];
    for (const value of values) {
      const current = this.tokens();
      if (current.length >= MAX_TOKENS || current.some((t) => t.toLowerCase() === value.toLowerCase())) continue;
      this.tokens.set([...current, value]);
      added.push(value);
    }
    if (added.length) this.announcer.announce(`Added ${added.join(', ')} to ${this.label()}`);
  }

  protected remove(token: string): void {
    this.tokens.set(this.tokens().filter((t) => t !== token));
    this.announcer.announce(`Removed ${token} from ${this.label()}`);
    this.field().nativeElement.focus();
  }
}
