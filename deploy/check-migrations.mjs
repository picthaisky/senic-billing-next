#!/usr/bin/env node
// Fails when a migration that was already published is changed, renamed or removed. A database that
// ran it would no longer match, and the next version could not start on it. Ported from
// senic-tenants-platform (deploy/check-migrations.mjs). CI compares with main:
//
//   node deploy/check-migrations.mjs <commit to compare with>     (origin/main when not given)
//
// Everything in the migrations folder counts, the Designer files too, except the model snapshot,
// which every new migration rewrites. A new migration must come after every published one:
// databases have run those already. Line endings do not count.
//
// What is compared is the working tree, so it also works before a commit. No dependencies.
// The rules: deploy/README.md, "กติกาของ migration".

import { execFileSync } from 'node:child_process'
import { existsSync, readdirSync, readFileSync } from 'node:fs'
import { join, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'

export const FOLDER = 'backend/src/SenicBilling.Infrastructure/Migrations'
const SNAPSHOT = /ModelSnapshot\.cs$/
const ID = /^(\d{14})_/

const normalized = (text) => text.replaceAll('\r\n', '\n')

/** What is wrong, one line each. Both arguments map a file's name in the folder to its text. */
export function problems(published, current) {
  const found = []
  for (const [name, text] of published) {
    if (SNAPSHOT.test(name)) continue
    if (!current.has(name)) found.push(`${name} was published and is gone (removed or renamed).`)
    else if (normalized(current.get(name)) !== normalized(text)) found.push(`${name} was published and has changed.`)
  }
  const last = [...published.keys()].map((name) => name.match(ID)?.[1]).filter(Boolean).sort().at(-1)
  for (const name of current.keys()) {
    const id = name.match(ID)?.[1]
    if (!published.has(name) && id && last && id <= last) {
      found.push(`${name} is new but does not come after ${last}, which databases have already run. Generate it again.`)
    }
  }
  return found
}

export function readPublished(repo, base) {
  const git = (...args) => execFileSync('git', args, { cwd: repo, encoding: 'utf8', maxBuffer: 64 * 1024 * 1024, stdio: ['ignore', 'pipe', 'pipe'] })
  // Fails for a commit that is not here (a shallow checkout, say): that must not look like "nothing published".
  const commit = git('rev-parse', '--verify', '--end-of-options', `${base}^{commit}`).trim()
  const names = git('ls-tree', '--name-only', commit, `${FOLDER}/`).split('\n').filter((name) => name.endsWith('.cs'))
  if (names.length === 0) throw new Error(`${base} has no file in ${FOLDER}. If the folder moved, change FOLDER in this script with it.`)
  return new Map(names.map((path) => [path.slice(FOLDER.length + 1), git('cat-file', 'blob', `${commit}:${path}`)]))
}

export function readCurrent(repo) {
  const folder = join(repo, FOLDER)
  if (!existsSync(folder)) return new Map()
  return new Map(readdirSync(folder).filter((name) => name.endsWith('.cs')).map((name) => [name, readFileSync(join(folder, name), 'utf8')]))
}

const same = (a, b) => resolve(a).toLowerCase() === resolve(b).toLowerCase()

// Run only when executed directly, not when imported by the tests.
if (process.argv[1] && same(fileURLToPath(import.meta.url), process.argv[1])) {
  const base = process.argv[2] || 'origin/main'
  try {
    const repo = execFileSync('git', ['rev-parse', '--show-toplevel'], { encoding: 'utf8' }).trim()
    const published = readPublished(repo, base)
    const found = problems(published, readCurrent(repo))
    if (found.length > 0) {
      console.error(`Published migrations must never change (compared with ${base}):`)
      for (const line of found) console.error(`  - ${line}`)
      console.error('Put every schema change in a new migration. See deploy/README.md, "กติกาของ migration".')
      process.exit(1)
    }
    console.log(`The ${published.size} files in ${FOLDER} at ${base} are all unchanged (the model snapshot may differ).`)
  } catch (error) {
    console.error(`Could not compare the migrations with ${base}: ${error.stderr?.toString().trim() || error.message}`)
    process.exit(1)
  }
}
