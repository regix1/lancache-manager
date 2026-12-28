// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React from 'react';
import { useTranslation } from 'react-i18next';
import { createPortal } from 'react-dom';
import { X } from 'lucide-react';
import { holdAppRoot, holdScrollLock } from '@utils/appRoot';
import { getFocusable } from '@utils/focus';
import { MODAL_EXIT_MS } from '@hooks/useExitPresence';
import { useDialogFocus } from '@hooks/useDialogFocus';
import { CustomScrollbar } from './CustomScrollbar';

// Global modal tracking for nested modal support
type ModalStackPriority = 'normal' | 'elevated';
interface StackedModal {
  id: number;
  priority: ModalStackPriority;
}
let modalStack: StackedModal[] = [];
let modalIdCounter = 0;

// Monotonic z-index for the most recently opened modal. A strictly increasing counter (reset once a
// band has no modals left) guarantees a later modal always stacks ABOVE an earlier one, regardless
// of open/close churn. The previous `80 + modalStack.length` scheme could hand a reopened modal a
// z-index at or below one already on screen - e.g. after a rapid open->close->open (which
// container-list reconcile churn drives) corrupted the shared stack - leaving the reopened modal
// stuck BEHIND another modal. NOTE: this only actually took effect once the `.modal-backdrop`
// `z-index: 80 !important` in modals.css was de-`!important`-ed; before that, the inline value here
// was silently overridden and every backdrop rendered at a flat 80.
const MODAL_BASE_Z = 80;
// 'elevated' modals (keep-pending login prompts - SteamAuthModal etc.) open in a band strictly ABOVE
// every 'normal' modal, so a later-opened normal modal (e.g. the Configure modal reopened while a
// persistent login prompt is still up) can NEVER leapfrog and cover the login prompt. The 10000 gap
// is far more headroom than any realistic modal-nesting depth could consume, so the two bands never
// collide. Each band has its own monotonic counter, reset independently when that band empties.
const MODAL_ELEVATED_BASE_Z = MODAL_BASE_Z + 10000;
let modalTopZ = MODAL_BASE_Z;
let elevatedTopZ = MODAL_ELEVATED_BASE_Z;

// Non-exported module constant (keeps Fast Refresh happy — only the component is exported).

type ModalSize = 'sm' | 'md' | 'lg' | 'xl' | '2xl' | 'full';

interface ModalProps {
  opened: boolean;
  onClose: () => void;
  title?: React.ReactNode;
  children: React.ReactNode;
  size?: ModalSize;
  className?: string;
  /**
   * Stacking band. 'normal' (default) uses the standard monotonic z-index. 'elevated' opens the
   * modal in a strictly-higher band so it always sits above every 'normal' modal regardless of open
   * order - used by the persistent-container login prompts (the keep-pending SteamAuthModal and its
   * Epic/Xbox equivalents), which must stay clickable above the Configure modal even if Configure is
   * reopened after them.
   */
  stackPriority?: ModalStackPriority;
  /**
   * When true, children own the scroll region inside a flex body, usually between a fixed header
   * and footer. Otherwise the shared scrollbar owns the whole body. The flex chain prevents a
   * second scrollbar when a child has its own bounded scroll area.
   */
  bodyFlexLayout?: boolean;
  /**
   * When false, a click on the backdrop leaves the modal open. Escape and the X button still call
   * `onClose`. The persistent-container login prompts pass false: their `onClose` cancels the login,
   * and a stray click outside the dialog must not throw that attempt away.
   */
  dismissOnBackdrop?: boolean;
}

