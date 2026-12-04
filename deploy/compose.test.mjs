// Checks of deploy/docker-compose.yml as Docker Compose reads it (needs the docker CLI, not a
// running Docker daemon: nothing is started). Run: node --test deploy/*.test.mjs
//
// What they protect is described in deploy/README.md: which ports reach the host, which
// variables a deployment must have, that every release is backed up first, and the names the
// live stack depends on (volumes, containers, images, the network alias), which must never change.

import assert from 'node:assert/strict'
import { execFileSync, spawnSync } from 'node:child_process'
import fs from 'node:fs'
import { test } from 'node:test'
import { fileURLToPath } from 'node:url'

const repoRoot = fileURLToPath(new URL('..', import.meta.url))
const composeFile = fileURLToPath(new URL('./docker-compose.yml', import.meta.url))
const adminFile = fileURLToPath(new URL('./docker-compose.admin.yml', import.meta.url))
const PROJECT = 'compose-test'

/** Placeholders only: the values mean nothing and are used nowhere else. */
const REQUIRED = {
  DB_PASSWORD: 'placeholder-database',
  MINIO_ROOT_USER: 'placeholder-user',
  MINIO_ROOT_PASSWORD: 'placeholder-storage',
  JWT_SECRET: 'placeholder-signing-key-of-enough-length',
}

/** The ranges of the other Senic networks on a shared host (deploy/README.md). */
const OTHER_NETWORKS = {
  'senic-internal': '172.30.0.0/24',
  'senic-pos-saas-system': '172.30.1.0/24',
  'senic-tenants-platform': '172.30.2.0/24',
  'Cloud-Accounting-SaaS': '172.30.3.0/24',
}

