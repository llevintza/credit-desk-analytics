import { HttpErrorResponse } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, DestroyRef, ElementRef, computed, effect, inject, signal, viewChild } from '@angular/core';
import { takeUntilDestroyed, toObservable, toSignal } from '@angular/core/rxjs-interop';
import { Observable, catchError, map, of, startWith, switchMap } from 'rxjs';
import {
  AccessRequestAdminService, AccessRequestApproval, AccessRequestStatus, AccessRequestView, DemoAccountSummary,
} from './access-request-admin.service';

export type Filter = AccessRequestStatus | 'all';
export type Action = 'approve' | 'reject' | 'delete';

export const filters: readonly { value: Filter; label: string }[] = [
  { value: 'pending', label: 'Pending' },
  { value: 'approved', label: 'Approved' },
  { value: 'rejected', label: 'Rejected' },
  { value: 'all', label: 'All' },
];

/** Archie's note on #627: deleting an approved request leaves its account; the CLI removes it. */
export const ACCOUNT_STAYS_HINT = 'Its demo account stays: remove it with Desk.UserAdmin if that is wanted too.';

type ListState =
  | { kind: 'loading' }
  | { kind: 'ready'; rows: AccessRequestView[] }
  | { kind: 'off' }
  | { kind: 'forbidden' }
  | { kind: 'error' };

/** The one-time panel. It lives only while the panel is open; closing it drops the secret (ADR-0029 D2 (i)). */
interface Issued { email: string; secret: string; expiresAt: string | null; }

interface Notice { tone: 'ok' | 'bad'; text: string }

/** "2026-11-11 14:05 UTC" from an ISO timestamp; null shows as a dash. */
export function whenText(at: string | null): string {
  return at === null ? '—' : `${new Date(at).toISOString().slice(0, 16).replace('T', ' ')} UTC`;
}

/** What an action's failure tells the admin: the API's problem title and detail for a 409, a plain sentence otherwise. */
export function explain(e: unknown): string {
  if (!(e instanceof HttpErrorResponse)) return 'Could not reach the server. Try again.';
  const problem = (e.error ?? null) as { title?: unknown; detail?: unknown } | null;
  const title = typeof problem?.title === 'string' ? problem.title : null;
  const detail = typeof problem?.detail === 'string' ? problem.detail : null;
  switch (e.status) {
    case 409: return [title, detail].filter(Boolean).join(': ') || 'The request changed meanwhile. Reload and try again.';
    case 403: return 'Only an admin can do this. Sign in again as an admin.';
    case 404: return 'That request no longer exists. The list has been reloaded.';
    default: return 'Could not reach the server. Try again.';
  }
}

/**
 * Admin "Access requests" (ADR-0029 §1, #541): the demo access-request queue with Approve, Reject and Delete, each
 * confirmed in an in-page dialog. Approve shows the generated password once, with Copy; closing the panel drops it.
 * A new filter or a reload supersedes the list request in flight (`switchMap`).
 */
