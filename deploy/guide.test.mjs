// Checks that deploy/README.md (the operator guide) and the files that point to it still agree:
// the sections they name exist, the commands name containers and volumes the stack has, and the
// guide documents every variable and every GitHub setting. Run: node --test deploy/*.test.mjs

import assert from 'node:assert/strict'
import { execFileSync } from 'node:child_process'
import fs from 'node:fs'
import { test } from 'node:test'
import { fileURLToPath } from 'node:url'
import { COMPOSE_PATH, MIGRATION_SECTION } from './portainer.mjs'

const read = (path) => fs.readFileSync(fileURLToPath(new URL(`../${path}`, import.meta.url)), 'utf8').replace(/\r\n/g, '\n')
const guide = read('deploy/README.md')

/** Every heading of the guide, without the leading #s. */
const headings = [...guide.matchAll(/^#{2,4} (.+)$/gm)].map((match) => match[1].trim())
const topHeadings = [...guide.matchAll(/^## (.+)$/gm)].map((match) => match[1].trim())

/** The fenced command blocks of the guide, without their indentation. */
const blocks = [...guide.matchAll(/^( *)```bash\n([\s\S]*?)\n\1```$/gm)].map((match) => match[2].replace(new RegExp(`^${match[1]}`, 'gm'), ''))
const block = (marker) => {
  const found = blocks.filter((text) => text.includes(marker))
  assert.equal(found.length, 1, `one command block with "${marker}"`)
  return found[0]
}

const section = (title) => {
  const start = guide.indexOf(`\n${title}\n`)
  assert.ok(start >= 0, title)
  const level = title.match(/^#+/)[0].length
  const next = guide.slice(start + 1).search(new RegExp(`\\n#{2,${level}} `))
  return next < 0 ? guide.slice(start) : guide.slice(start, start + 1 + next)
}

/** The stack as the files declare it (text only, no docker needed). */
const compose = read('deploy/docker-compose.yml')
const containers = [...compose.matchAll(/^\s+container_name: (\S+)$/gm)].map((match) => match[1])
const volumeKeys = ['senic-pgdata', 'senic-minio-data', 'senic-app-data', 'senic-db-backups']
const workflowFiles = ['.github/workflows/ci.yml', '.github/workflows/deploy.yml', '.github/workflows/portainer-stack.yml']

test('the guide has the sections of the reference guide, in its order, and the migration section near the top', () => {
  assert.deepEqual(topHeadings, [
    'ภาพรวม',
    'ย้ายจากรูปแบบเดิม (ทำครั้งเดียว)',
    'สิ่งที่ต้องมีก่อน',
    'ขั้นที่ 1: ให้ Portainer ดึง image ได้',
    'ขั้นที่ 2: เตรียมค่าความลับ',
    'ขั้นที่ 3: สร้าง stack (ทำครั้งเดียว)',
    'ขั้นที่ 4: ตั้งค่าการ deploy อัตโนมัติ',
    'การใช้งานประจำ',
    'ตรวจ production หลัง deploy',
    'สำรองและกู้คืนฐานข้อมูล',
    'Rollback',
    'Portainer ที่เข้าจากอินเทอร์เน็ตไม่ได้',
    'ทดสอบ stack ในเครื่อง',
    'ข้อจำกัดที่ควรรู้',
  ])
  for (const name of ['วิธี A: ใน Portainer UI', 'วิธี B: ผ่าน GitHub Actions', 'เปลี่ยนรหัสผ่านและกุญแจ', 'เชื่อมกับ senic-tenants-platform', 'กติกาของ migration', 'กู้คืน']) {
    assert.ok(headings.includes(name), name)
  }
})

test('every step of the migration section says how to check it and how to go back', () => {
  const migration = section('## ย้ายจากรูปแบบเดิม (ทำครั้งเดียว)')
  const steps = migration.split(/\n### /).slice(1)
  assert.deepEqual(steps.map((step) => step.match(/^ขั้น (\d+)/)?.[1]), ['0', '1', '2', '3', '4', '5', '6', '7'])
  for (const step of steps) {
    assert.match(step, /ตรวจ|ยืนยัน/, step.split('\n')[0])
    assert.match(step, /ย้อนกลับ/, step.split('\n')[0])
  }
  // What an operator must change on the live stack because of this release.
  for (const text of ['GITHUB_REPOSITORY', 'IMAGE_REGISTRY', COMPOSE_PATH, 'STACK_SUBNET', 'docker network rm', 'production', 'Required reviewers', 'HEALTH_URL', 'docker volume ls']) {
    assert.ok(migration.includes(text), text)
  }
  assert.match(migration, /ห้ามใช้ `docker compose down -v`/)
})

test('a pointer to the guide names a section that exists', () => {
  const files = ['deploy/docker-compose.yml', 'deploy/docker-compose.admin.yml', 'deploy/stack.env.example', 'deploy/portainer.mjs', 'deploy/check-migrations.mjs', ...workflowFiles]
  let pointers = 0
  for (const file of files) {
    // A pointer may continue on the next comment line.
    const text = read(file).replace(/\n\s*(#|\/\/) */g, ' ')
    for (const match of text.matchAll(/deploy\/README\.md,\s*"([^"]+)"/g)) {
      pointers += 1
      assert.ok(headings.includes(match[1]), `${file} points to "${match[1]}", which is not a heading of deploy/README.md`)
    }
  }
  assert.ok(pointers >= 12, `${pointers} pointers`)
  assert.ok(headings.includes(MIGRATION_SECTION.match(/"(.+)"/)[1]), 'portainer.mjs refers stacks on the old path to the migration section')
  assert.ok(read('deploy/docker-compose.yml').includes('deploy/README.md, "ย้ายจากรูปแบบเดิม (ทำครั้งเดียว)"'))
})

test('the commands name only containers, volumes and networks the stack has', () => {
  const known = new Set([
    ...containers,
    ...volumeKeys,
    'senic-network',
    'senic-internal',
    'senic-billing-api',
    // The two buckets of minio-create-bucket.
    'senic-billing',
    'senic-billing-logos',
    // The image names.
    'senic-billing-next-backend',
    'senic-billing-next-frontend',
    'senic-billing-next-admin-frontend',
    'senic-billing-next',
  ])
  assert.equal(containers.length, 9)
  for (const text of blocks) {
    for (const [name] of text.matchAll(/\bsenic-[a-z0-9-]*[a-z0-9]/g)) assert.ok(known.has(name), `"${name}" in:\n${text}`)
    // Whatever a docker command acts on by name is one of the stack's containers.
    for (const match of text.matchAll(/docker (?:exec(?: -it| -i)?(?: -e \S+)*|logs(?: --since \S+)?|start(?: -a)?|stop|inspect|cp -?) +("?)(senic-[a-z-]+)/g)) {
      assert.ok(containers.includes(match[2]), `docker ... ${match[2]}`)
    }
    for (const match of text.matchAll(/(senic-[a-z-]+):\//g)) assert.ok(containers.includes(match[1]), `docker cp ${match[1]}`)
  }
  // The data volumes are named as Compose names them in the stack.
  for (const key of volumeKeys) assert.ok(guide.includes(`<stack>_${key}`) || guide.includes(`"\${STACK}_${key}"`) || key === 'senic-db-backups', key)
  assert.ok(guide.includes('"${STACK}_senic-network"'))
})

test('the guide documents every variable of stack.env.example, and names no other stack variable', () => {
  const example = [...read('deploy/stack.env.example').matchAll(/^([A-Z][A-Z0-9_]*)=/gm)].map((match) => match[1])
  for (const name of example) assert.ok(guide.includes(`\`${name}\``), `${name} is not in deploy/README.md`)

  const github = new Set(workflowFiles.flatMap((file) => [...read(file).matchAll(/\b(?:secrets|vars)\.([A-Z][A-Z0-9_]*)/g)].map((match) => match[1])))
  github.delete('GITHUB_TOKEN')
  for (const name of github) assert.ok(guide.includes(`\`${name}\``), `the GitHub setting ${name} is not in deploy/README.md`)

  // Names in the guide that are neither: each is accounted for.
  const other = new Set([
    'GITHUB_REPOSITORY', // removed; the migration section replaces it
    'DEPLOY_REQUEST_TIMEOUT_SECONDS', // old CI names, renamed in the migration section
    'DEPLOY_WAIT_SECONDS',
    'EXPECTED_VERSION',
    'FILE',
    'NOT',
    'JWT_SECRET',
    'PLATFORM_ENFORCE_ENTITLEMENTS',
    'WEB_PORT', // Senic POS
  ])
  const mentioned = new Set([...guide.matchAll(/`([A-Z][A-Z0-9]*_[A-Z0-9_]+)(?:=[^`]*)?`/g)].map((match) => match[1]))
  for (const name of mentioned) {
    assert.ok(example.includes(name) || github.has(name) || other.has(name), `${name} is in deploy/README.md but is not a variable of the stack or a GitHub setting`)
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
  const restoreSection = section('### กู้คืน')
  const stepTwo = restoreSection.slice(restoreSection.indexOf('\n2. '), restoreSection.indexOf('\n3. '))
  assert.equal([...stepTwo.matchAll(/^ *FILE=</gm)].length, 2)

  const undo = block('nothing to undo')
  assert.ok(undo.indexOf('_before_restore"; then') < undo.indexOf('dropdb'), 'the kept copy is looked for before anything is removed')
  assert.ok(undo.indexOf('dropdb') < undo.indexOf('RENAME TO \\"$PGDATABASE\\"'))
  assert.match(restoreSection, /ห้าม start backend/)
  assert.match(restoreSection, /docker stop senic-backend/)
})

test('the pull instructions discard build output only, by paths Git accepts', () => {
  const command = guide.match(/^ *git restore -- (.+)$/m)?.[1] ?? ''
  assert.deepEqual(command.split(' '), ["'backend/src/*/bin/*'", "'backend/src/*/obj/*'", 'stack.env'])
  assert.match(guide, /นอกโฟลเดอร์ของ repo/)
})

test('the old operations guide is still in history where the guide says', () => {
  const commit = guide.match(/git show ([0-9a-f]{7,40}):docs\/operations-release-notes\.md/)?.[1]
  assert.ok(commit)
  let shallow = false
  try {
    execFileSync('git', ['cat-file', '-e', `${commit}:docs/operations-release-notes.md`], { stdio: 'ignore' })
  } catch {
    // A shallow checkout (CI's default) does not have the commit; that says nothing about the guide.
    shallow = execFileSync('git', ['rev-parse', '--is-shallow-repository'], { encoding: 'utf8' }).trim() === 'true'
    assert.ok(shallow, `${commit}:docs/operations-release-notes.md does not exist`)
  }
})

test('every test file names the command that CI runs', () => {
  assert.ok(read('.github/workflows/ci.yml').includes('run: node --test deploy/*.test.mjs'))
  const dir = fileURLToPath(new URL('.', import.meta.url))
  const files = fs.readdirSync(dir).filter((entry) => entry.endsWith('.test.mjs'))
  assert.ok(files.length >= 5, files.join())
  for (const name of files) {
    const head = fs.readFileSync(`${dir}/${name}`, 'utf8').split('\n').slice(0, 6).join('\n')
    assert.ok(head.includes('node --test deploy/*.test.mjs'), name)
  }
})

test('the waiting times of the deploy step can be set, and the guide names them', () => {
  const workflow = read('.github/workflows/deploy.yml')
  for (const name of ['DEPLOY_TIMEOUT_SECONDS', 'HEALTH_TIMEOUT_SECONDS']) {
    assert.ok(workflow.includes(`${name}: \${{ vars.${name} }}`), name)
    assert.ok(guide.includes(name), name)
  }
  assert.match(guide, /outcome is unknown/)
})

test('local setup is described where the guide says it is, and the old guide points here', () => {
  const readme = read('README.md')
  for (const name of ['Minio__AccessKey', 'Minio__SecretKey', 'ConnectionStrings__DefaultConnection', 'deploy/README.md']) assert.ok(readme.includes(name), name)
  assert.doesNotMatch(read('deploy/stack.env.example'), /copy it to stack\.env\b(?!\.)/)
  assert.match(read('docs/operations-release-notes.md'), /deploy\/README\.md/)
})
