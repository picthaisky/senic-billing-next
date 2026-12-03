#!/usr/bin/env node
// Portainer automation for the Senic Billing Next stack. No dependencies; needs Node 20+.
// Ported from senic-pos-saas-system (deploy/portainer.mjs), with the refusals of
// senic-tenants-platform's, and the long waits and the "outcome unknown" of the old
// ops/deploy.mjs of this repository.
//
//   node deploy/portainer.mjs create        Create the Git-based stack (once).
//   node deploy/portainer.mjs preflight     Say whether there is anything to deploy to, and refuse
//                                           a deployment whose result could not be verified.
//   node deploy/portainer.mjs deploy        Redeploy it: through the API if PORTAINER_API_KEY is
//                                           set (pins IMAGE_TAG), otherwise PORTAINER_WEBHOOK_URL.
//   node deploy/portainer.mjs wait-healthy  Wait until HEALTH_URL reports EXPECTED_VERSION.
//
// Everything is configured through environment variables: deploy/README.md,
// "ขั้นที่ 4: ตั้งค่าการ deploy อัตโนมัติ". A key, a webhook address or a value of the stack's
// variables is never printed.
//
// "Refused" and "outcome unknown" are different results. Refused: Portainer could not be
// reached, or answered with an error, or this script found a reason not to send anything;
// nothing was deployed by this run. Outcome unknown: the redeploy request was sent, but no
// answer came in time, the connection closed, or a gateway answered 502/504. The deployment
// may then be running or complete: `deploy` warns and leaves the decision to `wait-healthy`
// (which compares the running version), and fails only when HEALTH_URL is not set.

import { randomUUID } from 'node:crypto'
import { appendFileSync } from 'node:fs'
import http from 'node:http'
import https from 'node:https'
import { resolve } from 'node:path'
import { fileURLToPath } from 'node:url'

/** The only compose file this script deploys. A stack that uses another one is refused. */
export const COMPOSE_PATH = 'deploy/docker-compose.yml'
/** Where the guide tells how to move a stack to COMPOSE_PATH. */
export const MIGRATION_SECTION = 'deploy/README.md, "ย้ายจากรูปแบบเดิม (ทำครั้งเดียว)"'
export const DEFAULT_STACK_NAME = 'senic-billing-next'
/** The backend names its build in this response header of /health and /api/health. */
export const VERSION_HEADER = 'x-app-version'
/** What the Deploy workflow tags every image with. */
export const RELEASE_TAG = /^sha-[0-9a-f]{12}$/

/**
 * Variables of deploy/docker-compose.yml (the names of deploy/stack.env.example). `create`
 * copies those that are set from its environment into the new stack. `deploy` changes only
 * IMAGE_TAG and sends every other variable back as the stack has it.
 */
export const STACK_VARIABLES = [
  'DB_USER', 'DB_PASSWORD', 'DB_NAME', 'DB_PORT',
  'BACKEND_BIND', 'BACKEND_PORT',
  'IMAGE_TAG', 'IMAGE_REGISTRY',
  'FRONTEND_BIND', 'ADMIN_FRONTEND_BIND', 'FRONTEND_PORT', 'APP_FRONTEND_BASE_URL', 'ADMIN_FRONTEND_PORT', 'APP_ADMIN_BASE_URL',
  'JWT_SECRET', 'JWT_ISSUER', 'JWT_AUDIENCE', 'JWT_EXPIRY',
  'BOOTSTRAP_ADMIN_PASSWORD',
  'VAPID_SUBJECT', 'VAPID_PUBLIC_KEY', 'VAPID_PRIVATE_KEY',
  'GEMINI_API_KEY', 'GEMINI_MODEL',
  'ETAX_CERT_PATH', 'ETAX_CERT_PASSWORD',
  'OMISE_PUBLIC_KEY', 'OMISE_SECRET_KEY',
  'SMTP_HOST', 'SMTP_PORT', 'SMTP_USERNAME', 'SMTP_PASSWORD', 'SMTP_FROM_NAME', 'SMTP_FROM_EMAIL',
  'MINIO_ROOT_USER', 'MINIO_ROOT_PASSWORD', 'MINIO_BUCKET_NAME', 'MINIO_API_PORT', 'MINIO_CONSOLE_PORT',
  'BACKUP_INTERVAL_HOURS', 'BACKUP_KEEP_DAYS', 'BACKUP_KEEP_PREDEPLOY',
  'BACKUP_S3_BUCKET', 'BACKUP_S3_PREFIX', 'BACKUP_S3_PROVIDER', 'BACKUP_S3_ENDPOINT', 'BACKUP_S3_REGION',
  'BACKUP_S3_ACCESS_KEY_ID', 'BACKUP_S3_SECRET_ACCESS_KEY', 'BACKUP_OFFSITE_KEEP_DAYS',
  'LOG_DRIVER', 'LOG_MAX_SIZE', 'LOG_MAX_FILE',
  'STACK_SUBNET',
  'PLATFORM_INTERNAL_PORT', 'PLATFORM_ALLOWED_NETWORK', 'PLATFORM_KEY_HASH', 'PLATFORM_KEY_HASH_NEXT',
  'PLATFORM_ENFORCE_ENTITLEMENTS', 'PLATFORM_MANAGE_URL',
  'AUTH_SELF_SIGNUP_ENABLED', 'AUTH_SELF_SIGNUP_URL', 'AUTH_SELF_SIGNUP_PLAN_ID',
]

