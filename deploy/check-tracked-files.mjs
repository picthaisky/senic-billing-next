#!/usr/bin/env node
// Fails when Git tracks a file that must stay local: environment files (and copies of them
// under another name), editor history and build output. Such files were tracked once;
// .gitignore alone does not stop a file that is already tracked, or one added with
// `git add -f`. It also fails when a tracked appsettings*.json holds a value for a key that
// must be set per installation; only the file and the key name are printed.
//
// Run from anywhere inside the repository: node deploy/check-tracked-files.mjs
// To fix a finding: git rm --cached <path>   (the local copy stays)

import { execFileSync } from 'node:child_process'
import { readFileSync } from 'node:fs'
import { join, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'

/** Each rule: what it is, and a test of a repository path written with forward slashes. */
export const RULES = [
  // stack.env and .env under any name (stack.env.local, stack.env.old, prod.env, ...); only the
  // templates that end in exactly ".example" are allowed. Letter case does not matter.
  { what: 'environment file', test: (path) => /(^|\/)(stack\.env(?!\.example$)[^/]*|\.env(\.(?!example$)[^/]+)?|[^/]+\.env)$/i.test(path) },
  { what: 'editor history', test: (path) => /(^|\/)\.history\//i.test(path) },
  { what: 'build output', test: (path) => /(^|\/)(bin|obj)\//i.test(path) },
  { what: 'certificate or key file', test: (path) => /\.(pfx|p12|pem|key)$/i.test(path) },
  { what: 'database dump', test: (path) => /\.(dump|bak)$/i.test(path) },
]

export function findings(paths) {
  return paths.flatMap((path) => {
    const rule = RULES.find((candidate) => candidate.test(path))
    return rule ? [{ path, what: rule.what }] : []
  })
}

/** Keys of a settings file whose value belongs to one installation. */
const PER_INSTALLATION_KEY = /(PrivateKey|SecretKey|ApiKey|Password)$/i
/** A value that is plainly a placeholder: letters, "-" and "_" only, naming itself as one. */
const PLACEHOLDER = /^(?=.*(change|your|example|placeholder|xxx))[a-z_-]+$/i

/**
 * Names of the keys (never the values) of a settings file's text that hold something other
 * than nothing or a placeholder.
 */
export function settingsFindings(text) {
  let json
  try {
    json = JSON.parse(text.replace(/^\uFEFF/, ''))
  } catch {
    return ['(the file is not valid JSON, so it could not be checked)']
  }
  const found = []
  const walk = (node, prefix) => {
    for (const [key, value] of Object.entries(node ?? {})) {
      if (value && typeof value === 'object') walk(value, `${prefix}${key}:`)
      else if (PER_INSTALLATION_KEY.test(key) && value !== '' && value !== null && !PLACEHOLDER.test(String(value))) found.push(`${prefix}${key}`)
    }
  }
  walk(json, '')
  return found
}

export const isSettingsFile = (path) => /(^|\/)appsettings[^/]*\.json$/i.test(path)

const root = fileURLToPath(new URL('..', import.meta.url))

function trackedPaths() {
  const out = execFileSync('git', ['ls-files', '-z'], { cwd: root, encoding: 'utf8', maxBuffer: 64 * 1024 * 1024 })
  return out.split('\0').filter(Boolean)
}

const same = (a, b) => resolve(a).toLowerCase() === resolve(b).toLowerCase()

if (process.argv[1] && same(fileURLToPath(import.meta.url), process.argv[1])) {
  const tracked = trackedPaths()
  const found = findings(tracked)
  const settings = tracked.filter(isSettingsFile).flatMap((path) => {
    let text
    try {
      text = readFileSync(join(root, path), 'utf8')
    } catch {
      return [] // removed in the working folder and not yet committed
    }
    return settingsFindings(text).map((key) => ({ path, key }))
  })
  if (settings.length > 0) {
    console.error('settings files with a value that belongs to one installation:')
    for (const item of settings) console.error(`  ${item.path}  ${item.key}`)
    console.error('Leave these keys empty in the repository and set them as environment variables.\n')
    process.exitCode = 1
  }
  if (found.length === 0) {
    if (settings.length === 0) console.log('tracked files: nothing that must stay local')
  } else {
    // Paths only; a file's content is never printed.
    const groups = Map.groupBy(found, (item) => item.what)
    for (const [what, items] of groups) {
      console.error(`${what}: ${items.length} tracked file(s)`)
      for (const item of items.slice(0, 20)) console.error(`  ${item.path}`)
      if (items.length > 20) console.error(`  ... and ${items.length - 20} more`)
    }
    console.error('\nThese must not be in Git. Remove them from the index and keep the local copy:')
    console.error('  git rm --cached <path>')
    process.exit(1)
  }
}
