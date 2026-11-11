import { HttpClient } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable, map } from 'rxjs';

export type AccessRequestStatus = 'pending' | 'approved' | 'rejected';

/** One demo access request as the admin API lists it (ADR-0029 §1, #540: `AccessRequestView`). */
export interface AccessRequestView {
  id: number;
  email: string;
  name: string | null;
  purpose: string | null;
  status: AccessRequestStatus;
  createdAt: string;
  decidedAt: string | null;
  decidedBy: string | null;
  accountId: string | null;
}

/**
 * The approval's answer (#540: `AccessRequestApproval`). `password` is present only in the response that created the
 * account (shown once, ADR-0029 D2 (i)); a repeated approval returns null.
 */
export interface AccessRequestApproval {
  request: AccessRequestView;
  expiresAt: string | null;
  portfolios: number[];
  password: string | null;
}

/** Active (unexpired, not disabled) demo accounts against `DEMO_ACCOUNTS_MAX` (ADR-0029 §5, added by #542). */
export interface DemoAccountSummary {
  active: number;
  max: number;
}

/**
 * The admin side of the demo access-request queue (ADR-0029 §1, #540). Admin only and read live: the API answers
 * `no-store`. Nothing here logs, caches or stores a response; the approval's password goes straight to the caller.
 */
@Injectable({ providedIn: 'root' })
export class AccessRequestAdminService {
  static readonly url = '/api/admin/access-requests';
  private readonly http = inject(HttpClient);

  /** Newest first, at most 500; `null` lists every status. */
  list(status: AccessRequestStatus | null): Observable<AccessRequestView[]> {
    const params: Record<string, string> = status ? { status } : {};
    return this.http.get<AccessRequestView[]>(AccessRequestAdminService.url, { params });
  }

  summary(): Observable<DemoAccountSummary> {
    return this.http.get<DemoAccountSummary>(`${AccessRequestAdminService.url}/summary`);
  }

  approve(id: number): Observable<AccessRequestApproval> {
    return this.http.post<AccessRequestApproval>(`${AccessRequestAdminService.url}/${id}/approve`, null);
  }

  reject(id: number): Observable<AccessRequestView> {
    return this.http.post<AccessRequestView>(`${AccessRequestAdminService.url}/${id}/reject`, null);
  }

  delete(id: number): Observable<void> {
    return this.http.delete(`${AccessRequestAdminService.url}/${id}`).pipe(map(() => undefined));
  }
}