/** Without these the stack refuses to start, so `create` refuses to run. */
const REQUIRED_ON_CREATE = ['DB_PASSWORD', 'MINIO_ROOT_USER', 'MINIO_ROOT_PASSWORD', 'JWT_SECRET']

/** Refused: nothing was deployed by this run. */
export class DeployError extends Error {}
/** The request left this machine, and its result is not known. */
export class OutcomeUnknown extends Error {}

const NOTHING = 'Nothing was deployed by this run.'

const has = (env, name) => !!env[name]?.trim()

function required(env, name) {
  const value = env[name]?.trim()
  if (!value) throw new DeployError(`${name} is not set.`)
  return value
}

function httpUrl(env, name) {
  const value = required(env, name)
  if (!/^https?:\/\/[^\s]+$/i.test(value)) throw new DeployError(`${name} is not an http(s) address.`)
  return value
}

function seconds(env, name, fallback) {
  const text = env[name]?.trim()
  if (!text) return fallback
  const value = Number(text)
  if (!Number.isFinite(value) || value < 0) throw new DeployError(`${name} must be a number of seconds.`)
  return value
}

/** The release to deploy through the API. Never a moving tag: what runs afterwards could not be confirmed. */
function release(env) {
  const tag = required(env, 'IMAGE_TAG')
  if (!RELEASE_TAG.test(tag)) throw new DeployError(`IMAGE_TAG must be a release such as sha-0123456789ab, not "${tag}". ${NOTHING}`)
  return tag
}

/** The stack variables that are set (non-empty) in the environment, as Portainer's [{name, value}]. */
export function stackEnvFrom(env) {
  return STACK_VARIABLES.filter((name) => has(env, name)).map((name) => ({ name, value: env[name].trim() }))
}

/**
 * Puts `overrides` on top of the stack's current variables. Portainer replaces the whole list
 * on redeploy, so everything not overridden must be sent back unchanged or it would be lost.
 */
export function mergeEnv(current, overrides) {
  const merged = new Map((current ?? []).map((pair) => [pair.name, pair.value]))
  for (const pair of overrides) merged.set(pair.name, pair.value)
  return [...merged].map(([name, value]) => ({ name, value }))
}

/** A text without anything that could repeat a secret, shortened to one line. */
function scrub(text, secrets) {
  let out = String(text ?? '').slice(0, 500)
  for (const secret of secrets) if (secret && secret.length >= 6) out = out.split(secret).join('[hidden]')
  return out.replace(/\s+/g, ' ').trim()
}

const duration = (ms) => (ms >= 60_000 ? `${Math.round(ms / 60_000)} minute(s)` : `${Math.round(ms / 1000)} second(s)`)

/**
 * One request, without following redirects. node:http is used instead of fetch because fetch
 * gives up after five minutes without an answer, and Portainer answers a redeploy only when it
 * has finished: pulling three images, a database dump and the storage setup can take longer.
 * Rejects with { code, sent }: `sent` says whether the request may have reached the server.
 */
