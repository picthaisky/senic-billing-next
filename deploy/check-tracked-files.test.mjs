// Run: node --test deploy/*.test.mjs

import assert from 'node:assert/strict'
import { spawnSync } from 'node:child_process'
import { test } from 'node:test'
import { fileURLToPath } from 'node:url'
import { findings, isSettingsFile, settingsFindings } from './check-tracked-files.mjs'

test('files that must stay local are found wherever they are', () => {
  const paths = [
    'stack.env',
    'deploy/stack.env',
    '.env',
    'frontend/.env.local',
    '.history/backend/Program_20260101.cs',
    'frontend/.history/a.ts',
    'backend/src/SenicBilling.API/bin/Debug/net10.0/appsettings.json',
    'backend/src/SenicBilling.Domain/obj/project.assets.json',
    'backend/certs/signing.pfx',
    'backups/scheduled-20260101T000000Z.dump',
    // Copies under another name, and other letter case.
    'stack.env.local',
    'stack.env.old',
    'stack.env.backup',
    'stack.env.production',
    'stack.env.bak',
    'stack.env.example.old',
    'deploy/stack.env.example.bak',
    'prod.env',
    'deploy/live.env',
    'Stack.env',
    'STACK.ENV.LOCAL',
    'frontend/.ENV',
    'backend/src/SenicBilling.API/Bin/Release/x.dll',
    'backend/src/SenicBilling.API/OBJ/x.json',
    '.History/a.cs',
    'certs/site.PEM',
    'old/database.BAK',
  ]
  assert.deepEqual(findings(paths).map((item) => item.path), paths)
})

test('ordinary files are left alone', () => {
  const paths = [
    'stack.env.example',
    'frontend/.env.example',
    'docker-compose.yml',
    'deploy/docker-compose.yml',
    'deploy/docker-compose.admin.yml',
    'backend/src/SenicBilling.API/Program.cs',
    'backend/src/SenicBilling.API/appsettings.json',
    'frontend/src/components/bindings/objects.ts',
    'docs/history/notes.md',
    'frontend/src/utils/keyboard.ts',
    'deploy/stack.env.example',
    'frontend/src/env.d.ts',
    'frontend/src/environment.ts',
    'frontend/src/cabin/objects/item.ts',
  ]
  assert.deepEqual(findings(paths), [])
})

test('a settings file may hold nothing, or a placeholder, for a per-installation key', () => {
  const text = (value) => JSON.stringify({ Vapid: { Subject: 'mailto:a@example.com', PublicKey: 'anything', PrivateKey: value }, Other: { Name: 'x' } })

  assert.deepEqual(settingsFindings(text('')), [])
  assert.deepEqual(settingsFindings(text('change-me')), [])
  assert.deepEqual(settingsFindings(text('your_key_here')), [])
  assert.deepEqual(settingsFindings(text('skey_test_xxxxxx')), [])
  assert.deepEqual(settingsFindings(text('0123456789abcdefABCDEF-_0123456789abcdefABC')), ['Vapid:PrivateKey'])
  // A value is never repeated, only the key's name.
  assert.deepEqual(settingsFindings(JSON.stringify({ Omise: { SecretKey: 'not-shown-1' }, Smtp: { Password: 'not shown 2' }, Gemini: { ApiKey: 'n0tsh0wn' } })), [
    'Omise:SecretKey',
    'Smtp:Password',
    'Gemini:ApiKey',
  ])
  assert.equal(settingsFindings('{ not json').length, 1)

  assert.ok(isSettingsFile('backend/src/SenicBilling.API/appsettings.json'))
  assert.ok(isSettingsFile('backend/src/SenicBilling.API/appsettings.Production.json'))
  assert.ok(!isSettingsFile('frontend/package.json'))
})

test('this repository tracks none of them', () => {
  const script = fileURLToPath(new URL('./check-tracked-files.mjs', import.meta.url))
  const result = spawnSync(process.execPath, [script], { encoding: 'utf8' })
  assert.equal(result.status, 0, result.stderr)
})
