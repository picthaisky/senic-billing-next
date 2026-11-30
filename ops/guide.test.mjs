// Checks that the operator guide and the files that point to it still agree.
// Run: node --test "ops/*.test.mjs"

import assert from 'node:assert/strict'
import fs from 'node:fs'
import { test } from 'node:test'
import { fileURLToPath } from 'node:url'

const read = (path) => fs.readFileSync(fileURLToPath(new URL(`../${path}`, import.meta.url)), 'utf8').replace(/\r\n/g, '\n')
const guide = read('docs/operations-release-notes.md')

/** Section number -> title, from the guide's own headings. */
const sections = new Map([...guide.matchAll(/^## (\d+)\. (.+)$/gm)].map((match) => [Number(match[1]), match[2]]))

/** The fenced command blocks of the guide, without their indentation. */
const blocks = [...guide.matchAll(/^( *)```sh\n([\s\S]*?)\n\1```$/gm)].map((match) => match[2])
const block = (marker) => {
  const found = blocks.filter((text) => text.includes(marker))
  assert.equal(found.length, 1, `one command block with "${marker}"`)
  return found[0]
}

test('a pointer to the guide names the section it means', () => {
  const pointers = [
    ['docker-compose.admin.yml', 'Administration access'],
    ['stack.env.example', 'Backups and restore'],
    ['.github/workflows/ci-cd.yml', 'CI settings'],
    ['.github/workflows/ci-cd.yml', 'Deploy'],
    ['ops/deploy.mjs', 'CI settings'],
    ['ops/deploy.mjs', 'Deploy'],
  ]
  for (const [file, title] of pointers) {
    const match = read(file).match(new RegExp(`"${title}",? \\(?section (\\d+)\\)?`))
    assert.ok(match, `${file} points to "${title}" with its section number`)
    assert.ok(sections.get(Number(match[1]))?.startsWith(title), `${file}: section ${match[1]} is "${sections.get(Number(match[1]))}", not "${title}"`)
  }
  // Every other "section N" beside the guide's name is a section that exists.
  for (const file of ['docker-compose.yml', 'docker-compose.admin.yml', 'stack.env.example', '.github/workflows/ci-cd.yml', 'ops/deploy.mjs']) {
    for (const match of read(file).matchAll(/operations-release-notes\.md[^\n]*?section (\d+)/g)) {
      assert.ok(sections.has(Number(match[1])), `${file}: section ${match[1]}`)
    }
  }
})

test('the restore command checks the dump before it touches the database', () => {
  const restore = block('database restored')
  const order = ['-z "$FILE"', '-f "/backups/$FILE"', 'pg_restore --list "/backups/$FILE"', 'ALTER DATABASE', 'createdb', 'pg_restore --no-owner']
  const positions = order.map((text) => restore.indexOf(text))
  assert.ok(positions.every((position) => position >= 0), `all of: ${order.join(' | ')}`)
  assert.deepEqual(positions, [...positions].sort((a, b) => a - b))
  assert.match(restore, /nothing was changed/)
  assert.match(restore, /_before_restore/)
})

test('the guide sets FILE for a local dump as well, and has a way back', () => {
  const start = guide.indexOf('### Restore')
  const restoreSection = guide.slice(start, guide.indexOf('\n## ', start))
  const stepTwo = restoreSection.slice(restoreSection.indexOf('\n2. '), restoreSection.indexOf('\n3. '))
  assert.equal([...stepTwo.matchAll(/^ *FILE=</gm)].length, 2)

  const undo = block('nothing to undo')
  assert.ok(undo.indexOf('_before_restore"; then') < undo.indexOf('dropdb'), 'the kept copy is looked for before anything is removed')
  assert.ok(undo.indexOf('dropdb') < undo.indexOf('RENAME TO \\"$PGDATABASE\\"'))
  assert.match(restoreSection, /Do not start the backend/)
})

test('the pull instructions discard build output only, by paths Git accepts', () => {
  const command = guide.match(/^ *git restore -- (.+)$/m)?.[1] ?? ''
  assert.deepEqual(command.split(' '), ["'backend/src/*/bin/*'", "'backend/src/*/obj/*'", 'stack.env'])
  assert.match(guide, /outside the repository folder/)
})

test('every test file names the command that CI runs', () => {
  const workflow = read('.github/workflows/ci-cd.yml')
  assert.ok(workflow.includes('node --test "ops/*.test.mjs"'))
  const dir = fileURLToPath(new URL('.', import.meta.url))
  for (const name of fs.readdirSync(dir).filter((entry) => entry.endsWith('.test.mjs'))) {
    const head = fs.readFileSync(`${dir}/${name}`, 'utf8').split('\n').slice(0, 5).join('\n')
    assert.ok(head.includes('Run: node --test "ops/*.test.mjs"'), name)
  }
})

test('the waiting times of the deploy step can be set, and the guide names them', () => {
  const workflow = read('.github/workflows/ci-cd.yml')
  for (const name of ['DEPLOY_REQUEST_TIMEOUT_SECONDS', 'DEPLOY_WAIT_SECONDS']) {
    assert.ok(workflow.includes(`${name}: \${{ vars.${name} }}`), name)
    assert.ok(guide.includes(name), name)
  }
  assert.match(guide, /The outcome is unknown/)
})

test('local setup is described where the guide says it is', () => {
  const readme = read('README.md')
  for (const name of ['Minio__AccessKey', 'Minio__SecretKey', 'ConnectionStrings__DefaultConnection']) assert.ok(readme.includes(name), name)
  assert.doesNotMatch(guide, /or user secrets/)
  assert.doesNotMatch(read('stack.env.example'), /copy it to stack\.env\b(?!\.)/)
})