export function send(url, { method = 'GET', headers = {}, body, timeoutMs = 900_000 } = {}) {
  return new Promise((done, fail) => {
    const target = new URL(url)
    const client = target.protocol === 'https:' ? https : http
    const payload = body === undefined ? undefined : Buffer.from(typeof body === 'string' ? body : JSON.stringify(body))
    let sent = false
    const request = client.request(target, { method, headers: { ...headers, 'content-length': payload?.length ?? 0 } }, (response) => {
      const chunks = []
      let size = 0
      response.on('data', (chunk) => {
        if (size < 1_000_000) chunks.push(chunk)
        size += chunk.length
      })
      const finish = () => done({ status: response.statusCode ?? 0, headers: response.headers, text: Buffer.concat(chunks).toString('utf8') })
      response.on('end', finish)
      response.on('error', finish)
    })
    // The request is on its way as soon as the connection exists.
    request.on('socket', (socket) => {
      const connected = () => {
        sent = true
      }
      if (!socket.connecting) connected()
      else socket.once(target.protocol === 'https:' ? 'secureConnect' : 'connect', connected)
    })
    request.setTimeout(timeoutMs, () => request.destroy(Object.assign(new Error('timeout'), { code: 'TIMEOUT' })))
    // The message of a network error may hold the address; only its kind is passed on.
    request.on('error', (error) => fail(Object.assign(new Error('request failed'), { code: error?.code ?? 'network error', sent })))
    request.end(payload)
  })
}

function unknownAfterError(error, what, timeoutMs) {
  if (error.code === 'TIMEOUT') return new OutcomeUnknown(`${what} was sent, and Portainer did not answer within ${duration(timeoutMs)}. The deployment may be running or complete.`)
  return new OutcomeUnknown(`${what} was sent, and the connection closed before Portainer answered (${error.code}). The deployment may be running or complete.`)
}

/** Portainer's REST API, with the key of one of its users. */
function client(env, { secrets = [] } = {}) {
  const baseUrl = httpUrl(env, 'PORTAINER_URL').replace(/\/+$/, '')
  const apiKey = required(env, 'PORTAINER_API_KEY')
  const timeoutMs = seconds(env, 'DEPLOY_TIMEOUT_SECONDS', 900) * 1000
  const hidden = () => [apiKey, ...secrets]

  /** `writes`: the request changes something, so an answer that never came is not a refusal. */
  return async function request(method, path, body, { writes = false, hide = [] } = {}) {
    const where = `${method} ${path.split('?')[0]}`
    let answer
    try {
      answer = await send(`${baseUrl}/api${path}`, {
        method,
        headers: { 'X-API-Key': apiKey, accept: 'application/json', ...(body ? { 'content-type': 'application/json' } : {}) },
        body,
        timeoutMs,
      })
    } catch (error) {
      if (writes && error.sent) throw unknownAfterError(error, `The request ${where}`, timeoutMs)
      throw new DeployError(`Portainer at ${baseUrl} could not be reached for ${where} (${error.code}). ${NOTHING}`)
    }
    const { status, text } = answer
    if (status >= 300 && status < 400) {
      // Following it would send the API key to wherever it points.
      throw new DeployError(`Portainer at ${baseUrl} answered ${where} with a redirect (HTTP ${status}), which is not followed. Check PORTAINER_URL. ${NOTHING}`)
    }
    if (writes && (status === 502 || status === 504)) {
      throw new OutcomeUnknown(`A gateway in front of Portainer answered ${where} with HTTP ${status}. The request may have reached Portainer, so the deployment may be running or complete.`)
    }
    let data
    try {
      data = text ? JSON.parse(text) : undefined
    } catch {
      data = undefined
    }
    if (status < 200 || status > 299) {
      // Portainer explains errors in `message` / `details`.
      const reason = scrub(data?.details || data?.message || text || '', [...hidden(), ...hide]) || 'no reason given'
      const hint =
        status === 409
          ? ' (a deployment of this stack is already running, or the name is taken)'
          : status === 401 || status === 403
            ? ' (check PORTAINER_API_KEY and that its user may manage this environment)'
            : ''
      throw new DeployError(`Portainer ${where} failed with HTTP ${status}: ${reason}${hint}. ${NOTHING}`)
    }
    if (text && data === undefined) {
      if (writes) throw new OutcomeUnknown(`${where} was answered with HTTP ${status}, but not as Portainer answers. Check PORTAINER_URL; the deployment may be running or complete.`)
      throw new DeployError(`${where} did not answer as Portainer does (no JSON). Check PORTAINER_URL. ${NOTHING}`)
    }
    return data
  }
}

