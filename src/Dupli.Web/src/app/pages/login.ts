import { Component, inject, input, OnInit, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Router, RouterLink } from '@angular/router';
import { TranslocoModule } from '@jsverse/transloco';
import { firstValueFrom } from 'rxjs';
import { AuthService, safeReturnUrl } from '../core/auth.service';
import { problemCode, problemMessage } from '../core/http-errors.interceptor';
import { LocalAuthService } from '../core/local-auth.service';

type Step = 'password' | 'totp';

/** Local mode sign-in: email and password, then the authenticator code (or a recovery code) when 2FA is on. */
@Component({
  selector: 'app-login',
  imports: [FormsModule, RouterLink, TranslocoModule],
  template: `
    <section class="card notice auth-card">
      <h1>{{ 'login.title' | transloco }}</h1>
      @if (done() === 'activated') {
        <p class="success-box">{{ 'login.done.activated' | transloco }}</p>
      } @else if (done() === 'reset') {
        <p class="success-box">{{ 'login.done.reset' | transloco }}</p>
      }

      @if (step() === 'password') {
        <form class="form" (ngSubmit)="submitPassword()" #f="ngForm">
          <label class="field"
            >{{ 'login.email' | transloco }}
            <input
              name="email"
              type="email"
              [(ngModel)]="emailValue"
              required
              autocomplete="username"
          /></label>
          <label class="field"
            >{{ 'login.password' | transloco }}
            <input
              name="password"
              type="password"
              [(ngModel)]="password"
              required
              autocomplete="current-password"
          /></label>
          @if (error()) {
            <div class="error-box">{{ error() }}</div>
          }
          <div class="toolbar">
            <button type="submit" class="btn primary" [disabled]="f.invalid || busy()">
              {{ 'login.signIn' | transloco }}
            </button>
            @if (auth.user()?.passwordResetAvailable) {
              <a routerLink="/forgot-password">{{ 'login.forgotPassword' | transloco }}</a>
            }
          </div>
        </form>
      } @else {
        <form class="form" (ngSubmit)="submitTotp()" #g="ngForm">
          <p class="muted">
            {{ (useRecovery() ? 'login.recoveryPrompt' : 'login.totpPrompt') | transloco }}
          </p>
          @if (useRecovery()) {
            <label class="field"
              >{{ 'login.recoveryCode' | transloco }}
              <input
                name="recovery"
                type="text"
                [(ngModel)]="recoveryCode"
                required
                autocomplete="off"
                autocapitalize="off"
                spellcheck="false"
            /></label>
          } @else {
            <label class="field"
              >{{ 'login.code' | transloco }}
              <input
                name="code"
                type="text"
                inputmode="numeric"
                [(ngModel)]="code"
                required
                autocomplete="one-time-code"
            /></label>
          }
          @if (error()) {
            <div class="error-box">{{ error() }}</div>
          }
          <div class="toolbar">
            <button type="submit" class="btn primary" [disabled]="g.invalid || busy()">
              {{ 'login.verify' | transloco }}
            </button>
            <button type="button" class="link" (click)="toggleRecovery()">
              {{ (useRecovery() ? 'login.useAuthenticator' : 'login.useRecovery') | transloco }}
            </button>
            <button type="button" class="link" (click)="restart()">
              {{ 'login.back' | transloco }}
            </button>
          </div>
        </form>
      }
    </section>
  `,
})
export class LoginPage implements OnInit {
  protected readonly auth = inject(AuthService);
  private readonly local = inject(LocalAuthService);
  private readonly router = inject(Router);

  readonly returnUrl = input<string>();
  readonly email = input<string>();
  readonly done = input<string>();

  protected readonly step = signal<Step>('password');
  protected readonly busy = signal(false);
  protected readonly error = signal<string | null>(null);
  protected readonly useRecovery = signal(false);
  protected emailValue = '';
  protected password = '';
  protected code = '';
  protected recoveryCode = '';

  ngOnInit(): void {
    const user = this.auth.user();
    if (user?.authenticated) {
      this.goTo();
    } else if (user?.mode === 'Local' && user.setupRequired) {
      void this.router.navigateByUrl('/setup');
    }
    this.emailValue = this.email() ?? '';
  }

  protected async submitPassword(): Promise<void> {
    this.busy.set(true);
    this.error.set(null);
    try {
      const res = await firstValueFrom(
        this.local.passwordLogin({ email: this.emailValue.trim(), password: this.password }),
      );
      this.password = '';
      if (res.totpRequired) this.step.set('totp');
      else this.goTo();
    } catch (e) {
      this.error.set(problemMessage(e));
    } finally {
      this.busy.set(false);
    }
  }

  protected async submitTotp(): Promise<void> {
    this.busy.set(true);
    this.error.set(null);
    try {
      await firstValueFrom(
        this.local.totpLogin(
          this.useRecovery()
            ? { recoveryCode: this.recoveryCode.trim() }
            : { code: this.code.replace(/\s+/g, '') },
        ),
      );
      this.goTo();
    } catch (e) {
      this.error.set(problemMessage(e));
      // The pending sign-in expired: start again from the password.
      if (problemCode(e) === 'mfa_expired') this.step.set('password');
      this.code = '';
      this.recoveryCode = '';
    } finally {
      this.busy.set(false);
    }
  }

  protected toggleRecovery(): void {
    this.useRecovery.set(!this.useRecovery());
    this.error.set(null);
  }

  protected restart(): void {
    this.step.set('password');
    this.useRecovery.set(false);
    this.error.set(null);
    this.code = '';
    this.recoveryCode = '';
  }

  /** Full page load: the antiforgery token and /bff/user must be re-read for the new session. */
  private goTo(): void {
    window.location.assign(safeReturnUrl(this.returnUrl()));
  }
}
