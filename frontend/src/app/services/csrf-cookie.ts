/**
 * The readable CSRF proof of the current session, or null without one. Over
 * HTTPS the cookie carries the `__Host-` prefix, which plain HTTP cannot set.
 */
export function readCsrfCookie(): string | null {
  if (typeof document === 'undefined') return null;
  const value = document.cookie.split('; ')
    .find(item => item.startsWith('__Host-agentstudio-csrf=')
      || item.startsWith('agentstudio-csrf=') || item.startsWith('ts-studio-csrf='))
    ?.split('=', 2)[1];
  return value ? decodeURIComponent(value) : null;
}
