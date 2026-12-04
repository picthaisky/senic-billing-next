// Tests for portainer.mjs against a fake Portainer and a fake health address: a local server,
// nothing outside this machine is contacted. Run: node --test deploy/*.test.mjs
// The request shapes follow Portainer's source (api/http/handler/stacks), as in
// senic-pos-saas-system; they document what this script sends, not a guarantee of how a given
// Portainer version behaves.

import assert from 'node:assert/strict'
import fs from 'node:fs'
import http from 'node:http'
import { after, before, beforeEach, describe, it } from 'node:test'
import {
  canDeploy,
  COMPOSE_PATH,
  createStack,
  deploy,
  DeployError,
  main,
  mergeEnv,
  OutcomeUnknown,
  preflight,
  STACK_VARIABLES,
  stackEnvFrom,
  waitHealthy,
} from './portainer.mjs'

const OLD = 'sha-000000000001'
const NEW = 'sha-000000000002'
const KEY = 'portainer-key-0123456789'
const DB_SECRET = 'database-secret-value'
const HOOK_ID = '0000-not-a-real-webhook-id'

let requests
let stacks
/** (method, path) => { status, body, headers, afterMs, drop } to answer instead of the defaults. */
let answer
/** What the health address answers: { status, version, json }. */
let health
let healthCalls
let server
let baseUrl

const quiet = { log: () => {} }

before(async () => {
  server = http.createServer(async (req, res) => {
    let body = ''
    for await (const chunk of req) body += chunk
    const url = new URL(req.url, 'http://fake')
    if (url.pathname === '/api/health' || url.pathname === '/health') {
      healthCalls += 1
      const now = typeof health === 'function' ? health(healthCalls) : health
      const headers = now.version ? { 'X-App-Version': now.version } : {}
      if (now.json) {
        res.writeHead(now.status, { 'Content-Type': 'application/json', ...headers })
        return res.end(JSON.stringify(now.json))
      }
      res.writeHead(now.status, { 'Content-Type': 'text/plain', ...headers })
      return res.end(now.status === 200 ? 'Healthy' : 'Unhealthy')
    }
    requests.push({
      method: req.method,
      path: url.pathname,
      query: Object.fromEntries(url.searchParams),
      apiKey: req.headers['x-api-key'],
      body: body ? JSON.parse(body) : undefined,
    })
    const reply = (status, data, headers = {}) => {
      if (res.destroyed) return
      res.writeHead(status, { 'Content-Type': 'application/json', ...headers })
      res.end(data === undefined ? '' : typeof data === 'string' ? data : JSON.stringify(data))
    }
    const forced = answer?.(req.method, url.pathname)
    if (forced) {
      if (forced.drop) return req.socket.destroy()
      const send = () => reply(forced.status, forced.body, forced.headers)
      return forced.afterMs ? setTimeout(send, forced.afterMs) : send()
    }
    if (req.method === 'GET' && url.pathname === '/api/stacks') return reply(200, stacks)
    const one = url.pathname.match(/^\/api\/stacks\/(\d+)$/)
    if (req.method === 'GET' && one) return reply(200, stacks.find((s) => s.Id === Number(one[1])))
    if (req.method === 'POST' && url.pathname === '/api/stacks/create/standalone/repository') return reply(200, { Id: 7 })
    if (req.method === 'PUT' && /^\/api\/stacks\/\d+\/git\/redeploy$/.test(url.pathname)) return reply(200, { Id: 3 })
    if (req.method === 'POST' && url.pathname.startsWith('/api/stacks/webhooks/')) return reply(204)
    reply(404, { message: 'not found' })
  })
  await new Promise((done) => server.listen(0, '127.0.0.1', done))
  baseUrl = `http://127.0.0.1:${server.address().port}`
})

after(() => server.close())

beforeEach(() => {
  requests = []
  answer = null
  health = { status: 200, version: NEW }
  healthCalls = 0
  stacks = [
    {
      Id: 3,
      Name: 'senic-billing-next',
      EndpointId: 2,
      EntryPoint: COMPOSE_PATH,
      Env: [
        { name: 'DB_PASSWORD', value: DB_SECRET },
        { name: 'JWT_SECRET', value: 'jwt-secret-value' },
        { name: 'IMAGE_TAG', value: OLD },
      ],
      GitConfig: { URL: 'https://github.com/picthaisky/senic-billing-next', ReferenceName: 'refs/heads/main', ConfigFilePath: COMPOSE_PATH, Authentication: null },
    },
    { Id: 4, Name: 'senicpos', EndpointId: 2, EntryPoint: 'deploy/docker-compose.yml', Env: [{ name: 'A', value: 'b' }], GitConfig: { URL: 'https://github.com/picthaisky/senic-pos-saas-system' } },
  ]
})

