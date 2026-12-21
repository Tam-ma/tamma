/** A code from the API in plain words: `acceptance_decision` → "Acceptance decision". */
export function words(code: string): string {
  const text = code.replace(/[_-]+/g, ' ').trim();
  return text.charAt(0).toUpperCase() + text.slice(1);
}
