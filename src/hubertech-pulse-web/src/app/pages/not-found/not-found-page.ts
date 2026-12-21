import { ChangeDetectionStrategy, Component } from '@angular/core';
import { RouterLink } from '@angular/router';

@Component({
  selector: 'app-not-found-page',
  imports: [RouterLink],
  template: `
    <div class="not-found">
      <h1 tabindex="-1">Page not found</h1>
      <p class="muted">The page you requested does not exist or has moved.</p>
      <a class="btn btn--primary" routerLink="/">Go to overview</a>
    </div>
  `,
  styles: `
    .not-found {
      display: grid;
      justify-items: start;
      gap: var(--space-3);
    }
  `,
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class NotFoundPage {}
