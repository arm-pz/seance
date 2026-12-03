import { api, ApiError } from './api.js';
import { h, svg, clear, add, link, copyText } from './dom.js';
import { renderGraph, unmetInputs } from './graph.js';

const $ = (id) => document.getElementById(id);
const state = { reports: { repo: null, url: null }, graph: null, enabled: new Set(), selected: null, domain: null, challenge: null, verified: false };

// ---------- catalogue status ----------
async function loadCatalogStatus() {
  const box = $('catalog-status');
  clear(box);
  try {
    const c = await api.catalog();
    const cls = c.status === 'Live' ? 'pill-pass' : c.status === 'Stale' ? 'pill-warn' : 'pill-crit';
    box.append(
      h('span', { class: `pill ${cls}`, title: (c.warnings || []).join(' ') || 'SkillSmith catalogue' }, `Catalogue ${c.status}`),
      h('span', { class: 'ml-2 text-muted' }, `${c.counts.skills} skills · ${c.counts.mods} mods · ${c.counts.workflows} workflows (live)`),
    );
  } catch (e) {
    box.append(h('span', { class: 'pill pill-crit' }, 'Catalogue unavailable'), h('span', { class: 'ml-2 text-muted' }, e.detail || 'Retrying on next action.'));
  }
}

// ---------- tabs ----------
function initTabs() {
  const tabs = [$('tab-repo'), $('tab-url')];
  const panels = [$('panel-repo'), $('panel-url')];
  const select = (i) => tabs.forEach((t, j) => {
    t.setAttribute('aria-selected', String(i === j));
    t.tabIndex = i === j ? 0 : -1;
    panels[j].classList.toggle('hidden', i !== j);
  });
  tabs.forEach((t, i) => {
    t.addEventListener('click', () => select(i));
    t.addEventListener('keydown', (ev) => {
      if (ev.key === 'ArrowRight' || ev.key === 'ArrowLeft') { const n = (i + 1) % 2; select(n); tabs[n].focus(); }
    });
  });
}

function showError(msg) {
  const el = $('start-error');
  if (!msg) { el.classList.add('hidden'); return; }
  el.textContent = msg; el.classList.remove('hidden');
}

async function busy(button, label, fn) {
  const old = button.textContent;
  button.disabled = true; button.textContent = label; showError('');
  try { return await fn(); }
  catch (e) { showError(e instanceof ApiError ? `${e.title}${e.detail ? ': ' + e.detail : ''}` : 'Could not reach the server.'); return null; }
  finally { button.disabled = false; button.textContent = old; }
}

// ---------- repo ----------
function initRepo() {
  $('repo-form').addEventListener('submit', async (ev) => {
    ev.preventDefault();
    const report = await busy($('repo-go'), 'Examining…', () => api.repo($('repo-input').value.trim()));
    if (report) { state.reports.repo = report; afterReport('repo'); }
  });
}

// ---------- url verification ----------
function initUrl() {
  $('domain-form').addEventListener('submit', async (ev) => {
    ev.preventDefault();
    const domain = $('domain-input').value.trim();
    const ch = await busy($('domain-init'), 'Requesting…', () => api.verifyInit(domain));
    if (!ch) return;
    state.domain = ch.domain; state.challenge = ch; state.verified = false;
    renderVerify();
  });
}

function copyRow(label, value) {
  const btn = h('button', { type: 'button', class: 'btn-secondary !px-2 !py-1 text-xs' }, 'Copy');
  btn.addEventListener('click', () => copyText(value, btn));
  return h('div', { class: 'space-y-1' }, h('div', { class: 'flex items-center justify-between gap-2' }, h('span', { class: 'text-xs uppercase tracking-wide text-muted' }, label), btn), h('div', { class: 'code' }, value));
}

