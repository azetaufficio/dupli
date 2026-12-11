export const PASSWORD_MIN_LENGTH = 10;
export const PASSWORD_MAX_LENGTH = 128;

export type PasswordProblem = 'tooShort' | 'tooLong' | 'mismatch';

/** Mirrors the server policy (length only, no composition rules) so the form can say so before submitting. */
export function passwordProblem(password: string, confirm?: string): PasswordProblem | null {
  if (password.length < PASSWORD_MIN_LENGTH) return 'tooShort';
  if (password.length > PASSWORD_MAX_LENGTH) return 'tooLong';
  if (confirm !== undefined && confirm !== password) return 'mismatch';
  return null;
}
