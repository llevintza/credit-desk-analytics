import { ComponentFixture, TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { setGitHubAccess, resetGitHubAccessForTests } from './github-access';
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
  });

  it('renders a plain View on GitHub link when the check is off', () => {
    fixture.detectChanges();
    const link = fixture.nativeElement.querySelector('[data-testid="repo-badge"]') as HTMLAnchorElement;
    expect(link.textContent).toContain('View on GitHub');
    expect(link.href).toBe('https://github.com/labs/private-repo');
    expect(fixture.nativeElement.textContent).not.toContain('Request GitHub repo access');
  });

