import React, { useCallback, useEffect, useLayoutEffect, useRef, useState } from 'react';
import { ChevronLeft, ChevronRight, GripVertical, Pencil, Trash2 } from 'lucide-react';
import type { DashboardWidget } from '../types';
import { usePrefs } from '../lib/i18n';
import { getSpanClass, getTitle, WIDGET_WIDTHS } from '../lib/widgets';
import { SelectDropdown } from './SelectDropdown';

type GridWidget = Pick<DashboardWidget, 'id' | 'title' | 'description' | 'w'>;

export const WidgetCard = React.forwardRef<HTMLDivElement, { widget: GridWidget; className?: string; header?: React.ReactNode; onPointerDown?: (event: React.PointerEvent) => void; children: React.ReactNode }>(
  ({ widget, className = '', header, onPointerDown, children }, ref) => {
    const { t } = usePrefs();
    const title = getTitle(widget.title, t);
    return (
      <div ref={ref} className={`rl-panel flex flex-col overflow-hidden ${getSpanClass(widget)} ${className}`}>
        <div className={`rl-panel-header min-h-11 py-1.5 ${onPointerDown ? 'cursor-grab touch-none select-none active:cursor-grabbing' : ''}`} onPointerDown={onPointerDown}>
          <div className="flex min-w-0 items-center gap-2">
            {onPointerDown && <GripVertical className="h-4 w-4 shrink-0 text-ink-muted" aria-hidden />}
            <h2 className="truncate text-[0.8125rem] font-semibold text-ink-primary" title={widget.description || title}>
              {title}
            </h2>
          </div>
          {header}
        </div>
        <div className="min-w-0 flex-1">{children}</div>
      </div>
    );
  }
);

interface EditableGridProps {
  widgets: DashboardWidget[];
  onChange: (widgets: DashboardWidget[]) => void;
  onEdit: (widget: DashboardWidget) => void;
  renderWidget: (widget: DashboardWidget) => React.ReactNode;
}

const SWAP_PAUSE_MS = 180;

/** Widgets change places while one is dragged. Buttons do the same for keyboards and small screens. */
export const EditableGrid: React.FC<EditableGridProps> = ({ widgets, onChange, onEdit, renderWidget }) => {
  const { t, dir } = usePrefs();
  const cards = useRef(new Map<string, HTMLDivElement>());
  const positions = useRef<Map<string, DOMRect> | null>(null);
  const [draggedId, setDraggedId] = useState('');
  const current = useRef({ widgets, onChange });
  current.current = { widgets, onChange };

  const apply = useCallback((next: DashboardWidget[]) => {
    positions.current = new Map(Array.from(cards.current, ([id, element]) => [id, element.getBoundingClientRect()]));
    current.current.onChange(next);
  }, []);

  const move = useCallback(
    (id: string, to: number) => {
      const list = [...current.current.widgets];
      const from = list.findIndex((w) => w.id === id);
      if (from < 0 || to < 0 || to >= list.length || from === to) return;
      const [item] = list.splice(from, 1);
      list.splice(to, 0, item);
      apply(list);
    },
    [apply]
  );

  // Cards glide from their old to their new place.
  useLayoutEffect(() => {
    const previous = positions.current;
    positions.current = null;
    if (!previous || window.matchMedia('(prefers-reduced-motion: reduce)').matches) return;
    cards.current.forEach((element, id) => {
      const before = previous.get(id);
      if (!before) return;
      const after = element.getBoundingClientRect();
      const [x, y] = [before.left - after.left, before.top - after.top];
      if (Math.abs(x) + Math.abs(y) > 1) element.animate([{ transform: `translate(${x}px, ${y}px)` }, { transform: 'none' }], { duration: 200, easing: 'cubic-bezier(0.22, 1, 0.36, 1)' });
    });
  }, [widgets]);

  useEffect(() => {
    if (!draggedId) return;
    let lastSwap = 0;
    const onMove = (event: PointerEvent) => {
      if (event.timeStamp - lastSwap < SWAP_PAUSE_MS) return;
      const target = Array.from(cards.current).find(([id, element]) => {
        const box = element.getBoundingClientRect();
        return id !== draggedId && event.clientX >= box.left && event.clientX <= box.right && event.clientY >= box.top && event.clientY <= box.bottom;
      });
      if (!target) return;
      lastSwap = event.timeStamp;
      move(draggedId, current.current.widgets.findIndex((w) => w.id === target[0]));
    };
    const onEnd = () => setDraggedId('');
    window.addEventListener('pointermove', onMove);
    window.addEventListener('pointerup', onEnd);
    window.addEventListener('pointercancel', onEnd);
    return () => {
      window.removeEventListener('pointermove', onMove);
      window.removeEventListener('pointerup', onEnd);
      window.removeEventListener('pointercancel', onEnd);
    };
  }, [draggedId, move]);

  const Previous = dir === 'rtl' ? ChevronRight : ChevronLeft;
  const Next = dir === 'rtl' ? ChevronLeft : ChevronRight;
  return (
    <div className={`grid grid-cols-1 gap-4 md:grid-cols-12 ${draggedId ? 'select-none' : ''}`}>
      {widgets.map((widget, index) => (
        <WidgetCard
          key={widget.id}
          ref={(element) => {
            if (element) cards.current.set(widget.id, element);
            else cards.current.delete(widget.id);
          }}
          widget={widget}
          className={draggedId === widget.id ? 'border-brand! opacity-70 ring-2 ring-brand/30' : 'border-dashed! border-borderc-strong!'}
          onPointerDown={(event) => {
            if (event.button === 0) setDraggedId(widget.id);
          }}
          header={
            <div className="flex shrink-0 items-center gap-1" onPointerDown={(event) => event.stopPropagation()}>
              <button type="button" className="rl-btn h-7 w-6 px-0" disabled={index === 0} onClick={() => move(widget.id, index - 1)} aria-label={t('MoveBack')} title={t('MoveBack')}>
                <Previous className="h-3.5 w-3.5" />
              </button>
              <button type="button" className="rl-btn h-7 w-6 px-0" disabled={index === widgets.length - 1} onClick={() => move(widget.id, index + 1)} aria-label={t('MoveForward')} title={t('MoveForward')}>
                <Next className="h-3.5 w-3.5" />
              </button>
              <SelectDropdown
                size="sm"
                align="end"
                value={String(widget.w)}
                onChange={(value) => apply(widgets.map((w) => (w.id === widget.id ? { ...w, w: Number(value) } : w)))}
                options={WIDGET_WIDTHS.map((width) => ({ value: String(width), label: `${width}/12` }))}
                ariaLabel={t('WidthCols')}
                minMenuWidth={96}
                className="hidden sm:inline-flex"
              />
              <button type="button" className="rl-btn h-7 w-7 px-0" onClick={() => onEdit(widget)} aria-label={t('Edit')} title={t('Edit')}>
                <Pencil className="h-3.5 w-3.5" />
              </button>
              <button type="button" className="rl-btn-danger h-7 w-7 px-0" onClick={() => apply(widgets.filter((w) => w.id !== widget.id))} aria-label={t('Delete')} title={t('Delete')}>
                <Trash2 className="h-3.5 w-3.5" />
              </button>
            </div>
          }
        >
          {renderWidget(widget)}
        </WidgetCard>
      ))}
    </div>
  );
};
