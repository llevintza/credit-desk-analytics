import { ChangeDetectionStrategy, Component, DestroyRef, OnInit, computed, inject, signal } from '@angular/core';
import {
  forgetGitHubAccess,
  getCheckError,
  getGitHubAccess,
  githubAccessEnabled,
  startUrl,
  subscribeGitHubAccess,
  warmUpApi,
  type GitHubAccess,
  type GitHubAccessState,
} from './github-access';
import { repoConfig } from './repo-config';

const labels: Record<GitHubAccessState | 'unknown', string> = {
  unknown: 'View on GitHub',
  collaborator: 'View on GitHub',
  none: 'Request GitHub repo access',
  requested: 'GitHub access request pending',
  invited: 'Accept GitHub invitation',
};

