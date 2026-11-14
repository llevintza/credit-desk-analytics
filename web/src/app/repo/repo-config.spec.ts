import { describe, expect, it } from 'vitest';
import { readRepoConfig } from './repo-config';

describe('readRepoConfig', () => {
  it('defaults to a plain repo link with the check off', () => {
    expect(readRepoConfig('https://github.com/o/r', '', 'false')).toEqual({
      repoUrl: 'https://github.com/o/r',
      repoAccessRequestUrl: '',
      githubAccessEnabled: false,
    });
  });

  it('only treats the exact string true as enabled', () => {
    expect(readRepoConfig('https://github.com/o/r', 'https://example/form', 'true').githubAccessEnabled).toBe(true);
    expect(readRepoConfig('https://github.com/o/r', 'https://example/form', 'TRUE').githubAccessEnabled).toBe(false);
  });
});
