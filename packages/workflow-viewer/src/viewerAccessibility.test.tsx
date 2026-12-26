// @vitest-environment jsdom
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { CODED_FLOW_DESCRIPTION } from './elsaConverter';
import { NodeDetailPanel } from './NodeDetailPanel';
import { StationDetailPopup } from './StationDetailPopup';
import { WorkflowMap } from './WorkflowMap';
import { WorkflowViewer } from './WorkflowViewer';
import type { WorkflowDataset, WorkflowMetadata, WorkflowNode } from './types';

class MockResizeObserver {
  private readonly cb: ResizeObserverCallback;
  constructor(cb: ResizeObserverCallback) {
    this.cb = cb;
  }
  observe(target: Element): void {
    this.cb(
      [
        {
          target,
          contentRect: {
            width: 800,
            height: 600,
            x: 0,
            y: 0,
            top: 0,
            left: 0,
            bottom: 600,
            right: 800,
            toJSON: () => ({}),
          },
        } as ResizeObserverEntry,
      ],
      this as unknown as ResizeObserver,
    );
  }
  unobserve(): void {}
  disconnect(): void {}
}

beforeAll(() => {
  if (typeof globalThis.ResizeObserver === 'undefined') {
    globalThis.ResizeObserver = MockResizeObserver as unknown as typeof ResizeObserver;
  }
  Object.defineProperties(HTMLElement.prototype, {
    offsetHeight: { configurable: true, get: () => 76 },
    offsetWidth: { configurable: true, get: () => 210 },
  });
  HTMLElement.prototype.getBoundingClientRect = function () {
    return {
      x: 0,
      y: 0,
      top: 0,
      left: 0,
      bottom: 76,
      right: 210,
      width: 210,
      height: 76,
      toJSON: () => ({}),
    } as DOMRect;
  };
  if (typeof (SVGElement.prototype as unknown as { getBBox?: unknown }).getBBox === 'undefined') {
    (SVGElement.prototype as unknown as { getBBox: () => DOMRect }).getBBox = () =>
      ({ x: 0, y: 0, width: 60, height: 14, top: 0, left: 0, bottom: 14, right: 60, toJSON: () => ({}) }) as DOMRect;
  }
  if (typeof window.matchMedia === 'undefined') {
    Object.defineProperty(window, 'matchMedia', {
      writable: true,
      value: () => ({
        matches: false,
        media: '',
        onchange: null,
        addEventListener: () => {},
        removeEventListener: () => {},
        addListener: () => {},
        removeListener: () => {},
        dispatchEvent: () => false,
      }),
    });
  }
  if (typeof DOMMatrixReadOnly === 'undefined') {
    // Minimal stub for @xyflow/react viewport transform in jsdom.
    (globalThis as unknown as Record<string, unknown>).DOMMatrixReadOnly = class {
      m22 = 1;
      constructor(_init?: unknown) {}
    };
  }
});

afterEach(() => {
  cleanup();
});

function makeNode(id: string, overrides: Partial<WorkflowNode> = {}): WorkflowNode {
  return {
    id,
    name: id,
    className: 'Elsa.WriteLine',
    kind: 'activity',
    description: `Step ${id}`,
    inputs: [],
    outputs: [],
    outcomes: [],
    interactions: [],
    ...overrides,
  };
}

function makeTestWorkflow(overrides: Partial<WorkflowMetadata> = {}): WorkflowMetadata {
  return {
    id: 'demo-flow',
    flowId: 'demo-flow',
    version: '1.0.0',
    name: 'Demo Flow',
    description: 'Made-up workflow.',
    nodes: [
      makeNode('Alpha', { isStart: true }),
      makeNode('Beta', {
        kind: 'dispatch-subworkflow',
        subWorkflowId: 'child-flow',
        subWorkflowVersion: '^1.0.0',
        subWorkflowTargetId: 'child-flow@1.1.0',
        subWorkflowResolves: true,
      }),
      makeNode('Gamma', { kind: 'terminal' }),
    ],
    edges: [
      // 3 parallel routes with duplicate labels
      { from: 'Alpha', to: 'Beta', label: 'Retry' },
      { from: 'Alpha', to: 'Beta', label: 'Retry' },
      { from: 'Alpha', to: 'Beta', label: 'Proceed' },
      // 1 single route
      { from: 'Beta', to: 'Gamma', label: 'Done' },
    ],
    ...overrides,
  };
}

function hasAriaHiddenAncestor(el: Element | null): boolean {
  let cur: Element | null = el;
  while (cur !== null) {
    if (cur.getAttribute('aria-hidden') === 'true') {
      return true;
    }
    cur = cur.parentElement;
  }
  return false;
}

