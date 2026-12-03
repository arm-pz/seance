import { svg, clear } from './dom.js';

export const NODE_W = 184, NODE_H = 64, GAP_X = 96, GAP_Y = 34, PAD = 16;

const BREW_COLORS = ['#ff4d5e', '#f5b84b', '#8aa0ff', '#4fd1a5', '#c58bff'];

/** Longest-path layering over the full graph (disabled nodes keep their place). */
export function layout(graph) {
  const nodes = graph.nodes;
  const layer = new Map(nodes.map(n => [n.slug, 0]));
  for (const slug of graph.topologicalOrder) {
    for (const e of graph.edges) if (e.from === slug) layer.set(e.to, Math.max(layer.get(e.to), layer.get(slug) + 1));
  }
  const rows = new Map();
  const pos = new Map();
  for (const slug of graph.topologicalOrder) {
    const l = layer.get(slug);
    const r = rows.get(l) ?? 0; rows.set(l, r + 1);
    pos.set(slug, { x: PAD + l * (NODE_W + GAP_X), y: PAD + r * (NODE_H + GAP_Y), layer: l });
  }
  const maxLayer = Math.max(0, ...layer.values());
  const maxRows = Math.max(1, ...rows.values());
  return { pos, width: PAD * 2 + (maxLayer + 1) * NODE_W + maxLayer * GAP_X, height: PAD * 2 + maxRows * NODE_H + (maxRows - 1) * GAP_Y };
}

/** A node needs input when it expects an artifact and no enabled upstream node provides one. */
export function unmetInputs(graph, enabled) {
  const unmet = new Set();
  for (const n of graph.nodes) {
    if (!enabled.has(n.slug) || !n.input) continue;
    const provided = graph.edges.some(e => e.to === n.slug && enabled.has(e.from));
    if (!provided) unmet.add(n.slug);
  }
  return unmet;
}

export function renderGraph(container, graph, state, handlers) {
  clear(container);
  if (!graph.nodes.length) return;
  const { pos, width, height } = layout(graph);
  const unmet = unmetInputs(graph, state.enabled);
  const brews = [...new Set(graph.nodes.map(n => n.brew))];
  const color = (n) => BREW_COLORS[brews.indexOf(n.brew) % BREW_COLORS.length];

  const root = svg('svg', { width: '100%', style: `height:auto;min-width:${Math.min(width, 720)}px;max-width:${width}px`, viewBox: `0 0 ${width} ${height}`, role: 'group', 'aria-label': 'Directed acyclic graph of SkillSmith nodes' });
  root.append(svg('defs', {}, svg('marker', { id: 'arrow', viewBox: '0 0 10 10', refX: 9, refY: 5, markerWidth: 7, markerHeight: 7, orient: 'auto-start-reverse' },
    svg('path', { d: 'M0 0L10 5L0 10z', fill: '#4a5260' }))));

  for (const e of graph.edges) {
    const a = pos.get(e.from), b = pos.get(e.to);
    const x1 = a.x + NODE_W, y1 = a.y + NODE_H / 2, x2 = b.x, y2 = b.y + NODE_H / 2;
    const mx = (x1 + x2) / 2;
    const off = !(state.enabled.has(e.from) && state.enabled.has(e.to));
    root.append(svg('path', { d: `M${x1} ${y1} C${mx} ${y1} ${mx} ${y2} ${x2 - 2} ${y2}`, class: 'gedge' + (off ? ' off' : ''), 'marker-end': 'url(#arrow)' }));
    if (e.contract) {
      const t = svg('text', { x: mx, y: Math.min(y1, y2) + Math.abs(y2 - y1) / 2 - 6, 'text-anchor': 'middle', class: 'gedge-label' });
      t.textContent = e.contract.inferred ? 'report ~' : e.contract.name;
      root.append(t);
    }
  }

  for (const n of graph.nodes) {
    const p = pos.get(n.slug);
    const on = state.enabled.has(n.slug);
    const cls = ['gnode', state.selected === n.slug ? 'selected' : '', on ? '' : 'off', unmet.has(n.slug) ? 'unmet' : ''].filter(Boolean).join(' ');
    const g = svg('g', {
      class: cls, transform: `translate(${p.x} ${p.y})`, tabindex: 0, role: 'button',
      'aria-label': `${n.slug}, ${on ? 'included' : 'excluded'}${unmet.has(n.slug) ? ', needs input' : ''}. Press Enter for details, T to toggle.`,
      'aria-pressed': state.selected === n.slug ? 'true' : 'false',
    });
    g.addEventListener('click', () => handlers.onSelect(n.slug));
    g.addEventListener('keydown', (ev) => {
      if (ev.key === 'Enter' || ev.key === ' ') { ev.preventDefault(); handlers.onSelect(n.slug); }
      else if (ev.key === 't' || ev.key === 'T') { ev.preventDefault(); handlers.onToggle(n.slug); }
    });
    g.append(svg('rect', { class: 'body', width: NODE_W, height: NODE_H, rx: 10 }));
    g.append(svg('rect', { x: 0, y: 8, width: 4, height: NODE_H - 16, rx: 2, fill: color(n) }));
    const title = svg('text', { x: 16, y: 26, 'font-size': 12.5, 'font-weight': 600 });
    title.textContent = n.slug.length > 24 ? n.slug.slice(0, 23) + '…' : n.slug;
    const sub = svg('text', { x: 16, y: 46, 'font-size': 10.5, class: 'sub' });
    sub.textContent = unmet.has(n.slug) ? 'needs input artifact' : (n.brew.length > 26 ? n.brew.slice(0, 25) + '…' : n.brew);
    g.append(title, sub);

    const sw = svg('g', {
      class: 'switch' + (on ? ' on' : ''), transform: `translate(${NODE_W - 22} 14)`, role: 'switch', 'aria-checked': on ? 'true' : 'false',
      'aria-label': `Include ${n.slug} in export`, tabindex: 0,
    });
    sw.append(svg('circle', { class: 'track', r: 7, cx: 0, cy: 0 }), svg('path', { d: on ? 'M-3 0l2 2 4-4' : 'M-3 -3l6 6M3 -3l-6 6', stroke: on ? '#07110d' : '#8a93a0', 'stroke-width': 1.6, fill: 'none', 'stroke-linecap': 'round' }));
    sw.addEventListener('click', (ev) => { ev.stopPropagation(); handlers.onToggle(n.slug); });
    sw.addEventListener('keydown', (ev) => { if (ev.key === 'Enter' || ev.key === ' ') { ev.preventDefault(); ev.stopPropagation(); handlers.onToggle(n.slug); } });
    g.append(sw);
    root.append(g);
  }
  container.append(root);
}
