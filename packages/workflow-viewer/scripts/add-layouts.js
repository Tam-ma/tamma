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
import { oneLevel } from '../src/oneLevel.ts';
import { hasFailureRoutes, layoutName, layoutWorkflow } from '../src/routedLayout.ts';

/** Adds `layouts` to every workflow that has steps. Changes the dataset it is given. */
export async function addLayouts(dataset) {
  const engine = new ELK();
  for (const workflow of dataset.workflows) {
    if (workflow.nodes.length === 0) continue;
    // The map that is drawn: one level, with step counts and the markers of a part.
    const map = oneLevel(dataset.workflows, workflow);
    workflow.layouts = {};
    for (const failureRoutes of hasFailureRoutes(map) ? [false, true] : [false]) {
      for (const compact of [false, true]) {
        const options = { failureRoutes, compact };
        workflow.layouts[layoutName(options)] = await layoutWorkflow(map, engine, options);
      }
    }
  }
  return dataset;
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