const apiEnv = (extra = {}) => ({ PORTAINER_URL: `${baseUrl}/`, PORTAINER_API_KEY: KEY, IMAGE_TAG: NEW, ...extra })
const hookUrl = () => `${baseUrl}/api/stacks/webhooks/${HOOK_ID}`
const writes = () => requests.filter((r) => r.method !== 'GET')

/** Runs a command as the workflow does, and collects what it printed. */
async function cli(command, env, options) {
  const lines = []
  const log = console.log
  const error = console.error
  console.log = (line) => lines.push(String(line))
  console.error = (line) => lines.push(String(line))
  try {
    const code = await main(command, env, options)
    return { code, output: lines.join('\n') }
  } finally {
    console.log = log
    console.error = error
  }
}

describe('stack variables', () => {
  it('takes only the known, non-empty variables from the environment', () => {
    const env = { IMAGE_TAG: 'sha-1', JWT_SECRET: '  ', PATH: '/usr/bin', DB_PASSWORD: 'p' }
    assert.deepEqual(stackEnvFrom(env), [
      { name: 'DB_PASSWORD', value: 'p' },
      { name: 'IMAGE_TAG', value: 'sha-1' },
    ])
  })

  it('merges overrides over the current values and keeps everything else', () => {
    const merged = mergeEnv(
      [
        { name: 'JWT_SECRET', value: 'keep' },
        { name: 'IMAGE_TAG', value: 'old' },
      ],
      [
        { name: 'IMAGE_TAG', value: 'new' },
        { name: 'FRONTEND_PORT', value: '80' },
      ],
    )
    assert.deepEqual(merged, [
      { name: 'JWT_SECRET', value: 'keep' },
      { name: 'IMAGE_TAG', value: 'new' },
      { name: 'FRONTEND_PORT', value: '80' },
    ])
    assert.deepEqual(mergeEnv(undefined, [{ name: 'A', value: '1' }]), [{ name: 'A', value: '1' }])
  })

  it('are exactly the names of stack.env.example', () => {
    const template = fs.readFileSync(new URL('./stack.env.example', import.meta.url), 'utf8')
    const names = [...template.matchAll(/^([A-Z][A-Z0-9_]*)=/gm)].map((match) => match[1])
    assert.deepEqual([...STACK_VARIABLES].sort(), [...names].sort())
  })
})

