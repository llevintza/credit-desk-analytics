import { ChangeDetectionStrategy, Component, DestroyRef, OnInit, computed, inject, signal } from '@angular/core';
import {
  forgetGitHubAccess,
  getCheckError,
  getGitHubAccess,
  githubAccessEnabled,
  startUrl,
  subscribeGitHubAccess,
  type GitHubAccess,
  type GitHubAccessState,
} from './github-access';
import { API_BASE_URL } from '../core/api-base';
import { repoConfig } from './repo-config';

const labels: Record<GitHubAccessState | 'unknown', string> = {
  unknown: 'View on GitHub',
  collaborator: 'View on GitHub',
  none: 'Request GitHub repo access',
  requested: 'GitHub access request pending',
  invited: 'Accept GitHub invitation',
};

const hints: Record<GitHubAccessState | 'unknown', string> = {
  unknown: 'The repo is private: GitHub checks your access first, then opens it or the access request form.',
  collaborator: '',
  none: 'Asks the owner to add your GitHub account as a collaborator. GitHub checks your access again first.',
  requested: 'Opens your access request on GitHub.',
  invited: 'Your request was granted. Accept the invitation GitHub emailed you.',
};

/**
 * One GitHub pill on the login page and in the shell (ADR-0035). With the check off it's a plain repo link;
 * with it on, the label comes from what GitHub last said about this visitor. Every label says "GitHub" so it
 * is never confused with the in-app "Request a demo account" flow (ADR-0029).
 */
@Component({
  selector: 'app-repo-badge',
  templateUrl: './repo-badge.html',
  styleUrl: './repo-badge.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class RepoBadge implements OnInit {
  private readonly destroyRef = inject(DestroyRef);
  private readonly apiBase = inject(API_BASE_URL);

  protected readonly repoUrl = repoConfig.repoUrl;
  protected readonly checked = githubAccessEnabled();
  private readonly access = signal<GitHubAccess | null>(getGitHubAccess());
  protected readonly error = signal<string | null>(getCheckError());

  protected readonly state = computed(() => this.access()?.access ?? 'unknown');
  /** Set by "Not @login?": the next check asks GitHub which account to use (GitHub re-approves silently otherwise). */
  private readonly switchingAccount = signal(false);
  protected readonly href = computed(() =>
    this.state() === 'collaborator'
      ? this.repoUrl
      : startUrl(this.apiBase, { selectAccount: this.switchingAccount() }),
  );
  protected readonly label = computed(() => labels[this.state()]);
  protected readonly hint = computed(() => this.error() ?? hints[this.state()]);
  protected readonly emphasis = computed(() => this.state() === 'none' || this.state() === 'invited');
  protected readonly login = computed(() => this.access()?.login ?? null);
  protected readonly repoName = computed(() => {
    try {
      return new URL(this.repoUrl).pathname.replace(/^\/+|\/+$/g, '') || this.repoUrl;
    } catch {
      return this.repoUrl;
    }
  });

  ngOnInit(): void {
    if (!this.repoUrl) return;
    const unsub = subscribeGitHubAccess(() => {
      this.access.set(getGitHubAccess());
      this.error.set(getCheckError());
    });
    this.destroyRef.onDestroy(unsub);
  }

  protected forget(): void {
    this.switchingAccount.set(true);
    forgetGitHubAccess();
  }
}
