import { HttpClient, HttpContext } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable } from 'rxjs';
import { SILENT_ERRORS } from './http-errors.interceptor';
import {
  PasswordLoginRequest,
  PasswordLoginResponse,
  SetupRequest,
  SetupStatus,
  TokenInfo,
  TokenRedeemRequest,
  TotpLoginRequest,
} from './models';

/**
 * Anonymous Local mode endpoints (/bff). Errors are shown by the pages themselves (SILENT_ERRORS): a 401 here
 * means "wrong credentials", not "session expired".
 */
@Injectable({ providedIn: 'root' })
export class LocalAuthService {
  private readonly http = inject(HttpClient);
  private readonly options = { context: new HttpContext().set(SILENT_ERRORS, true) };

  setupStatus(): Observable<SetupStatus> {
    return this.http.get<SetupStatus>('/bff/setup', this.options);
  }

  setup(request: SetupRequest): Observable<void> {
    return this.http.post<void>('/bff/setup', request, this.options);
  }

  passwordLogin(request: PasswordLoginRequest): Observable<PasswordLoginResponse> {
    return this.http.post<PasswordLoginResponse>('/bff/login/password', request, this.options);
  }

  totpLogin(request: TotpLoginRequest): Observable<void> {
    return this.http.post<void>('/bff/login/totp', request, this.options);
  }

  tokenInfo(token: string): Observable<TokenInfo> {
    return this.http.get<TokenInfo>(`/bff/token/${encodeURIComponent(token)}`, this.options);
  }

  redeemToken(request: TokenRedeemRequest): Observable<void> {
    return this.http.post<void>('/bff/token', request, this.options);
  }

  forgotPassword(email: string): Observable<void> {
    return this.http.post<void>('/bff/forgot-password', { email }, this.options);
  }
}
