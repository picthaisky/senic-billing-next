// Tests for check-migrations.mjs, with a git repository of its own. Ported from
// senic-tenants-platform (deploy/release.test.mjs). Run: node --test deploy/*.test.mjs

import assert from 'node:assert/strict'
import { execFileSync, spawnSync } from 'node:child_process'
import { existsSync, mkdirSync, mkdtempSync, renameSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { dirname, join } from 'node:path'
import { after, describe, it } from 'node:test'
import { fileURLToPath } from 'node:url'
import { FOLDER, problems } from './check-migrations.mjs'

// Run from a git hook, these would point the commands below at the real repository.
for (const name of Object.keys(process.env)) if (name.startsWith('GIT_')) delete process.env[name]

const temporary = []
after(() => temporary.forEach((dir) => rmSync(dir, { recursive: true, force: true })))

/** A repository with these files committed, on a branch called main. Windows line endings, as a Windows checkout has. */
function repository(files) {
  const dir = mkdtempSync(join(tmpdir(), 'senic-billing-test-'))
  temporary.push(dir)
  const git = (...args) =>
    execFileSync('git', ['-c', 'user.name=t', '-c', 'user.email=t@t.test', '-c', 'commit.gpgsign=false', ...args], { cwd: dir, encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] })
  git('init', '-q', '-b', 'main')
  git('config', 'core.autocrlf', 'true')
  const write = (path, text) => {
    mkdirSync(dirname(join(dir, path)), { recursive: true })
    writeFileSync(join(dir, path), text)
  }
  for (const [path, text] of Object.entries(files)) write(path, text)
  git('add', '-A')
  git('commit', '-qm', 'first')
  return { dir, git, write }
}

describe('check-migrations', () => {
  const FIRST = '20260101000000_First.cs'
  const designer = '20260101000000_First.Designer.cs'
  const published = new Map([
    [FIRST, 'a\n'],
    [designer, 'b\n'],
    ['SenicBillingDbContextModelSnapshot.cs', 'c\n'],
  ])
  const now = (changes) => {
    const files = new Map(published)
    for (const [name, text] of Object.entries(changes)) text === null ? files.delete(name) : files.set(name, text)
    return problems(published, files)
  }

  it("looks at this repository's migrations folder, which exists", () => {
    assert.equal(FOLDER, 'backend/src/SenicBilling.Infrastructure/Migrations')
    assert.ok(existsSync(fileURLToPath(new URL(`../${FOLDER}/SenicBillingDbContextModelSnapshot.cs`, import.meta.url))))
  })

  it('allows a new migration, a new snapshot and other line endings', () => {
    assert.deepEqual(
      now({ '20260102000000_Second.cs': 'x', '20260102000000_Second.Designer.cs': 'x', 'SenicBillingDbContextModelSnapshot.cs': 'new', [FIRST]: 'a\r\n' }),
      [],
    )
  })

  it('refuses a published file that is changed, removed or renamed, the Designer file too', () => {
    assert.match(now({ [FIRST]: 'A\n' }).join(), /First\.cs was published and has changed/)
    assert.match(now({ [designer]: 'B\n' }).join(), /Designer\.cs was published and has changed/)
    assert.match(now({ [FIRST]: null }).join(), /is gone/)
    // As when InitialCreate is generated again: a new id, and the old file gone.
    assert.equal(now({ [FIRST]: null, [designer]: null, '20260105000000_First.cs': 'a\n', '20260105000000_First.Designer.cs': 'b\n' }).length, 2)
  })

  it('refuses a new migration that comes before a published one', () => {
    assert.match(now({ '20251231000000_Late.cs': 'x' }).join(), /does not come after 20260101000000/)
  })

  it('compares the working tree with a commit, and fails when it cannot', () => {
    const repo = repository({ [`${FOLDER}/${FIRST}`]: 'a\r\n', [`${FOLDER}/${designer}`]: 'b\r\n' })
    const script = fileURLToPath(new URL('./check-migrations.mjs', import.meta.url))
    const check = (base) => {
      const { status, stdout, stderr } = spawnSync(process.execPath, [script, base], { cwd: repo.dir, encoding: 'utf8' })
      return [status, stdout + stderr]
    }
    repo.git('checkout', '-qb', 'work')
    repo.write(`${FOLDER}/20260102000000_Second.cs`, 'new')
    assert.deepEqual(check('main')[0], 0)
    // Renamed and committed: what counts is what main has.
    renameSync(join(repo.dir, FOLDER, FIRST), join(repo.dir, FOLDER, '20260103000000_First.cs'))
    repo.git('add', '-A')
    repo.git('commit', '-qm', 'regenerated')
    const [status, said] = check('main')
    assert.equal(status, 1)
    assert.match(said, /20260101000000_First\.cs was published and is gone/)
    assert.match(said, /deploy\/README\.md, "กติกาของ migration"/)
    assert.equal(check('HEAD')[0], 0)
    for (const bad of ['no-such-branch', '--help']) assert.equal(check(bad)[0], 1, bad)
    // A folder that moved must not pass as one with nothing published in it.
    repo.git('checkout', '-q', '--orphan', 'empty')
    repo.git('rm', '-rfq', '--cached', '.')
    repo.git('commit', '-q', '--allow-empty', '-m', 'empty')
    assert.match(check('empty')[1], /has no file in/)
  })
})
