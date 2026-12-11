import { Component, inject, input, OnInit, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Router, RouterLink } from '@angular/router';
import { TranslocoModule, TranslocoService } from '@jsverse/transloco';
import { firstValueFrom } from 'rxjs';
import { problemCode, problemMessage } from '../core/http-errors.interceptor';
import { LocalAuthService } from '../core/local-auth.service';
import { TokenInfo } from '../core/models';
import { PASSWORD_MAX_LENGTH, PASSWORD_MIN_LENGTH, passwordProblem } from '../core/password';

/** Opened from an activation or password-reset link: the same one-time token page handles both. */
@Component({
  selector: 'app-activate',
  imports: [FormsModule, RouterLink, TranslocoModule],
  template: `
    <section class="card notice auth-card">
      @if (loading()) {
        <p class="muted">{{ 'common.loading' | transloco }}</p>
      } @else if (info(); as i) {
        <h1>
          {{ (i.purpose === 'activation' ? 'activate.titleActivation' : 'activate.titleReset') | transloco }}
        </h1>
        <p class="muted">
          {{ (i.purpose === 'activation' ? 'activate.subtitleActivation' : 'activate.subtitleReset') | transloco }}
        </p>
        <form class="form" (ngSubmit)="submit(i)" #f="ngForm">
          <label class="field"
            >{{ 'activate.email' | transloco }}
            <input
              name="email"
              type="email"
              [value]="i.email"
              readonly
              autocomplete="username"
          /></label>
          <label class="field"
            >{{ 'activate.password' | transloco }}
            <span class="hint">{{
              'activate.passwordHint' | transloco: { min: min, max: max }
            }}</span>
            <input
              name="password"
              type="password"
              [(ngModel)]="password"
              required
              autocomplete="new-password"
          /></label>
          <label class="field"
            >{{ 'activate.confirmPassword' | transloco }}
            <input
              name="confirm"
              type="password"
              [(ngModel)]="confirm"
              required
              autocomplete="new-password"
          /></label>
          @if (problem(); as p) {
            <div class="error-box">{{ 'errors.password_' + p | transloco }}</div>
          }
          @if (error()) {
            <div class="error-box">{{ error() }}</div>
          }
          <div class="toolbar">
            <button type="submit" class="btn primary" [disabled]="f.invalid || !!problem() || busy()">
              {{ (i.purpose === 'activation' ? 'activate.submitActivation' : 'activate.submitReset') | transloco }}
            </button>
          </div>
        </form>
      } @else {
        <h1>{{ 'activate.invalidTitle' | transloco }}</h1>
        <div class="error-box">{{ error() }}</div>
        <p><a routerLink="/login">{{ 'activate.backToSignIn' | transloco }}</a></p>
      }
    </section>
  `,
})
export class ActivatePage implements OnInit {
  private readonly local = inject(LocalAuthService);
  private readonly router = inject(Router);
  private readonly transloco = inject(TranslocoService);

  readonly token = input<string>();

  protected readonly min = PASSWORD_MIN_LENGTH;
  protected readonly max = PASSWORD_MAX_LENGTH;
  protected readonly loading = signal(true);
  protected readonly info = signal<TokenInfo | null>(null);
  protected readonly busy = signal(false);
  protected readonly error = signal<string | null>(null);
  protected password = '';
  protected confirm = '';

  async ngOnInit(): Promise<void> {
    try {
      const token = this.token();
      if (!token) throw new Error('missing token');
      this.info.set(await firstValueFrom(this.local.tokenInfo(token)));
    } catch (e) {
      // Unknown, expired, used or missing: the server says invalid_token; show that for a missing token too.
      this.error.set(problemCode(e) ? problemMessage(e) : this.transloco.translate('errors.invalid_token'));
    } finally {
      this.loading.set(false);
    }
  }

  protected problem(): string | null {
    if (!this.password && !this.confirm) return null;
    const p = passwordProblem(this.password, this.confirm);
    return p === 'tooShort' ? 'too_short' : p === 'tooLong' ? 'too_long' : p;
  }

  protected async submit(info: TokenInfo): Promise<void> {
    this.busy.set(true);
    this.error.set(null);
    try {
      await firstValueFrom(
        this.local.redeemToken({ token: this.token()!, password: this.password }),
      );
      await this.router.navigate(['/login'], {
        queryParams: {
          email: info.email,
          done: info.purpose === 'activation' ? 'activated' : 'reset',
        },
      });
    } catch (e) {
      this.error.set(problemMessage(e));
      this.busy.set(false);
    }
  }
}
