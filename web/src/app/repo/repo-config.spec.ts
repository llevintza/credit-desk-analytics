import { describe, expect, it } from 'vitest';
import { defineString, readRepoConfig } from './repo-config';

describe('defineString', () => {
  it('keeps a string define', () => {
    expect(defineString('https://github.com/o/r')).toBe('https://github.com/o/r');
  });

  it('turns a missing define into an empty string', () => {
    expect(defineString(undefined)).toBe('');
  });
});

describe('readRepoConfig', () => {
  it('defaults to a plain repo link with the check off', () => {
    expect(readRepoConfig('https://github.com/o/r', '', 'false')).toEqual({
      repoUrl: 'https://github.com/o/r',
      repoAccessRequestUrl: '',
      githubAccessEnabled: false,
    });
  });

  it('trims whitespace on every field', () => {
    expect(readRepoConfig('  https://github.com/o/r  ', '  https://form  ', '  true  ')).toEqual({
      repoUrl: 'https://github.com/o/r',
      repoAccessRequestUrl: 'https://form',
      githubAccessEnabled: true,
    });
  });

  it('only treats the exact string true as enabled', () => {
    expect(
      readRepoConfig('https://github.com/o/r', 'https://example/form', 'true').githubAccessEnabled,
    ).toBe(true);
    expect(
      readRepoConfig('https://github.com/o/r', 'https://example/form', 'TRUE').githubAccessEnabled,
    ).toBe(false);
    expect(
      readRepoConfig('https://github.com/o/r', 'https://example/form', '').githubAccessEnabled,
    ).toBe(false);
  });

  it('reads the build defines when called with no arguments', () => {
    const config = readRepoConfig();
    expect(config.repoUrl).toContain('github.com');
    expect(config.githubAccessEnabled).toBe(false);
  });
});
