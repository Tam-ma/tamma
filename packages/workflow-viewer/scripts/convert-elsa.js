#!/usr/bin/env node
/**
 * convert-elsa.js  (@tamma/workflow-viewer)
 * -----------------------------------------------------------------------------
 * Small CLI that converts one or more Tamma Elsa workflow definition JSON files
 * (Flowchart root or `tamma:catalogSpec`) into the deterministic `WorkflowDataset`
 * JSON consumed by `<WorkflowViewer />` and `<WorkflowMap />`.
 *
 * Usage:
 *   node packages/workflow-viewer/scripts/convert-elsa.js <file1.json> [file2.json ...] [--out <path>] [--compact]
 */

import { mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, isAbsolute, resolve } from 'node:path';
import process from 'node:process';
import { convertElsaDataset } from '../src/elsaConverter.ts';

function printUsage(stream) {
  stream.write(
    'Usage: convert-elsa.js <file1.json> [file2.json ...] [--out <path>] [--compact]\n' +
      '\n' +
      'Options:\n' +
      '  -o, --out <path>   Write dataset JSON to <path> instead of stdout\n' +
      '  --compact          Emit compact JSON (default: 2-space indented)\n' +
      '  -h, --help         Show this help message\n',
  );
}

function parseArgs(argv) {
  /** @type {string[]} */
  const files = [];
  /** @type {string | undefined} */
  let outFile;
  let compact = false;
  let help = false;

  for (let i = 0; i < argv.length; i++) {
    const arg = argv[i];
    if (arg === '-h' || arg === '--help') {
      help = true;
    } else if (arg === '--compact') {
      compact = true;
    } else if (arg === '-o' || arg === '--out') {
      const next = argv[i + 1];
      if (!next || next.startsWith('-')) {
        throw new Error(`Option ${arg} requires a file path.`);
      }
      outFile = next;
      i++;
    } else if (arg.startsWith('-')) {
      throw new Error(`Unknown option: ${arg}`);
    } else {
      files.push(arg);
    }
  }

  return { files, outFile, compact, help };
}

function main() {
  let parsed;
  try {
    parsed = parseArgs(process.argv.slice(2));
  } catch (err) {
    process.stderr.write(`Error: ${err instanceof Error ? err.message : String(err)}\n`);
    printUsage(process.stderr);
    process.exit(1);
  }

  if (parsed.help) {
    printUsage(process.stdout);
    process.exit(0);
  }

  if (parsed.files.length === 0) {
    process.stderr.write('Error: at least one input file is required.\n');
    printUsage(process.stderr);
    process.exit(1);
  }

  const inputs = [];
  for (const file of parsed.files) {
    const absPath = isAbsolute(file) ? file : resolve(process.cwd(), file);
    let raw;
    try {
      raw = readFileSync(absPath, 'utf8');
    } catch (err) {
      process.stderr.write(
        `Error reading "${file}": ${err instanceof Error ? err.message : String(err)}\n`,
      );
      process.exit(1);
    }
    inputs.push(raw);
  }

  let dataset;
  try {
    dataset = convertElsaDataset(inputs);
  } catch (err) {
    process.stderr.write(`Conversion error: ${err instanceof Error ? err.message : String(err)}\n`);
    process.exit(1);
  }

  const json = `${JSON.stringify(dataset, null, parsed.compact ? undefined : 2)}\n`;

  if (parsed.outFile) {
    const outPath = isAbsolute(parsed.outFile)
      ? parsed.outFile
      : resolve(process.cwd(), parsed.outFile);
    mkdirSync(dirname(outPath), { recursive: true });
    writeFileSync(outPath, json, 'utf8');
  } else {
    process.stdout.write(json);
  }
}

main();
