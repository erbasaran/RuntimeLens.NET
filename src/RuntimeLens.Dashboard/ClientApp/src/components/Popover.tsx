import React, { useEffect, useLayoutEffect, useRef, useState } from 'react';
import { createPortal } from 'react-dom';
import { usePrefs } from '../lib/i18n';

interface PopoverProps {
  open: boolean;
  onClose: () => void;
  anchor: React.RefObject<HTMLElement | null>;
  children: React.ReactNode;
  align?: 'start' | 'end';
  /** Without a width, the panel is as wide as its anchor, but at least minWidth. */
  width?: number;
  minWidth?: number;
  role?: string;
  label?: string;
  className?: string;
}

const MARGIN = 8;
const GAP = 6;

/** Panel that stays next to its anchor and always inside the window, above every other element. */
export const Popover: React.FC<PopoverProps> = ({ open, onClose, anchor, children, align = 'start', width, minWidth = 0, role, label, className = '' }) => {
  const { dir } = usePrefs();
  const panel = useRef<HTMLDivElement | null>(null);
  const close = useRef(onClose);
  close.current = onClose;
  const [style, setStyle] = useState<React.CSSProperties>({ visibility: 'hidden' });

  useLayoutEffect(() => {
    if (!open) return;
    const place = () => {
      if (!anchor.current || !panel.current) return;
      const rect = anchor.current.getBoundingClientRect();
      const { innerWidth, innerHeight } = window;
      const panelWidth = Math.min(width ?? Math.max(rect.width, minWidth), innerWidth - 2 * MARGIN);
      const height = panel.current.scrollHeight + 2;
      const below = innerHeight - rect.bottom - GAP - MARGIN;
      const above = rect.top - GAP - MARGIN;
      const opensUp = below < height && above > below;
      const alignsRight = (align === 'end') !== (dir === 'rtl');
      const left = Math.max(MARGIN, Math.min(alignsRight ? rect.right - panelWidth : rect.left, innerWidth - panelWidth - MARGIN));
      setStyle({
        width: panelWidth,
        left,
        maxHeight: Math.max(120, opensUp ? above : below),
        ...(opensUp ? { bottom: innerHeight - rect.top + GAP } : { top: rect.bottom + GAP }),
      });
    };
    place();
    const observer = new ResizeObserver(place);
    if (panel.current) observer.observe(panel.current.firstElementChild ?? panel.current);
    window.addEventListener('resize', place);
    window.addEventListener('scroll', place, true);
    return () => {
      observer.disconnect();
      window.removeEventListener('resize', place);
      window.removeEventListener('scroll', place, true);
    };
  }, [open, align, width, minWidth, dir, anchor]);

  useEffect(() => {
    if (!open) return;
    // A panel can contain fields that open another panel; only the topmost one reacts.
    const isTopmost = () => {
      const panels = document.querySelectorAll('[data-rl-popover]');
      return panels[panels.length - 1] === panel.current;
    };
    const onPointerDown = (event: PointerEvent) => {
      const target = event.target as Node;
      if (isTopmost() && !panel.current?.contains(target) && !anchor.current?.contains(target)) close.current();
    };
    const onKeyDown = (event: KeyboardEvent) => {
      if (event.key !== 'Escape' || event.defaultPrevented || !isTopmost()) return;
      event.preventDefault();
      close.current();
      anchor.current?.focus();
    };
    document.addEventListener('pointerdown', onPointerDown);
    document.addEventListener('keydown', onKeyDown);
    return () => {
      document.removeEventListener('pointerdown', onPointerDown);
      document.removeEventListener('keydown', onKeyDown);
    };
  }, [open, anchor]);

  if (!open) return null;
  return createPortal(
    <div
      ref={panel}
      data-rl-popover=""
      role={role}
      aria-label={label}
      dir={dir}
      style={{ position: 'fixed', zIndex: 95, ...style }}
      className={`rl-popover-in overflow-y-auto rounded-xl border border-borderc-strong bg-surface-1 text-ink-primary shadow-elevated ${className}`}
    >
      <div>{children}</div>
    </div>,
    document.body
  );
};
