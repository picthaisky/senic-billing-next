// Checks of docker-compose.yml as Docker Compose reads it (needs the docker CLI; nothing is
// started). Run: node --test "ops/*.test.mjs"
//
// What they protect is described in docs/operations-release-notes.md: which ports reach the
// host, which variables a deployment must have, and that every release is backed up first.

import assert from 'node:assert/strict'
import { execFileSync, spawnSync } from 'node:child_process'
import fs from 'node:fs'
import { test } from 'node:test'
import { fileURLToPath } from 'node:url'

const repoRoot = fileURLToPath(new URL('..', import.meta.url))
const composeFile = fileURLToPath(new URL('../docker-compose.yml', import.meta.url))
const adminFile = fileURLToPath(new URL('../docker-compose.admin.yml', import.meta.url))

/** Placeholders only: the values mean nothing and are used nowhere else. */
const REQUIRED = {
  DB_PASSWORD: 'placeholder-database',
  MINIO_ROOT_USER: 'placeholder-user',
  MINIO_ROOT_PASSWORD: 'placeholder-storage',
  JWT_SECRET: 'placeholder-signing-key-of-enough-length',
  GITHUB_REPOSITORY: 'example/senic-billing-next',
}

/** Every variable the file reads, so the test starts from the file's own defaults. */
function variableNames() {
  const text = (fs.readFileSync(composeFile, 'utf8') + '\n' + fs.readFileSync(adminFile, 'utf8'))
    .split(/\r?\n/)
    .filter((line) => !/^\s*#/.test(line))
    .join('\n')
  return [...new Set([...text.matchAll(/(?<!\$)\$\{([A-Z0-9_]+)/g)].map((match) => match[1]))]
}

function environment(extra = {}, without = []) {
  const env = { ...process.env }
  for (const name of variableNames()) delete env[name]
  Object.assign(env, REQUIRED, extra)
  for (const name of without) delete env[name]
  return env
}

function compose(args, env) {
  return spawnSync('docker', ['compose', '-p', 'compose-test', ...args], { env, encoding: 'utf8' })
}

/** The stack as Compose resolves it. */
function resolve(extra = {}, files = [composeFile]) {
  const json = execFileSync(
    'docker',
    ['compose', '-p', 'compose-test', ...files.flatMap((file) => ['-f', file]), 'config', '--format', 'json'],
    { env: environment(extra), encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] },
  )
  return JSON.parse(json)
}

const published = (service) =>
  (service.ports ?? []).map((port) => `${port.host_ip ?? '*'}:${port.published}->${port.target}`)

test('only the web applications are published to every interface; the backend to loopback', () => {
  const { services } = resolve()

  assert.deepEqual(published(services.frontend), ['0.0.0.0:8810->80'])
  assert.deepEqual(published(services['admin-frontend']), ['0.0.0.0:8811->80'])
  assert.deepEqual(published(services.backend), ['127.0.0.1:8080->8080'])

  for (const [name, service] of Object.entries(services)) {
    if (['frontend', 'admin-frontend', 'backend'].includes(name)) continue
    assert.deepEqual(published(service), [], `${name} must not publish a port`)
  }
  // The integration port is reachable over senic-internal only.
  for (const service of Object.values(services)) {
    for (const port of service.ports ?? []) assert.notEqual(Number(port.target), 8081)
  }
})

test('the backend port can be opened for a reverse proxy elsewhere, and moved', () => {
  const { services } = resolve({ BACKEND_BIND: '0.0.0.0', BACKEND_PORT: '18080' })
  assert.deepEqual(published(services.backend), ['0.0.0.0:18080->8080'])
})

test('the administration file adds loopback-only ports and nothing else', () => {
  const { services } = resolve({}, [composeFile, adminFile])

  assert.deepEqual(published(services.database), ['127.0.0.1:5432->5432'])
  assert.deepEqual(published(services.minio).sort(), ['127.0.0.1:9080->9000', '127.0.0.1:9081->9001'])
  const portLines = fs.readFileSync(adminFile, 'utf8').split(/\r?\n/).filter((line) => /^\s+- "/.test(line))
  assert.equal(portLines.length, 3)
  for (const line of portLines) assert.match(line, /^\s+- "127\.0\.0\.1:/)
})

test('a deployment is refused until each required variable has a value', () => {
  for (const name of ['DB_PASSWORD', 'MINIO_ROOT_USER', 'MINIO_ROOT_PASSWORD', 'JWT_SECRET', 'GITHUB_REPOSITORY']) {
    for (const env of [environment({}, [name]), environment({ [name]: '' })]) {
      const result = compose(['-f', composeFile, 'config', '-q'], env)
      assert.notEqual(result.status, 0, `${name} missing or empty must be refused`)
      assert.match(result.stderr, new RegExp(name))
    }
  }
  assert.equal(compose(['-f', composeFile, 'config', '-q'], environment()).status, 0)
})

test('the file has no default for a secret', () => {
  const text = fs.readFileSync(composeFile, 'utf8')
  for (const name of ['DB_PASSWORD', 'MINIO_ROOT_USER', 'MINIO_ROOT_PASSWORD', 'JWT_SECRET']) {
    assert.doesNotMatch(text, new RegExp(`\\$\\{${name}:-`), `${name} must not have a default`)
    assert.doesNotMatch(text, new RegExp(`\\$\\{${name}\\}`), `${name} must be checked wherever it is read`)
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
  // Kept for images from before this release (a rollback); it also uses the fixed port.
  assert.match(env.ConnectionStrings__DefaultConnection, /^Host=database;Port=5432;Database=billing;Username=app;Password=/)
  assert.equal(services.database.environment.POSTGRES_PASSWORD.replaceAll('$$', '$'), password)
  assert.equal(services.backup.environment.PGPASSWORD.replaceAll('$$', '$'), password)
  assert.equal(services.backup.environment.PGUSER, 'app')
  assert.equal(services.backup.environment.PGDATABASE, 'billing')
})

test('all three images of a release use one tag', () => {
  const tagged = resolve({ IMAGE_TAG: 'sha-0123abc' }).services
  assert.equal(tagged.backend.image, 'ghcr.io/example/senic-billing-next-backend:sha-0123abc')
  assert.equal(tagged.frontend.image, 'ghcr.io/example/senic-billing-next-frontend:sha-0123abc')
  assert.equal(tagged['admin-frontend'].image, 'ghcr.io/example/senic-billing-next-admin-frontend:sha-0123abc')
  assert.equal(tagged['backup-before-deploy'].environment.DEPLOY_TAG, 'sha-0123abc')

  const untagged = resolve().services
  for (const name of ['backend', 'frontend', 'admin-frontend']) assert.match(untagged[name].image, /:latest$/)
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
  assert.equal(services['backup-offsite'].environment.BACKUP_S3_PREFIX, 'senic-billing')
})

test('the data volumes keep their names', () => {
  const { services } = resolve()
  const source = (service, target) => service.volumes.find((v) => v.target === target)?.source

  assert.equal(source(services.database, '/var/lib/postgresql/data'), 'senic-pgdata')
  assert.equal(source(services.minio, '/data'), 'senic-minio-data')
  assert.equal(source(services.backend, '/app/App_Data'), 'senic-app-data')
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

test('the template names every variable the stack reads, with placeholders for secrets', () => {
  const template = fs.readFileSync(new URL('../stack.env.example', import.meta.url), 'utf8')
  const names = new Set([...template.matchAll(/^([A-Z0-9_]+)=/gm)].map((match) => match[1]))
  for (const name of variableNames()) assert.ok(names.has(name), `${name} is missing from stack.env.example`)

  const value = (name) => template.match(new RegExp(`^${name}=(.*)$`, 'm'))?.[1]
  for (const name of ['DB_PASSWORD', 'MINIO_ROOT_PASSWORD', 'JWT_SECRET']) assert.match(value(name), /^change-me/)
  for (const name of ['BACKUP_S3_ACCESS_KEY_ID', 'BACKUP_S3_SECRET_ACCESS_KEY', 'BOOTSTRAP_ADMIN_PASSWORD']) {
    assert.equal(value(name), '')
  }
})

test('the images are built without local build output or settings files', () => {
  const backend = fs.readFileSync(`${repoRoot}/backend/.dockerignore`, 'utf8')
  for (const rule of ['**/bin/', '**/obj/', '**/stack.env*', '**/*.env', '**/.env', '**/.env.*']) assert.ok(backend.split(/\r?\n/).includes(rule), rule)
  for (const app of ['frontend', 'admin-frontend']) {
    const rules = fs.readFileSync(`${repoRoot}/${app}/.dockerignore`, 'utf8').split(/\r?\n/)
    for (const rule of ['node_modules/', 'dist/', '.env']) assert.ok(rules.includes(rule), `${app}: ${rule}`)
  }
  assert.match(fs.readFileSync(`${repoRoot}/backend/Dockerfile`, 'utf8'), /ARG APP_VERSION=dev\r?\nENV APP_VERSION=\$APP_VERSION/)
})