async function findStack(request, env) {
  const id = env.PORTAINER_STACK_ID?.trim()
  if (id) {
    if (!/^\d+$/.test(id)) throw new DeployError(`PORTAINER_STACK_ID must be a number. ${NOTHING}`)
    const stack = await request('GET', `/stacks/${id}`)
    if (!stack?.Id) throw new DeployError(`Portainer did not answer with stack ${id}. ${NOTHING}`)
    return stack
  }
  const name = env.PORTAINER_STACK_NAME?.trim() || DEFAULT_STACK_NAME
  const stacks = await request('GET', '/stacks')
  if (!Array.isArray(stacks)) throw new DeployError(`Portainer did not answer with its list of stacks. ${NOTHING}`)
  const matches = stacks.filter((stack) => stack.Name === name)
  if (matches.length === 0) {
    throw new DeployError(`There is no stack named "${name}". Set PORTAINER_STACK_NAME to the live stack's name, or create the stack first (deploy/README.md). ${NOTHING}`)
  }
  if (matches.length > 1) throw new DeployError(`More than one stack is named "${name}". Set PORTAINER_STACK_ID to choose one. ${NOTHING}`)
  return matches[0]
}

const normalPath = (path) => String(path ?? '').trim().replace(/\\/g, '/').replace(/^(\.\/|\/)+/, '')

/** Reasons not to redeploy this stack through the API, found before anything is sent. */
function refusals(stack) {
  const name = `Stack "${stack.Name}" (id ${stack.Id})`
  if (!stack.GitConfig) {
    return `${name} was not created from a Git repository (it was pasted into Portainer's editor, or uploaded), so it cannot be redeployed from Git. Move it to a Git-based stack first: ${MIGRATION_SECTION}.`
  }
  const path = normalPath(stack.GitConfig.ConfigFilePath || stack.EntryPoint)
  if (!path) return `Portainer did not say which compose file ${name} uses. Check it in Portainer: ${MIGRATION_SECTION}.`
  if (path !== COMPOSE_PATH) {
    return `${name} uses the compose file "${path}", and this repository has it at "${COMPOSE_PATH}". Re-point the stack first: ${MIGRATION_SECTION}.`
  }
  const outside = (stack.AdditionalFiles ?? []).map(normalPath).filter((file) => !file.startsWith('deploy/'))
  if (outside.length > 0) {
    return `${name} also uses ${outside.map((file) => `"${file}"`).join(', ')}, which this repository has under deploy/. Change the additional paths first: ${MIGRATION_SECTION}.`
  }
  if (!stack.Env?.length) {
    return `Portainer answered without the variables of ${name}. Sending back an empty list would remove its secrets.`
  }
  return null
}

/**
 * Takes the compose file from the stack's Git branch, sets IMAGE_TAG and nothing else, and
 * redeploys with fresh images. Portainer answers once that is done, or with what went wrong.
 */
export async function redeployViaApi(env, { log = console.log } = {}) {
  const tag = release(env)
  const gitToken = env.GIT_TOKEN?.trim()
  const request = client(env, { secrets: [gitToken] })
  const stack = await findStack(request, env)
  const refused = refusals(stack)
  if (refused) throw new DeployError(`${refused} ${NOTHING}`)
  if (stack.AutoUpdate?.Interval) {
    log(`::warning title=GitOps polling is on::Stack "${stack.Name}" also updates itself by polling Git. Two ways of deploying can undo each other: turn polling off (deploy/README.md, "ขั้นที่ 4: ตั้งค่าการ deploy อัตโนมัติ").`)
  }

  await request(
    'PUT',
    `/stacks/${stack.Id}/git/redeploy?endpointId=${stack.EndpointId}`,
    {
      env: mergeEnv(stack.Env, [{ name: 'IMAGE_TAG', value: tag }]),
      prune: true,
      // Current name, plus the name used before Portainer 2.36.
      repullImageAndRedeploy: true,
      pullImage: true,
      repositoryReferenceName: env.REPO_REF?.trim() || stack.GitConfig.ReferenceName,
      // Keep the repository credentials the stack already has, unless new ones are supplied.
      repositoryAuthentication: !!gitToken || !!stack.GitConfig.Authentication,
      ...(gitToken ? { repositoryUsername: env.GIT_USERNAME?.trim() || 'git', repositoryPassword: gitToken } : {}),
    },
    // Whatever Portainer says about the variables, their values are not repeated.
    { writes: true, hide: stack.Env.map((pair) => String(pair.value ?? '')).filter((value) => value.length >= 6) },
  )
  log(`Portainer redeployed stack "${stack.Name}" (id ${stack.Id}) with IMAGE_TAG=${tag}.`)
}