export const Modal: React.FC<ModalProps> = ({
  opened,
  onClose,
  title,
  children,
  size = 'md',
  className = '',
  stackPriority = 'normal',
  bodyFlexLayout = false,
  dismissOnBackdrop = true
}) => {
  const { t } = useTranslation();
  const [isVisible, setIsVisible] = React.useState(false);
  const [isAnimating, setIsAnimating] = React.useState(false);
  const [zIndex, setZIndex] = React.useState(80);
  const modalId = React.useRef<number | null>(null);
  const animationTimerRef = React.useRef<ReturnType<typeof setTimeout> | null>(null);
  const closeTimerRef = React.useRef<ReturnType<typeof setTimeout> | null>(null);
  const contentRef = React.useRef<HTMLDivElement>(null);
  const previouslyFocusedRef = React.useRef<HTMLElement | null>(null);
  const titleId = React.useId();

  const sizes: Record<ModalSize, string> = {
    sm: 'max-w-md',
    md: 'max-w-lg',
    lg: 'max-w-2xl',
    xl: 'max-w-4xl',
    '2xl': 'max-w-6xl',
    full: 'max-w-7xl'
  };

  React.useEffect(() => {
    // Drop this modal's id from the shared stack and reset the monotonic z counter so it never
    // grows without bound across a long session.
    const removeFromStack = (id: number) => {
      modalStack = modalStack.filter((stacked) => stacked.id !== id);
      // Reset each band's counter as soon as that band is empty (not only when the whole stack is).
      // This keeps a 'normal' modal reopened while an 'elevated' login prompt lingers from climbing
      // toward the portaled dropdown/tooltip layer (z 85-90): the moment the last normal modal
      // closes its counter drops back to the base, so the reopened one restarts at base+1.
      if (!modalStack.some((stacked) => stacked.priority === 'normal')) {
        modalTopZ = MODAL_BASE_Z;
      }
      if (!modalStack.some((stacked) => stacked.priority === 'elevated')) {
        elevatedTopZ = MODAL_ELEVATED_BASE_Z;
      }
    };

    // Cancel any pending open/close animation timers from a previous toggle. This is what makes a
    // rapid open -> close -> open (which container-list reconcile churn can drive) safe: without it a
    // stale close timer fires ~250ms later and forces isVisible=false on a modal that has since
    // reopened, so it flashes open and then vanishes even though `opened` is still true.
    if (animationTimerRef.current) {
      clearTimeout(animationTimerRef.current);
      animationTimerRef.current = null;
    }
    if (closeTimerRef.current) {
      clearTimeout(closeTimerRef.current);
      closeTimerRef.current = null;
    }

    if (opened) {
      // Assign a unique id to this open instance.
      const id = ++modalIdCounter;
      modalId.current = id;

      // Remember what had focus so we can restore it on close.
      previouslyFocusedRef.current = (document.activeElement as HTMLElement) ?? null;

      // Add this modal to the stack and give it a z-index strictly above every modal already open in
      // its band ('elevated' login prompts always outrank 'normal' modals regardless of open order).
      modalStack.push({ id, priority: stackPriority });
      if (stackPriority === 'elevated') {
        elevatedTopZ += 1;
        setZIndex(elevatedTopZ);
      } else {
        modalTopZ += 1;
        setZIndex(modalTopZ);
      }

      // Start animation with slight delay for smoother appearance.
      setIsVisible(true);
      animationTimerRef.current = setTimeout(() => {
        setIsAnimating(true);
      }, 25);

      return () => {
        // Torn down while still open (unmount, or `opened` flipped to false and this effect re-ran):
        // clear timers and drop THIS open's id - captured locally, never read back from the ref,
        // which a later reopen may have already reassigned.
        if (animationTimerRef.current) {
          clearTimeout(animationTimerRef.current);
          animationTimerRef.current = null;
        }
        removeFromStack(id);
        if (modalId.current === id) {
          modalId.current = null;
        }
      };
    }

    // opened === false: play the close animation, then hide. Stack bookkeeping for this modal
    // already ran in the open branch's cleanup (React runs it before this effect), so the close path
    // only has to finish the visual close.
    setIsAnimating(false);
    closeTimerRef.current = setTimeout(() => {
      setIsVisible(false);
    }, MODAL_EXIT_MS);

    return () => {
      if (closeTimerRef.current) {
        clearTimeout(closeTimerRef.current);
        closeTimerRef.current = null;
      }
    };
    // stackPriority is constant per modal instance; listed so the open branch always reads the value
    // it renders with (it never actually changes mid-open, so this cannot cause a spurious re-run).
  }, [opened, stackPriority]);

  // Lock the page's scroll and hide it from assistive technology for as long as this dialog is
  // drawn, its closing fade included: a scroll during the fade would move the page behind it.
  React.useEffect(() => {
    if (!isVisible) return;
    const releaseScrollLock = holdScrollLock();
    const releaseRoot = holdAppRoot(false);
    return () => {
      releaseScrollLock();
      releaseRoot();
    };
  }, [isVisible]);

  // Move focus into the modal once it becomes visible. Don't steal focus if the
  // content already focused something itself (e.g. an autoFocus input).
  React.useEffect(() => {
    if (!isVisible) return;
    const el = contentRef.current;
    if (!el) return;
    if (el.contains(document.activeElement)) return;
    el.focus();
  }, [isVisible]);

  useDialogFocus(contentRef, opened, isVisible, zIndex);

  React.useEffect(() => {
    if (opened || isVisible) return;

    // Restore focus only after React has committed removal of this modal's portal.
    const prev = previouslyFocusedRef.current;
    if (prev && typeof prev.focus === 'function' && document.contains(prev)) {
      prev.focus();
    }
    previouslyFocusedRef.current = null;
  }, [opened, isVisible]);

  if (!isVisible) return null;

  const handleKeyDown = (e: React.KeyboardEvent<HTMLDivElement>) => {
    // A modal opened from inside this one renders through a portal, so its DOM sits outside this
    // element - but React bubbles its events along the component tree, so they arrive here all
    // the same. Only what actually started inside this modal is this modal's to handle: without
    // this, a Tab in the modal on top fell through to the branch below that pulls escaped focus
    // back in, and the caret jumped from the field being typed into onto THIS modal's close
    // button, behind it.
    const content = contentRef.current;
    if (content && e.target instanceof Node && !content.contains(e.target)) return;

    if (e.key === 'Escape') {
      e.stopPropagation();
      onClose();
      return;
    }
    if (e.key !== 'Tab') return;

    const el = contentRef.current;
    if (!el) return;
    const focusable = getFocusable(el);
    if (focusable.length === 0) {
      e.preventDefault();
      el.focus();
      return;
    }
    const first = focusable[0];
    const last = focusable[focusable.length - 1];
    const active = document.activeElement;

    // Focus is on the container (or escaped the modal) — pull it back in.
    if (!el.contains(active) || active === el) {
      e.preventDefault();
      (e.shiftKey ? last : first).focus();
      return;
    }
    if (e.shiftKey && active === first) {
      e.preventDefault();
      last.focus();
    } else if (!e.shiftKey && active === last) {
      e.preventDefault();
      first.focus();
    }
  };

  const modalContent = (
    <div
      className={`modal-backdrop fixed inset-0 overflow-hidden py-2 sm:py-4 transition duration-[250ms] ease-out ${
        isAnimating ? 'bg-black/50 pointer-events-auto' : 'bg-transparent pointer-events-none'
      }`}
      style={{ zIndex }}
      onClick={(e) => dismissOnBackdrop && e.target === e.currentTarget && onClose()}
      onKeyDown={handleKeyDown}
    >
      <div
        className="min-h-full flex items-center justify-center px-4"
        onClick={(e) => dismissOnBackdrop && e.target === e.currentTarget && onClose()}
      >
        <div
          ref={contentRef}
          role="dialog"
          aria-modal="true"
          aria-labelledby={title ? titleId : undefined}
          tabIndex={-1}
          className={`themed-card border themed-border-radius ${sizes[size]} ${className} w-full max-h-[calc(100dvh-1rem)] sm:max-h-[calc(100dvh-2rem)] flex flex-col transform transition duration-[250ms] ease-out ${
            isAnimating
              ? 'opacity-100 scale-100 translate-y-0 delay-[50ms]'
              : 'opacity-0 scale-90 translate-y-8 delay-0'
          }`}
        >
          {title && (
            <div className="modal-header flex items-center justify-between p-4 sm:p-6 border-b border-themed-secondary flex-shrink-0">
              <div
                id={titleId}
                className="modal-title text-base sm:text-lg font-semibold text-themed-primary"
              >
                {title}
              </div>
              <button
                type="button"
                onClick={onClose}
                aria-label={t('common.close')}
                className="modal-close p-0 hover:bg-themed-hover themed-border-radius-sm smooth-transition"
              >
                <X className="w-5 h-5 text-themed-muted" />
              </button>
            </div>
          )}
          {bodyFlexLayout ? (
            <div className="modal-body p-4 sm:p-6 flex-1 min-h-0 flex flex-col overflow-hidden">
              {children}
            </div>
          ) : (
            <CustomScrollbar
              maxHeight="none"
              className="modal-body modal-body--scroll flex-1 min-h-0"
              radius="none"
            >
              <div className="modal-body__content py-4 sm:py-6">{children}</div>
            </CustomScrollbar>
          )}
        </div>
      </div>
    </div>
  );

  // Render modal using portal directly to document.body to escape any stacking contexts
  return createPortal(modalContent, document.body);
};