describe('create', () => {
  const createEnv = (extra = {}) =>
    apiEnv({
      PORTAINER_ENDPOINT_ID: '2',
      PORTAINER_STACK_NAME: 'billing-new',
      REPO_URL: 'https://github.com/example/repo',
      DB_PASSWORD: DB_SECRET,
      MINIO_ROOT_USER: 'storage-user',
      MINIO_ROOT_PASSWORD: 'storage-secret',
      JWT_SECRET: 'jwt-secret-value',
      IMAGE_TAG: 'latest',
      ...extra,
    })

  it('creates a Git-based stack with the compose path and variables', async () => {
    await createStack(createEnv(), quiet)

    const create = requests.find((r) => r.method === 'POST')
    assert.equal(create.path, '/api/stacks/create/standalone/repository')
    assert.deepEqual(create.query, { endpointId: '2' })
    assert.equal(create.apiKey, KEY)
    assert.deepEqual(create.body, {
      name: 'billing-new',
      repositoryURL: 'https://github.com/example/repo',
      repositoryReferenceName: 'refs/heads/main',
      composeFile: 'deploy/docker-compose.yml',
      repositoryAuthentication: false,
      env: [
        { name: 'DB_PASSWORD', value: DB_SECRET },
        { name: 'IMAGE_TAG', value: 'latest' },
        { name: 'JWT_SECRET', value: 'jwt-secret-value' },
        { name: 'MINIO_ROOT_USER', value: 'storage-user' },
        { name: 'MINIO_ROOT_PASSWORD', value: 'storage-secret' },
      ],
    })
  })

  it('sends repository credentials and a webhook only when asked to, and never prints them', async () => {
    const lines = []
    await createStack(createEnv({ GIT_TOKEN: 'git-token-value', GIT_USERNAME: 'bot', PORTAINER_ENABLE_WEBHOOK: 'true' }), { log: (line) => lines.push(line) })

    const { body } = requests.find((r) => r.method === 'POST')
    assert.equal(body.repositoryAuthentication, true)
    assert.equal(body.repositoryUsername, 'bot')
    assert.equal(body.repositoryPassword, 'git-token-value')
    assert.match(body.autoUpdate.webhook, /^[0-9a-f-]{36}$/)
    assert.equal(body.autoUpdate.forcePullImage, true)
    const printed = lines.join('\n')
    assert.ok(!printed.includes(body.autoUpdate.webhook), 'the webhook address is a secret')
    for (const secret of ['git-token-value', DB_SECRET, 'storage-secret', 'jwt-secret-value', KEY]) assert.ok(!printed.includes(secret), secret)
  })

  it('refuses to touch a stack that already exists, or to start a second one from this repository', async () => {
    await assert.rejects(createStack(createEnv({ PORTAINER_STACK_NAME: 'senic-billing-next' }), quiet), /already exists/)
    await assert.rejects(
      createStack(createEnv({ REPO_URL: 'https://github.com/PicThaiSky/senic-billing-next.git' }), quiet),
      /Stack "senic-billing-next" \(id 3\) is already deployed from/,
    )
    assert.deepEqual(writes(), [])
  })

  it('refuses to create a stack that could not start, or without a name chosen on purpose', async () => {
    for (const name of ['DB_PASSWORD', 'MINIO_ROOT_USER', 'MINIO_ROOT_PASSWORD', 'JWT_SECRET', 'PORTAINER_STACK_NAME', 'PORTAINER_ENDPOINT_ID', 'REPO_URL']) {
      await assert.rejects(createStack(createEnv({ [name]: '' }), quiet), new RegExp(`${name} is not set`))
    }
    await assert.rejects(createStack(createEnv({ IMAGE_TAG: 'main' }), quiet), /IMAGE_TAG must be latest or a release/)
    await assert.rejects(createStack(createEnv({ PORTAINER_STACK_NAME: 'Billing Live' }), quiet), /lowercase/)
    assert.equal(requests.length, 0)
  })
})