@Component({
  selector: 'app-access-requests',
  templateUrl: './access-requests.html',
  styleUrl: './access-requests.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class AccessRequestsPage {
  private readonly api = inject(AccessRequestAdminService);
  private readonly destroyRef = inject(DestroyRef);

  protected readonly filters = filters;
  protected readonly whenText = whenText;
  protected readonly accountStaysHint = ACCOUNT_STAYS_HINT;

  protected readonly filter = signal<Filter>('pending');
  private readonly reloads = signal(0);

  /** The action waiting for confirmation; null = no dialog. */
  protected readonly confirming = signal<{ action: Action; request: AccessRequestView } | null>(null);
  protected readonly busy = signal(false);
  protected readonly notice = signal<Notice | null>(null);
  /** Shown once: set only while the panel is open, cleared on close and on destroy, never logged or stored. */
  protected readonly issued = signal<Issued | null>(null);
  protected readonly copied = signal<'idle' | 'done' | 'failed'>('idle');

  protected readonly state = toSignal(
    toObservable(computed(() => ({ filter: this.filter(), reload: this.reloads() }))).pipe(
      switchMap(({ filter }) => this.api.list(filter === 'all' ? null : filter).pipe(
        map((rows): ListState => ({ kind: 'ready', rows })),
        catchError((e: unknown) => of(AccessRequestsPage.failed(e))),
        startWith<ListState>({ kind: 'loading' }),
      )),
    ),
    { initialValue: { kind: 'loading' } as ListState },
  );

  /** Active demo accounts against the cap; null until it loads, or when the API can't answer it. */
  protected readonly summary = toSignal(
    toObservable(this.reloads).pipe(
      switchMap(() => this.api.summary().pipe(
        map((s): DemoAccountSummary | null => s),
        catchError(() => of(null)),
      )),
    ),
    { initialValue: null },
  );

  protected readonly rows = computed(() => {
    const s = this.state();
    return s.kind === 'ready' ? s.rows : [];
  });

  protected readonly atCap = computed(() => {
    const s = this.summary();
    return s !== null && s.active >= s.max;
  });

  /** The safe button of whichever dialog is open (Cancel, or Done on the panel): it takes the focus. */
  private readonly first = viewChild<ElementRef<HTMLButtonElement>>('first');

  constructor() {
    this.destroyRef.onDestroy(() => this.issued.set(null));
    effect(() => this.first()?.nativeElement.focus());
  }

  private static failed(e: unknown): ListState {
    if (e instanceof HttpErrorResponse && e.status === 404) return { kind: 'off' };
    if (e instanceof HttpErrorResponse && e.status === 403) return { kind: 'forbidden' };
    return { kind: 'error' };
  }

  protected setFilter(value: Filter): void {
    this.filter.set(value);
  }

  protected reload(): void {
    this.reloads.update((n) => n + 1);
  }

  protected ask(action: Action, request: AccessRequestView): void {
    this.notice.set(null);
    this.confirming.set({ action, request });
  }

  protected cancel(): void {
    if (!this.busy()) this.confirming.set(null);
  }

  protected confirm(): void {
    const pending = this.confirming();
    if (pending === null || this.busy()) return;
    const { action, request } = pending;
    this.busy.set(true);
    let call: Observable<Notice | null>;
    if (action === 'approve') {
      call = this.api.approve(request.id).pipe(map((a) => this.approved(a)));
    } else if (action === 'reject') {
      call = this.api.reject(request.id).pipe(map((): Notice => ({ tone: 'ok', text: `Rejected the request from ${request.email}.` })));
    } else {
      const hint = request.status === 'approved' ? ` ${ACCOUNT_STAYS_HINT}` : '';
      call = this.api.delete(request.id).pipe(map((): Notice => ({ tone: 'ok', text: `Deleted the request from ${request.email}.${hint}` })));
    }
    call.pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
      next: (notice) => this.settle(notice),
      error: (e: unknown) => this.settle({ tone: 'bad', text: explain(e) }),
    });
  }

  /** The generated secret goes into the panel and nowhere else: no log, no storage, no notice text. */
  private approved(a: AccessRequestApproval): Notice | null {
    const { password: secret, request, expiresAt } = a;
    if (!secret) {
      return { tone: 'ok', text: `${request.email} was already approved. Its password was shown once; reset it with Desk.UserAdmin if needed.` };
    }
    this.copied.set('idle');
    this.issued.set({ email: request.email, secret, expiresAt });
    return null;
  }

  private settle(notice: Notice | null): void {
    this.busy.set(false);
    this.confirming.set(null);
    this.notice.set(notice);
    this.reload();
  }

  protected copy(): void {
    const secret = this.issued()?.secret;
    const clipboard = typeof navigator === 'undefined' ? undefined : navigator.clipboard;
    if (!secret || !clipboard) {
      this.copied.set('failed');
      return;
    }
    clipboard.writeText(secret).then(
      () => this.copied.set('done'),
      () => this.copied.set('failed'),
    );
  }

  /** Closing drops the secret from memory: this signal held the only reference. */
  protected closePanel(): void {
    this.issued.set(null);
    this.copied.set('idle');
  }

  protected onDialogKey(event: KeyboardEvent): void {
    if (event.key !== 'Escape') return;
    event.preventDefault();
    if (this.issued()) this.closePanel();
    else this.cancel();
  }
}
