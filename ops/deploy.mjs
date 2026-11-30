#!/usr/bin/env node
// The deploy step of .github/workflows/ci-cd.yml. Uses only Node's standard library.
//
//   node ops/deploy.mjs
//
// Reads from the environment:
//   PORTAINER_WEBHOOK_URL  the stack's webhook in Portainer (a secret; never printed)
//   HEALTH_URL             optional, e.g. https://billing.example.com/api/health
//   EXPECTED_VERSION       the image tag of this build, e.g. sha-0123abc
//   DEPLOY_WAIT_SECONDS    optional, how long to wait for the new version (default 600)
//   DEPLOY_REQUEST_TIMEOUT_SECONDS  optional, how long to wait for Portainer's answer (default 900)
//
// Result:
//   no webhook             nothing is deployed; says so; exit 0 (a missing setting is not an error)
//   request not sent       (no connection) exit 1; nothing was deployed
//   webhook refused        exit 1, with Portainer's answer
//   request sent, no answer in time, or a gateway answered 502/504: the outcome is unknown.
//                          HEALTH_URL set: the health check decides. Not set: exit 1, and the
//                          message says to look at the stack; it never says nothing was deployed.
//   webhook accepted, no HEALTH_URL   says that the running version was NOT confirmed; exit 0
//   webhook accepted, HEALTH_URL set  exit 0 only when the address reports EXPECTED_VERSION
//
// docs/operations-release-notes.md, "CI settings" (section 5) and "Deploy" (section 6).

import { appendFileSync } from 'node:fs'
import http from 'node:http'
import https from 'node:https'
import { resolve } from 'node:path'
import { fileURLToPath } from 'node:url'

export const VERSION_HEADER = 'x-app-version'

const sleep = (ms) => new Promise((done) => setTimeout(done, ms))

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

/** An answer's text without anything that could repeat the webhook address. */
function safeBody(text, secret) {
  let body = (text ?? '').slice(0, 500)
  if (secret) body = body.split(secret).join('[webhook]')
  return body.replace(/\s+/g, ' ').trim()
}

/** A request that left this machine but whose result is not known. */
export class OutcomeUnknown extends Error {}

/**
 * One POST, without following redirects. node:http is used instead of fetch because fetch
 * gives up after five minutes without an answer, and a redeploy may take longer.
 */
function post(url, timeoutMs) {
  return new Promise((done, fail) => {
    const target = new URL(url)
    const client = target.protocol === 'https:' ? https : http
    let sent = false
    const request = client.request(target, { method: 'POST', headers: { 'content-length': 0 } }, (response) => {
      const chunks = []
      let size = 0
      response.on('data', (chunk) => {
        if (size < 4096) chunks.push(chunk)
        size += chunk.length
      })
      const finish = () => done({ status: response.statusCode ?? 0, text: Buffer.concat(chunks).toString('utf8') })
      response.on('end', finish)
      response.on('error', finish)
    })
    // With an empty body the request is on its way as soon as the connection exists.
    request.on('socket', (socket) => {
      const connected = () => {
        sent = true
      }
      if (!socket.connecting) connected()
      else socket.once(target.protocol === 'https:' ? 'secureConnect' : 'connect', connected)
    })
    request.setTimeout(timeoutMs, () => request.destroy(Object.assign(new Error('timeout'), { code: 'TIMEOUT' })))
    request.on('error', (error) => fail(Object.assign(new Error('request failed'), { code: error?.code ?? 'network error', sent })))
    request.end()
  })
}

const minutes = (ms) => (ms >= 60_000 ? `${Math.round(ms / 60_000)} minute(s)` : `${Math.round(ms / 1000)} second(s)`)

export async function triggerWebhook(url, { requestTimeoutMs = 900_000 } = {}) {
  let answer
  try {
    answer = await post(url, requestTimeoutMs)
  } catch (error) {
    // The message of a network error may hold the address; only its kind is repeated.
    if (error.code === 'TIMEOUT' && error.sent) {
      throw new OutcomeUnknown(`Portainer did not answer within ${minutes(requestTimeoutMs)}. The request was sent, so the deployment may be running or complete.`)
    }
    if (error.sent) {
      throw new OutcomeUnknown(`The connection to Portainer closed before it answered (${error.code}). The request was sent, so the deployment may be running or complete.`)
    }
    throw new Error(`Portainer could not be reached (${error.code}). Nothing was deployed by this run.`)
  }
  const body = safeBody(answer.text, url)
  if (answer.status === 502 || answer.status === 504) {
    throw new OutcomeUnknown(`A gateway in front of Portainer answered HTTP ${answer.status}. The request may have reached Portainer, so the deployment may be running or complete.`)
  }
  if (answer.status < 200 || answer.status > 299) {
    throw new Error(`Portainer refused the deployment: HTTP ${answer.status}${body ? ` ${body}` : ''} Nothing was deployed by this run.`)
  }
  return answer.status
}

