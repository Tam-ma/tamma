/**
 * The short machine code of a failure from outside, such as `ECONNREFUSED` or a PostgreSQL
 * code. The message is not used: it can quote documents, or a key that was in a header.
 */
export function errorCode(error: unknown): string | undefined {
  for (let at = error; at instanceof Error; at = at.cause) {
    const code: unknown = 'code' in at ? at.code : undefined;
    if (typeof code === 'string' && /^[A-Z0-9_]{3,40}$/.test(code)) return code;
  }
  return undefined;
}
