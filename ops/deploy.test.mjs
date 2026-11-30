// Run: node --test "ops/*.test.mjs"
// A local server stands in for Portainer and for the application; nothing outside is contacted.

import assert from 'node:assert/strict'
import http from 'node:http'
import { after, before, test } from 'node:test'
import { main } from './deploy.mjs'

let server
let base
/** What the stand-in answers; each test sets it. */
let portainer
let health
let webhookCalls
let healthCalls

before(async () => {
  server = http.createServer((request, response) => {
    if (request.url.startsWith('/webhook/')) {
      webhookCalls.push(request.method)
      const answer = () => {
        if (response.destroyed) return
        response.writeHead(portainer.status, { 'content-type': 'application/json' })
        response.end(portainer.body)
      }
      if (portainer.drop) request.socket.destroy()
      else if (portainer.afterMs) setTimeout(answer, portainer.afterMs)
      else answer()
      return
    }
    healthCalls += 1
    const answer = typeof health === 'function' ? health(healthCalls) : health
    response.writeHead(answer.status, answer.version ? { 'X-App-Version': answer.version } : {})
    response.end(answer.status === 200 ? 'Healthy' : 'Unhealthy')
  })
  await new Promise((done) => server.listen(0, '127.0.0.1', done))
  base = `http://127.0.0.1:${server.address().port}`
})

after(() => server.close())

/** Runs the deploy step and collects what it printed. */
async function run(env, options = {}) {
  webhookCalls = []
  healthCalls = 0
  const lines = []
  const log = console.log
  console.log = (line) => lines.push(String(line))
  try {
    const code = await main(env, { intervalMs: 20, ...options })
    return { code, output: lines.join('\n') }
  } finally {
    console.log = log
  }
}

const webhookUrl = () => `${base}/webhook/0000-not-a-real-id`

test('without a webhook nothing is deployed and the run does not fail', async () => {
  const { code, output } = await run({ HEALTH_URL: `${base}/api/health`, EXPECTED_VERSION: 'sha-new' })

  assert.equal(code, 0)
  assert.match(output, /Nothing was deployed/)
  assert.deepEqual(webhookCalls, [])
  assert.equal(healthCalls, 0)
})

test('an error answer from Portainer fails the step and is shown', async () => {
  portainer = { status: 404, body: '{"message":"Unable to find the stack by webhook ID"}' }
  const { code, output } = await run({ PORTAINER_WEBHOOK_URL: webhookUrl(), HEALTH_URL: `${base}/api/health`, EXPECTED_VERSION: 'sha-new' })

  assert.equal(code, 1)
  assert.match(output, /HTTP 404/)
  assert.match(output, /Unable to find the stack/)
  assert.match(output, /Nothing was deployed by this run/)
  assert.equal(healthCalls, 0)
})

test('the webhook address is never printed', async () => {
  portainer = { status: 500, body: `failed for ${webhookUrl()}` }
  const failed = await run({ PORTAINER_WEBHOOK_URL: webhookUrl(), EXPECTED_VERSION: 'sha-new' })
  assert.doesNotMatch(failed.output, /0000-not-a-real-id/)

  const unreachable = await run({ PORTAINER_WEBHOOK_URL: 'http://127.0.0.1:1/webhook/0000-not-a-real-id', EXPECTED_VERSION: 'sha-new' })
  assert.equal(unreachable.code, 1)
  assert.doesNotMatch(unreachable.output, /0000-not-a-real-id/)
})

test('without a health address the request is sent and the result says it was not confirmed', async () => {
  portainer = { status: 204, body: '' }
  const { code, output } = await run({ PORTAINER_WEBHOOK_URL: webhookUrl(), EXPECTED_VERSION: 'sha-new' })

  assert.equal(code, 0)
  assert.deepEqual(webhookCalls, ['POST'])
  assert.match(output, /::warning::/)
  assert.match(output, /NOT confirmed/)
  assert.doesNotMatch(output, /Deployed and confirmed/)
})

test('the step waits until the address reports this build', async () => {
  portainer = { status: 204, body: '' }
  // The old version answers first, then the application restarts, then the new one answers.
  health = (call) => (call < 3 ? { status: 200, version: 'sha-old' } : call < 5 ? { status: 503 } : { status: 200, version: 'sha-new' })
  const { code, output } = await run({ PORTAINER_WEBHOOK_URL: webhookUrl(), HEALTH_URL: `${base}/api/health`, EXPECTED_VERSION: 'sha-new' })

  assert.equal(code, 0)
  assert.match(output, /Deployed and confirmed/)
  assert.equal(healthCalls, 5)
})

