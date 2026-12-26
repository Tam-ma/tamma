// @vitest-environment jsdom
import * as React from 'react';
import ELK from 'elkjs/lib/elk.bundled.js';
import { cleanup, fireEvent, render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { checkLayout } from './layoutChecks';
import { nextTrail, oneLevel, onlyTrail, stepCount, trailTo } from './oneLevel';
import { failureRouteCount, layoutKey, layoutWorkflow, shownRoutes, type LayoutEngine } from './routedLayout';
import type { WorkflowEdge, WorkflowMetadata, WorkflowNode } from './types';
import { WorkflowMap } from './WorkflowMap';
import { WorkflowViewer } from './WorkflowViewer';

beforeAll(() => {
  globalThis.ResizeObserver ??= class {
    private readonly cb: ResizeObserverCallback;
    constructor(cb: ResizeObserverCallback) {
      this.cb = cb;
    }
    observe(target: Element): void {
      this.cb([{ target, contentRect: { width: 800, height: 600 } } as ResizeObserverEntry], this as unknown as ResizeObserver);
    }
    unobserve(): void {}
    disconnect(): void {}
  } as unknown as typeof ResizeObserver;
  Object.defineProperties(HTMLElement.prototype, { offsetHeight: { configurable: true, get: () => 600 }, offsetWidth: { configurable: true, get: () => 800 } });
  (globalThis as unknown as Record<string, unknown>)['DOMMatrixReadOnly'] ??= class {
    m22 = 1;
  };
});
afterEach(cleanup);

const step = (id: string, more: Partial<WorkflowNode> = {}): WorkflowNode => ({ id, name: id, className: 'X', kind: 'activity', description: '', inputs: [], outputs: [], outcomes: [], interactions: [], ...more });
const box = (id: string, name: string, target: string): WorkflowNode => step(id, { name, kind: 'dispatch-subworkflow', subWorkflowId: target, subWorkflowResolves: true, stage: id });
const flow = (id: string, nodes: WorkflowNode[], edges: WorkflowEdge[], more: Partial<WorkflowMetadata> = {}): WorkflowMetadata => ({ id, name: `Flow ${id}`, description: '', nodes, edges, ...more });

/** Made up: a soup kitchen whose cooking part is entered at two steps and can send the reader back to the shopping. */
const kitchen = (): WorkflowMetadata[] => [
  flow('soup', [{ ...box('shop', 'Buy the food', 'soup-shop'), isStart: true }, box('cook', 'Cook the soup', 'soup-cook'), box('end', 'Serve', 'soup-end')], [
    { from: 'shop', to: 'cook', label: 'all bought', enterAt: 'begin' },
    { from: 'shop', to: 'cook', label: 'stock is left', enterAt: 'warm' },
    { from: 'cook', to: 'shop', label: 'salt is missing', enterAt: 'begin' },
    { from: 'cook', to: 'end', label: 'ready', enterAt: 'begin' },
    { from: 'cook', to: 'end', label: 'stopped by the person', enterAt: 'begin', kind: 'stop' },
  ], { stages: ['shop', 'cook', 'end'].map((id) => ({ id, name: id })), stageLinks: [{ from: 'shop', to: 'cook', label: 'food is there' }] }),
  flow('soup-shop', [step('in_begin', { kind: 'entry', enterAt: 'begin', isStart: true }), step('list'), step('out', { kind: 'exit', name: 'all bought' }), step('out2', { kind: 'exit', name: 'stock is left' })], [
    { from: 'in_begin', to: 'list' }, { from: 'list', to: 'out', label: 'paid' }, { from: 'list', to: 'out2', label: 'nothing to buy' },
  ]),
  flow('soup-cook', [
    step('in_begin', { kind: 'entry', enterAt: 'begin', isStart: true }), step('in_warm', { kind: 'entry', enterAt: 'warm' }),
    step('peel'), step('boil', { kind: 'dispatch-subworkflow', subWorkflowId: 'heat', subWorkflowResolves: true }), step('taste', { kind: 'decision' }),
    step('out_salt', { kind: 'exit', name: 'salt is missing' }), step('out_ready', { kind: 'exit', name: 'ready' }), step('out_stop', { kind: 'exit', name: 'stopped by the person' }),
    step('repair', { recovery: true }),
  ], [
    { from: 'in_begin', to: 'peel' }, { from: 'in_warm', to: 'boil' }, { from: 'peel', to: 'boil', label: 'peeled' }, { from: 'boil', to: 'taste', label: 'hot' },
    { from: 'taste', to: 'boil', label: 'too cold' }, { from: 'taste', to: 'out_salt', label: 'bland' }, { from: 'taste', to: 'out_ready', label: 'good' },
    { from: 'boil', to: 'out_stop', label: 'stopped by the person', kind: 'stop' }, { from: 'boil', to: 'repair', label: 'failed' }, { from: 'repair', to: 'boil', label: 'again' },
  ]),
  flow('soup-end', [step('in_begin', { kind: 'entry', enterAt: 'begin', isStart: true }), step('serve', { kind: 'terminal' })], [{ from: 'in_begin', to: 'serve' }]),
  flow('heat', [step('on', { isStart: true }), step('off', { kind: 'terminal' })], [{ from: 'on', to: 'off' }]),
  flow('tea', [step('kettle', { kind: 'dispatch-subworkflow', subWorkflowId: 'heat', subWorkflowResolves: true, isStart: true })], []),
];
const view = (id: string, all = kitchen()): WorkflowMetadata => oneLevel(all, all.find((w) => w.id === id)!);
const engine = new ELK() as unknown as LayoutEngine;

describe('one level per map', () => {
  it('shows a flow that is opened as one box with its number of steps, and nothing from inside', () => {
    const main = view('soup');
    expect(main.nodes.map((n) => [n.id, n.stepCount])).toEqual([['shop', 1], ['cook', 3], ['end', 1]]);
    expect(stepCount(kitchen()[2]!)).toBe(3);
    // Two routes between the same boxes are one line with the words of the file.
    expect(shownRoutes(main, false).map((r) => [r.from, r.to, r.label])).toEqual([['shop', 'cook', 'food is there'], ['cook', 'shop', 'salt is missing'], ['cook', 'end', 'ready']]);
  });

  it('names where a part is entered from and where it goes next, with the words of the larger flow', () => {
    const cook = view('soup-cook');
    expect(cook.nodes.map((n) => n.name)).toEqual(['from: Buy the food', 'peel', 'boil', 'taste', 'to: Buy the food', 'to: Serve', 'repair']);
    expect(cook.nodes.filter((n) => n.goTo).map((n) => n.goTo)).toEqual(['soup-shop', 'soup-shop', 'soup-end']);
    expect(cook.edges.filter((e) => e.from === 'in:shop').map((e) => [e.to, e.label])).toEqual([['peel', 'all bought'], ['boil', 'stock is left']]);
    expect(cook.edges.filter((e) => e.to.startsWith('out:')).map((e) => [e.from, e.to, e.label])).toEqual([['taste', 'out:shop', 'bland'], ['taste', 'out:end', 'good'], ['boil', 'out:end', 'stopped by the person']]);
    expect(failureRouteCount(cook)).toBe(3);
  });

  it('hides a marker that only a stop leads to together with the stop', async () => {
    const all = kitchen();
    all[0]!.edges = all[0]!.edges.filter((e) => e.label !== 'ready');
    all[2]!.edges = all[2]!.edges.filter((e) => e.to !== 'out_ready');
    all[2]!.nodes = all[2]!.nodes.filter((n) => n.id !== 'out_ready');
    const cook = view('soup-cook', all);
    expect((await layoutWorkflow(cook, engine)).nodes.map((n) => n.id)).not.toContain('out:end');
    const shown = await layoutWorkflow(cook, engine, { failureRoutes: true });
    expect(shown.nodes.map((n) => n.id)).toContain('out:end');
    expect(shown.nodes.find((n) => n.id === 'boil')!.markers.map((m) => m.text)).toContain('stopped by the person → Serve');
  });

  it('shows the names of the file when the larger flow is not there', () => {
    const [, , cook] = kitchen();
    const alone = oneLevel([cook!], cook!);
    expect(alone.nodes.filter((n) => n.kind === 'exit').map((n) => n.name)).toEqual(['salt is missing', 'ready', 'stopped by the person']);
    expect(alone.nodes.some((n) => n.goTo !== undefined)).toBe(false);
    expect(alone.nodes.find((n) => n.id === 'peel')?.isStart).toBe(true);
  });

  it('draws every level without faults, and draws again when a step count changes', async () => {
    for (const w of kitchen()) {
      for (const compact of [false, true]) {
        const { throughBox, onTop, labelHits, labelFar, boxHits, outside } = checkLayout(await layoutWorkflow(oneLevel(kitchen(), w), engine, { compact, failureRoutes: true }));
        expect([throughBox, onTop, labelHits, labelFar, boxHits, outside].flat(), w.id).toEqual([]);
      }
    }
    const more = kitchen();
    more[4]!.nodes.push(step('wait'));
    expect(layoutKey(view('soup-cook', more))).not.toBe(layoutKey(view('soup-cook')));
  });

  it('keeps every route into and out of a part: stops, doubles, and ways in that nobody uses', async () => {
    const all = kitchen();
    all[0]!.edges.push({ from: 'cook', to: 'shop', label: 'ready', enterAt: 'begin' }, { from: 'shop', to: 'end', label: 'shop is closed', enterAt: 'begin', kind: 'stop' });
    all[2]!.nodes.push(step('in_spare', { name: 'At the tasting', kind: 'entry', enterAt: 'spare' }));
    all[2]!.edges.push({ from: 'in_spare', to: 'taste' });
    const cook = view('soup-cook', all);
    expect(cook.edges.filter((e) => e.label === 'good').map((e) => e.to)).toEqual(['out:end', 'out:shop']);
    expect(cook.nodes.find((n) => n.id === 'in_spare')?.name).toBe('At the tasting');
    const end = view('soup-end', all);
    const stops = end.edges.filter((e) => e.kind === 'stop').map((e) => [e.from, e.to, e.label]);
    expect(stops).toEqual([['in:cook', 'serve', 'stopped by the person'], ['in:shop', 'serve', 'shop is closed']]);
    // The shop leads here only by a stop, the kitchen also when the soup is ready.
    expect((await layoutWorkflow(end, engine)).nodes.map((n) => n.id)).toEqual(['in:cook', 'serve']);
    const shown = await layoutWorkflow(end, engine, { failureRoutes: true });
    expect(shown.nodes.flatMap((n) => n.markers.map((m) => [n.id, m.text])).sort()).toEqual([['in:cook', 'stopped by the person → serve'], ['in:shop', 'shop is closed → serve']]);
  });

  it('keeps a way that goes straight through a part, and a stop that only the larger flow knows', async () => {
    const all = kitchen();
    all[2]!.nodes.push(step('in_skip', { kind: 'entry', enterAt: 'skip' }));
    all[2]!.edges.push({ from: 'in_skip', to: 'out_ready' });
    all[0]!.edges.push({ from: 'shop', to: 'cook', label: 'soup was a gift', enterAt: 'skip' });
    const cook = view('soup-cook', all);
    expect(cook.edges.filter((e) => e.label === 'soup was a gift')).toEqual([{ from: 'in:shop', to: 'out:end', label: 'soup was a gift' }]);
    expect((await layoutWorkflow(cook, engine)).edges.some((e) => e.from === 'in:shop' && e.to === 'out:end')).toBe(true);
    // The first way in goes straight through: there is no step to mark as the start, so its name stays.
    const through = flow('pass', [step('in', { name: 'At the beginning', kind: 'entry', isStart: true }), step('out', { name: 'done', kind: 'exit' })], [{ from: 'in', to: 'out' }]);
    expect(oneLevel([through], through).edges).toEqual([{ from: 'in', to: 'out' }]);
    // A stop written on that way stays a stop, alone and inside a larger flow.
    const halted = flow('halted', through.nodes, [{ from: 'in', to: 'out', kind: 'stop', label: 'cancelled' }]);
    const alone = oneLevel([halted], halted);
    expect(alone.edges).toEqual([{ from: 'in', to: 'out', kind: 'stop', label: 'cancelled' }]);
    expect(failureRouteCount(alone)).toBe(1);
    expect(shownRoutes(alone, false)).toEqual([]);
    const around = flow('around', [step('before'), box('mid', 'Middle', 'halted'), step('after')], [{ from: 'before', to: 'mid', label: 'go' }, { from: 'mid', to: 'after', label: 'done' }]);
    expect(oneLevel([around, halted], halted).edges).toEqual([{ from: 'in:before', to: 'out:after', label: 'go', kind: 'stop' }]);

    const bought = kitchen();
    bought[0]!.edges.push({ from: 'shop', to: 'end', label: 'shop is closed', enterAt: 'begin', kind: 'stop' });
    bought[1]!.nodes.push(step('out3', { kind: 'exit', name: 'shop is closed' }));
    bought[1]!.edges.push({ from: 'list', to: 'out3', label: 'no light' });
    const shop = view('soup-shop', bought);
    expect(shop.edges.find((e) => e.label === 'no light')?.kind).toBe('stop');
    expect(shop.nodes.find((n) => n.id === 'out:end')?.recovery).toBe(true);
    expect(failureRouteCount(shop)).toBe(1);
  });

  it('shows the words of a route in full on the phone map too', async () => {
    const wf = flow('words', [step('a'), step('b')], [{ from: 'a', to: 'b', label: 'continue at the questions' }]);
    expect((await layoutWorkflow(wf, engine, { compact: true })).edges[0]?.labelText).toBe('continue at the questions');
  });

  it('names the parts of the larger flow the reader came from, and of none when that is not known', () => {
    const all = kitchen();
    all.push(flow('stew', [box('hunt', 'Hunt', 'tea'), box('pot', 'Fill the pot', 'soup-cook')], [{ from: 'hunt', to: 'pot', label: 'game', enterAt: 'begin' }]));
    const cook = all[2]!;
    const names = (parent?: string): string[] => oneLevel(all, cook, parent).nodes.filter((n) => n.kind === 'entry').map((n) => n.name);
    // The other way in belongs to the soup.
    expect(names('stew')).toEqual(['from: Hunt']);
    expect(names('soup')).toEqual(['from: Buy the food']);
    expect(names()).toEqual(['in_warm']);
    expect(oneLevel(all, cook).nodes.some((n) => n.goTo !== undefined)).toBe(false);
  });

  it('knows the way back: as opened, or the only one there is', () => {
    const all = kitchen();
    expect(onlyTrail(all, 'soup-cook')).toEqual(['soup', 'soup-cook']);
    // Two flows open this one: without a way that was walked, none is made up.
    expect(onlyTrail(all, 'heat')).toEqual(['heat']);
    expect(nextTrail(all, ['soup', 'soup-cook'], 'heat')).toEqual(['soup', 'soup-cook', 'heat']);
    expect(nextTrail(all, ['soup', 'soup-cook', 'heat'], 'soup')).toEqual(['soup']);
    expect(nextTrail(all, ['soup', 'soup-cook'], 'soup-end', true)).toEqual(['soup', 'soup-end']);
    // The kitchen also opens the serving part itself: a box goes down, a marker stays in the larger flow.
    all[2]!.nodes.push(box('try', 'Try it', 'soup-end'));
    expect(nextTrail(all, ['soup', 'soup-cook'], 'soup-end')).toEqual(['soup', 'soup-cook', 'soup-end']);
    expect(nextTrail(all, ['soup', 'soup-cook'], 'soup-end', true)).toEqual(['soup', 'soup-end']);
    expect(trailTo(all, 'heat', ['tea', 'heat'], ['soup', 'soup-cook', 'heat'])).toEqual(['tea', 'heat']);
    // The page keeps the ways and has none here: the one walked before is not this one.
    expect(trailTo(all, 'heat', null, ['soup', 'soup-cook', 'heat'])).toEqual(['heat']);
    // A saved way that no longer exists is not shown.
    expect(trailTo(all, 'heat', ['soup-end', 'heat'], undefined)).toEqual(['heat']);
  });
});

describe.each([['WorkflowViewer', WorkflowViewer], ['WorkflowMap', WorkflowMap]] as const)('%s', (_name, View) => {
  function Page({ all, first = 'soup', onOpen }: { all: WorkflowMetadata[]; first?: string; onOpen?: (id: string) => void }) {
    const [at, setAt] = React.useState(first);
    const [picked, setPicked] = React.useState<string>();
    return <View metadata={all} workflowId={at} {...(picked !== undefined ? { stepId: picked } : {})} onStepChange={(s) => setPicked(s ?? undefined)} onNavigate={(id) => { onOpen?.(id); setAt(id); }} />;
  }

  it('opens the next level with a click, follows the markers and goes back by the path', async () => {
    const all = kitchen();
    const onOpen = vi.fn();
    render(<Page all={all} onOpen={onOpen} />);
    const cook = await screen.findByRole('button', { name: 'Cook the soup (Opens a flow, 3 steps)' });
    cook.focus();
    fireEvent.click(cook);
    expect(document.activeElement?.textContent).toBe('Flow soup-cook');
    await screen.findByRole('button', { name: /^taste/ });
    expect(screen.queryByRole('button', { name: /^Cook the soup/ })).toBeNull();
    const path = within(screen.getByRole('navigation'));
    expect(path.getByText('Flow soup-cook').getAttribute('aria-current')).toBe('page');
    fireEvent.click(await screen.findByRole('button', { name: 'to: Serve (open this part)' }));
    await screen.findByRole('button', { name: /^serve/ });
    fireEvent.click(within(screen.getByRole('navigation')).getByRole('button', { name: 'Flow soup' }));
    await screen.findByRole('button', { name: /^Cook the soup/ });
    expect(screen.queryByRole('navigation')).toBeNull();
    expect(document.activeElement?.getAttribute('role')).toBe('region');
    expect(onOpen.mock.calls.flat()).toEqual(['soup-cook', 'soup-end', 'soup']);
  });

  it('marks what leads out, what comes in and what opens a flow', async () => {
    const { container } = render(<Page all={kitchen()} first="soup-cook" />);
    await screen.findByRole('button', { name: /^to: Serve/ });
    const marked = (attr: string) => [...container.querySelectorAll(`[${attr}="true"]`)].map((n) => n.textContent?.replace(/\d+ steps?i?$|\s/g, '')).sort();
    expect(marked('data-out')).toEqual(['to:Buythefood', 'to:Serve']);
    expect(marked('data-opens')).toEqual(['boil']);
    expect(screen.getByText('Leads out')).toBeTruthy();
    expect(screen.getByText('Comes in')).toBeTruthy();
    cleanup();
    render(<Page all={kitchen()} />);
    await screen.findByRole('button', { name: /^Cook the soup/ });
    expect(screen.queryByText('Leads out')).toBeNull();
    expect(screen.queryByText('Comes in')).toBeNull();
  });

  it('dims nothing on a map that opens under a resting mouse', async () => {
    const user = userEvent.setup();
    const { container } = render(<Page all={kitchen()} />);
    const dimmed = () => container.querySelector('[data-dim="true"]');
    const cook = await screen.findByRole('button', { name: /^Cook the soup/ });
    await user.hover(cook);
    expect(dimmed()).not.toBeNull();
    await user.click(cook);
    const taste = await screen.findByRole('button', { name: /^taste/ });
    expect(dimmed()).toBeNull();
    fireEvent.pointerOver(taste);
    expect(dimmed()).toBeNull();
    await user.hover(taste);
    expect(dimmed()).not.toBeNull();
  });

  it('forgets what the mouse was on when the reader comes back to a map', async () => {
    const user = userEvent.setup();
    const { container } = render(<Page all={kitchen()} />);
    const cook = await screen.findByRole('button', { name: /^Cook the soup/ });
    await user.hover(cook);
    expect(container.querySelector('[data-dim="true"]')).not.toBeNull();
    fireEvent.click(cook);
    await screen.findByRole('button', { name: /^taste/ });
    fireEvent.click(screen.getByRole('button', { name: 'Flow soup' }));
    await screen.findByRole('button', { name: /^Cook the soup/ });
    expect(container.querySelector('[data-dim="true"]')).toBeNull();
  });

  it('keeps the details of a box that opens a flow behind a button of their own', async () => {
    const onOpen = vi.fn();
    const picked = vi.fn();
    render(<View metadata={kitchen()} onNavigate={onOpen} onStepChange={picked} />);
    fireEvent.click(await screen.findByRole('button', { name: 'Details of Cook the soup' }));
    expect(onOpen).not.toHaveBeenCalled();
    expect(picked).toHaveBeenLastCalledWith('cook');
  });

  it('says how many failure and stop routes are hidden, and shows them on request', async () => {
    render(<Page all={kitchen()} first="soup-cook" />);
    await screen.findByText('3 failure and stop routes are hidden');
    fireEvent.click(screen.getByRole('checkbox', { name: 'Show failure and stop routes' }));
    await screen.findByRole('button', { name: 'Route from boil to repair: failed' });
    expect(screen.queryByText(/are hidden/)).toBeNull();
  });

  it('opens the details instead when the page has nowhere to go', async () => {
    const picked = vi.fn();
    render(<View metadata={kitchen()} onStepChange={picked} />);
    fireEvent.click(await screen.findByRole('button', { name: /^Cook the soup/ }));
    expect(picked).toHaveBeenCalledWith('cook');
    expect(screen.queryByRole('button', { name: 'Details of Cook the soup' })).toBeNull();
  });

  it('does not offer a flow that the page cannot show', async () => {
    const go = vi.fn();
    render(<View metadata={kitchen()} workflowId="soup-cook" stepId="boil" onNavigate={go} subWorkflowHref={(id) => (id === 'soup-end' ? '/end' : undefined)} />);
    await screen.findByRole('button', { name: 'to: Serve (open this part)' });
    expect(screen.queryByRole('button', { name: /Open workflow|heat →/ })).toBeNull();
    expect(within(screen.getByRole('navigation')).queryByRole('button')).toBeNull();
    expect(within(screen.getByRole('navigation')).getByText('Flow soup')).toBeTruthy();
  });

  it('does not offer it in the details of a route either', async () => {
    const all = kitchen();
    all[0]!.edges.find((e) => e.label === 'ready')!.kind = 'stop';
    render(<View metadata={all} workflowId="soup-cook" onNavigate={vi.fn()} subWorkflowHref={(id) => (id === 'soup' ? '/soup' : undefined)} />);
    fireEvent.click(await screen.findByRole('checkbox'));
    fireEvent.click((await screen.findAllByRole('button', { name: /good/ }))[0]!);
    const dialog = within(await screen.findByRole('dialog'));
    expect(dialog.getByRole('button', { name: /to: Serve/ }).hasAttribute('disabled')).toBe(true);
    expect(dialog.getByRole('button', { name: /taste/ }).hasAttribute('disabled')).toBe(false);
  });

  it('hides the ways to and from a failure step of the larger flow, and marks where the first try begins', async () => {
    const all = [...kitchen().filter((w) => w.id !== 'soup'), flow('try', [{ ...box('cook', 'Try to cook', 'soup-cook'), isStart: true }, box('bye', 'Serve', 'soup-end'), step('fix', { name: 'Call for help', recovery: true })], [
      { from: 'cook', to: 'bye', label: 'ready' }, { from: 'cook', to: 'fix', label: 'salt is missing' }, { from: 'fix', to: 'cook', label: 'again', enterAt: 'begin' }, { from: 'fix', to: 'cook', label: 'warm it', enterAt: 'warm' },
    ])];
    const map = view('soup-cook', all);
    const markers = Object.fromEntries(map.nodes.filter((n) => n.kind === 'entry' || n.kind === 'exit').map((n) => [n.name, n.recovery === true]));
    expect(markers).toMatchObject({ 'from: Call for help': true, 'to: Call for help': true, 'to: Serve': false });
    expect(map.nodes.find((n) => n.id === 'peel')!.isStart).toBe(true);
    expect(shownRoutes(map, false).some((r) => r.from.startsWith('in:') || r.to === 'out:fix')).toBe(false);
    expect(shownRoutes(map, true).some((r) => r.to === 'out:fix')).toBe(true);
  });

  it('shows no way in that only another flow uses', async () => {
    const all = [...kitchen(), flow('snack', [{ ...box('cook', 'Cook a little', 'soup-cook'), isStart: true }, box('bye', 'Serve', 'soup-end')], [{ from: 'cook', to: 'bye', label: 'ready' }])];
    const cook = all.find((w) => w.id === 'soup-cook')!;
    expect(oneLevel(all, cook, 'snack').nodes.filter((n) => n.kind === 'entry')).toEqual([]);
    // Without a flow the reader came from, all ways in stay.
    expect(oneLevel([cook], cook).nodes.filter((n) => n.kind === 'entry').map((n) => n.id)).toEqual(['in_warm']);
  });

  it('stores a map for each flow that opens a shared one, because its markers name that flow', async () => {
    const { addLayouts } = (await import('../scripts/add-layouts.js' as string)) as { addLayouts: (d: { workflows: WorkflowMetadata[] }) => Promise<unknown> };
    const all = [...kitchen(), flow('party', [{ ...box('dance', 'Dance', 'heat'), isStart: true }, box('cook', 'Cook for many', 'soup-cook'), box('bye', 'Go home', 'soup-end')], [
      { from: 'dance', to: 'cook', label: 'hungry', enterAt: 'begin' }, { from: 'cook', to: 'bye', label: 'ready', enterAt: 'begin' },
    ])];
    await addLayouts({ workflows: all });
    const cook = all.find((w) => w.id === 'soup-cook')!;
    for (const parent of [undefined, 'soup', 'party']) {
      const map = oneLevel(all, cook, parent);
      const stored = [cook.layouts, ...(cook.callerLayouts ?? [])].filter((l) => l?.normal?.key === layoutKey(map));
      expect(stored, String(parent)).toHaveLength(1);
      expect(stored[0]!.all!.nodes.length).toBeGreaterThan(4);
    }
    // A flow without markers looks the same from everywhere.
    expect(all.find((w) => w.id === 'heat')!.callerLayouts).toBeUndefined();
    // The page draws it at once, without computing anything.
    render(<WorkflowViewer metadata={all} workflowId="soup-cook" trail={['party', 'soup-cook']} />);
    expect(screen.getByRole('button', { name: /^from: Dance/ })).toBeTruthy();
    expect(screen.queryByText('Drawing the map…')).toBeNull();
  });

  it('works with the keyboard alone, and the details give the focus back to their button', async () => {
    const user = userEvent.setup();
    render(<Page all={kitchen()} />);
    const details = await screen.findByRole('button', { name: 'Details of Cook the soup' });
    details.focus();
    await user.keyboard('{Enter}');
    await user.keyboard('{Escape}');
    const close = screen.queryByRole('button', { name: /close/i });
    if (close !== null) await user.click(close);
    expect(document.activeElement).toBe(screen.getByRole('button', { name: 'Details of Cook the soup' }));
    screen.getByRole('button', { name: /^Cook the soup/ }).focus();
    await user.keyboard('{Enter}');
    await screen.findByRole('button', { name: /^taste/ });
  });

  it('keeps a way of its own beside another map with the same flows', async () => {
    const all = kitchen();
    render(
      <React.StrictMode>
        <div data-testid="one"><Page all={all} first="tea" /></div>
        <div data-testid="two"><Page all={all} first="soup-cook" /></div>
      </React.StrictMode>,
    );
    const [one, two] = [within(screen.getByTestId('one')), within(screen.getByTestId('two'))];
    fireEvent.click(await one.findByRole('button', { name: /^kettle/ }));
    fireEvent.click(await two.findByRole('button', { name: /^boil/ }));
    expect(one.getByRole('navigation').textContent).toBe('Flow teaFlow heat');
    expect(two.getByRole('navigation').textContent).toBe('Flow soupFlow soup-cookFlow heat');
  });

  it('gets the way back from the history of the page', async () => {
    const all = kitchen();
    const history: { id: string; trail?: string[] | undefined }[] = [{ id: 'tea' }];
    const show = (at: { id: string; trail?: string[] | null | undefined }) => <View metadata={all} workflowId={at.id} trail={at.trail} onNavigate={(id, _step, trail) => history.push({ id, trail })} />;
    const { rerender } = render(show(history[0]!));
    fireEvent.click(await screen.findByRole('button', { name: /^kettle/ }));
    rerender(show(history[1]!));
    expect(screen.getByRole('navigation').textContent).toBe('Flow teaFlow heat');
    rerender(show({ id: 'heat', trail: null }));
    expect(screen.queryByRole('navigation')?.textContent ?? '').not.toContain('tea');
    rerender(show({ id: 'soup' }));
    rerender(show(history[1]!));
    expect(screen.getByRole('navigation').textContent).toBe('Flow teaFlow heat');
  });
});
