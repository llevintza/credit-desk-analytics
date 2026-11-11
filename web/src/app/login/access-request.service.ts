import { HttpClient } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable, catchError, map, of } from 'rxjs';

/** What the request form sends to `POST /api/access-requests` (ADR-0029 §3, §4). */
export interface AccessRequest {
  email: string;
  name: string | null;
  purpose: string | null;
  /** The honeypot: a hidden input a person leaves empty. */
  website: string;
  /** When the form rendered (ISO 8601); the API drops a submit less than 3 s later, silently. */
  startedAt: string;
}

/**
 * The anonymous demo access request (ADR-0029, #539). Root-relative `/api/…` URLs, so the API-base interceptor sends
 * them to the configured API origin on the GitHub Pages build (ADR-0024).
 */
@Injectable({ providedIn: 'root' })
export class AccessRequestService {
  static readonly url = '/api/access-requests';
  private readonly http = inject(HttpClient);

  /**
   * Whether the feature is on (ADR-0029 §2): the static `GET` probe answers 204 when on and 404 when off. A 404, a
   * maintenance 503 or a network error all read as off, so the link stays hidden.
   */
  available(): Observable<boolean> {
    return this.http.get(AccessRequestService.url, { observe: 'response' }).pipe(
      map((r) => r.status === 204),
      catchError(() => of(false)),
    );
  }

  /** Always a 202 with the same body when accepted; the body says nothing about the address, and the form ignores it. */
  submit(request: AccessRequest): Observable<void> {
    return this.http.post(AccessRequestService.url, request).pipe(map(() => undefined));
  }
}
