import { HttpContextToken, HttpErrorResponse, HttpInterceptorFn } from '@angular/common/http';
import { inject } from '@angular/core';
import { TranslocoService } from '@jsverse/transloco';
import { catchError, throwError } from 'rxjs';
import { AuthService } from './auth.service';
import { ProblemDetails } from './models';
import { ToastService } from './toast.service';

/** Set on a request whose errors the caller displays itself (e.g. form validation). */
export const SILENT_ERRORS = new HttpContextToken<boolean>(() => false);

export function problemMessage(error: unknown): string {
  if (error instanceof HttpErrorResponse) {
    const body = error.error as ProblemDetails | string | null;
    if (body && typeof body === 'object' && (body.detail || body.title))
      return body.detail ?? body.title!;
    if (typeof body === 'string' && body.length > 0 && body.length < 300) return body;
    if (error.status === 0) return 'Server unreachable';
    return `${error.status} ${error.statusText}`;
  }
  return error instanceof Error ? error.message : String(error);
}

/** The stable `code` of a ProblemDetails error response, if the server sent one. */
export function problemCode(error: unknown): string | null {
  if (error instanceof HttpErrorResponse) {
    const body = error.error as ProblemDetails | string | null;
    if (body && typeof body === 'object' && typeof body.code === 'string') return body.code;
  }
  return null;
}

/**
 * Replaces the detail of a coded ProblemDetails with the translation of `errors.<code>`, so every caller of
 * problemMessage shows it in the user's language. Unknown codes keep the server's detail.
 */
export function translateProblem(error: unknown, transloco: TranslocoService): unknown {
  const code = problemCode(error);
  if (!code || !(error instanceof HttpErrorResponse)) return error;
  const key = 'errors.' + code;
  const text = transloco.translate(key);
  if (!text || text === key) return error;
  return new HttpErrorResponse({
    error: { ...(error.error as ProblemDetails), detail: text },
    headers: error.headers,
    status: error.status,
    statusText: error.statusText,
    url: error.url ?? undefined,
  });
}

export const httpErrorsInterceptor: HttpInterceptorFn = (req, next) => {
  const auth = inject(AuthService);
  const toasts = inject(ToastService);
  const transloco = inject(TranslocoService);
  return next(req).pipe(
    catchError((original: unknown) => {
      const error = translateProblem(original, transloco);
      if (
        error instanceof HttpErrorResponse &&
        error.status === 401 &&
        !req.url.startsWith('/bff/') &&
        !auth.standalone()
      ) {
        auth.login();
      } else if (!req.context.get(SILENT_ERRORS)) {
        toasts.error(problemMessage(error));
      }
      return throwError(() => error);
    }),
  );
};
