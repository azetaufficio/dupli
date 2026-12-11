import { passwordProblem } from './password';

describe('passwordProblem', () => {
  it('enforces 10-128 characters and the confirmation', () => {
    expect(passwordProblem('123456789')).toBe('tooShort');
    expect(passwordProblem('1234567890')).toBeNull();
    expect(passwordProblem('x'.repeat(128))).toBeNull();
    expect(passwordProblem('x'.repeat(129))).toBe('tooLong');
    expect(passwordProblem('1234567890', 'other')).toBe('mismatch');
    expect(passwordProblem('1234567890', '1234567890')).toBeNull();
  });
});
