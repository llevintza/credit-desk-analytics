import { describe, expect, it } from 'vitest';
import { shouldBootstrapAfterHandoff } from './boot-handoff';

describe('shouldBootstrapAfterHandoff (ADR-0035)', () => {
  it('skips bootstrap when the callback fragment was consumed', () => {
    expect(shouldBootstrapAfterHandoff(true)).toBe(false);
  });

  it('bootstraps when there was no GitHub handoff fragment', () => {
    expect(shouldBootstrapAfterHandoff(false)).toBe(true);
  });
});
