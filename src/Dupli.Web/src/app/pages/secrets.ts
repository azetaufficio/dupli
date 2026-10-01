import { HttpContext, httpResource } from '@angular/common/http';
import { Component, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { RouterLink } from '@angular/router';
import { TranslocoModule, TranslocoService } from '@jsverse/transloco';
import { ApiService } from '../core/api.service';
import { AuthService } from '../core/auth.service';
import { problemMessage, SILENT_ERRORS } from '../core/http-errors.interceptor';
import { Secret, SECRET_TYPES, SecretType, SecretUsage } from '../core/models';
import { ToastService } from '../core/toast.service';
import { ConfirmService } from '../shared/confirm';
import { DateTimePipe } from '../shared/format';

interface SecretForm {
  name: string;
  type: SecretType;
  accessKeyId: string;
  /** Write-only, always starts empty (even when editing): left blank, the stored value is unchanged. */
  value: string;
  skipVerification: boolean;
}

function emptySecretForm(): SecretForm {
  return { name: '', type: 'S3', accessKeyId: '', value: '', skipVerification: false };
}

@Component({
  selector: 'app-secrets',
  imports: [DateTimePipe, FormsModule, RouterLink, TranslocoModule],
  template: `
    <div class="page-header">
      <div>
        <h1>{{ 'secrets.title' | transloco }}</h1>
        <p class="muted">{{ 'secrets.subtitle' | transloco }}</p>
      </div>
    </div>

    @if (auth.isOwner()) {
      <section class="card">
        <h2>
          {{ (editingId() ? 'secrets.form.editTitle' : 'secrets.form.newTitle') | transloco }}
        </h2>
        <form class="form" (ngSubmit)="save()" #f="ngForm">
          <div class="form-row">
            <label class="field"
              >{{ 'secrets.form.name' | transloco }}
              <input name="name" [(ngModel)]="form.name" required
            /></label>
            <label class="field">
              {{ 'secrets.form.type' | transloco }}
              <select name="type" [(ngModel)]="form.type" [disabled]="!!editingId()">
                @for (t of types; track t) {
                  <option [value]="t">{{ 'secrets.type.' + t | transloco }}</option>
                }
              </select>
            </label>
            @if (form.type === 'S3') {
              <label class="field"
                >{{ 'secrets.form.accessKeyId' | transloco }}
                <input
                  name="accessKeyId"
                  [(ngModel)]="form.accessKeyId"
                  required
                  autocomplete="off"
              /></label>
            }
            <label class="field">
              {{
                (form.type === 'S3' ? 'secrets.form.secretAccessKey' : 'secrets.form.password')
                  | transloco
              }}
              <input
                type="password"
                name="value"
                [(ngModel)]="form.value"
                [required]="!editingId()"
                autocomplete="new-password"
              />
              <span class="hint">{{
                (editingId() ? 'secrets.form.valueHintEditing' : 'secrets.form.valueHintNew')
                  | transloco
              }}</span>
            </label>
          </div>
          @if (editingId() && form.type === 'S3') {
            <label class="check">
              <input type="checkbox" name="skipVerification" [(ngModel)]="form.skipVerification" />
              {{ 'secrets.form.skipVerification' | transloco }}
            </label>
          }
          @if (error()) {
            <div class="error-box">{{ error() }}</div>
          }
          <div class="toolbar">
            <button type="submit" class="btn primary" [disabled]="f.invalid || saving()">
              {{ (editingId() ? 'common.save' : 'secrets.form.create') | transloco }}
            </button>
            @if (editingId()) {
              <button type="button" class="btn" (click)="cancelEdit()">
                {{ 'common.cancel' | transloco }}
              </button>
            }
            <span class="muted">{{ 'secrets.form.notice' | transloco }}</span>
          </div>
        </form>
      </section>
    }

    <section class="card flush">
      @if ((secrets.value() ?? []).length === 0) {
        <div class="empty">{{ 'secrets.empty' | transloco }}</div>
      } @else {
        <div class="table-wrap">
          <table>
            <thead>
              <tr>
                <th>{{ 'secrets.table.name' | transloco }}</th>
                <th>{{ 'secrets.table.type' | transloco }}</th>
                <th>{{ 'secrets.table.accessKeyId' | transloco }}</th>
                <th>{{ 'secrets.table.usedBy' | transloco }}</th>
                <th>{{ 'secrets.table.updated' | transloco }}</th>
                <th></th>
              </tr>
            </thead>
            <tbody>
              @for (s of secrets.value() ?? []; track s.id) {
                <tr>
                  <td>{{ s.name }}</td>
                  <td>{{ 'secrets.type.' + s.type | transloco }}</td>
                  <td class="mono">{{ s.accessKeyId ?? '—' }}</td>
                  <td>
                    {{
                      'secrets.table.usage'
                        | transloco: { agents: s.agentCount, connections: s.connectionCount }
                    }}
                  </td>
                  <td class="nowrap">
                    {{ s.updatedAt | datetime }}
                    <span class="muted">{{ s.updatedBy }}</span>
                  </td>
                  <td class="num nowrap">
                    <button type="button" class="btn small" (click)="toggleUsage(s)">
                      {{ 'secrets.actions.usage' | transloco }}
                    </button>
                    @if (auth.isOwner()) {
                      <button type="button" class="btn small" (click)="edit(s)">
                        {{ 'common.edit' | transloco }}
                      </button>
                      <button type="button" class="btn small danger" (click)="remove(s)">
                        {{ 'common.delete' | transloco }}
                      </button>
                    }
                  </td>
                </tr>
                @if (usageOf() === s.id) {
                  <tr>
                    <td colspan="6">
                      @if (usage(); as u) {
                        @if (u.agents.length === 0 && u.connections.length === 0) {
                          <span class="muted">{{ 'secrets.usage.none' | transloco }}</span>
                        }
                        <ul>
                          @for (a of u.agents; track a.id) {
                            <li>
                              {{ 'secrets.usage.agent' | transloco }}
                              <a [routerLink]="['/agents', a.id]">{{ a.name }}</a>
                            </li>
                          }
                          @for (c of u.connections; track c.id) {
                            <li>
                              {{ 'secrets.usage.connection' | transloco }}
                              <a [routerLink]="['/agents', c.agentId]">{{ c.agentName }}</a>
                              / {{ c.name }}
                            </li>
                          }
                        </ul>
                      } @else {
                        <span class="muted">{{ 'common.loading' | transloco }}</span>
                      }
                    </td>
                  </tr>
                }
              }
            </tbody>
          </table>
        </div>
      }
    </section>
  `,
})
export class SecretsPage {
  protected readonly auth = inject(AuthService);
  private readonly api = inject(ApiService);
  private readonly toasts = inject(ToastService);
  private readonly confirm = inject(ConfirmService);
  private readonly transloco = inject(TranslocoService);

  protected readonly types = SECRET_TYPES;
  protected readonly secrets = httpResource<Secret[]>(() => '/api/admin/secrets');
  protected readonly saving = signal(false);
  protected readonly error = signal<string | null>(null);
  protected readonly editingId = signal<string | null>(null);
  protected form: SecretForm = emptySecretForm();

  protected readonly usageOf = signal<string | null>(null);
  protected readonly usage = signal<SecretUsage | null>(null);

  protected edit(s: Secret): void {
    this.editingId.set(s.id);
    this.error.set(null);
    this.form = {
      name: s.name,
      type: s.type,
      accessKeyId: s.accessKeyId ?? '',
      value: '',
      skipVerification: false,
    };
  }

  protected cancelEdit(): void {
    this.editingId.set(null);
    this.error.set(null);
    this.form = emptySecretForm();
  }

  protected save(): void {
    const id = this.editingId();
    const context = new HttpContext().set(SILENT_ERRORS, true);
    const accessKeyId = this.form.type === 'S3' ? this.form.accessKeyId.trim() : null;
    const call = id
      ? this.api.updateSecret(
          id,
          {
            name: this.form.name.trim(),
            accessKeyId,
            value: this.form.value || null,
            skipVerification: this.form.skipVerification,
          },
          context,
        )
      : this.api.createSecret(
          {
            name: this.form.name.trim(),
            type: this.form.type,
            accessKeyId,
            value: this.form.value,
          },
          context,
        );

    this.saving.set(true);
    this.error.set(null);
    call.subscribe({
      next: (secret) => {
        this.toasts.success(this.transloco.translate('secrets.saved', { name: secret.name }));
        this.saving.set(false);
        this.cancelEdit();
        this.secrets.reload();
        if (this.usageOf() === secret.id) this.loadUsage(secret.id);
      },
      error: (e) => {
        this.error.set(problemMessage(e));
        this.saving.set(false);
      },
    });
  }

  protected toggleUsage(s: Secret): void {
    if (this.usageOf() === s.id) {
      this.usageOf.set(null);
      return;
    }
    this.usageOf.set(s.id);
    this.loadUsage(s.id);
  }

  private loadUsage(id: string): void {
    this.usage.set(null);
    this.api.secretUsage(id).subscribe((u) => this.usage.set(u));
  }

  protected async remove(s: Secret): Promise<void> {
    const ok = await this.confirm.ask(
      this.transloco.translate('secrets.confirms.deleteTitle', { name: s.name }),
      this.transloco.translate('secrets.confirms.deleteBody'),
      { confirmLabel: this.transloco.translate('common.delete'), danger: true },
    );
    if (!ok) return;
    // A secret still in use answers 409 with the list of its users: shown by the global error toast.
    this.api.deleteSecret(s.id).subscribe(() => {
      this.toasts.success(this.transloco.translate('secrets.deleted', { name: s.name }));
      this.secrets.reload();
    });
  }
}
