// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, within } from '@testing-library/react';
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

    const multiRoute = screen.getByRole('button', { name: 'Routes from Alpha to Beta: 3' });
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

    const multiRoute = screen.getByRole('button', { name: 'Routes from Alpha to Beta: 3' });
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
    const alphaBtn = screen.getByRole('button', { name: 'Alpha (Activity)' });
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
import * as React from 'react';