const withoutComments = (text) =>
  text
    .split(/\r?\n/)
    .filter((line) => !/^\s*#/.test(line))
    .join('\n')
const composeText = withoutComments(fs.readFileSync(composeFile, 'utf8'))
const adminText = withoutComments(fs.readFileSync(adminFile, 'utf8'))

/** Every variable the two files read. */
function variableNames() {
  return [...new Set([...(composeText + '\n' + adminText).matchAll(/(?<!\$)\$\{([A-Z][A-Z0-9_]*)/g)].map((match) => match[1]))]
}

function environment(extra = {}, without = []) {
  const env = { ...process.env, COMPOSE_DISABLE_ENV_FILE: '1' }
  // Start from the files' own defaults, whatever the shell running the test has set.
  for (const name of [...variableNames(), 'GITHUB_REPOSITORY']) delete env[name]
  Object.assign(env, REQUIRED, extra)
  for (const name of without) delete env[name]
  return env
}

function compose(args, env) {
  return spawnSync('docker', ['compose', '-p', PROJECT, ...args], { env, encoding: 'utf8' })
}

/** The stack as Compose resolves it. */
function resolve(extra = {}, files = [composeFile]) {
  const json = execFileSync('docker', ['compose', '-p', PROJECT, ...files.flatMap((file) => ['-f', file]), 'config', '--format', 'json'], {
    env: environment(extra),
    encoding: 'utf8',
    stdio: ['ignore', 'pipe', 'pipe'],
  })
  return JSON.parse(json)
}

const published = (service) => (service.ports ?? []).map((port) => `${port.host_ip ?? '*'}:${port.published}->${port.target}`)

function parseCidr(text) {
  const [address, bits = '32'] = text.trim().split('/')
  const parts = address.split('.').map(Number)
  assert.equal(parts.length, 4, `${text} is not an IPv4 address or range`)
  const value = parts.reduce((sum, part) => sum * 256 + part, 0)
  const size = 2 ** (32 - Number(bits))
  const start = Math.floor(value / size) * size
  return { start, end: start + size - 1 }
}
const overlaps = (a, b) => parseCidr(a).start <= parseCidr(b).end && parseCidr(b).start <= parseCidr(a).end

// ---- Names the live stack and the operators depend on: these never change. ----

test('the services keep their names and their fixed container names', () => {
  const { services } = resolve()
  const names = Object.fromEntries(Object.entries(services).map(([name, service]) => [name, service.container_name]))
  assert.deepEqual(names, {
    database: 'senic-db',
    'backup-before-deploy': 'senic-backup-before-deploy',
    backup: 'senic-backup',
    'backup-offsite': 'senic-backup-offsite',
    backend: 'senic-backend',
    frontend: 'senic-frontend',
    'admin-frontend': 'senic-admin-frontend',
    minio: 'senic-minio',
    'minio-create-bucket': 'senic-minio-setup',
  })
})

test('the data volumes keep their keys, and Compose names them after the project as before', () => {
  const { services, volumes } = resolve()
  assert.deepEqual(Object.keys(volumes).sort(), ['senic-app-data', 'senic-db-backups', 'senic-minio-data', 'senic-pgdata'])
  for (const [key, volume] of Object.entries(volumes)) {
    // No `name:` and no `external:`: the volume of a stack is <stack name>_<key>, as it always was.
    assert.equal(volume.name, `${PROJECT}_${key}`, key)
    assert.ok(!volume.external, key)
  }
  const source = (service, target) => service.volumes.find((v) => v.target === target)?.source
  assert.equal(source(services.database, '/var/lib/postgresql/data'), 'senic-pgdata')
  assert.equal(source(services.minio, '/data'), 'senic-minio-data')
  assert.equal(source(services.backend, '/app/App_Data'), 'senic-app-data')
  // The project name is the stack's name: the file must not set one of its own.
  assert.doesNotMatch(composeText, /^name:/m)
})

test('the images keep their names, and one tag runs all three', () => {
  const tagged = resolve({ IMAGE_TAG: 'sha-0123456789ab' }).services
  assert.equal(tagged.backend.image, 'ghcr.io/picthaisky/senic-billing-next-backend:sha-0123456789ab')
  assert.equal(tagged.frontend.image, 'ghcr.io/picthaisky/senic-billing-next-frontend:sha-0123456789ab')
  assert.equal(tagged['admin-frontend'].image, 'ghcr.io/picthaisky/senic-billing-next-admin-frontend:sha-0123456789ab')
  assert.equal(tagged['backup-before-deploy'].environment.DEPLOY_TAG, 'sha-0123456789ab')

  const untagged = resolve().services
  for (const name of ['backend', 'frontend', 'admin-frontend']) assert.match(untagged[name].image, /^ghcr\.io\/picthaisky\/senic-billing-next-[a-z-]+:latest$/)

  const elsewhere = resolve({ IMAGE_REGISTRY: 'registry.example.com/team' }).services
  assert.equal(elsewhere.frontend.image, 'registry.example.com/team/senic-billing-next-frontend:latest')
  // GITHUB_REPOSITORY of earlier versions of this file is no longer read.
  assert.doesNotMatch(composeText, /GITHUB_REPOSITORY/)
  assert.equal(resolve({ GITHUB_REPOSITORY: 'someone/else' }).services.backend.image, untagged.backend.image)
})

test('the backend keeps its alias on senic-internal, and 8081 is never published', () => {
  const stack = resolve({}, [composeFile, adminFile])
  assert.deepEqual(stack.services.backend.networks['senic-internal'].aliases, ['senic-billing-api'])
  assert.equal(stack.networks['senic-internal'].external, true)
  assert.equal(stack.networks['senic-internal'].name, 'senic-internal')
  for (const [name, service] of Object.entries(stack.services)) {
    for (const port of service.ports ?? []) {
      assert.notEqual(Number(port.target), 8081, `${name} publishes the internal port`)
      assert.notEqual(Number(port.published), 8081, `${name} publishes host port 8081`)
    }
  }
  assert.equal(stack.services.backend.environment.PlatformIntegration__InternalPort, '8081')
})

test('only the web applications are published to every interface; the backend to loopback', () => {
  const { services } = resolve()

  assert.deepEqual(published(services.frontend), ['0.0.0.0:8810->80'])
  assert.deepEqual(published(services['admin-frontend']), ['0.0.0.0:8811->80'])
  assert.deepEqual(published(services.backend), ['127.0.0.1:8080->8080'])

  for (const [name, service] of Object.entries(services)) {
    if (['frontend', 'admin-frontend', 'backend'].includes(name)) continue
    assert.deepEqual(published(service), [], `${name} must not publish a port`)
  }
})

test('the off-site copy keeps its folder in the bucket', () => {
  const { services } = resolve()
  assert.equal(services['backup-offsite'].environment.BACKUP_S3_PREFIX, 'senic-billing')
})

// ---- The stack network ----

test("the stack's own network has a fixed range that no other Senic network uses", () => {
  const stack = resolve()
  const network = stack.networks['senic-network']
  assert.equal(network.name, `${PROJECT}_senic-network`)
  assert.deepEqual(network.ipam?.config, [{ subnet: '172.30.4.0/24' }])
  for (const [name, range] of Object.entries(OTHER_NETWORKS)) assert.ok(!overlaps('172.30.4.0/24', range), name)

  assert.deepEqual(resolve({ STACK_SUBNET: '10.77.0.0/24' }).networks['senic-network'].ipam.config, [{ subnet: '10.77.0.0/24' }])
})

// ---- Behaviour that was there before and stays ----

test('the backend port can be opened for a reverse proxy elsewhere, and moved', () => {
  const { services } = resolve({ BACKEND_BIND: '0.0.0.0', BACKEND_PORT: '18080' })
  assert.deepEqual(published(services.backend), ['0.0.0.0:18080->8080'])
})

test('the administration file adds loopback-only ports and nothing else', () => {
  const { services } = resolve({}, [composeFile, adminFile])

  assert.deepEqual(published(services.database), ['127.0.0.1:5432->5432'])
  assert.deepEqual(published(services.minio).sort(), ['127.0.0.1:9080->9000', '127.0.0.1:9081->9001'])
  const portLines = adminText.split('\n').filter((line) => /^\s+- "/.test(line))
  assert.equal(portLines.length, 3)
  for (const line of portLines) assert.match(line, /^\s+- "127\.0\.0\.1:/)
})

test('a deployment is refused until each required variable has a value', () => {
  for (const name of Object.keys(REQUIRED)) {
    for (const env of [environment({}, [name]), environment({ [name]: '' })]) {
      const result = compose(['-f', composeFile, 'config', '-q'], env)
      assert.notEqual(result.status, 0, `${name} missing or empty must be refused`)
      assert.match(result.stderr, new RegExp(name))
      assert.match(result.stderr, /deploy\/README\.md/)
    }
  }
  assert.equal(compose(['-f', composeFile, 'config', '-q'], environment()).status, 0)
})

test('Compose reads both files without a single warning', () => {
  for (const files of [[composeFile], [composeFile, adminFile]]) {
    const result = compose([...files.flatMap((file) => ['-f', file]), 'config', '--quiet'], environment())
    assert.equal(result.status, 0, result.stderr)
    assert.equal(result.stderr.trim(), '', 'no warnings')
  }
  // Every variable has a default (":-") or is required (":?"); none is read bare.
  assert.deepEqual([...(composeText + adminText).matchAll(/(?<!\$)\$\{([A-Z][A-Z0-9_]*)\}/g)].map((match) => match[1]), [])
  assert.doesNotMatch(composeText, /^version:/m)
})

test('the file has no default for a secret', () => {
  for (const name of ['DB_PASSWORD', 'MINIO_ROOT_USER', 'MINIO_ROOT_PASSWORD', 'JWT_SECRET']) {
    assert.doesNotMatch(composeText, new RegExp(`\\$\\{${name}:-`), `${name} must not have a default`)
    assert.doesNotMatch(composeText, new RegExp(`\\$\\{${name}\\}`), `${name} must be checked wherever it is read`)
  }
})

test('the database is reached on its fixed port, with the password kept apart', () => {
  // A value with the characters that would break a hand-written connection string.
  const password = `p;a=s's "w" o$rd#%{}`
  const { services } = resolve({ DB_PASSWORD: password, DB_PORT: '15432', DB_USER: 'app', DB_NAME: 'billing' })
  const env = services.backend.environment

  assert.equal(env.Database__Host, 'database')
  assert.equal(env.Database__Port, '5432') // not DB_PORT, which is a host port
  assert.equal(env.Database__Name, 'billing')
  assert.equal(env.Database__Username, 'app')
  assert.equal(env.Database__Password.replaceAll('$$', '$'), password)
  // Kept for images from before the operations release (a rollback); it also uses the fixed port.
  assert.match(env.ConnectionStrings__DefaultConnection, /^Host=database;Port=5432;Database=billing;Username=app;Password=/)
  assert.equal(services.database.environment.POSTGRES_PASSWORD.replaceAll('$$', '$'), password)
  assert.equal(services.backup.environment.PGPASSWORD.replaceAll('$$', '$'), password)
  assert.equal(services.backup.environment.PGUSER, 'app')
  assert.equal(services.backup.environment.PGDATABASE, 'billing')
})

test('the backend starts only after a database dump and after storage is private', () => {
  const { services } = resolve()
  const needs = services.backend.depends_on

  assert.equal(needs['backup-before-deploy'].condition, 'service_completed_successfully')
  assert.equal(needs['minio-create-bucket'].condition, 'service_completed_successfully')
  assert.equal(needs.database.condition, 'service_healthy')
  assert.equal(services['backup-before-deploy'].restart, 'no')
  assert.equal(services['minio-create-bucket'].restart, 'no')

  const setup = services['minio-create-bucket'].command.join('\n')
  assert.match(setup, /set -eu/)
  assert.match(setup, /mc anonymous set none/)
  assert.doesNotMatch(setup, /anonymous set (download|public|upload)/)
  assert.doesNotMatch(setup, /exit 0/)
  // The credentials reach the script as environment variables, never as text in the script.
  assert.doesNotMatch(setup, new RegExp(REQUIRED.MINIO_ROOT_PASSWORD))
  assert.match(services['minio-create-bucket'].environment.SETUP_BUCKETS, /^senic-billing senic-billing-logos$/)
})

test('backups are kept in their own volume and copied read-only', () => {
  const { services, volumes } = resolve()
  const mounts = (service) => (service.volumes ?? []).map((v) => `${v.source}:${v.target}${v.read_only ? ':ro' : ''}`)

  assert.ok(volumes['senic-db-backups'])
  assert.deepEqual(mounts(services.backup), ['senic-db-backups:/backups'])
  assert.deepEqual(mounts(services['backup-before-deploy']), ['senic-db-backups:/backups'])
  assert.deepEqual(mounts(services['backup-offsite']).sort(), ['senic-app-data:/app-data:ro', 'senic-db-backups:/backups:ro'])
  // Objects are read through the storage API, not from MinIO's data folder.
  assert.ok(!mounts(services['backup-offsite']).some((mount) => mount.startsWith('senic-minio-data')))
  assert.equal(services['backup-offsite'].environment.RCLONE_CONFIG_STORAGE_ENDPOINT, 'http://minio:9000')
  assert.equal(services['backup-offsite'].environment.BACKUP_S3_BUCKET, '') // off until a destination is set
})

test('every container has a log limit', () => {
  const { services } = resolve()
  for (const [name, service] of Object.entries(services)) {
    assert.equal(service.logging?.driver, 'json-file', name)
    assert.equal(service.logging?.options?.['max-size'], '10m', name)
    assert.equal(service.logging?.options?.['max-file'], '5', name)
  }
  const other = resolve({ LOG_DRIVER: 'local', LOG_MAX_SIZE: '20m', LOG_MAX_FILE: '3' }).services.backend.logging
  assert.deepEqual(other, { driver: 'local', options: { 'max-size': '20m', 'max-file': '3' } })
})

// ---- stack.env.example ----

const template = fs.readFileSync(new URL('./stack.env.example', import.meta.url), 'utf8')
const example = new Map([...template.matchAll(/^([A-Z][A-Z0-9_]*)=(.*)$/gm)].map((match) => [match[1], match[2].trim()]))

test('stack.env.example names every variable of the two files, and nothing else', () => {
  const used = variableNames()
  assert.deepEqual(used.filter((name) => !example.has(name)), [], 'missing from stack.env.example')
  assert.deepEqual([...example.keys()].filter((name) => !used.includes(name)), [], 'in stack.env.example but read by neither file')
})

test('stack.env.example shows the defaults of the compose files', () => {
  const defaults = [...(composeText + '\n' + adminText).matchAll(/(?<!\$)\$\{([A-Z][A-Z0-9_]*):-([^${}]*)\}/g)]
  assert.ok(defaults.length > 40)
  for (const [, name, value] of defaults) assert.equal(example.get(name), value, `the default of ${name}`)
})

test('stack.env.example has placeholders for the required secrets and nothing real for the others', () => {
  for (const name of ['DB_PASSWORD', 'MINIO_ROOT_PASSWORD', 'JWT_SECRET']) assert.match(example.get(name), /^change-me/)
  for (const name of ['BACKUP_S3_ACCESS_KEY_ID', 'BACKUP_S3_SECRET_ACCESS_KEY', 'BOOTSTRAP_ADMIN_PASSWORD', 'VAPID_PRIVATE_KEY', 'OMISE_SECRET_KEY', 'SMTP_PASSWORD', 'GEMINI_API_KEY', 'ETAX_CERT_PASSWORD']) {
    assert.equal(example.get(name), '', name)
  }
})

// ---- The images ----

test('the images are built without local build output or settings files, and from pinned bases', () => {
  const backend = fs.readFileSync(`${repoRoot}/backend/.dockerignore`, 'utf8')
  for (const rule of ['**/bin/', '**/obj/', '**/stack.env*', '**/*.env', '**/.env', '**/.env.*']) assert.ok(backend.split(/\r?\n/).includes(rule), rule)
  for (const app of ['frontend', 'admin-frontend']) {
    const rules = fs.readFileSync(`${repoRoot}/${app}/.dockerignore`, 'utf8').split(/\r?\n/)
    for (const rule of ['node_modules/', 'dist/', '.env']) assert.ok(rules.includes(rule), `${app}: ${rule}`)
    // A moving base (nginx:alpine) changes the web server under a release without a commit.
    assert.match(fs.readFileSync(`${repoRoot}/${app}/Dockerfile`, 'utf8'), /^FROM nginx:\d+\.\d+-alpine\r?$/m, app)
  }
  assert.match(fs.readFileSync(`${repoRoot}/backend/Dockerfile`, 'utf8'), /ARG APP_VERSION=dev\r?\nENV APP_VERSION=\$APP_VERSION/)
})