describe('Fix 1 (UI): Sub-flow version navigation in NodeDetailPanel and StationDetailPopup', () => {
  it('opens the highest matching version dataset id and keeps requested range visible', async () => {
    const user = userEvent.setup();
    const onOpen = vi.fn();
    const node = makeNode('CallChild', {
      kind: 'dispatch-subworkflow',
      subWorkflowId: 'steep-leaves',
      subWorkflowVersion: '^1.0.0',
      subWorkflowTargetId: 'steep-leaves@1.1.0',
      subWorkflowResolves: true,
    });

    const { unmount } = render(
      <NodeDetailPanel node={node} onClose={() => {}} onOpenSubWorkflow={onOpen} />,
    );
    expect(screen.getByText('^1.0.0')).toBeTruthy();
    const btn = screen.getByRole('button', { name: /open workflow/i });
    await user.click(btn);
    expect(onOpen).toHaveBeenCalledWith('steep-leaves@1.1.0');
    unmount();

    onOpen.mockReset();
    const hrefCalls: string[] = [];
    render(
      <StationDetailPopup
        node={node}
        onClose={() => {}}
        onOpenSubWorkflow={onOpen}
        subWorkflowHref={(id) => {
          hrefCalls.push(id);
          return `/workflows/${id}/map`;
        }}
      />,
    );
    expect(hrefCalls).toEqual(['steep-leaves@1.1.0']);
    expect(screen.getByText('^1.0.0')).toBeTruthy();
    const link = screen.getByRole('link');
    expect(link.getAttribute('href')).toBe('/workflows/steep-leaves@1.1.0/map');
    await user.click(link);
    expect(onOpen).toHaveBeenCalledWith('steep-leaves@1.1.0');
  });

  it('shows unavailable state with no link or button when no version matches', () => {
    const node = makeNode('CallMissing', {
      kind: 'dispatch-subworkflow',
      subWorkflowId: 'steep-leaves',
      subWorkflowVersion: '^3.0.0',
      subWorkflowResolves: false,
    });

    const { unmount } = render(
      <NodeDetailPanel node={node} onClose={() => {}} onOpenSubWorkflow={() => {}} />,
    );
    expect(screen.getByText('^3.0.0')).toBeTruthy();
    expect(screen.getByText(/not available/i)).toBeTruthy();
    expect(screen.queryByRole('button', { name: /open workflow/i })).toBeNull();
    expect(screen.queryByRole('link')).toBeNull();
    unmount();

    render(
      <StationDetailPopup
        node={node}
        onClose={() => {}}
        onOpenSubWorkflow={() => {}}
        subWorkflowHref={() => '/should-not-render'}
      />,
    );
    expect(screen.getByText('^3.0.0')).toBeTruthy();
    expect(screen.getByText(/not available/i)).toBeTruthy();
    expect(screen.queryByRole('link')).toBeNull();
  });
});

describe('Fix 4 (UI): Engine-code notice rendered visibly in both viewers', () => {
  it('renders the engine-code notice in WorkflowMap and WorkflowViewer when note is set', () => {
    const wf = makeTestWorkflow({ note: CODED_FLOW_DESCRIPTION });
    const dataset: WorkflowDataset = { workflows: [wf] };

    const { unmount } = render(<WorkflowMap metadata={dataset} workflowId={wf.id} />);
    expect(screen.getByRole('note').textContent).toContain(CODED_FLOW_DESCRIPTION);
    unmount();

    render(<WorkflowViewer metadata={dataset} workflowId={wf.id} />);
    expect(screen.getByRole('note').textContent).toContain(CODED_FLOW_DESCRIPTION);
  });

  it('omits the notice banner when workflow has no note', () => {
    const wf = makeTestWorkflow();
    const dataset: WorkflowDataset = { workflows: [wf] };

    const { unmount } = render(<WorkflowMap metadata={dataset} workflowId={wf.id} />);
    expect(screen.queryByRole('note')).toBeNull();
    unmount();

    render(<WorkflowViewer metadata={dataset} workflowId={wf.id} />);
    expect(screen.queryByRole('note')).toBeNull();
  });
});

describe('Fix 3 & Fix 5 (jsdom): Keyboard, screen reader, focus trap, and full duplicate route list in WorkflowMap', () => {
  it('reaches every route line by Tab, opens with Enter and Space, lists all 3 duplicate routes, traps focus, and returns focus on Escape', async () => {
    const user = userEvent.setup();
    const wf = makeTestWorkflow();
    const dataset: WorkflowDataset = { workflows: [wf] };

    render(<WorkflowMap metadata={dataset} workflowId={wf.id} />);

    const multiRoute = await screen.findByRole('button', { name: 'Routes from Alpha to Beta: 3' });
    const singleRoute = screen.getByRole('button', { name: 'Route from Beta to Gamma: Done' });

    // Neither route may sit inside aria-hidden.
    expect(hasAriaHiddenAncestor(multiRoute)).toBe(false);
    expect(hasAriaHiddenAncestor(singleRoute)).toBe(false);

    // Tab until we reach the multi-route line.
    let reachedMulti = false;
    for (let i = 0; i < 15; i++) {
      await user.tab();
      if (document.activeElement === multiRoute) {
        reachedMulti = true;
        break;
      }
    }
    expect(reachedMulti).toBe(true);

    // Open with Enter.
    await user.keyboard('{Enter}');
    const dialog = screen.getByRole('dialog');

    // Lists ALL 3 routes including both "Retry" entries (Fix 3).
    expect(within(dialog).getByText('Routes (3)')).toBeTruthy();
    const items = within(dialog).getAllByRole('listitem');
    expect(items.map((li) => li.textContent)).toEqual(['Retry', 'Retry', 'Proceed']);

    // Focus moved into the dialog.
    expect(dialog.contains(document.activeElement)).toBe(true);

    // Tabbing forward and Shift+Tabbing backward stay trapped inside the dialog.
    for (let i = 0; i < 8; i++) {
      await user.tab();
      expect(dialog.contains(document.activeElement)).toBe(true);
    }
    for (let i = 0; i < 8; i++) {
      await user.tab({ shift: true });
      expect(dialog.contains(document.activeElement)).toBe(true);
    }

    // Escape closes the dialog and gives focus back to the route line.
    await user.keyboard('{Escape}');
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(document.activeElement).toBe(multiRoute);

    // Space also opens the route line.
    await user.keyboard(' ');
    expect(screen.getByRole('dialog')).toBeTruthy();
    await user.keyboard('{Escape}');
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(document.activeElement).toBe(multiRoute);

    // Single route is also keyboard-reachable and opens on Space.
    singleRoute.focus();
    await user.keyboard(' ');
    const singleDialog = screen.getByRole('dialog');
    expect(within(singleDialog).getByText('Done')).toBeTruthy();
    await user.keyboard('{Escape}');
    expect(document.activeElement).toBe(singleRoute);
  });
});