function renderVerify(message) {
  const box = $('verify-box'); clear(box); box.classList.remove('hidden');
  const c = state.challenge;
  if (state.verified) {
    const run = h('button', { type: 'button', class: 'btn-primary' }, 'Run preflight scan');
    run.addEventListener('click', async () => {
      const report = await busy(run, 'Scanning…', () => api.url(state.domain));
      if (report) { state.reports.url = report; afterReport('url'); }
    });
    box.append(h('p', { class: 'text-pass' }, `Ownership of ${state.domain} verified. ${message || ''}`), run);
    return;
  }
  const check = h('button', { type: 'button', class: 'btn-primary' }, 'Check verification');
  check.addEventListener('click', async () => {
    const r = await busy(check, 'Checking…', () => api.verifyCheck(state.domain));
    if (!r) return;
    if (r.verified) { state.verified = true; renderVerify(r.expiresAt ? `Valid until ${new Date(r.expiresAt).toLocaleTimeString()}.` : ''); }
    else renderVerify(r.message);
  });
  add(box,
    h('p', {}, `Prove you own ${c.domain} with either method. The token expires at ${new Date(c.expiresAt).toLocaleTimeString()}.`),
    h('div', { class: 'grid gap-4 md:grid-cols-2' },
      h('div', { class: 'space-y-2' }, h('h3', { class: 'font-semibold' }, 'Option A · DNS TXT record'), copyRow('Name', c.dns.name), copyRow('Value', c.dns.value)),
      h('div', { class: 'space-y-2' }, h('h3', { class: 'font-semibold' }, 'Option B · well-known file'), copyRow('URL', c.file.url), copyRow('File content', c.file.content)),
    ),
    message ? h('p', { class: 'text-warn' }, message) : null,
    check,
  );
}

// ---------- reports ----------
const SEV = { Critical: ['crit', 'pill-crit'], Warning: ['warn', 'pill-warn'], Inconclusive: ['inc', 'pill-inc'], Pass: ['pass', 'pill-pass'] };

function scoreRing(score) {
  const r = 42, c = 2 * Math.PI * r;
  const color = score >= 80 ? '#4fd1a5' : score >= 50 ? '#f5b84b' : '#ff4d5e';
  return svg('svg', { width: 112, height: 112, viewBox: '0 0 112 112', role: 'img', 'aria-label': `Vitality score ${score} out of 100` },
    svg('circle', { cx: 56, cy: 56, r, fill: 'none', stroke: '#1c2027', 'stroke-width': 9 }),
    svg('circle', { cx: 56, cy: 56, r, fill: 'none', stroke: color, 'stroke-width': 9, 'stroke-linecap': 'round', 'stroke-dasharray': `${(score / 100) * c} ${c}`, transform: 'rotate(-90 56 56)' }),
    (() => { const t = svg('text', { x: 56, y: 62, 'text-anchor': 'middle', 'font-size': 26, 'font-weight': 700, fill: color }); t.textContent = String(score); return t; })(),
  );
}

function findingCard(f) {
  const [cls, pill] = SEV[f.severity] || SEV.Inconclusive;
  return h('li', { class: `finding ${cls}` },
    h('div', { class: 'flex flex-wrap items-center gap-2' }, h('span', { class: `pill ${pill}` }, f.severity), h('span', { class: 'font-medium' }, f.title), h('span', { class: 'text-xs text-muted' }, f.category)),
    f.detail ? h('p', { class: 'mt-1 text-sm text-muted' }, f.detail) : null,
    f.evidence ? h('p', { class: 'mt-1 break-words font-mono text-xs text-ink/80' }, f.evidence) : null,
    f.signals?.length ? h('p', { class: 'mt-1 flex flex-wrap gap-1' }, f.signals.map(s => h('span', { class: 'pill pill-muted font-mono' }, s))) : null,
  );
}

