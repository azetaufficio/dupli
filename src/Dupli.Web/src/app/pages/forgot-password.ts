import { Component, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { RouterLink } from '@angular/router';
import { TranslocoModule } from '@jsverse/transloco';
import { firstValueFrom } from 'rxjs';
import { problemMessage } from '../core/http-errors.interceptor';
import { LocalAuthService } from '../core/local-auth.service';

/** Self-service reset request. The answer never reveals whether the account exists. */
@Component({
  selector: 'app-forgot-password',
  imports: [FormsModule, RouterLink, TranslocoModule],
  template: `
    <section class="card notice auth-card">
      <h1>{{ 'forgotPassword.title' | transloco }}</h1>
      @if (sent()) {
        <p class="success-box">{{ 'forgotPassword.sent' | transloco }}</p>
      } @else {
        <p class="muted">{{ 'forgotPassword.subtitle' | transloco }}</p>
        <form class="form" (ngSubmit)="submit()" #f="ngForm">
          <label class="field"
            >{{ 'forgotPassword.email' | transloco }}
            <input name="email" type="email" [(ngModel)]="email" required autocomplete="username"
          /></label>
          @if (error()) {
            <div class="error-box">{{ error() }}</div>
          }
          <div class="toolbar">
            <button type="submit" class="btn primary" [disabled]="f.invalid || busy()">
              {{ 'forgotPassword.submit' | transloco }}
            </button>
          </div>
        </form>
      }
      <p><a routerLink="/login">{{ 'forgotPassword.backToSignIn' | transloco }}</a></p>
    </section>
  `,
})
export class ForgotPasswordPage {
  private readonly local = inject(LocalAuthService);

  protected readonly busy = signal(false);
  protected readonly sent = signal(false);
  protected readonly error = signal<string | null>(null);
  protected email = '';

  protected async submit(): Promise<void> {
    this.busy.set(true);
    this.error.set(null);
    try {
      await firstValueFrom(this.local.forgotPassword(this.email.trim()));
      this.sent.set(true);
    } catch (e) {
      // Only transport-level problems (e.g. rate limit) get here: the server always answers 204.
      this.error.set(problemMessage(e));
    } finally {
      this.busy.set(false);
    }
  }
}