describe('Fix 3 & Fix 5 (jsdom): Keyboard, screen reader, focus trap, and full duplicate route list in WorkflowViewer', () => {
  it('reaches every route line by Tab, opens with Enter and Space, lists all 3 duplicate routes, traps focus, and returns focus on Escape', async () => {
    const user = userEvent.setup();
    const wf = makeTestWorkflow();
    const dataset: WorkflowDataset = { workflows: [wf] };

    render(<WorkflowViewer metadata={dataset} workflowId={wf.id} />);

    const multiRoute = await screen.findByRole('button', { name: 'Routes from Alpha to Beta: 3' });
    const singleRoute = screen.getByRole('button', { name: 'Route from Beta to Gamma: Done' });

    expect(hasAriaHiddenAncestor(multiRoute)).toBe(false);
    expect(hasAriaHiddenAncestor(singleRoute)).toBe(false);

    // Reach multiRoute via Tab.
    let reachedMulti = false;
    for (let i = 0; i < 25; i++) {
      await user.tab();
      if (document.activeElement === multiRoute) {
        reachedMulti = true;
        break;
      }
    }
    expect(reachedMulti).toBe(true);

    // Open with Enter.
    await user.keyboard('{Enter}');
    const dialog = screen.getByRole('dialog');
    expect(within(dialog).getByText('Routes (3)')).toBeTruthy();
    expect(within(dialog).getAllByRole('listitem').map((li) => li.textContent)).toEqual([
      'Retry',
      'Retry',
      'Proceed',
    ]);
    expect(dialog.contains(document.activeElement)).toBe(true);

    // Focus stays inside dialog across Tab / Shift+Tab.
    for (let i = 0; i < 8; i++) {
      await user.tab();
      expect(dialog.contains(document.activeElement)).toBe(true);
    }
    for (let i = 0; i < 8; i++) {
      await user.tab({ shift: true });
      expect(dialog.contains(document.activeElement)).toBe(true);
    }

    // Escape closes and returns focus to the edge.
    await user.keyboard('{Escape}');
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(document.activeElement).toBe(multiRoute);

    // Space opens too.
    await user.keyboard(' ');
    expect(screen.getByRole('dialog')).toBeTruthy();
    await user.keyboard('{Escape}');
    expect(document.activeElement).toBe(multiRoute);

    // Clicking single route also opens LinkDetailPopup and Escape returns focus.
    singleRoute.focus();
    fireEvent.keyDown(singleRoute, { key: ' ' });
    const singleDialog = screen.getByRole('dialog');
    expect(within(singleDialog).getByText('Done')).toBeTruthy();
    await user.keyboard('{Escape}');
    expect(document.activeElement).toBe(singleRoute);
  });
});

describe('Headings in the details', () => {
  it('names a called flow in the words of the legend', () => {
    const node: WorkflowNode = {
      id: 'call',
      name: 'Call',
      className: 'Call',
      kind: 'dispatch-subworkflow',
      description: '',
      inputs: [],
      outputs: [],
      outcomes: [],
      interactions: [],
      subWorkflowId: 'other',
      subWorkflowResolves: true,
    };
    for (const Details of [NodeDetailPanel, StationDetailPopup]) {
      const { container, unmount } = render(<Details node={node} onClose={() => {}} />);
      expect(container.textContent).toContain('The flow it opens');
      expect(container.textContent).not.toContain('Sub-workflow');
      unmount();
    }
  });
});

