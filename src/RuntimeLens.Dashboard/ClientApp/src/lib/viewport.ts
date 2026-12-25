import { useSyncExternalStore } from 'react';

export interface Viewport {
  width: number;
  height: number;
  /** Text and spacing grow a little on very wide screens; canvas charts have to follow by themselves. */
  scale: number;
}

/** Widths from which more panels stand next to each other. The same limits are breakpoints in styles.css. */
export const WIDE = 1920;
export const ULTRA_WIDE = 3200;
/** Height from which a table shows twice as many rows. */
export const TALL = 1300;

const read = (): Viewport => ({ width: window.innerWidth, height: window.innerHeight, scale: (parseFloat(getComputedStyle(document.documentElement).fontSize) || 16) / 16 });

let current: Viewport | null = null;
const listeners = new Set<() => void>();
let frame = 0;

function onResize() {
  cancelAnimationFrame(frame);
  frame = requestAnimationFrame(() => {
    const next = read();
    if (current && next.width === current.width && next.height === current.height && next.scale === current.scale) return;
    current = next;
    listeners.forEach((listener) => listener());
  });
}

function subscribe(listener: () => void) {
  if (listeners.size === 0) window.addEventListener('resize', onResize);
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
    if (listeners.size === 0) window.removeEventListener('resize', onResize);
  };
}

export const getViewport = (): Viewport => (current ??= read());

export const useViewport = (): Viewport => useSyncExternalStore(subscribe, getViewport);

/** Charts use the height of tall screens. The given height fits a window of 900 pixels. */
export const toRowHeight = (height: number, viewport: Viewport): number => Math.round(height * Math.min(1.6, Math.max(1, viewport.height / 900)) * viewport.scale);

export function useRowHeight(height: number): number {
  return toRowHeight(height, useViewport());
}