function reportCard(report) {
  const by = (s) => report.findings.filter(f => f.severity === s);
  const counts = ['Critical', 'Warning', 'Inconclusive', 'Pass'].map(s => h('span', { class: `pill ${SEV[s][1]}` }, `${by(s).length} ${s}`));
  const attention = report.findings.filter(f => f.severity !== 'Pass');
  const passes = by('Pass');
  return h('article', { class: 'card p-5' },
    h('div', { class: 'flex flex-wrap items-center gap-5' },
      scoreRing(report.vitalityScore),
      h('div', { class: 'min-w-0 flex-1 space-y-2' },
        h('p', { class: 'text-xs uppercase tracking-wide text-muted' }, report.kind === 'Repo' ? 'Repository' : 'Live site'),
        h('p', { class: 'break-all font-mono text-lg' }, report.kind === 'Repo' ? link(`https://github.com/${report.target}`, report.target, 'hover:underline') : report.target),
        h('div', { class: 'flex flex-wrap gap-2' }, counts),
        h('p', { class: 'text-xs text-muted' }, `Vitality score: 100 minus 20 per Critical, 7 per Warning, 2 per Inconclusive. Inconclusive means a check could not run; it is never counted as a pass.`),
      )),
    attention.length ? h('ul', { class: 'mt-4 space-y-2' }, attention.map(findingCard)) : h('p', { class: 'mt-4 text-pass' }, 'Nothing needs attention.'),
    passes.length ? h('details', { class: 'mt-3' }, h('summary', { class: 'cursor-pointer text-sm text-muted' }, `${passes.length} passing checks`), h('ul', { class: 'mt-2 space-y-2' }, passes.map(findingCard))) : null,
  );
}

async function afterReport(kind) {
  $('report-section').classList.remove('hidden');
  const wrap = $('reports'); clear(wrap);
  for (const k of ['repo', 'url']) if (state.reports[k]) wrap.append(reportCard(state.reports[k]));
  $('report-section').scrollIntoView({ behavior: 'smooth', block: 'start' });
  await replan();
}

// ---------- graph ----------
async function replan() {
  const reports = Object.values(state.reports).filter(Boolean);
  if (!reports.length) return;
  $('graph-section').classList.remove('hidden');
  try {
    state.graph = await api.plan(reports);
  } catch (e) {
    state.graph = null;
    $('graph-warnings').replaceChildren(h('p', { class: 'text-crit' }, e instanceof ApiError ? `${e.title}: ${e.detail}` : 'Could not plan the graph.'));
    return;
  }
  state.enabled = new Set(state.graph.nodes.map(n => n.slug));
  state.selected = null;
  drawGraph();
  loadCatalogStatus();
}

function drawGraph() {
  const g = state.graph;
  const warns = $('graph-warnings'); clear(warns);
  for (const w of g.warnings || []) warns.append(h('p', { class: 'rounded border border-warn/40 bg-warn/5 px-3 py-1.5 text-warn' }, w));

  const wrap = $('graph-wrap'); clear(wrap);
  const empty = g.nodes.length === 0;
  $('export-bundle').disabled = empty || state.enabled.size === 0;
  $('copy-installs').disabled = empty || state.enabled.size === 0;
  if (empty) {
    wrap.append(h('p', { class: 'p-6 text-pass' }, 'No SkillSmith remediation nodes are needed for these findings.'));
  } else {
    renderGraph(wrap, g, state, { onSelect: select, onToggle: toggle });
  }
  renderPanel();
}

function select(slug) { state.selected = slug; drawGraph(); focusNode(slug); }
function toggle(slug) {
  if (state.enabled.has(slug)) state.enabled.delete(slug); else state.enabled.add(slug);
  drawGraph(); focusNode(slug);
}
function focusNode(slug) {
  const idx = state.graph.nodes.findIndex(n => n.slug === slug);
  const el = $('graph-wrap').querySelectorAll('g.gnode')[idx];
  if (el) el.focus({ preventScroll: true });
}

function contractLine(label, c) {
  return h('div', {}, h('dt', { class: 'text-xs uppercase tracking-wide text-muted' }, label),
    h('dd', { class: 'font-mono' }, c ? [c.name, h('span', { class: 'ml-1 text-xs text-muted' }, `${c.mediaType}${c.inferred ? ' · inferred' : ''}`)] : 'none'));
}