describe('Fix 6 (jsdom): StationDetailPopup focus-in, focus trap, and Escape focus return', () => {
  it('moves focus into station popup, traps Tab, and restores focus to station button on Escape', async () => {
    const user = userEvent.setup();
    const wf = makeTestWorkflow();
    const dataset: WorkflowDataset = { workflows: [wf] };

    function Harness() {
      const [step, setStep] = React.useState<string | undefined>(undefined);
      return (
        <WorkflowMap
          metadata={dataset}
          workflowId={wf.id}
          stepId={step}
          onStepChange={(next) => setStep(next ?? undefined)}
        />
      );
    }

    render(<Harness />);
    const alphaBtn = await screen.findByRole('button', { name: 'Alpha (Step)' });
    alphaBtn.focus();
    await user.keyboard('{Enter}');

    const dialog = screen.getByRole('dialog');
    expect(dialog.contains(document.activeElement)).toBe(true);

    for (let i = 0; i < 10; i++) {
      await user.tab();
      expect(dialog.contains(document.activeElement)).toBe(true);
    }

    await user.keyboard('{Escape}');
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(document.activeElement).toBe(alphaBtn);
  });
});

describe('Re-review Fix 5 (jsdom): Controlled router selection (?step=Alpha) keeps route popup open on Enter and closes only on workflow change', () => {
  it('keeps LinkDetailPopup open when clearing ?step=Alpha in a wiki-style controlled parent, and closes it when workflowId changes', async () => {
    const user = userEvent.setup();
    const wf1 = makeTestWorkflow({ id: 'flow-one', name: 'Flow One' });
    const wf2 = makeTestWorkflow({ id: 'flow-two', name: 'Flow Two' });

    function WikiStyleParent() {
      const [activeWfId, setActiveWfId] = React.useState('flow-one');
      const [stepId, setStepId] = React.useState<string | undefined>('Alpha');

      // Mirror wiki-site's WorkflowDiagram: parent re-renders with a new
      // onStepChange closure and URL-driven stepId when selection changes.
      const handleStepChange = (next: string | null) => {
        setStepId(next ?? undefined);
      };

      return (
        <div>
          <button type="button" onClick={() => setActiveWfId('flow-two')}>
            Switch Workflow
          </button>
          <span data-testid="step-param">{stepId ?? 'none'}</span>
          <WorkflowViewer
            metadata={{ workflows: [wf1, wf2] }}
            workflowId={activeWfId}
            stepId={stepId}
            onStepChange={handleStepChange}
          />
        </div>
      );
    }

    render(<WikiStyleParent />);
    expect(screen.getByTestId('step-param').textContent).toBe('Alpha');

    const routeBtn = await screen.findByRole('button', { name: 'Routes from Alpha to Beta: 3' });
    routeBtn.focus();
    await user.keyboard('{Enter}');

    // Step selection was cleared AND the route popup stayed open!
    expect(screen.getByTestId('step-param').textContent).toBe('none');
    expect(screen.getByRole('dialog')).toBeTruthy();

    // Switching to another workflow closes the popup.
    await user.click(screen.getByRole('button', { name: 'Switch Workflow' }));
    expect(screen.queryByRole('dialog')).toBeNull();
  });
});

