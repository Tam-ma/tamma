import type { ElkGraph, LayoutEngine } from './routedLayout';

/**
 * ELK is large (1.6 MB), so it is loaded only when a map opens whose positions
 * were not computed at build time, and it works in a worker so that the page
 * stays responsive. Where no worker can run, it falls back to the page itself.
 */
let engine: Promise<LayoutEngine> | undefined;

export function loadLayoutEngine(): Promise<LayoutEngine> {
  engine ??= typeof Worker === 'function' ? inWorker() : inPage();
  engine.catch(() => {
    engine = undefined; // a failed download may work the next time
  });
  return engine;
}

async function inPage(): Promise<LayoutEngine> {
  const { default: ELK } = await import('elkjs/lib/elk.bundled.js');
  return new ELK() as unknown as LayoutEngine;
}

async function inWorker(): Promise<LayoutEngine> {
  const { default: ELK } = await import('elkjs/lib/elk-api.js');
  let broken: (reason: Error) => void = () => {};
  const failure = new Promise<never>((_, reject) => {
    broken = reject;
  });
  failure.catch(() => {});
  try {
    const elk = new ELK({
      workerFactory: () => {
        const worker = new Worker(new URL('elkjs/lib/elk-worker.min.js', import.meta.url));
        worker.addEventListener('error', () => broken(new Error('The layout worker could not start')));
        return worker;
      },
    }) as unknown as LayoutEngine;
    let page: Promise<LayoutEngine> | undefined;
    return {
      async layout(graph: ElkGraph): Promise<ElkGraph> {
        if (page === undefined) {
          let stopped = false;
          failure.catch(() => {
            stopped = true;
          });
          try {
            return await Promise.race([elk.layout(graph), failure]);
          } catch (error) {
            await Promise.resolve();
            if (!stopped) throw error; // ELK itself refused this graph
            page = inPage();
          }
        }
        return (await page).layout(graph);
      },
    };
  } catch {
    return inPage();
  }
}
