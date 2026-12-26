#!/usr/bin/env node
/**
 * convert-elsa.js  (@tamma/workflow-viewer)
 * -----------------------------------------------------------------------------
 * Small CLI that converts one or more Tamma Elsa Flowchart workflow definition
 * JSON files into the deterministic `WorkflowDataset` JSON consumed by
 * `<WorkflowViewer />` and `<WorkflowMap />`.
 *
 * Error messages are always single-line with control characters escaped, each
 * field capped at 120 characters, and never echo raw file contents or stack traces.
 *
 * Usage:
 *   node packages/workflow-viewer/scripts/convert-elsa.js <file1.json> [file2.json ...] [--out <path>] [--compact]
 */

import { mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { basename, dirname, isAbsolute, resolve } from 'node:path';
import process from 'node:process';
import {
  ElsaConversionError,
  convertElsaDataset,
  sanitizeErrorField,
} from '../src/elsaConverter.ts';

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
        throw new Error('MISSING_OPTION_VALUE');
      }
      outFile = next;
      i++;
    } else if (arg.startsWith('-')) {
      throw new Error('UNKNOWN_OPTION');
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
    const code = err instanceof Error ? sanitizeErrorField(err.message) : 'INVALID_ARGS';
    process.stderr.write(`Error: ${code}\n`);
    printUsage(process.stderr);
    process.exit(1);
  }

  if (parsed.help) {
    printUsage(process.stdout);
    process.exit(0);
  }

  if (parsed.files.length === 0) {
    process.stderr.write('Error: MISSING_INPUT_FILES\n');
    printUsage(process.stderr);
    process.exit(1);
  }

  const inputs = [];
  for (const file of parsed.files) {
    const absPath = isAbsolute(file) ? file : resolve(process.cwd(), file);
    const fileLabel = basename(file);
    let raw;
    try {
      raw = readFileSync(absPath, 'utf8');
    } catch {
      process.stderr.write(`file=${sanitizeErrorField(fileLabel)}: FILE_READ_ERROR\n`);
      process.exit(1);
    }
    inputs.push({ definition: raw, sourceFile: fileLabel });
  }

  let dataset;
  try {
    dataset = convertElsaDataset(inputs);
  } catch (err) {
    if (err instanceof ElsaConversionError) {
      process.stderr.write(`${err.message}\n`);
    } else {
      process.stderr.write('CONVERSION_ERROR\n');
    }
    process.exit(1);
  }

  const json = `${JSON.stringify(dataset, null, parsed.compact ? undefined : 2)}\n`;

  if (parsed.outFile) {
    const outPath = isAbsolute(parsed.outFile)
      ? parsed.outFile
      : resolve(process.cwd(), parsed.outFile);
    try {
      mkdirSync(dirname(outPath), { recursive: true });
      writeFileSync(outPath, json, 'utf8');
    } catch {
      process.stderr.write(
        `file=${sanitizeErrorField(basename(parsed.outFile))}: FILE_WRITE_ERROR\n`,
      );
      process.exit(1);
    }
  } else {
    process.stdout.write(json);
  }
}

main();