describe('Re-review Fix 6 (jsdom): Focus preservation across popup transitions, edge reorders, and removed lines', () => {
  it('WorkflowMap: opening a step from a route popup and closing it returns focus to the original route line (never body)', async () => {
    const user = userEvent.setup();
    const wf = makeTestWorkflow();
    const dataset: WorkflowDataset = { workflows: [wf] };

    function MapHarness() {
      const [step, setStep] = React.useState<string | undefined>(undefined);
      return (
        <WorkflowMap
          metadata={dataset}
          workflowId={wf.id}
          stepId={step}
          onStepChange={(next) => setStep(next ?? undefined)}
        />
      );
    }

    render(<MapHarness />);
    const routeBtn = await screen.findByRole('button', { name: 'Routes from Alpha to Beta: 3' });
    routeBtn.focus();
    await user.keyboard('{Enter}');

    const linkDialog = screen.getByRole('dialog');
    const toBetaBtn = within(linkDialog).getByRole('button', { name: /to\s*beta/i });
    await user.click(toBetaBtn);

    // Station popup for Beta is now open.
    const stationDialog = screen.getByRole('dialog', { name: 'Details for Beta' });
    expect(stationDialog.contains(document.activeElement)).toBe(true);

    // Closing Beta's popup must return focus to the original Alpha->Beta route line, NOT body!
    await user.keyboard('{Escape}');
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(document.activeElement).toBe(routeBtn);
    expect(document.activeElement).not.toBe(document.body);
  });

  it('WorkflowViewer: opening a step panel from a route popup and closing it returns focus to the original route line (never body)', async () => {
    const user = userEvent.setup();
    const wf = makeTestWorkflow();
    const dataset: WorkflowDataset = { workflows: [wf] };

    function ViewerHarness() {
      const [step, setStep] = React.useState<string | undefined>(undefined);
      return (
        <WorkflowViewer
          metadata={dataset}
          workflowId={wf.id}
          stepId={step}
          onStepChange={(next) => setStep(next ?? undefined)}
        />
      );
    }

    render(<ViewerHarness />);
    const routeBtn = await screen.findByRole('button', { name: 'Routes from Alpha to Beta: 3' });
    routeBtn.focus();
    await user.keyboard('{Enter}');

    const linkDialog = screen.getByRole('dialog');
    const toBetaBtn = within(linkDialog).getByRole('button', { name: /to\s*beta/i });
    await user.click(toBetaBtn);

    // NodeDetailPanel for Beta is open; closing it must return focus to the original route line, NOT body!
    const closeDetails = screen.getByRole('button', { name: 'Close details' });
    await user.click(closeDetails);

    expect(screen.queryByRole('button', { name: 'Close details' })).toBeNull();
    expect(document.activeElement).toBe(routeBtn);
    expect(document.activeElement).not.toBe(document.body);
  });

  it('reordering edges while popup is open finds the replacement line by (workflow, from, to); removing it focuses the viewer region (never body)', async () => {
    const user = userEvent.setup();
    const initialWf = makeTestWorkflow();
    const reorderedWf = makeTestWorkflow({
      // Put Beta->Gamma first so Alpha->Beta gets a new firstIndex and new edge/rail id!
      edges: [
        { from: 'Beta', to: 'Gamma', label: 'Done' },
        { from: 'Alpha', to: 'Beta', label: 'Proceed' },
        { from: 'Alpha', to: 'Beta', label: 'Retry' },
        { from: 'Alpha', to: 'Beta', label: 'Retry' },
      ],
    });
    const removedWf = makeTestWorkflow({
      // Remove Alpha->Beta completely while popup is open!
      edges: [{ from: 'Beta', to: 'Gamma', label: 'Done' }],
    });

    // 1. Test WorkflowMap reorder + removal
    function MapReorderHarness() {
      const [wf, setWf] = React.useState(initialWf);
      return (
        <div>
          <button type="button" onClick={() => setWf(reorderedWf)}>
            Reorder
          </button>
          <button type="button" onClick={() => setWf(removedWf)}>
            RemoveRoute
          </button>
          <WorkflowMap metadata={{ workflows: [wf] }} workflowId={wf.id} />
        </div>
      );
    }

    const { unmount } = render(<MapReorderHarness />);
    const mapRoute = await screen.findByRole('button', { name: 'Routes from Alpha to Beta: 3' });
    mapRoute.focus();
    await user.keyboard('{Enter}');
    expect(screen.getByRole('dialog')).toBeTruthy();

    // Reorder edges while popup is open -> popup stays open and Escape focuses the redrawn replacement!
    fireEvent.click(screen.getByRole('button', { name: 'Reorder' }));
    expect(screen.getByRole('dialog')).toBeTruthy();
    // The old map goes at once; only the new one has the line again.
    const redrawnMapRoute = await screen.findByRole('button', { name: 'Routes from Alpha to Beta: 3' });
    await user.keyboard('{Escape}');
    expect(document.activeElement).toBe(redrawnMapRoute);

    // Re-open, then remove the route while popup is open -> Escape focuses the viewer region, NOT body!
    await user.keyboard('{Enter}');
    fireEvent.click(screen.getByRole('button', { name: 'RemoveRoute' }));
    await user.keyboard('{Escape}');
    expect(document.activeElement).not.toBe(document.body);
    expect(document.activeElement?.getAttribute('role')).toBe('region');
    unmount();

    // 2. Test WorkflowViewer reorder + removal
    function ViewerReorderHarness() {
      const [wf, setWf] = React.useState(initialWf);
      return (
        <div>
          <button type="button" onClick={() => setWf(reorderedWf)}>
            Reorder
          </button>
          <button type="button" onClick={() => setWf(removedWf)}>
            RemoveRoute
          </button>
          <WorkflowViewer metadata={{ workflows: [wf] }} workflowId={wf.id} />
        </div>
      );
    }

    render(<ViewerReorderHarness />);
    const viewerRoute = await screen.findByRole('button', { name: 'Routes from Alpha to Beta: 3' });
    viewerRoute.focus();
    await user.keyboard('{Enter}');
    expect(screen.getByRole('dialog')).toBeTruthy();

    fireEvent.click(screen.getByRole('button', { name: 'Reorder' }));
    expect(screen.getByRole('dialog')).toBeTruthy();
    // The old map goes at once; only the new one has the line again.
    const redrawnViewerRoute = await screen.findByRole('button', { name: 'Routes from Alpha to Beta: 3' });
    await user.keyboard('{Escape}');
    expect(document.activeElement).toBe(redrawnViewerRoute);

    await user.keyboard('{Enter}');
    fireEvent.click(screen.getByRole('button', { name: 'RemoveRoute' }));
    await user.keyboard('{Escape}');
    expect(document.activeElement).not.toBe(document.body);
    expect(document.activeElement?.getAttribute('role')).toBe('region');
  });

  it('clears route selection when the selected pair disappears so the popup does not reopen when the route returns', async () => {
    const user = userEvent.setup();
    const initialWf = makeTestWorkflow();
    const removedWf = makeTestWorkflow({
      edges: [{ from: 'Beta', to: 'Gamma', label: 'Done' }],
    });

    // 1. WorkflowMap
    function MapDisappearHarness() {
      const [wf, setWf] = React.useState(initialWf);
      return (
        <div>
          <button type="button" onClick={() => setWf(removedWf)}>
            RemoveRoute
          </button>
          <button type="button" onClick={() => setWf(initialWf)}>
            RestoreRoute
          </button>
          <WorkflowMap metadata={{ workflows: [wf] }} workflowId={wf.id} />
        </div>
      );
    }

    const { unmount } = render(<MapDisappearHarness />);
    const mapRoute = await screen.findByRole('button', { name: 'Routes from Alpha to Beta: 3' });
    mapRoute.focus();
    await user.keyboard('{Enter}');
    expect(screen.getByRole('dialog')).toBeTruthy();

    fireEvent.click(screen.getByRole('button', { name: 'RemoveRoute' }));
    expect(screen.queryByRole('dialog')).toBeNull();

    // Route returns -> popup must NOT spontaneously reopen!
    fireEvent.click(screen.getByRole('button', { name: 'RestoreRoute' }));
    expect(screen.queryByRole('dialog')).toBeNull();
    unmount();

    // 2. WorkflowViewer
    function ViewerDisappearHarness() {
      const [wf, setWf] = React.useState(initialWf);
      return (
        <div>
          <button type="button" onClick={() => setWf(removedWf)}>
            RemoveRoute
          </button>
          <button type="button" onClick={() => setWf(initialWf)}>
            RestoreRoute
          </button>
          <WorkflowViewer metadata={{ workflows: [wf] }} workflowId={wf.id} />
        </div>
      );
    }

    render(<ViewerDisappearHarness />);
    const viewerRoute = await screen.findByRole('button', { name: 'Routes from Alpha to Beta: 3' });
    viewerRoute.focus();
    await user.keyboard('{Enter}');
    expect(screen.getByRole('dialog')).toBeTruthy();

    fireEvent.click(screen.getByRole('button', { name: 'RemoveRoute' }));
    expect(screen.queryByRole('dialog')).toBeNull();

    fireEvent.click(screen.getByRole('button', { name: 'RestoreRoute' }));
    expect(screen.queryByRole('dialog')).toBeNull();
  });
});
import * as React from 'react';