test('another version, an unhealthy answer or no version at all fails the step', async () => {
  portainer = { status: 204, body: '' }
  const env = { PORTAINER_WEBHOOK_URL: webhookUrl(), HEALTH_URL: `${base}/api/health`, EXPECTED_VERSION: 'sha-new', DEPLOY_WAIT_SECONDS: '0.2' }

  for (const answer of [{ status: 200, version: 'sha-old' }, { status: 503, version: 'sha-new' }, { status: 200 }]) {
    health = answer
    const { code, output } = await run(env)
    assert.equal(code, 1, JSON.stringify(answer))
    assert.match(output, /was not confirmed/)
    assert.match(output, /Expected sha-new/)
  }
})

test('a health address without the build to expect is refused before anything is sent', async () => {
  portainer = { status: 204, body: '' }
  const { code } = await run({ PORTAINER_WEBHOOK_URL: webhookUrl(), HEALTH_URL: `${base}/api/health` })

  assert.equal(code, 1)
  assert.deepEqual(webhookCalls, [])
})

test('an answer that comes late is waited for', async () => {
  portainer = { status: 204, body: '', afterMs: 300 }
  health = { status: 200, version: 'sha-new' }
  const { code, output } = await run({ PORTAINER_WEBHOOK_URL: webhookUrl(), HEALTH_URL: `${base}/api/health`, EXPECTED_VERSION: 'sha-new' })

  assert.equal(code, 0)
  assert.match(output, /Portainer accepted/)
  assert.match(output, /Deployed and confirmed/)
})

// A request that was sent and not answered may have started a deployment. The step must not
// say that nothing was deployed, and the health address settles it when there is one.
for (const [name, answer] of [
  ['no answer in time', { status: 204, body: '', afterMs: 2000 }],
  ['a gateway timeout', { status: 504, body: 'Gateway Time-out' }],
  ['a bad gateway', { status: 502, body: 'Bad Gateway' }],
  ['a closed connection', { drop: true }],
]) {
  test(`${name}: the health address decides`, async () => {
    portainer = answer
    const env = { PORTAINER_WEBHOOK_URL: webhookUrl(), HEALTH_URL: `${base}/api/health`, EXPECTED_VERSION: 'sha-new', DEPLOY_WAIT_SECONDS: '0.3' }

    health = (call) => (call < 3 ? { status: 200, version: 'sha-old' } : { status: 200, version: 'sha-new' })
    const confirmed = await run(env, { requestTimeoutMs: 150 })
    assert.equal(confirmed.code, 0)
    assert.deepEqual(webhookCalls, ['POST'])
    assert.match(confirmed.output, /::warning::.*outcome is unknown/)
    assert.match(confirmed.output, /Deployed and confirmed/)
    assert.doesNotMatch(confirmed.output, /Nothing was deployed/)

    health = { status: 200, version: 'sha-old' }
    const notConfirmed = await run(env, { requestTimeoutMs: 150 })
    assert.equal(notConfirmed.code, 1)
    assert.match(notConfirmed.output, /was not confirmed/)
    assert.doesNotMatch(notConfirmed.output, /Nothing was deployed/)
  })

  test(`${name}, without a health address: fails and says the outcome is unknown`, async () => {
    portainer = answer
    const { code, output } = await run({ PORTAINER_WEBHOOK_URL: webhookUrl(), EXPECTED_VERSION: 'sha-new' }, { requestTimeoutMs: 150 })

    assert.equal(code, 1)
    assert.match(output, /::error::.*outcome is unknown/)
    assert.match(output, /Check the stack in Portainer/)
    assert.doesNotMatch(output, /Nothing was deployed/)
    assert.doesNotMatch(output, /0000-not-a-real-id/)
    assert.equal(healthCalls, 0)
  })
}

test('the time allowed for the answer can be set, and is longer than five minutes by default', async () => {
  portainer = { status: 204, body: '', afterMs: 1500 }
  const { code, output } = await run({ PORTAINER_WEBHOOK_URL: webhookUrl(), EXPECTED_VERSION: 'sha-new', DEPLOY_REQUEST_TIMEOUT_SECONDS: '0.2' })
  assert.equal(code, 1)
  assert.match(output, /did not answer within/)

  const source = await import('node:fs').then((fs) => fs.readFileSync(new URL('./deploy.mjs', import.meta.url), 'utf8'))
  assert.ok(source.includes('DEPLOY_REQUEST_TIMEOUT_SECONDS, 900)'))
  assert.ok(!source.includes('fetchImpl(url'))
})

test('a server that cannot be connected to: nothing was deployed', async () => {
  const { code, output } = await run({ PORTAINER_WEBHOOK_URL: 'http://127.0.0.1:1/webhook/0000-not-a-real-id', HEALTH_URL: `${base}/api/health`, EXPECTED_VERSION: 'sha-new' })

  assert.equal(code, 1)
  assert.match(output, /could not be reached/)
  assert.match(output, /Nothing was deployed by this run/)
  assert.equal(healthCalls, 0)
})
