/**
 * Layered left-to-right layout for the application map: callers left, called systems right. The result depends only on the
 * structure of the graph, so the picture stays the same while the numbers in it change.
 */
export interface LayoutNode {
  id: string;
  /** Nodes with the same sort key stay next to each other when the connections allow it. */
  sortKey: string;
  /** Pins the node to the first column. */
  isFirst?: boolean;
  /** A system that is only called. Those share the last columns, separated by this group. */
  group?: string;
}

export interface LayoutEdge {
  id: string;
  source: string;
  target: string;
}

export interface Point {
  x: number;
  y: number;
}

export interface GraphLayout {
  width: number;
  height: number;
  /** Top left corner of every node. */
  nodes: Map<string, Point>;
  /** Points an edge passes, from the border of its source to the border of its target. */
  edges: Map<string, Point[]>;
}

export interface LayoutOptions {
  nodeWidth: number;
  nodeHeight: number;
  columnGap: number;
  rowGap: number;
  mirrored?: boolean;
}

interface Vertex {
  id: string;
  rank: number;
  sortKey: string;
  height: number;
  /** Center. */
  y: number;
  order: number;
  before: Vertex[];
  after: Vertex[];
}

const LANE_HEIGHT = 14;
const ORDER_SWEEPS = 16;
const POSITION_SWEEPS = 12;
/** More called systems than this in one column are split by group. */
const MAX_LAST_COLUMN = 8;

/** Finds the edges that close a cycle, such as two services that call each other. */
function findBackEdges(nodes: LayoutNode[], edges: LayoutEdge[]): Set<string> {
  const outgoing = new Map<string, LayoutEdge[]>(nodes.map((n) => [n.id, []]));
  const incoming = new Map<string, number>(nodes.map((n) => [n.id, 0]));
  for (const edge of edges) {
    outgoing.get(edge.source)?.push(edge);
    incoming.set(edge.target, (incoming.get(edge.target) ?? 0) + 1);
  }
  const state = new Map<string, 'open' | 'done'>();
  const back = new Set<string>();

  const visit = (start: string) => {
    const stack = [{ id: start, next: 0 }];
    state.set(start, 'open');
    while (stack.length > 0) {
      const top = stack[stack.length - 1];
      const edge = outgoing.get(top.id)?.[top.next++];
      if (!edge) {
        state.set(top.id, 'done');
        stack.pop();
      } else if (state.get(edge.target) === 'open') {
        back.add(edge.id);
      } else if (!state.has(edge.target)) {
        state.set(edge.target, 'open');
        stack.push({ id: edge.target, next: 0 });
      }
    }
  };

  // Starting where nothing comes in keeps the main direction of the traffic.
  const starts = [...nodes].sort((a, b) => Number(b.isFirst ?? false) - Number(a.isFirst ?? false) || (incoming.get(a.id) ?? 0) - (incoming.get(b.id) ?? 0) || a.sortKey.localeCompare(b.sortKey));
  for (const node of starts) if (!state.has(node.id)) visit(node.id);
  return back;
}

function assignRanks(nodes: LayoutNode[], edges: Array<{ from: string; to: string }>): Map<string, number> {
  const hasFirst = nodes.some((n) => n.isFirst);
  const ranks = new Map(nodes.map((n) => [n.id, n.isFirst || !hasFirst ? 0 : 1]));
  const pending = new Map(nodes.map((n) => [n.id, 0]));
  for (const { to } of edges) pending.set(to, (pending.get(to) ?? 0) + 1);
  const queue = nodes.filter((n) => pending.get(n.id) === 0).map((n) => n.id);
  while (queue.length > 0) {
    const id = queue.shift() as string;
    for (const { from, to } of edges) {
      if (from !== id) continue;
      ranks.set(to, Math.max(ranks.get(to) ?? 0, (ranks.get(id) ?? 0) + 1));
      pending.set(to, (pending.get(to) ?? 1) - 1);
      if (pending.get(to) === 0) queue.push(to);
    }
  }

  const callers = new Set(edges.map((e) => e.from));
  const leaves = nodes.filter((n) => n.group && !callers.has(n.id));
  if (leaves.length === 0) return ranks;
  const last = Math.max(...nodes.filter((n) => !leaves.includes(n)).map((n) => ranks.get(n.id) ?? 0), 0) + 1;
  const groups = [...new Set(leaves.map((n) => n.group))].sort();
  for (const leaf of leaves) ranks.set(leaf.id, last + (leaves.length > MAX_LAST_COLUMN && groups.length > 1 && leaf.group !== groups[0] ? 1 : 0));
  return ranks;
}