describe('Steps and routes in both viewers', () => {
  it('WorkflowViewer: a step opens with Enter and Space, and closing the panel returns the focus to it', async () => {
    const user = userEvent.setup();
    const onStepChange = vi.fn();
    const view = (stepId?: string) => <WorkflowViewer metadata={[makeTestWorkflow()]} {...(stepId !== undefined ? { stepId } : {})} onStepChange={onStepChange} />;
    const { rerender } = render(view());
    const button = await screen.findByRole('button', { name: 'Alpha (Step)' });
    for (const key of ['{Enter}', ' ']) {
      button.focus();
      await user.keyboard(key);
      expect(onStepChange).toHaveBeenLastCalledWith('Alpha');
      rerender(view('Alpha'));
      expect(document.activeElement).not.toBe(button);
      expect(document.activeElement).not.toBe(document.body);
      rerender(view());
      expect(document.activeElement).toBe(button);
    }
  });

  it.each([['WorkflowViewer', WorkflowViewer], ['WorkflowMap', WorkflowMap]] as const)('%s: a stop between the same steps as a route has details of its own, only when shown', async (_, Viewer) => {
    const user = userEvent.setup();
    const wf = makeTestWorkflow({
      edges: [
        { from: 'Alpha', to: 'Beta', label: 'Proceed' },
        { from: 'Alpha', to: 'Beta', label: 'Cancelled', kind: 'stop' },
        { from: 'Beta', to: 'Gamma', label: 'Done' },
      ],
    });
    render(<Viewer metadata={[wf]} />);
    const open = async (name: string): Promise<string> => {
      const el = await screen.findByRole('button', { name });
      (el as unknown as HTMLElement).focus();
      await user.keyboard('{Enter}');
      const text = screen.getByRole('dialog').textContent ?? '';
      await user.keyboard('{Escape}');
      expect(document.activeElement).toBe(el);
      return text;
    };
    const line = await open('Route from Alpha to Beta: Proceed');
    expect(line).toContain('Proceed');
    expect(line).not.toContain('Cancelled');
    expect(screen.queryByRole('button', { name: /Cancelled/ })).toBeNull();

    await user.click(screen.getByRole('checkbox', { name: 'Show failure and stop routes' }));
    const text = await open('Route from Alpha to Beta: Cancelled');
    expect(text).toContain('Cancelled');
    expect(text).not.toContain('Proceed');
    expect(await open('Route from Alpha to Beta: Proceed')).not.toContain('Cancelled');
  });
});

