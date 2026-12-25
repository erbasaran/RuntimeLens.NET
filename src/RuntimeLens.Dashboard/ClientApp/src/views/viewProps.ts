import type { GlobalFilterState, NavViewId } from '../types';
import type { Notify } from '../components/UiPrimitives';
import type { ViewParams } from '../lib/router';

/** What the frame hands to every telemetry view. */
export interface ViewProps {
  filters: GlobalFilterState;
  refreshKey: number;
  /** Selection of this view, kept in the address. */
  params: ViewParams;
  setParams: (change: ViewParams, push?: boolean) => void;
  navigate: (view: NavViewId, params?: ViewParams, filters?: Partial<GlobalFilterState>) => void;
  inspect: (spanId: string) => void;
  selectRange: (from: number, to: number) => void;
  notify: Notify;
  refresh: () => void;
}