function renderPanel() {
  const p = $('node-panel'); clear(p);
  const n = state.graph?.nodes.find(x => x.slug === state.selected);
  if (!n) { p.append(h('p', { class: 'text-muted' }, 'Select a node to see its SkillSmith page, artifact contract and install command.')); return; }
  const enabled = state.enabled.has(n.slug);
  const unmet = unmetInputs(state.graph, state.enabled).has(n.slug);
  const copyBtn = h('button', { type: 'button', class: 'btn-secondary !px-2 !py-1 text-xs' }, 'Copy');
  copyBtn.addEventListener('click', () => copyText(n.installCommand, copyBtn));
  const cb = h('input', { type: 'checkbox', id: 'node-enabled', class: 'h-4 w-4 accent-[#ff4d5e]' });
  cb.checked = enabled;
  cb.addEventListener('change', () => toggle(n.slug));
  add(p,
    h('h3', { class: 'break-words text-base font-semibold' }, n.title),
    h('p', { class: 'mt-1 text-xs text-muted' }, `${n.type} · ${n.brew}`),
    h('p', { class: 'mt-3' }, link(n.skillsmithUrl, 'Open on skillsmith.tech ↗', 'inline-block rounded-md bg-crit px-3 py-1.5 text-sm font-semibold text-black hover:brightness-110')),
    h('label', { class: 'mt-4 flex items-center gap-2', for: 'node-enabled' }, cb, 'Include in export'),
    unmet ? h('p', { class: 'mt-2 rounded border border-warn/40 bg-warn/5 p-2 text-warn' }, `Needs ${n.input?.name}. No enabled upstream node provides it; you will supply it manually.`) : null,
    h('dl', { class: 'mt-4 space-y-2' }, contractLine('Takes', n.input), contractLine('Hands off', n.output)),
    h('div', { class: 'mt-4' }, h('div', { class: 'mb-1 flex items-center justify-between' }, h('span', { class: 'text-xs uppercase tracking-wide text-muted' }, 'Install'), copyBtn), h('div', { class: 'code' }, n.installCommand)),
    n.reasons?.length ? h('div', { class: 'mt-4' }, h('p', { class: 'mb-1 text-xs uppercase tracking-wide text-muted' }, 'Because of'), h('p', { class: 'flex flex-wrap gap-1' }, n.reasons.map(r => h('span', { class: 'pill pill-muted font-mono' }, r)))) : null,
  );
}

// ---------- export ----------
function enabledOrder() { return state.graph.topologicalOrder.filter(s => state.enabled.has(s)); }

function initExport() {
  $('copy-installs').addEventListener('click', () => {
    const cmds = enabledOrder().map(s => state.graph.nodes.find(n => n.slug === s).installCommand);
    copyText(cmds.join('\n'), $('copy-installs'));
  });
  $('export-bundle').addEventListener('click', async () => {
    const status = $('export-status');
    const nodes = enabledOrder();
    const edges = state.graph.edges.filter(e => state.enabled.has(e.from) && state.enabled.has(e.to)).map(e => ({ from: e.from, to: e.to }));
    status.textContent = 'Compiling bundle…';
    try {
      const blob = await api.bundle({ nodes, edges, target: state.reports.repo?.target ?? null });
      const url = URL.createObjectURL(blob);
      const a = h('a', { href: url, download: 'seance-kiro-bundle.zip' });
      document.body.append(a); a.click(); a.remove();
      setTimeout(() => URL.revokeObjectURL(url), 5000);
      status.textContent = 'Downloaded seance-kiro-bundle.zip. Unzip it into your project root so .kiro/ lands next to your code, then set the Seance path in .kiro/settings/mcp.json.';
    } catch (e) {
      status.textContent = e instanceof ApiError ? `${e.title}: ${e.detail}` : 'Export failed.';
    }
  });
}

initTabs(); initRepo(); initUrl(); initExport(); loadCatalogStatus();
