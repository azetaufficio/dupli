import { Component, inject, OnInit, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Router } from '@angular/router';
import { TranslocoModule } from '@jsverse/transloco';
import { firstValueFrom } from 'rxjs';
import { AuthService } from '../core/auth.service';
import { problemMessage } from '../core/http-errors.interceptor';
import { LocalAuthService } from '../core/local-auth.service';
import { PASSWORD_MAX_LENGTH, PASSWORD_MIN_LENGTH, passwordProblem } from '../core/password';

/** First-run wizard (Local mode): creates the first Owner. Closed by the server once any user exists. */
@Component({
  selector: 'app-setup',
  imports: [FormsModule, TranslocoModule],
  template: `
    <section class="card notice auth-card">
      <h1>{{ 'setup.title' | transloco }}</h1>
      <p class="muted">{{ 'setup.subtitle' | transloco }}</p>
      <form class="form" (ngSubmit)="submit()" #f="ngForm">
        <label class="field"
          >{{ 'setup.email' | transloco }}
          <input name="email" type="email" [(ngModel)]="email" required autocomplete="username"
        /></label>
        <label class="field"
          >{{ 'setup.displayName' | transloco }}
          <input name="displayName" type="text" [(ngModel)]="displayName" autocomplete="name"
        /></label>
        <label class="field"
          >{{ 'setup.password' | transloco }}
          <span class="hint">{{
            'setup.passwordHint' | transloco: { min: min, max: max }
          }}</span>
          <input
            name="password"
            type="password"
            [(ngModel)]="password"
            required
            autocomplete="new-password"
        /></label>
        <label class="field"
          >{{ 'setup.confirmPassword' | transloco }}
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
            {{ 'setup.submit' | transloco }}
          </button>
        </div>
      </form>
    </section>
  `,
})
export class SetupPage implements OnInit {
  private readonly auth = inject(AuthService);
  private readonly local = inject(LocalAuthService);
  private readonly router = inject(Router);

  protected readonly min = PASSWORD_MIN_LENGTH;
  protected readonly max = PASSWORD_MAX_LENGTH;
  protected readonly busy = signal(false);
  protected readonly error = signal<string | null>(null);
  protected email = '';
  protected displayName = '';
  protected password = '';
  protected confirm = '';

  async ngOnInit(): Promise<void> {
    const user = this.auth.user();
    if (user?.authenticated) {
      await this.router.navigateByUrl('/');
    } else if (user && !user.setupRequired) {
      await this.router.navigateByUrl('/login');
    }
  }

  /** Only after the user started typing: an empty form is not an error yet. */
  protected problem(): string | null {
    if (!this.password && !this.confirm) return null;
    const p = passwordProblem(this.password, this.confirm);
    return p === 'tooShort' ? 'too_short' : p === 'tooLong' ? 'too_long' : p;
  }

  protected async submit(): Promise<void> {
    this.busy.set(true);
    this.error.set(null);
    try {
      await firstValueFrom(
        this.local.setup({
          email: this.email.trim(),
          displayName: this.displayName.trim() || undefined,
          password: this.password,
        }),
      );
      // The Owner is signed in: reload so /bff/user and the antiforgery token reflect the new session.
      window.location.assign('/');
    } catch (e) {
      this.error.set(problemMessage(e));
      this.busy.set(false);
    }
  }
}
