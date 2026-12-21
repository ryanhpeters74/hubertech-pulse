import { HttpErrorResponse } from '@angular/common/http';

/** User-facing message for a failed API call (ProblemDetails, validation errors, network and rate-limit failures). */
export function errorMessage(error: unknown, fallback = 'Something went wrong.'): string {
  if (error instanceof HttpErrorResponse) {
    if (error.status === 0) return 'The API could not be reached.';
    if (error.status === 429) return 'Too many requests. Wait a moment and try again.';
    const body = error.error as { detail?: string; title?: string; errors?: Record<string, string[]> } | null;
    const fieldMessages = body?.errors ? Object.values(body.errors).flat() : [];
    if (fieldMessages.length) return fieldMessages.join(' ');
    return body?.detail || body?.title || fallback;
  }
  return fallback;
}

/** Field-level validation messages keyed by the API's camelCase field names. */
export function fieldErrors(error: unknown): Record<string, string> {
  if (error instanceof HttpErrorResponse && error.status === 400) {
    const errors = (error.error as { errors?: Record<string, string[]> } | null)?.errors ?? {};
    return Object.fromEntries(Object.entries(errors).map(([key, messages]) => [key, messages.join(' ')]));
  }
  return {};
}