describe('deploy through the API', () => {
  it('changes only IMAGE_TAG and sends every other variable back as it was', async () => {
    // Variables of the machine running this are never sent: only IMAGE_TAG changes.
    await deploy(apiEnv({ DB_PASSWORD: 'of the machine running this', LOG_DRIVER: 'local' }), quiet)

    assert.equal(writes().length, 1)
    const [redeploy] = writes()
    assert.equal(redeploy.path, '/api/stacks/3/git/redeploy')
    assert.deepEqual(redeploy.query, { endpointId: '2' })
    assert.equal(redeploy.apiKey, KEY)
    assert.deepEqual(redeploy.body, {
      env: [
        { name: 'DB_PASSWORD', value: DB_SECRET },
        { name: 'JWT_SECRET', value: 'jwt-secret-value' },
        { name: 'IMAGE_TAG', value: NEW },
      ],
      prune: true,
      repullImageAndRedeploy: true,
      pullImage: true,
      repositoryReferenceName: 'refs/heads/main',
      repositoryAuthentication: false,
    })
  })

  it('keeps the repository credentials, unless new ones are given', async () => {
    stacks[0].GitConfig.Authentication = { Username: 'bot' }
    await deploy(apiEnv(), quiet)
    assert.deepEqual([writes()[0].body.repositoryAuthentication, writes()[0].body.repositoryPassword], [true, undefined])
    await deploy(apiEnv({ GIT_TOKEN: 'pat-value' }), quiet)
    assert.deepEqual([writes()[1].body.repositoryUsername, writes()[1].body.repositoryPassword], ['git', 'pat-value'])
  })

  it('finds the stack by its id, and by another name', async () => {
    await deploy(apiEnv({ PORTAINER_STACK_ID: '3', PORTAINER_STACK_NAME: 'something else' }), quiet)
    assert.deepEqual(requests.map((r) => `${r.method} ${r.path}`), ['GET /api/stacks/3', 'PUT /api/stacks/3/git/redeploy'])

    requests = []
    stacks[0].Name = 'billing'
    await deploy(apiEnv({ PORTAINER_STACK_NAME: 'billing' }), quiet)
    assert.equal(writes().length, 1)
  })

  it('accepts the compose path written in other ways', async () => {
    for (const path of ['./deploy/docker-compose.yml', '/deploy/docker-compose.yml', 'deploy\\docker-compose.yml']) {
      stacks[0].GitConfig.ConfigFilePath = path
      await deploy(apiEnv(), quiet)
    }
    stacks[0].GitConfig.ConfigFilePath = ''
    stacks[0].AdditionalFiles = ['deploy/docker-compose.admin.yml']
    await deploy(apiEnv(), quiet)
    assert.equal(writes().length, 4)
  })

  const refusals = {
    'a moving tag': [() => ({ IMAGE_TAG: 'latest' }), /must be a release/],
    'a short tag': [() => ({ IMAGE_TAG: 'sha-0123abc' }), /must be a release/],
    'no tag': [() => ({ IMAGE_TAG: '' }), /IMAGE_TAG is not set/],
    'a stack that is not there': [() => ({ PORTAINER_STACK_NAME: 'missing' }), /no stack named "missing"/],
    'a stack id that is not a number': [() => ({ PORTAINER_STACK_ID: '3; rm' }), /must be a number/],
    'two stacks of one name': [() => { stacks[1].Name = stacks[0].Name }, /More than one stack/],
    'a stack that is not from Git': [() => { delete stacks[0].GitConfig }, /not created from a Git repository.*ย้ายจากรูปแบบเดิม/],
    'a stack on the old compose path': [() => { stacks[0].GitConfig.ConfigFilePath = 'docker-compose.yml'; stacks[0].EntryPoint = 'docker-compose.yml' }, /uses the compose file "docker-compose\.yml".*deploy\/README\.md, "ย้ายจากรูปแบบเดิม \(ทำครั้งเดียว\)"/],
    'an additional file on the old path': [() => { stacks[0].AdditionalFiles = ['docker-compose.admin.yml'] }, /also uses "docker-compose\.admin\.yml".*ย้ายจากรูปแบบเดิม/],
    'a stack without its variables': [() => { stacks[0].Env = [] }, /would remove its secrets/],
    "an answer that is not Portainer's": [() => { answer = () => ({ status: 200, body: '<html>' }) }, /did not answer as Portainer does/],
    'an answer that is not a list of stacks': [() => { answer = () => ({ status: 200, body: {} }) }, /list of stacks/],
    'a redirect': [() => { answer = (_, path) => (path === '/steal' ? null : { status: 302, headers: { Location: `${baseUrl}/steal` } }) }, /redirect \(HTTP 302\), which is not followed/],
    'a plain http address that is not one': [() => ({ PORTAINER_URL: 'portainer.example.com' }), /not an http\(s\) address/],
  }
  for (const [name, [arrange, message]] of Object.entries(refusals)) {
    it(`refuses ${name} and changes nothing`, async () => {
      await assert.rejects(deploy(apiEnv(arrange() ?? {}), quiet), (error) => {
        assert.ok(error instanceof DeployError, error.message)
        assert.match(error.message, message)
        assert.doesNotMatch(error.message, new RegExp(KEY))
        return true
      })
      assert.deepEqual(writes(), [])
      assert.ok(!requests.some((r) => r.path === '/steal'))
    })
  }

  it('fails when Portainer does, and never prints the key or a value of the stack', async () => {
    for (const [status, hint] of [[409, /already running/], [403, /check PORTAINER_API_KEY/], [500, /HTTP 500: pull failed/]]) {
      answer = (method) => (method === 'PUT' ? { status, body: { message: 'x', details: `pull failed (${KEY}, password ${DB_SECRET})` } } : null)
      await assert.rejects(deploy(apiEnv(), quiet), (error) => {
        assert.ok(error instanceof DeployError)
        assert.match(error.message, hint)
        assert.match(error.message, /Nothing was deployed by this run/)
        assert.doesNotMatch(error.message, new RegExp(KEY))
        assert.doesNotMatch(error.message, new RegExp(DB_SECRET))
        return true
      })
    }
  })

  it('reports an unreachable Portainer as refused: nothing was deployed', async () => {
    await assert.rejects(deploy(apiEnv({ PORTAINER_URL: 'http://127.0.0.1:1' }), quiet), (error) => {
      assert.ok(error instanceof DeployError)
      assert.match(error.message, /could not be reached for GET \/stacks.*Nothing was deployed by this run/)
      return true
    })
  })

  // A redeploy that was sent and not answered may have started. It must never be reported as
  // "nothing was deployed"; the health address settles it.
  for (const [name, reply] of [
    ['no answer in time', { status: 200, body: { Id: 3 }, afterMs: 1500 }],
    ['a gateway timeout', { status: 504, body: 'Gateway Time-out' }],
    ['a bad gateway', { status: 502, body: 'Bad Gateway' }],
    ['a closed connection', { drop: true }],
    ['a page instead of an answer', { status: 200, body: '<html>login</html>' }],
  ]) {
    it(`${name} after the redeploy was sent: the outcome is unknown`, async () => {
      answer = (method) => (method === 'PUT' ? reply : null)
      await assert.rejects(deploy(apiEnv({ DEPLOY_TIMEOUT_SECONDS: '0.2' }), quiet), (error) => {
        assert.ok(error instanceof OutcomeUnknown, error.message)
        assert.doesNotMatch(error.message, /Nothing was deployed/)
        return true
      })
      assert.equal(writes().length, 1)
    })
  }

  it('the outcome unknown: the health check decides when there is one, otherwise the step fails', async () => {
    answer = (method) => (method === 'PUT' ? { status: 504, body: 'Gateway Time-out' } : null)
    const withHealth = await cli('deploy', apiEnv({ HEALTH_URL: `${baseUrl}/api/health` }))
    assert.equal(withHealth.code, 0)
    assert.match(withHealth.output, /::warning::.*The outcome is unknown; the health address decides/)
    assert.doesNotMatch(withHealth.output, /Nothing was deployed/)

    const without = await cli('deploy', apiEnv())
    assert.equal(without.code, 1)
    assert.match(without.output, /::error::.*The outcome is unknown: check the stack in Portainer/)
    assert.doesNotMatch(without.output, /Nothing was deployed/)
  })

  it('waits longer than five minutes for Portainer by default, without fetch', () => {
    const source = fs.readFileSync(new URL('./portainer.mjs', import.meta.url), 'utf8')
    assert.ok(source.includes("seconds(env, 'DEPLOY_TIMEOUT_SECONDS', 900)"))
    // fetch gives up after five minutes without an answer: only the health check uses it.
    assert.equal([...source.matchAll(/fetchImpl\(/g)].length, 1)
    assert.ok(!/\bfetch\(/.test(source))
  })
})

describe('deploy through the webhook', () => {
  it('posts to the webhook when there is no API key', async () => {
    await deploy({ PORTAINER_WEBHOOK_URL: hookUrl() }, quiet)
    assert.deepEqual(requests.map((r) => `${r.method} ${r.path}`), [`POST /api/stacks/webhooks/${HOOK_ID}`])
  })

  it('never prints the webhook address, also when Portainer repeats it', async () => {
    answer = () => ({ status: 500, body: `failed for ${hookUrl()}` })
    const failed = await cli('deploy', { PORTAINER_WEBHOOK_URL: hookUrl() })
    assert.equal(failed.code, 1)
    assert.match(failed.output, /refused the webhook: HTTP 500/)
    assert.doesNotMatch(failed.output, new RegExp(HOOK_ID))

    const unreachable = await cli('deploy', { PORTAINER_WEBHOOK_URL: `http://127.0.0.1:1/api/stacks/webhooks/${HOOK_ID}` })
    assert.equal(unreachable.code, 1)
    assert.match(unreachable.output, /could not be reached.*Nothing was deployed by this run/)
    assert.doesNotMatch(unreachable.output, new RegExp(HOOK_ID))
  })

  it('a 409 and a redirect are refusals', async () => {
    for (const [reply, message] of [[{ status: 409 }, /409 \(a deployment is already running/], [{ status: 302, headers: { Location: '/elsewhere' } }, /302 \(a redirect/]]) {
      answer = () => reply
      await assert.rejects(deploy({ PORTAINER_WEBHOOK_URL: hookUrl() }, quiet), (error) => error instanceof DeployError && message.test(error.message))
    }
  })

  for (const [name, reply] of [
    ['no answer in time', { status: 204, afterMs: 1500 }],
    ['a gateway timeout', { status: 504 }],
    ['a closed connection', { drop: true }],
  ]) {
    it(`${name}: the outcome is unknown, never "nothing was deployed"`, async () => {
      answer = () => reply
      await assert.rejects(deploy({ PORTAINER_WEBHOOK_URL: hookUrl(), DEPLOY_TIMEOUT_SECONDS: '0.2' }, quiet), (error) => {
        assert.ok(error instanceof OutcomeUnknown, error.message)
        assert.doesNotMatch(error.message, new RegExp(HOOK_ID))
        return true
      })
    })
  }

  it('says what to configure when neither way is set up', async () => {
    await assert.rejects(deploy({}, quiet), /PORTAINER_API_KEY .* or PORTAINER_WEBHOOK_URL/)
  })
})

describe('preflight', () => {
  const verifiable = { HEALTH_URL: 'https://billing.example.com/api/health', EXPECTED_VERSION: NEW }
  const viaApi = { PORTAINER_URL: 'https://portainer.example.com', PORTAINER_API_KEY: 'key' }
  const viaWebhook = { PORTAINER_WEBHOOK_URL: 'https://portainer.example.com/api/stacks/webhooks/x' }

  // [what is set, result]: true = deploy, false = say that nothing was deployed, Error = fail first.
  const table = [
    ['nothing', {}, false],
    ['nothing, as GitHub passes unset settings', { PORTAINER_URL: '', PORTAINER_API_KEY: '', PORTAINER_WEBHOOK_URL: '', ...verifiable }, false],
    ['API, verifiable', { ...viaApi, ...verifiable }, true],
    ['webhook, verifiable', { ...viaWebhook, ...verifiable }, true],
    ['both: the API is used', { ...viaApi, ...viaWebhook, ...verifiable }, true],
    ['webhook, PORTAINER_URL also set', { ...viaWebhook, PORTAINER_URL: viaApi.PORTAINER_URL, ...verifiable }, true],
    ['only PORTAINER_URL (half set up)', { PORTAINER_URL: viaApi.PORTAINER_URL }, /set up only in part/],
    ['API key without PORTAINER_URL', { PORTAINER_API_KEY: 'key', ...verifiable }, /not set: PORTAINER_URL\./],
    ['API without HEALTH_URL', { ...viaApi, EXPECTED_VERSION: NEW }, /not set: HEALTH_URL\./],
    ['webhook without HEALTH_URL', { ...viaWebhook, EXPECTED_VERSION: NEW }, /not set: HEALTH_URL\./],
    ['without the version to expect', { ...viaApi, HEALTH_URL: verifiable.HEALTH_URL, EXPECTED_VERSION: ' ' }, /not set: EXPECTED_VERSION\./],
    ['a moving version to expect', { ...viaApi, ...verifiable, EXPECTED_VERSION: 'latest' }, /EXPECTED_VERSION must be a release/],
    ['a health address that is not http(s)', { ...viaWebhook, ...verifiable, HEALTH_URL: 'billing.example.com/api/health' }, /HEALTH_URL is not an http\(s\) address/],
    ['a webhook that is not http(s)', { PORTAINER_WEBHOOK_URL: 'portainer/webhook', ...verifiable }, /PORTAINER_WEBHOOK_URL is not an http\(s\) address/],
  ]
  for (const [name, env, expected] of table) {
    it(name, () => {
      if (expected instanceof RegExp) {
        assert.throws(() => canDeploy(env), (error) => error instanceof DeployError && error.message.startsWith('Nothing was redeployed') && expected.test(error.message))
      } else {
        assert.equal(canDeploy(env), expected)
      }
    })
  }

  it('does not fail without any configuration, and says clearly that nothing was deployed', async () => {
    const files = { output: '', summary: '' }
    const lines = []
    const result = await preflight({ GITHUB_OUTPUT: 'output', GITHUB_STEP_SUMMARY: 'summary' }, { log: (line) => lines.push(line), append: (file, text) => (files[file] += text) })
    assert.equal(result, false)
    assert.equal(files.output, 'configured=false\n')
    assert.match(files.summary, /^## Nothing was deployed\n/)
    assert.match(lines.join('\n'), /^::warning title=Nothing was deployed::/)
  })

  it('lets the next steps go ahead, without printing a secret', async () => {
    let output = ''
    const lines = []
    await preflight(
      { ...verifiable, ...viaApi, ...viaWebhook, PORTAINER_API_KEY: 'very-secret-key', GITHUB_OUTPUT: 'output' },
      { log: (line) => lines.push(line), append: (_, text) => (output += text) },
    )
    assert.equal(output, 'configured=true\n')
    assert.doesNotMatch(lines.join('\n'), /very-secret-key|webhooks\/x/)
  })

  it('fails the step, before anything is sent, when half set up', async () => {
    const { code, output } = await cli('preflight', { PORTAINER_API_KEY: 'very-secret-key', ...verifiable })
    assert.equal(code, 1)
    assert.match(output, /::error::Nothing was redeployed/)
    assert.doesNotMatch(output, /very-secret-key/)
  })
})

describe('wait-healthy', () => {
  const fast = { ...quiet, sleep: async () => {}, intervalMs: 1 }
  const env = (extra = {}) => ({ HEALTH_URL: `${baseUrl}/api/health`, EXPECTED_VERSION: NEW, ...extra })

  it('never accepts whatever version happens to be running', async () => {
    for (const EXPECTED_VERSION of [undefined, '', ' ']) {
      await assert.rejects(waitHealthy(env({ EXPECTED_VERSION }), fast), /EXPECTED_VERSION is not set/)
    }
    await assert.rejects(waitHealthy(env({ HEALTH_URL: '' }), fast), /HEALTH_URL is not set/)
  })

  it('takes the version from the X-App-Version header, as this backend sends it', async () => {
    health = { status: 200, version: NEW }
    await waitHealthy(env(), fast)
  })

  it('takes the version from a JSON body when there is no header, as the other products send it', async () => {
    health = { status: 200, json: { status: 'healthy', version: NEW } }
    await waitHealthy(env(), fast)
  })

  it('the header wins over the body', async () => {
    health = { status: 200, version: OLD, json: { version: NEW } }
    await assert.rejects(waitHealthy(env({ HEALTH_TIMEOUT_SECONDS: '0' }), fast), new RegExp(`version ${OLD}`))
  })

  const failures = {
    'no version at all': [{ status: 200 }, /no version in the answer/],
    'a JSON body without a version': [{ status: 200, json: { status: 'healthy' } }, /no version in the answer/],
    'a version that is not text': [{ status: 200, json: { version: 2 } }, /no version in the answer/],
    'a build without a version': [{ status: 200, version: 'unknown' }, /version unknown/],
    'the old version': [{ status: 200, version: OLD }, new RegExp(`version ${OLD}`)],
    'the new version, unhealthy': [{ status: 503, version: NEW }, new RegExp(`HTTP 503, version ${NEW}`)],
  }
  for (const [name, [reply, message]] of Object.entries(failures)) {
    it(`fails on ${name}`, async () => {
      health = reply
      await assert.rejects(waitHealthy(env({ HEALTH_TIMEOUT_SECONDS: '0' }), fast), (error) => {
        assert.ok(error instanceof DeployError)
        assert.match(error.message, /was not confirmed/)
        assert.match(error.message, new RegExp(`Expected ${NEW}`))
        assert.match(error.message, message)
        return true
      })
    })
  }

  it('waits while the old version answers and the application restarts', async () => {
    health = (call) => (call < 3 ? { status: 200, version: OLD } : call < 5 ? { status: 503 } : { status: 200, version: NEW })
    await waitHealthy(env({ HEALTH_TIMEOUT_SECONDS: '5' }), fast)
    assert.equal(healthCalls, 5)
  })

  it('fails when there is no answer, or with a bad time limit', async () => {
    await assert.rejects(waitHealthy(env({ HEALTH_URL: 'http://127.0.0.1:1/api/health', HEALTH_TIMEOUT_SECONDS: '0' }), fast), /no answer/)
    await assert.rejects(waitHealthy(env({ HEALTH_TIMEOUT_SECONDS: 'soon' }), fast), /must be a number/)
  })
})