describe('The map and its data stay together', () => {
  /** Lets a test change the size of the screen; the size itself is what the mock reports. */
  function resizable(): { to: (width: number, height: number) => void; restore: () => void } {
    const all = new Map<ResizeObserverCallback, Element[]>();
    const before = globalThis.ResizeObserver;
    let size = { width: 844, height: 390 };
    Object.defineProperties(HTMLElement.prototype, {
      clientWidth: { configurable: true, get: () => size.width },
      clientHeight: { configurable: true, get: () => size.height },
      offsetWidth: { configurable: true, get: () => size.width },
      offsetHeight: { configurable: true, get: () => size.height },
    });
    const tell = (cb: ResizeObserverCallback, target: Element): void =>
      cb([{ target, contentRect: { ...size, x: 0, y: 0, top: 0, left: 0, right: size.width, bottom: size.height } } as ResizeObserverEntry], {} as ResizeObserver);
    globalThis.ResizeObserver = class {
      private readonly cb: ResizeObserverCallback;
      constructor(cb: ResizeObserverCallback) {
        this.cb = cb;
        all.set(cb, []);
      }
      observe(target: Element): void {
        all.get(this.cb)?.push(target);
        tell(this.cb, target);
      }
      unobserve(): void {}
      disconnect(): void {
        all.delete(this.cb);
      }
    } as unknown as typeof ResizeObserver;
    return {
      to: (width, height) => {
        size = { width, height };
        act(() => all.forEach((targets, cb) => targets.forEach((t) => tell(cb, t))));
      },
      restore: () => {
        globalThis.ResizeObserver = before;
        // The values of Element.prototype are used again.
        delete (HTMLElement.prototype as Partial<HTMLElement>).clientWidth;
        delete (HTMLElement.prototype as Partial<HTMLElement>).clientHeight;
        Object.defineProperties(HTMLElement.prototype, { offsetWidth: { configurable: true, get: () => 210 }, offsetHeight: { configurable: true, get: () => 76 } });
      },
    };
  }

  it.each([['WorkflowMap', WorkflowMap], ['WorkflowViewer', WorkflowViewer]] as const)('%s: other steps under the same id never show the old map', async (_name, View) => {
    const wf = makeTestWorkflow({ id: 'same-id' });
    const changed = { ...wf, nodes: wf.nodes.map((n) => (n.id === 'Gamma' ? { ...n, name: 'Delta' } : n)) };
    const view = (w: WorkflowMetadata) => (
      <React.StrictMode>
        <View metadata={[w]} workflowId="same-id" />
      </React.StrictMode>
    );
    const { rerender } = render(view(wf));
    await screen.findByRole('button', { name: /^Gamma/ });
    rerender(view(changed));
    expect(screen.queryByRole('button', { name: /^Gamma/ })).toBeNull();
    await screen.findByRole('button', { name: /^Delta/ });
    // An equal copy is the same map: nothing is drawn again.
    rerender(view(structuredClone(changed)));
    expect(screen.getByRole('button', { name: /^Delta/ })).toBeTruthy();
  });

  it('WorkflowMap: after turning the screen the first step is still in sight, and a reader keeps the place', async () => {
    const screenSize = resizable();
    try {
      const kinds = Array.from({ length: 12 }, (_, i) => makeNode(`Side ${i}`));
      const wide = makeTestWorkflow({
        id: 'wide',
        nodes: [makeNode('First', { isStart: true }), ...kinds],
        edges: kinds.map((n) => ({ from: 'First', to: n.id, label: n.id })),
      });
      render(<WorkflowMap metadata={[wide]} />);
      const box = (await screen.findByRole('button', { name: /^First/ })).parentElement!;
      const scroller = document.querySelector<HTMLElement>('.twv-map-scroll')!;
      const scaleNow = (): number => Number(/scale\(([\d.]+)\)/.exec(document.querySelector<HTMLElement>('.twv-map-plane')!.style.transform)![1]);
      const middle = (): number => (parseFloat(box.style.left) + parseFloat(box.style.width) / 2) * scaleNow() - scroller.scrollLeft;
      const inSight = (width: number): boolean => {
        const half = (parseFloat(box.style.width) / 2) * scaleNow();
        return middle() - half >= 0 && middle() + half <= width;
      };
      expect(inSight(844)).toBe(true);
      screenSize.to(390, 844);
      expect(inSight(390)).toBe(true);
      // The reader moves on; after another turn the same point is in the middle.
      scroller.scrollLeft += 200;
      fireEvent.scroll(scroller);
      const fromMiddle = middle() - 390 / 2;
      screenSize.to(500, 700);
      expect(middle() - 500 / 2).toBeCloseTo(fromMiddle, 0);
      // And again, without moving in between: the place is still the reader's.
      screenSize.to(600, 400);
      expect(middle() - 600 / 2).toBeCloseTo(fromMiddle, 0);
      // Only the height changes: the same point stays in the middle.
      scroller.scrollTop = 120;
      fireEvent.scroll(scroller);
      screenSize.to(600, 200);
      expect(scroller.scrollTop).toBeCloseTo(220, 0);
    } finally {
      screenSize.restore();
    }
  });

  it.each([['WorkflowMap', WorkflowMap], ['WorkflowViewer', WorkflowViewer]] as const)('%s: hiding failure routes closes the details of one of them', async (_name, View) => {
    const user = userEvent.setup();
    const wf = makeTestWorkflow({ id: 'with-stop' });
    wf.edges.push({ from: 'Alpha', to: 'Gamma', label: 'stopped by the person', kind: 'stop' });
    render(<View metadata={[wf]} />);
    const toggle = await screen.findByRole('checkbox');
    await user.click(toggle);
    fireEvent.click(await screen.findByRole('button', { name: 'Route from Alpha to Gamma: stopped by the person' }));
    expect(screen.getByRole('dialog')).toBeTruthy();
    fireEvent.click(toggle);
    expect(screen.queryByRole('dialog')).toBeNull();
  });

  it('WorkflowViewer: a step chosen by the page closes the details of a route', async () => {
    const wf = makeTestWorkflow({ id: 'chosen' });
    const { rerender } = render(<WorkflowViewer metadata={[wf]} />);
    fireEvent.click(await screen.findByRole('button', { name: 'Route from Beta to Gamma: Done' }));
    expect(screen.getByRole('dialog')).toBeTruthy();
    rerender(<WorkflowViewer metadata={[wf]} stepId="Alpha" />);
    expect(screen.queryByRole('dialog')).toBeNull();
  });

  it('WorkflowViewer: stands in the page at its full height, without zoom, dragging or a small map', async () => {
    const screenSize = resizable();
    try {
      const wf = makeTestWorkflow({ id: 'in-page' });
      const { container } = render(<WorkflowViewer metadata={[wf]} />);
      await screen.findByRole('button', { name: /^Alpha/ });
      const canvas = container.querySelector<HTMLElement>('.twv-canvas')!;
      const size = (): number[] => [parseFloat(canvas.style.width), parseFloat(canvas.style.height)];
      const zoom = (): string => container.querySelector<HTMLElement>('.react-flow__viewport')!.style.transform;
      const [wide, high] = size();
      expect(high).toBeGreaterThan(200);
      expect(zoom()).toBe('translate(0px,0px) scale(1)');
      expect(container.querySelector('.react-flow__minimap, .react-flow__controls')).toBeNull();
      const event = new WheelEvent('wheel', { deltaY: 40, bubbles: true, cancelable: true });
      container.querySelector('.react-flow__pane')!.dispatchEvent(event);
      expect(event.defaultPrevented).toBe(false);
      expect(zoom()).toBe('translate(0px,0px) scale(1)');
      // A narrower page makes the map smaller, but never too small to read; then it scrolls sideways.
      screenSize.to(wide! * 0.9, 600);
      expect(size()).toEqual([expect.closeTo(wide! * 0.9, 1), expect.closeTo(high! * 0.9, 1)]);
      expect(screen.queryByText(/scroll sideways/)).toBeNull();
      screenSize.to(wide! * 0.5, 600);
      expect(size()).toEqual([expect.closeTo(wide! * 0.7, 1), expect.closeTo(high! * 0.7, 1)]);
      expect(screen.getByText(/scroll sideways/)).toBeTruthy();
    } finally {
      screenSize.restore();
    }
  });

  it.each([['WorkflowMap', WorkflowMap], ['WorkflowViewer', WorkflowViewer]] as const)('%s: the details of a step that opens a flow show its name, not its id', async (_name, View) => {
    const child = makeTestWorkflow({ id: 'child-flow@1.1.0', flowId: 'child-flow', name: 'Check the parts' });
    const { container } = render(<View metadata={[makeTestWorkflow({ id: 'names' }), child]} stepId="Beta" />);
    const details = await waitFor(() => container.ownerDocument.querySelector<HTMLElement>('.twv-panel, .twv-popup') ?? Promise.reject(new Error('no details yet')));
    expect(within(details).getByText('Check the parts')).toBeTruthy();
    expect(details.querySelector('.twv-subwf')!.textContent).not.toContain('child-flow');
  });

  it.each([['WorkflowMap', WorkflowMap], ['WorkflowViewer', WorkflowViewer]] as const)('%s: Tab reaches a map that is wider than the page, and only such a map', async (_name, View) => {
    const screenSize = resizable();
    try {
      const { container } = render(<View metadata={[makeTestWorkflow({ id: 'keys' })]} />);
      await screen.findByRole('button', { name: /^Alpha/ });
      const box = container.querySelector<HTMLElement>('.twv-canvas-wrap, .twv-map-scroll')!;
      screenSize.to(1600, 600);
      expect(box.tabIndex).toBe(-1);
      screenSize.to(60, 600);
      expect(box.tabIndex).toBe(0);
      expect(box.getAttribute('aria-label')).toMatch(/arrow keys/);
    } finally {
      screenSize.restore();
    }
  });

  it.each([['WorkflowMap', WorkflowMap], ['WorkflowViewer', WorkflowViewer]] as const)('%s: the details of a step list every way out, also the hidden ones, and no empty class name', async (_name, View) => {
    const wf = makeTestWorkflow({ id: 'ways' });
    wf.nodes[0]!.className = '';
    wf.edges.push({ from: 'Alpha', to: 'Gamma', label: 'stopped by the person', kind: 'stop' });
    const { container } = render(<View metadata={[wf]} stepId="Alpha" />);
    expect(await screen.findByText('Proceed → Beta')).toBeTruthy();
    expect(screen.getByText('stopped by the person → Gamma')).toBeTruthy();
    expect(container.querySelector('.twv-panel-class')).toBeNull();
    expect(screen.queryByRole('tab')).toBeNull();
  });
});
