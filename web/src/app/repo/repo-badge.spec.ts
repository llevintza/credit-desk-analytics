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

