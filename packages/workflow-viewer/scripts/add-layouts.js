#!/usr/bin/env node
/**
 * add-layouts.js  (@tamma/workflow-viewer)
 * Computes the map positions of every flow in a dataset and stores them in it, so
 * that a reader's browser never loads the layout library.
 *
 * Usage: node packages/workflow-viewer/scripts/add-layouts.js <dataset.json> [--out <path>]
 */
import { readFileSync, writeFileSync } from 'node:fs';
import process from 'node:process';
import { fileURLToPath } from 'node:url';
import ELK from 'elkjs/lib/elk.bundled.js';
import { oneLevel, parentsOf } from '../src/oneLevel.ts';
import { hasFailureRoutes, layoutKey, layoutName, layoutWorkflow } from '../src/routedLayout.ts';

/** Adds `layouts` to every workflow that has steps. Changes the dataset it is given. */
export async function addLayouts(dataset) {
  const engine = new ELK();
  for (const workflow of dataset.workflows) {
    if (workflow.nodes.length === 0) continue;
    // The map that is drawn: one level, with step counts and the markers of a part.
    const map = oneLevel(dataset.workflows, workflow);
    const layouts = await layoutsOf(map, engine);
    // The markers name the flow the reader came from, so each one that opens this flow has its own map.
    const others = new Map();
    for (const parent of parentsOf(dataset.workflows, workflow.id)) {
      const seen = oneLevel(dataset.workflows, workflow, parent.id);
      if (layoutKey(seen) !== layoutKey(map)) others.set(layoutKey(seen), seen);
    }
    const callerLayouts = [];
    for (const seen of others.values()) callerLayouts.push(await layoutsOf(seen, engine));
    workflow.layouts = layouts;
    if (callerLayouts.length > 0) workflow.callerLayouts = callerLayouts;
    else delete workflow.callerLayouts;
  }
  return dataset;
}

async function layoutsOf(map, engine) {
  const layouts = {};
  for (const failureRoutes of hasFailureRoutes(map) ? [false, true] : [false]) {
    for (const compact of [false, true]) {
      const options = { failureRoutes, compact };
      layouts[layoutName(options)] = await layoutWorkflow(map, engine, options);
    }
  }
  return layouts;
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  const [file, flag, out] = process.argv.slice(2);
  if (file === undefined || (flag !== undefined && (flag !== '--out' || out === undefined))) {
    process.stderr.write('Usage: add-layouts.js <dataset.json> [--out <path>]\n');
    process.exit(2);
  }
  const dataset = await addLayouts(JSON.parse(readFileSync(file, 'utf8')));
  writeFileSync(out ?? file, JSON.stringify(dataset));
  process.stdout.write(`Map positions added to ${dataset.workflows.filter((w) => w.layouts).length} flows\n`);
}
