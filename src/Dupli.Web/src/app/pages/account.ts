import { HttpContext } from '@angular/common/http';
import { Component, inject, OnInit, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { TranslocoModule, TranslocoService } from '@jsverse/transloco';
import { ApiService } from '../core/api.service';
import { problemMessage, SILENT_ERRORS } from '../core/http-errors.interceptor';
import { TotpEnrollment, TotpStatus } from '../core/models';
import { PASSWORD_MAX_LENGTH, PASSWORD_MIN_LENGTH, passwordProblem } from '../core/password';
import { ToastService } from '../core/toast.service';

type PasswordAction = 'disable' | 'regenerate';

/** Local mode: the signed-in operator's own password and two-factor authentication (TOTP). */
@Component({
  selector: 'app-account',
  imports: [FormsModule, TranslocoModule],
  template: `
    <div class="page-header">
      <div>
        <h1>{{ 'account.title' | transloco }}</h1>
        <p class="muted">{{ 'account.subtitle' | transloco }}</p>
      </div>
    </div>

    <section class="card">
      <h2>{{ 'account.password.title' | transloco }}</h2>
      <form class="form" (ngSubmit)="changePassword()" #pf="ngForm">
        <label class="field"
          >{{ 'account.password.current' | transloco }}
          <input
            name="current"
            type="password"
            [(ngModel)]="currentPassword"
            required
            autocomplete="current-password"
        /></label>
        <div class="form-row">
          <label class="field"
            >{{ 'account.password.new' | transloco }}
            <span class="hint">{{
              'account.password.hint' | transloco: { min: min, max: max }
            }}</span>
            <input
              name="new"
              type="password"
              [(ngModel)]="newPassword"
              required
              autocomplete="new-password"
          /></label>
          <label class="field"
            >{{ 'account.password.confirm' | transloco }}
            <input
              name="confirm"
              type="password"
              [(ngModel)]="confirmPassword"
              required
              autocomplete="new-password"
          /></label>
        </div>
        @if (newProblem(); as p) {
          <div class="error-box">{{ 'errors.password_' + p | transloco }}</div>
        }
        @if (passwordError()) {
          <div class="error-box">{{ passwordError() }}</div>
        }
        <div class="toolbar">
          <button
            type="submit"
            class="btn primary"
            [disabled]="pf.invalid || !!newProblem() || passwordBusy()"
          >
            {{ 'account.password.submit' | transloco }}
          </button>
        </div>
      </form>
    </section>

    <section class="card">
      <h2>{{ 'account.totp.title' | transloco }}</h2>
      <p class="muted">{{ 'account.totp.description' | transloco }}</p>

      @if (recoveryCodes(); as codes) {
        <div class="form">
          <div class="success-box">{{ 'account.totp.codesSaved' | transloco }}</div>
          <div class="secret-box">
            <strong>{{ 'account.totp.recoveryTitle' | transloco }}</strong>
            <p class="muted">{{ 'account.totp.recoveryWarning' | transloco }}</p>
            <code class="recovery-codes">{{ codes.join('\\n') }}</code>
            <div class="toolbar">
              <button type="button" class="btn small" (click)="copyCodes(codes)">
                {{ 'account.totp.copy' | transloco }}
              </button>
              <button type="button" class="btn small" (click)="downloadCodes(codes)">
                {{ 'account.totp.download' | transloco }}
              </button>
              <button type="button" class="btn small primary" (click)="recoveryCodes.set(null)">
                {{ 'account.totp.done' | transloco }}
              </button>
            </div>
          </div>
        </div>
      } @else if (enrollment(); as e) {
        <form class="form" (ngSubmit)="confirmEnrollment()" #tf="ngForm">
          <p>{{ 'account.totp.scan' | transloco }}</p>
          @if (qr()) {
            <img
              class="qr"
              [src]="qr()"
              width="200"
              height="200"
              [alt]="'account.totp.qrAlt' | transloco"
            />
          }
          <div class="secret-box">
            <span class="muted">{{ 'account.totp.manualEntry' | transloco }}</span>
            <code>{{ e.secret }}</code>
          </div>
          <label class="field"
            >{{ 'account.totp.code' | transloco }}
            <input
              name="code"
              type="text"
              inputmode="numeric"
              [(ngModel)]="code"
              required
              autocomplete="one-time-code"
          /></label>
          @if (totpError()) {
            <div class="error-box">{{ totpError() }}</div>
          }
          <div class="toolbar">
            <button type="submit" class="btn primary" [disabled]="tf.invalid || totpBusy()">
              {{ 'account.totp.confirm' | transloco }}
            </button>
            <button type="button" class="btn" (click)="cancelEnrollment()">
              {{ 'common.cancel' | transloco }}
            </button>
          </div>
        </form>
      } @else if (status(); as s) {
        <p>
          <strong>{{
            (s.enabled ? 'account.totp.statusEnabled' : 'account.totp.statusDisabled') | transloco
          }}</strong>
          @if (s.enabled) {
            <span class="muted">
              ·
              {{ 'account.totp.codesLeft' | transloco: { count: s.recoveryCodesLeft } }}</span
            >
          }
        </p>
        @if (action(); as a) {
          <form class="form" (ngSubmit)="runAction(a)" #af="ngForm">
            <label class="field"
              >{{ 'account.totp.passwordPrompt' | transloco }}
              <input
                name="actionPassword"
                type="password"
                [(ngModel)]="actionPassword"
                required
                autocomplete="current-password"
            /></label>
            @if (totpError()) {
              <div class="error-box">{{ totpError() }}</div>
            }
            <div class="toolbar">
              <button
                type="submit"
                class="btn"
                [class.danger]="a === 'disable'"
                [class.primary]="a === 'regenerate'"
                [disabled]="af.invalid || totpBusy()"
              >
                {{
                  (a === 'disable' ? 'account.totp.disable' : 'account.totp.regenerate') | transloco
                }}
              </button>
              <button type="button" class="btn" (click)="setAction(null)">
                {{ 'common.cancel' | transloco }}
              </button>
            </div>
          </form>
        } @else if (s.enabled) {
          <div class="toolbar">
            <button type="button" class="btn" (click)="setAction('regenerate')">
              {{ 'account.totp.regenerate' | transloco }}
            </button>
            <button type="button" class="btn danger" (click)="setAction('disable')">
              {{ 'account.totp.disable' | transloco }}
            </button>
          </div>
        } @else {
          @if (totpError()) {
            <div class="error-box">{{ totpError() }}</div>
          }
          <div class="toolbar">
            <button type="button" class="btn primary" [disabled]="totpBusy()" (click)="enroll()">
              {{ 'account.totp.enable' | transloco }}
            </button>
          </div>
        }
      } @else {
        <p class="muted">{{ 'common.loading' | transloco }}</p>
      }
    </section>
  `,
})
export class AccountPage implements OnInit {
  private readonly api = inject(ApiService);
  private readonly toasts = inject(ToastService);
  private readonly transloco = inject(TranslocoService);
  private readonly silent = new HttpContext().set(SILENT_ERRORS, true);

  protected readonly min = PASSWORD_MIN_LENGTH;
  protected readonly max = PASSWORD_MAX_LENGTH;

  protected readonly passwordBusy = signal(false);
  protected readonly passwordError = signal<string | null>(null);
  protected currentPassword = '';
  protected newPassword = '';
  protected confirmPassword = '';

  protected readonly status = signal<TotpStatus | null>(null);
  protected readonly enrollment = signal<TotpEnrollment | null>(null);
  protected readonly qr = signal<string | null>(null);
  protected readonly recoveryCodes = signal<string[] | null>(null);
  protected readonly action = signal<PasswordAction | null>(null);
  protected readonly totpBusy = signal(false);
  protected readonly totpError = signal<string | null>(null);
  protected code = '';
  protected actionPassword = '';

  ngOnInit(): void {
    this.loadStatus();
  }

  protected newProblem(): string | null {
    if (!this.newPassword && !this.confirmPassword) return null;
    const p = passwordProblem(this.newPassword, this.confirmPassword);
    return p === 'tooShort' ? 'too_short' : p === 'tooLong' ? 'too_long' : p;
  }

  protected changePassword(): void {
    this.passwordBusy.set(true);
    this.passwordError.set(null);
    this.api
      .changeMyPassword(
        { currentPassword: this.currentPassword, newPassword: this.newPassword },
        this.silent,
      )
      .subscribe({
        next: () => {
          this.currentPassword = this.newPassword = this.confirmPassword = '';
          this.passwordBusy.set(false);
          this.toasts.success(this.transloco.translate('account.password.changed'));
        },
        error: (e) => {
          this.passwordError.set(problemMessage(e));
          this.passwordBusy.set(false);
        },
      });
  }

  protected enroll(): void {
    this.totpBusy.set(true);
    this.totpError.set(null);
    this.api.enrollMyTotp().subscribe({
      next: async (enrollment) => {
        // Rendered locally to a data: URL (the CSP allows img-src data:, no external service involved).
        const { toDataURL } = await import('qrcode');
        this.qr.set(await toDataURL(enrollment.otpauthUri, { width: 200, margin: 1 }));
        this.code = '';
        this.enrollment.set(enrollment);
        this.totpBusy.set(false);
      },
      error: () => this.totpBusy.set(false),
    });
  }

  protected cancelEnrollment(): void {
    this.enrollment.set(null);
    this.qr.set(null);
    this.totpError.set(null);
  }

  protected confirmEnrollment(): void {
    this.totpBusy.set(true);
    this.totpError.set(null);
    this.api.confirmMyTotp(this.code.replace(/\s+/g, ''), this.silent).subscribe({
      next: (r) => {
        this.code = '';
        this.enrollment.set(null);
        this.qr.set(null);
        this.recoveryCodes.set(r.recoveryCodes);
        this.totpBusy.set(false);
        this.loadStatus();
      },
      error: (e) => {
        this.totpError.set(problemMessage(e));
        this.totpBusy.set(false);
      },
    });
  }

  protected setAction(action: PasswordAction | null): void {
    this.action.set(action);
    this.actionPassword = '';
    this.totpError.set(null);
  }

  protected runAction(action: PasswordAction): void {
    this.totpBusy.set(true);
    this.totpError.set(null);
    const password = this.actionPassword;
    if (action === 'disable') {
      this.api.disableMyTotp(password, this.silent).subscribe({
        next: () => {
          this.finishAction();
          this.toasts.success(this.transloco.translate('account.totp.disabled'));
        },
        error: (e) => this.failAction(e),
      });
    } else {
      this.api.regenerateMyRecoveryCodes(password, this.silent).subscribe({
        next: (r) => {
          this.finishAction();
          this.recoveryCodes.set(r.recoveryCodes);
        },
        error: (e) => this.failAction(e),
      });
    }
  }

  protected async copyCodes(codes: string[]): Promise<void> {
    await navigator.clipboard.writeText(codes.join('\n'));
    this.toasts.success(this.transloco.translate('account.totp.copied'));
  }

  protected downloadCodes(codes: string[]): void {
    const blob = new Blob([codes.join('\n') + '\n'], { type: 'text/plain' });
    const url = URL.createObjectURL(blob);
    const a = document.createElement('a');
    a.href = url;
    a.download = 'dupli-recovery-codes.txt';
    a.click();
    URL.revokeObjectURL(url);
  }

  private finishAction(): void {
    this.totpBusy.set(false);
    this.setAction(null);
    this.loadStatus();
  }

  private failAction(e: unknown): void {
    this.totpError.set(problemMessage(e));
    this.totpBusy.set(false);
  }

  private loadStatus(): void {
    this.api.myTotp().subscribe((s) => this.status.set(s));
  }
}