/** Triggers the stack's GitOps webhook. It redeploys whatever IMAGE_TAG the stack is set to. */
export async function redeployViaWebhook(env, { log = console.log } = {}) {
  const url = httpUrl(env, 'PORTAINER_WEBHOOK_URL')
  const timeoutMs = seconds(env, 'DEPLOY_TIMEOUT_SECONDS', 900) * 1000
  let answer
  try {
    answer = await send(url, { method: 'POST', timeoutMs })
  } catch (error) {
    if (error.sent) throw unknownAfterError(error, 'The webhook request', timeoutMs)
    throw new DeployError(`Portainer's webhook could not be reached (${error.code}). ${NOTHING}`)
  }
  const { status } = answer
  if (status === 502 || status === 504) {
    throw new OutcomeUnknown(`A gateway in front of Portainer answered the webhook with HTTP ${status}. The request may have reached Portainer, so the deployment may be running or complete.`)
  }
  if (status < 200 || status > 299) {
    // The address is a credential: neither it nor anything that repeats it is printed.
    const body = scrub(answer.text, [url, new URL(url).pathname.split('/').at(-1)])
    const hint = status === 409 ? ' (a deployment is already running, or GitOps updates are not available for this stack)' : status >= 300 && status < 400 ? ' (a redirect, which is not followed)' : ''
    throw new DeployError(`Portainer refused the webhook: HTTP ${status}${hint}${body ? `: ${body}` : ''}. ${NOTHING}`)
  }
  log(`Portainer accepted the webhook (HTTP ${status}); the stack is redeployed with the IMAGE_TAG it is set to.`)
}

export async function deploy(env, options = {}) {
  if (has(env, 'PORTAINER_API_KEY')) return redeployViaApi(env, options)
  if (has(env, 'PORTAINER_WEBHOOK_URL')) return redeployViaWebhook(env, options)
  throw new DeployError(`Nothing to deploy with: set PORTAINER_URL and PORTAINER_API_KEY (pins the image version), or PORTAINER_WEBHOOK_URL. ${NOTHING}`)
}

/**
 * Before a deployment: false when there is nothing to deploy with. Throws when deployment is
 * set up only in part, or could not be carried out, or its result could not be verified, so
 * that this is found out before anything changes.
 */
export function canDeploy(env) {
  const viaApi = has(env, 'PORTAINER_API_KEY')
  const viaWebhook = has(env, 'PORTAINER_WEBHOOK_URL')
  if (!viaApi && !viaWebhook) {
    if (has(env, 'PORTAINER_URL')) {
      throw new DeployError('Nothing was redeployed: deployment is set up only in part. PORTAINER_URL is set, but neither PORTAINER_API_KEY nor PORTAINER_WEBHOOK_URL is.')
    }
    return false
  }

  const missing = [...(viaApi ? ['PORTAINER_URL'] : []), 'HEALTH_URL', 'EXPECTED_VERSION'].filter((name) => !has(env, name))
  if (missing.length > 0) {
    throw new DeployError(
      `Nothing was redeployed: deployment is set up, but not set: ${missing.join(', ')}. ` +
        'HEALTH_URL and the version to expect are what show that the new version is running.',
    )
  }
  try {
    httpUrl(env, viaApi ? 'PORTAINER_URL' : 'PORTAINER_WEBHOOK_URL')
    httpUrl(env, 'HEALTH_URL')
  } catch (error) {
    throw new DeployError(`Nothing was redeployed: ${error.message}`)
  }
  if (!RELEASE_TAG.test(env.EXPECTED_VERSION.trim())) {
    throw new DeployError(`Nothing was redeployed: EXPECTED_VERSION must be a release such as sha-0123456789ab.`)
  }
  return true
}

