import { HttpErrorResponse, HttpEventType, HttpInterceptorFn } from '@angular/common/http';
import { filter, throwError, timeout } from 'rxjs';

export const REQUEST_TIMEOUT_MS = 20_000;

/**
 * Fails reads that never get an answer, so each panel shows its own error instead of loading forever.
 * Writes are exempt: crawls, syncs and imports legitimately run for minutes. So are the receiver stream
 * checks, which wait on a remote receiver with their own server-side time limit.
 */
export const requestTimeoutInterceptor: HttpInterceptorFn = (req, next) => {
  if (req.method !== 'GET' || req.url.includes('/stream/')) return next(req);
  return next(req).pipe(
    // Angular emits Sent immediately; it must not count as the first answer.
    filter((event) => event.type !== HttpEventType.Sent),
    timeout({
      first: REQUEST_TIMEOUT_MS,
      with: () =>
        throwError(
          () =>
            new HttpErrorResponse({
              status: 504,
              statusText: 'Timeout',
              url: req.urlWithParams,
              error: { detail: 'The server took too long to respond. Try again in a moment.' },
            }),
        ),
    }),
  );
};