function countCrossings(layers: Vertex[][]): number {
  let crossings = 0;
  for (const layer of layers) {
    const links = layer.flatMap((v) => v.after.map((w) => [v.order, w.order]));
    for (let i = 0; i < links.length; i++) {
      for (let j = i + 1; j < links.length; j++) {
        if ((links[i][0] - links[j][0]) * (links[i][1] - links[j][1]) < 0) crossings += 1;
      }
    }
  }
  return crossings;
}

function orderLayers(layers: Vertex[][]): void {
  const number = (layer: Vertex[]) => layer.forEach((v, index) => (v.order = index));
  for (const layer of layers) {
    layer.sort((a, b) => a.sortKey.localeCompare(b.sortKey));
    number(layer);
  }

  let best = layers.map((layer) => [...layer]);
  let bestCrossings = countCrossings(layers);
  for (let sweep = 0; sweep < ORDER_SWEEPS && bestCrossings > 0; sweep++) {
    const forward = sweep % 2 === 0;
    for (const layer of forward ? layers : [...layers].reverse()) {
      const center = new Map(
        layer.map((v) => {
          const neighbors = forward ? v.before : v.after;
          return [v, neighbors.length > 0 ? neighbors.reduce((sum, n) => sum + n.order, 0) / neighbors.length : v.order];
        })
      );
      layer.sort((a, b) => (center.get(a) as number) - (center.get(b) as number) || a.order - b.order);
      number(layer);
    }
    const crossings = countCrossings(layers);
    if (crossings < bestCrossings) {
      bestCrossings = crossings;
      best = layers.map((layer) => [...layer]);
    }
  }
  best.forEach((layer, index) => {
    layers[index] = layer;
    number(layer);
  });
}

/** Moves the vertices of a layer as close as possible to the wanted positions without overlaps (isotonic regression). */
function placeLayer(layer: Vertex[], wanted: number[], rowGap: number): void {
  const offsets: number[] = [];
  let offset = 0;
  layer.forEach((v, index) => {
    if (index > 0) offset += (layer[index - 1].height + v.height) / 2 + rowGap;
    offsets.push(offset);
  });

  const blocks: Array<{ sum: number; size: number }> = [];
  wanted.forEach((value, index) => {
    blocks.push({ sum: value - offsets[index], size: 1 });
    while (blocks.length > 1) {
      const [a, b] = blocks.slice(-2);
      if (a.sum / a.size <= b.sum / b.size) break;
      blocks.splice(-2, 2, { sum: a.sum + b.sum, size: a.size + b.size });
    }
  });

  let index = 0;
  for (const { sum, size } of blocks) {
    for (let i = 0; i < size; i++, index++) layer[index].y = sum / size + offsets[index];
  }
}

function positionLayers(layers: Vertex[][], rowGap: number): void {
  for (const layer of layers) placeLayer(layer, layer.map(() => 0), rowGap);
  for (let sweep = 0; sweep < POSITION_SWEEPS; sweep++) {
    const forward = sweep % 2 === 0;
    for (const layer of forward ? layers : [...layers].reverse()) {
      const wanted = layer.map((v) => {
        const preferred = forward ? v.before : v.after;
        const neighbors = preferred.length > 0 ? preferred : forward ? v.after : v.before;
        return neighbors.length > 0 ? neighbors.reduce((sum, n) => sum + n.y, 0) / neighbors.length : v.y;
      });
      placeLayer(layer, wanted, rowGap);
    }
  }
}