/** `canDeploy` for GitHub Actions: the output "configured", and when it is false a clear message. */
export async function preflight(env, { log = console.log, append = appendFileSync } = {}) {
  const configured = canDeploy(env)
  if (env.GITHUB_OUTPUT) append(env.GITHUB_OUTPUT, `configured=${configured}\n`)
  if (configured) {
    const way = has(env, 'PORTAINER_API_KEY') ? 'the Portainer API (pins IMAGE_TAG)' : "the stack's webhook (redeploys the IMAGE_TAG the stack is set to)"
    log(`Deploying version ${env.EXPECTED_VERSION.trim()} through ${way}; it will be verified afterwards.`)
    return true
  }

  const message =
    'Nothing was deployed. The images were built and pushed, but neither PORTAINER_API_KEY nor ' +
    'PORTAINER_WEBHOOK_URL is set, so the running stack was not touched. See deploy/README.md.'
  log(`::warning title=Nothing was deployed::${message}`)
  if (env.GITHUB_STEP_SUMMARY) append(env.GITHUB_STEP_SUMMARY, `## Nothing was deployed\n\n${message}\n`)
  return false
}

/**
 * The build a health answer names: the X-App-Version header first (what this backend sends),
 * then a JSON body's `version` (what the other Senic products send). Undefined when neither
 * names one: an answer without a version is never taken for the expected one.
 */
export async function readVersion(response) {
  const header = response.headers.get(VERSION_HEADER)?.trim()
  const text = await response.text().catch(() => '')
  if (header) return header
  try {
    const version = JSON.parse(text)?.version
    return typeof version === 'string' && version.trim() ? version.trim() : undefined
  } catch {
    return undefined
  }
}

/**
 * Polls GET HEALTH_URL until it answers 200 and reports EXPECTED_VERSION. Both are required: an
 * answer from whatever version happens to be running proves nothing.
 */
export async function waitHealthy(
  env,
  { fetchImpl = fetch, log = console.log, sleep = (ms) => new Promise((done) => setTimeout(done, ms)), intervalMs = 10_000 } = {},
) {
  const url = httpUrl(env, 'HEALTH_URL')
  const expected = required(env, 'EXPECTED_VERSION')
  const waitSeconds = seconds(env, 'HEALTH_TIMEOUT_SECONDS', 600)
  const deadline = Date.now() + waitSeconds * 1000
  let last = 'no answer yet'

  for (;;) {
    try {
      const response = await fetchImpl(url, { redirect: 'follow', cache: 'no-store', signal: AbortSignal.timeout(15_000) })
      const version = await readVersion(response)
      last = `HTTP ${response.status}, ${version ? `version ${version}` : 'no version in the answer'}`
      if (response.status === 200 && version === expected) {
        log(`Deployed and confirmed: ${url} answers HTTP 200 with version ${expected}.`)
        return
      }
    } catch (error) {
      last = `no answer (${error?.cause?.code ?? error?.name ?? 'network error'})`
    }
    if (Date.now() + intervalMs > deadline) break
    await sleep(intervalMs)
  }
  throw new DeployError(
    `The new version was not confirmed within ${waitSeconds} seconds. Expected ${expected} at ${url}; last answer: ${last}. ` +
      'The stack may still be running the previous version, may pin another IMAGE_TAG, or may have failed to start: check it in Portainer.',
  )
}

const sameRepository = (a, b) => {
  const plain = (url) => String(url ?? '').trim().toLowerCase().replace(/\/+$/, '').replace(/\.git$/, '')
  return !!a && plain(a) === plain(b)
}

