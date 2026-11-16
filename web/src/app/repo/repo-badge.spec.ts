import { ComponentFixture, TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import {
  consumeCallbackFragment,
  forgetGitHubAccess,
  resetGitHubAccessForTests,
  setGitHubAccess,
} from './github-access';
import { RepoBadge } from './repo-badge';
import { repoConfig } from './repo-config';

const original = { ...repoConfig };

describe('RepoBadge (ADR-0035)', () => {
  let fixture: ComponentFixture<RepoBadge>;

  beforeEach(async () => {
    Object.assign(repoConfig, {
      repoUrl: 'https://github.com/labs/private-repo',
      repoAccessRequestUrl: 'https://github.com/me/intake/issues/new?template=access-request.yml',
      githubAccessEnabled: false,
    });
    resetGitHubAccessForTests();
    localStorage.clear();
    await TestBed.configureTestingModule({ imports: [RepoBadge] }).compileComponents();
    fixture = TestBed.createComponent(RepoBadge);
  });

  afterEach(() => {
    Object.assign(repoConfig, original);
    resetGitHubAccessForTests();
    localStorage.clear();
    vi.restoreAllMocks();
  });

  it('renders a plain View on GitHub link when the check is off', () => {
    fixture.detectChanges();
    const link = fixture.nativeElement.querySelector(
      '[data-testid="repo-badge"]',
    ) as HTMLAnchorElement;
    expect(link.textContent).toContain('View on GitHub');
    expect(link.href).toBe('https://github.com/labs/private-repo');
    expect(fixture.nativeElement.textContent).not.toContain('Request GitHub repo access');
  });

  it('renders nothing when the repo URL is empty', () => {
    repoConfig.repoUrl = '';
    fixture = TestBed.createComponent(RepoBadge);
    fixture.detectChanges();
    expect(fixture.nativeElement.querySelector('[data-testid="repo-badge"]')).toBeNull();
  });

  it('labels none as Request GitHub repo access when the check is on', () => {
    repoConfig.githubAccessEnabled = true;
    setGitHubAccess({
      login: 'ada',
      access: 'none',
      expiresAt: Date.now() + 60_000,
    });
    fixture = TestBed.createComponent(RepoBadge);
    fixture.detectChanges();
    const link = fixture.nativeElement.querySelector(
      '[data-testid="repo-badge"]',
    ) as HTMLAnchorElement;
    expect(link.textContent).toContain('Request GitHub repo access');
    expect(link.href).toContain('/api/repo-access/github/start?return=');
    expect(link.className).toContain('repo-badge__button--emphasis');
    expect(fixture.nativeElement.textContent).toContain('Not @ada?');
    expect(fixture.nativeElement.querySelector('#repo-badge-hint')?.textContent).toContain(
      'collaborator',
    );
  });

  it('sends a remembered collaborator straight to the repo', () => {
    repoConfig.githubAccessEnabled = true;
    setGitHubAccess({
      login: 'ada',
      access: 'collaborator',
      expiresAt: Date.now() + 60_000,
    });
    fixture = TestBed.createComponent(RepoBadge);
    fixture.detectChanges();
    const link = fixture.nativeElement.querySelector(
      '[data-testid="repo-badge"]',
    ) as HTMLAnchorElement;
    expect(link.textContent).toContain('View on GitHub');
    expect(link.href).toBe('https://github.com/labs/private-repo');
  });

  it.each([
    ['requested', 'GitHub access request pending', 'Opens your access request on GitHub.', false],
    ['invited', 'Accept GitHub invitation', 'Accept the invitation GitHub emailed you.', true],
  ] as const)('labels %s correctly', (access, label, hint, emphasis) => {
    repoConfig.githubAccessEnabled = true;
    setGitHubAccess({ login: 'ada', access, issue: 7, expiresAt: Date.now() + 60_000 });
    fixture = TestBed.createComponent(RepoBadge);
    fixture.detectChanges();
    const link = fixture.nativeElement.querySelector(
      '[data-testid="repo-badge"]',
    ) as HTMLAnchorElement;
    expect(link.textContent).toContain(label);
    expect(link.className.includes('repo-badge__button--emphasis')).toBe(emphasis);
    expect(fixture.nativeElement.querySelector('#repo-badge-hint')?.textContent).toContain(hint);
  });

  it('falls back to the raw URL when it is not absolute', () => {
    repoConfig.repoUrl = 'not-a-url';
    fixture = TestBed.createComponent(RepoBadge);
    fixture.detectChanges();
    const link = fixture.nativeElement.querySelector(
      '[data-testid="repo-badge"]',
    ) as HTMLAnchorElement;
    expect(link.getAttribute('aria-label')).toContain('not-a-url');
  });

  it('falls back to the host URL when the path is only slashes', () => {
    repoConfig.repoUrl = 'https://github.com/';
    fixture = TestBed.createComponent(RepoBadge);
    fixture.detectChanges();
    const link = fixture.nativeElement.querySelector(
      '[data-testid="repo-badge"]',
    ) as HTMLAnchorElement;
    expect(link.getAttribute('aria-label')).toContain('https://github.com/');
  });

  it('forget clears the remembered login from the badge', () => {
    repoConfig.githubAccessEnabled = true;
    setGitHubAccess({ login: 'ada', access: 'none', expiresAt: Date.now() + 60_000 });
    fixture = TestBed.createComponent(RepoBadge);
    fixture.detectChanges();
    const forget = fixture.nativeElement.querySelector(
      '[data-testid="repo-badge-forget"]',
    ) as HTMLButtonElement;
    forget.click();
    fixture.detectChanges();
    expect(fixture.nativeElement.querySelector('[data-testid="repo-badge-forget"]')).toBeNull();
    // The next check asks GitHub which account to use instead of re-approving the same one.
    expect(
      (fixture.nativeElement.querySelector('[data-testid="repo-badge"]') as HTMLAnchorElement).href,
    ).toContain('&account=select');
    expect(
      fixture.nativeElement.querySelector('[data-testid="repo-badge"]')?.textContent,
    ).toContain('View on GitHub');
  });

  it('marks the hint as status when a check error is present', () => {
    repoConfig.githubAccessEnabled = true;
    consumeCallbackFragment(
      { hash: '#gh_error=failed', pathname: '/', search: '', replace: vi.fn() },
      { replaceState: vi.fn() },
    );
    fixture = TestBed.createComponent(RepoBadge);
    fixture.detectChanges();
    expect(fixture.nativeElement.querySelector('#repo-badge-hint')?.getAttribute('role')).toBe(
      'status',
    );
    forgetGitHubAccess();
  });
});