export function layoutGraph(allNodes: LayoutNode[], allEdges: LayoutEdge[], options: LayoutOptions): GraphLayout {
  const { nodeWidth, nodeHeight, columnGap, rowGap, mirrored } = options;
  const known = new Set(allNodes.map((n) => n.id));
  const edges = allEdges.filter((e) => e.source !== e.target && known.has(e.source) && known.has(e.target));
  const linked = new Set(edges.flatMap((e) => [e.source, e.target]));
  const nodes = allNodes.filter((n) => linked.has(n.id));
  const isolated = allNodes.filter((n) => !linked.has(n.id)).sort((a, b) => a.sortKey.localeCompare(b.sortKey));

  const back = findBackEdges(nodes, edges);
  const directed = edges.map((e) => (back.has(e.id) ? { id: e.id, from: e.target, to: e.source } : { id: e.id, from: e.source, to: e.target }));
  const ranks = assignRanks(nodes, directed);

  const vertices = new Map<string, Vertex>();
  const add = (id: string, rank: number, sortKey: string, height: number): Vertex => {
    const vertex: Vertex = { id, rank, sortKey, height, y: 0, order: 0, before: [], after: [] };
    vertices.set(id, vertex);
    return vertex;
  };
  for (const node of nodes) add(node.id, ranks.get(node.id) ?? 0, node.sortKey, nodeHeight);

  // Edges over several columns get a lane in every column between, so they do not run behind nodes.
  const lanes = new Map<string, Vertex[]>();
  for (const { id, from, to } of directed) {
    let previous = vertices.get(from) as Vertex;
    const target = vertices.get(to) as Vertex;
    const path = [previous];
    for (let rank = previous.rank + 1; rank < target.rank; rank++) {
      const lane = add(`${id}#${rank}`, rank, target.sortKey, LANE_HEIGHT);
      previous.after.push(lane);
      lane.before.push(previous);
      path.push(lane);
      previous = lane;
    }
    previous.after.push(target);
    target.before.push(previous);
    lanes.set(id, [...path, target]);
  }

  const layerCount = Math.max(-1, ...[...vertices.values()].map((v) => v.rank)) + 1;
  const layers: Vertex[][] = Array.from({ length: layerCount }, () => []);
  for (const vertex of vertices.values()) layers[vertex.rank].push(vertex);
  orderLayers(layers);
  positionLayers(layers, rowGap);

  const top = Math.min(0, ...[...vertices.values()].map((v) => v.y - v.height / 2));
  for (const vertex of vertices.values()) vertex.y -= top;
  const graphHeight = Math.max(0, ...[...vertices.values()].map((v) => v.y + v.height / 2));
  const columnWidth = nodeWidth + columnGap;
  const perRow = Math.max(layerCount, Math.min(4, isolated.length));
  const width = Math.max(0, perRow * columnWidth - columnGap);
  const toX = (x: number, itemWidth = 0) => (mirrored ? width - x - itemWidth : x);

  const positions = new Map<string, Point>();
  for (const node of nodes) {
    const vertex = vertices.get(node.id) as Vertex;
    positions.set(node.id, { x: toX(vertex.rank * columnWidth, nodeWidth), y: vertex.y - nodeHeight / 2 });
  }
  const isolatedTop = graphHeight > 0 ? graphHeight + rowGap * 2.5 : 0;
  isolated.forEach((node, index) => {
    positions.set(node.id, { x: toX((index % perRow) * columnWidth, nodeWidth), y: isolatedTop + Math.floor(index / perRow) * (nodeHeight + rowGap) });
  });

  const paths = new Map<string, Point[]>();
  for (const [id, path] of lanes) {
    const points = path.flatMap((vertex, index) => {
      const left = vertex.rank * columnWidth;
      if (index === 0) return [{ x: toX(left + nodeWidth), y: vertex.y }];
      if (index === path.length - 1) return [{ x: toX(left), y: vertex.y }];
      return [
        { x: toX(left), y: vertex.y },
        { x: toX(left + nodeWidth), y: vertex.y },
      ];
    });
    paths.set(id, back.has(id) ? points.reverse() : points);
  }

  const isolatedRows = Math.ceil(isolated.length / Math.max(1, perRow));
  return { width, height: isolatedRows > 0 ? isolatedTop + isolatedRows * (nodeHeight + rowGap) - rowGap : graphHeight, nodes: positions, edges: paths };
}

/** Smooth path through the points of an edge: curves between columns, straight lines within one. */
export function toPath(points: Point[]): string {
  let path = `M${points[0].x},${points[0].y}`;
  for (let i = 1; i < points.length; i++) {
    const [a, b] = [points[i - 1], points[i]];
    const middle = (a.x + b.x) / 2;
    path += a.y === b.y ? `L${b.x},${b.y}` : `C${middle},${a.y} ${middle},${b.y} ${b.x},${b.y}`;
  }
  return path;
}

/** Point on the curve between two points of an edge; the position runs from 0 to 1. */
export function pointOnCurve(a: Point, b: Point, position: number): Point {
  const middle = (a.x + b.x) / 2;
  const rest = 1 - position;
  const weights = [rest ** 3, 3 * rest * rest * position, 3 * rest * position * position, position ** 3];
  return { x: weights[0] * a.x + (weights[1] + weights[2]) * middle + weights[3] * b.x, y: (weights[0] + weights[1]) * a.y + (weights[2] + weights[3]) * b.y };
}