/** Creates the stack from the Git repository. Fails rather than touch or duplicate an existing stack. */
export async function createStack(env, { log = console.log } = {}) {
  // The stack's name is the Compose project, and so part of every volume name
  // (<name>_senic-pgdata, ...): it is never guessed.
  const name = required(env, 'PORTAINER_STACK_NAME')
  if (!/^[a-z0-9][a-z0-9_-]*$/.test(name)) throw new DeployError(`PORTAINER_STACK_NAME must be lowercase letters, digits, "-" and "_".`)
  const endpointId = required(env, 'PORTAINER_ENDPOINT_ID')
  if (!/^\d+$/.test(endpointId)) throw new DeployError('PORTAINER_ENDPOINT_ID must be a number.')
  const repositoryURL = httpUrl(env, 'REPO_URL')
  for (const variable of REQUIRED_ON_CREATE) required(env, variable)
  const tag = env.IMAGE_TAG?.trim()
  if (tag && tag !== 'latest' && !RELEASE_TAG.test(tag)) throw new DeployError(`IMAGE_TAG must be latest or a release such as sha-0123456789ab, not "${tag}".`)

  const gitToken = env.GIT_TOKEN?.trim()
  const variables = stackEnvFrom(env)
  const request = client(env, { secrets: [gitToken, ...variables.map((pair) => pair.value)] })
  const stacks = await request('GET', '/stacks')
  if (!Array.isArray(stacks)) throw new DeployError('Portainer did not answer with its list of stacks.')
  if (stacks.some((stack) => stack.Name === name)) throw new DeployError(`A stack named "${name}" already exists. Use "deploy" to update it.`)
  const twin = stacks.find((stack) => sameRepository(stack.GitConfig?.URL, repositoryURL))
  if (twin) {
    throw new DeployError(`Stack "${twin.Name}" (id ${twin.Id}) is already deployed from ${repositoryURL}. A second one would not start next to it (same container names). Use "deploy", or ${MIGRATION_SECTION}.`)
  }

  const webhookId = env.PORTAINER_ENABLE_WEBHOOK?.trim() === 'true' ? randomUUID() : null
  const stack = await request(
    'POST',
    `/stacks/create/standalone/repository?endpointId=${encodeURIComponent(endpointId)}`,
    {
      name,
      repositoryURL,
      repositoryReferenceName: env.REPO_REF?.trim() || 'refs/heads/main',
      composeFile: env.COMPOSE_PATH?.trim() || COMPOSE_PATH,
      // Only needed for a private repository.
      repositoryAuthentication: !!gitToken,
      ...(gitToken ? { repositoryUsername: env.GIT_USERNAME?.trim() || 'git', repositoryPassword: gitToken } : {}),
      env: variables,
      // A webhook lets the stack be redeployed without an API key (see `deploy`).
      ...(webhookId ? { autoUpdate: { webhook: webhookId, forcePullImage: true } } : {}),
    },
    { writes: true },
  )

  log(`Created stack "${name}" (id ${stack?.Id ?? 'unknown'}) from ${repositoryURL}, compose file ${env.COMPOSE_PATH?.trim() || COMPOSE_PATH}. Variables set: ${variables.map((pair) => pair.name).join(', ')}.`)
  if (webhookId) {
    // Anyone who has the address can redeploy, and this log may be read by others: it is not printed.
    log("A webhook was created. Copy its address from the stack's page in Portainer (GitOps updates) into the PORTAINER_WEBHOOK_URL secret.")
  }
  return stack
}

/** Shown in the log, on the run's summary page, and as an annotation. */
function report(level, message, env) {
  console.log(`::${level}::${message}`)
  if (env.GITHUB_STEP_SUMMARY) {
    try {
      appendFileSync(env.GITHUB_STEP_SUMMARY, `${message}\n\n`)
    } catch {
      // The summary is a convenience; the log above has the same text.
    }
  }
}

const commands = { create: createStack, preflight, deploy, 'wait-healthy': waitHealthy }

/** Runs one command; returns the exit code. */
export async function main(command, env = process.env, options = {}) {
  const run = commands[command]
  if (!run) {
    console.error(`Usage: node deploy/portainer.mjs <${Object.keys(commands).join('|')}>`)
    return 2
  }
  try {
    await run(env, options)
    return 0
  } catch (error) {
    if (error instanceof OutcomeUnknown) {
      if (env.GITHUB_OUTPUT) appendFileSync(env.GITHUB_OUTPUT, 'outcome=unknown\n')
      if (command === 'deploy' && has(env, 'HEALTH_URL')) {
        report('warning', `${error.message} The outcome is unknown; the health address decides the result of this run (wait-healthy).`, env)
        return 0
      }
      report('error', `${error.message} The outcome is unknown: check the stack in Portainer before deploying again or rolling back.`, env)
      return 1
    }
    if (error instanceof DeployError) {
      report('error', error.message, env)
      return 1
    }
    throw error
  }
}

const same = (a, b) => resolve(a).toLowerCase() === resolve(b).toLowerCase()

// Run only when executed directly, not when imported by the tests.
if (process.argv[1] && same(fileURLToPath(import.meta.url), process.argv[1])) {
  process.exit(await main(process.argv[2]))
}