/** Waits until the health address answers 200 and names the expected build. */
export async function waitForVersion(healthUrl, expected, { waitSeconds = 600, intervalMs = 10_000, fetchImpl = fetch } = {}) {
  const deadline = Date.now() + waitSeconds * 1000
  let last = 'no answer yet'
  for (;;) {
    try {
      const response = await fetchImpl(healthUrl, { redirect: 'follow', signal: AbortSignal.timeout(15_000) })
      const version = response.headers.get(VERSION_HEADER) ?? '(no version header)'
      await response.arrayBuffer().catch(() => {})
      last = `HTTP ${response.status}, version ${version}`
      if (response.status === 200 && version === expected) return last
    } catch (error) {
      last = `no answer (${error?.cause?.code ?? error?.name ?? 'network error'})`
    }
    if (Date.now() + intervalMs > deadline) break
    await sleep(intervalMs)
  }
  throw new Error(
    `The new version was not confirmed within ${waitSeconds} seconds. Expected ${expected}; last answer: ${last}. ` +
      'The stack may still be running the previous version, may pin another IMAGE_TAG, or may have failed to start: check it in Portainer.',
  )
}

export async function main(env = process.env, options = {}) {
  const webhook = (env.PORTAINER_WEBHOOK_URL ?? '').trim()
  const healthUrl = (env.HEALTH_URL ?? '').trim()
  const expected = (env.EXPECTED_VERSION ?? '').trim()

  if (!webhook) {
    report('notice', 'Nothing was deployed: PORTAINER_WEBHOOK_URL is not set. The images were built and pushed.', env)
    return 0
  }
  if (!/^https?:\/\//i.test(webhook)) {
    report('error', 'PORTAINER_WEBHOOK_URL is not an http(s) address. Nothing was deployed.', env)
    return 1
  }
  if (healthUrl && !/^https?:\/\//i.test(healthUrl)) {
    report('error', 'HEALTH_URL is not an http(s) address. Nothing was deployed.', env)
    return 1
  }
  if (healthUrl && !expected) {
    report('error', 'EXPECTED_VERSION is empty, so the result could not be checked. Nothing was deployed.', env)
    return 1
  }

  const seconds = (value, fallback) => (Number(value) > 0 ? Number(value) : fallback)
  const requestTimeoutMs = options.requestTimeoutMs ?? seconds(env.DEPLOY_REQUEST_TIMEOUT_SECONDS, 900) * 1000

  let accepted = true
  try {
    const status = await triggerWebhook(webhook, { requestTimeoutMs })
    console.log(`Portainer accepted the deployment request (HTTP ${status}).`)
  } catch (error) {
    if (!(error instanceof OutcomeUnknown)) {
      report('error', error.message, env)
      return 1
    }
    if (!healthUrl) {
      report(
        'error',
        `${error.message} The outcome is unknown: the HEALTH_URL variable is not set, so this run cannot tell. ` +
          'Check the stack in Portainer before deploying again or rolling back.',
        env,
      )
      return 1
    }
    accepted = false
    report('warning', `${error.message} The outcome is unknown; the health address decides the result of this run.`, env)
  }

  if (!healthUrl) {
    report(
      'warning',
      `Portainer accepted the request, but the running version was NOT confirmed: the HEALTH_URL variable is not set. ` +
        `Nothing in this run proves that ${expected || 'this build'} is running. Check the stack in Portainer.`,
      env,
    )
    return 0
  }

  try {
    const waitSeconds = seconds(env.DEPLOY_WAIT_SECONDS, 600)
    const answer = await waitForVersion(healthUrl, expected, { waitSeconds, ...options })
    report('notice', `Deployed and confirmed: ${healthUrl} answers ${answer}.${accepted ? '' : ' (Portainer itself did not confirm the request.)'}`, env)
    return 0
  } catch (error) {
    report('error', error.message, env)
    return 1
  }
}

const same = (a, b) => resolve(a).toLowerCase() === resolve(b).toLowerCase()

if (process.argv[1] && same(fileURLToPath(import.meta.url), process.argv[1])) {
  process.exit(await main())
}
