import { describe, expect, it, vi } from 'vitest';
import { bootUnlessHandedOff } from './boot-handoff';

describe('bootUnlessHandedOff (ADR-0035)', () => {
  it('skips bootstrap when the callback fragment was consumed', () => {
    const start = vi.fn();
    bootUnlessHandedOff(() => true, start);
    expect(start).not.toHaveBeenCalled();
  });

  it('bootstraps when there was no GitHub handoff fragment', () => {
    const start = vi.fn();
    bootUnlessHandedOff(() => false, start);
    expect(start).toHaveBeenCalledOnce();
  });
});
