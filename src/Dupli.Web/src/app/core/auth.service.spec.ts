import { hasRole, isStandalonePath, readCookie, safeReturnUrl } from './auth.service';

describe('readCookie', () => {
  it('reads and decodes a cookie by name', () => {
    document.cookie = 'XSRF-TOKEN=a%2Bb%3D';
    document.cookie = 'other=1';
    expect(readCookie('XSRF-TOKEN')).toBe('a+b=');
    expect(readCookie('missing')).toBeNull();
  });
});

describe('hasRole', () => {
  it('orders Viewer < Operator < Owner', () => {
    expect(hasRole('Owner', 'Operator')).toBe(true);
    expect(hasRole('Operator', 'Operator')).toBe(true);
    expect(hasRole('Viewer', 'Operator')).toBe(false);
    expect(hasRole(null, 'Viewer')).toBe(false);
  });
});

describe('isStandalonePath', () => {
  it('matches the pages that work without a session only', () => {
    for (const p of ['/login', '/setup', '/activate', '/forgot-password'])
      expect(isStandalonePath(p)).toBe(true);
    expect(isStandalonePath('/account')).toBe(false);
    expect(isStandalonePath('/admin')).toBe(true);
    expect(isStandalonePath('/access-denied')).toBe(true);
    expect(isStandalonePath('/administrator')).toBe(false);
    expect(isStandalonePath('/agents')).toBe(false);
  });
});

describe('safeReturnUrl', () => {
  it('keeps same-origin paths and rejects everything else', () => {
    expect(safeReturnUrl('/agents?x=1')).toBe('/agents?x=1');
    expect(safeReturnUrl('//evil.example')).toBe('/');
    expect(safeReturnUrl('https://evil.example')).toBe('/');
    expect(safeReturnUrl('/login?returnUrl=%2F')).toBe('/');
    expect(safeReturnUrl(undefined)).toBe('/');
  });
});
