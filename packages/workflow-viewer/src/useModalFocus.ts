import { useEffect, useRef, type RefObject } from 'react';

const FOCUSABLE_SELECTOR = [
  'a[href]',
  'button:not([disabled])',
  'input:not([disabled])',
  'select:not([disabled])',
  'textarea:not([disabled])',
  '[tabindex]:not([tabindex="-1"])',
].join(', ');

function getFocusableElements(container: HTMLElement): HTMLElement[] {
  return Array.from(container.querySelectorAll<HTMLElement>(FOCUSABLE_SELECTOR)).filter(
    (el) => !el.hasAttribute('disabled') && el.getAttribute('aria-hidden') !== 'true',
  );
}

/**
 * Shared accessible modal dialog behaviour:
 *  - moves focus inside the dialog on mount
 *  - traps Tab and Shift+Tab inside the dialog
 *  - closes on Escape
 *  - locks document body scroll while open
 *  - returns focus to the triggering element on unmount (unless caller navigated away)
 */
export function useModalFocus(
  dialogRef: RefObject<HTMLDivElement | null>,
  onClose: () => void,
  returnFocusTo?: Element | null,
): { skipReturnFocus: () => void } {
  const onCloseRef = useRef(onClose);
  onCloseRef.current = onClose;

  const skipReturnFocusRef = useRef(false);
  const triggerRef = useRef<Element | null>(null);

  useEffect(() => {
    triggerRef.current =
      returnFocusTo ?? (typeof document !== 'undefined' ? document.activeElement : null);

    const dialog = dialogRef.current;
    if (dialog) {
      const focusables = getFocusableElements(dialog);
      const first = focusables[0];
      if (first) {
        first.focus();
      } else {
        dialog.focus();
      }
    }

    const onKeyDown = (e: KeyboardEvent) => {
      if (e.key === 'Escape') {
        e.preventDefault();
        e.stopPropagation();
        onCloseRef.current();
        return;
      }

      if (e.key !== 'Tab') {
        return;
      }
      const root = dialogRef.current;
      if (!root) {
        return;
      }
      const focusables = getFocusableElements(root);
      if (focusables.length === 0) {
        e.preventDefault();
        root.focus();
        return;
      }

      const first = focusables[0]!;
      const last = focusables[focusables.length - 1]!;
      const active = document.activeElement;

      if (!root.contains(active)) {
        e.preventDefault();
        (e.shiftKey ? last : first).focus();
        return;
      }

      if (e.shiftKey && (active === first || active === root)) {
        e.preventDefault();
        last.focus();
      } else if (!e.shiftKey && active === last) {
        e.preventDefault();
        first.focus();
      }
    };

    document.addEventListener('keydown', onKeyDown, true);
    const prevOverflow = document.body.style.overflow;
    document.body.style.overflow = 'hidden';

    return () => {
      document.removeEventListener('keydown', onKeyDown, true);
      document.body.style.overflow = prevOverflow;
      if (!skipReturnFocusRef.current) {
        const target = triggerRef.current;
        if (target && typeof (target as HTMLElement).focus === 'function' && target.isConnected) {
          (target as HTMLElement).focus();
        }
      }
    };
  }, [dialogRef, returnFocusTo]);

  return {
    skipReturnFocus: () => {
      skipReturnFocusRef.current = true;
    },
  };
}
