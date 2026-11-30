# Access release: operator guide

This release follows the security release (`docs/security-release-notes.md`) and builds on it. It
changes sign-up, user names, sign-in limits, sessions, the audit log, manual payments, and what
Billing does while the platform decides each organization's plan
(`PlatformIntegration:EnforceEntitlements=true`, called "enforcement" below).

The rules for publishing and deploying are the same as in the security release: read its sections
2, 3 and 6 first. Do not put passwords, keys or customer data in tickets, chats or websites.

**What the release needs.** Nothing new is required. Every new setting is optional and has a
default that keeps today's behaviour. The backend starts with the same variables as before.

**What changes in the database.** One migration, applied when the backend starts:

- `20261130071533_AddUserSecurityStamp` adds the empty column `AppUsers.SecurityStamp`. It changes
  no existing row, adds no index and no constraint, and the previous version runs with it.

No unique index on user names is added in this release (see section 4).

## 1. What changes for users

Part A applies whether enforcement is on or off. Part B applies only while enforcement is on.

### A. Always

| Who | What they see |
| --- | --- |
| A user whose password is changed or reset, whose role is changed, or who is deactivated | Every session of that account ends at its next request, and its live connection closes within a few seconds. It makes no difference who made the change or on which screen. The browser in which a user changes their own password stays signed in. |
| Everyone else | Nothing. A token from before this release keeps working until it expires, or until something about its user changes. Nobody is signed out by the deployment itself. |
| Visitors who sign up | The plan is chosen by Billing, never by the request: the configured plan, or else the free plan that allows the least. If there is no free plan, sign-up is refused. A plan id in the request is ignored. |
| Anyone adding a user or an organization | A user name can be used once in the whole product, whatever its letter case and the spaces around it, also when an inactive account has it. The message does not say who has the name. User names are at most 100 characters, and new passwords have 6 to 200 characters. |
| Accounts that already share a user name | They keep working. Sign-in still needs the name spelled as it was created. It checks the password against every active account with that spelling and continues only when exactly one matches. If the passwords are the same, neither can sign in until one is changed (section 4). |
| Anyone asking for a password reset | The answer is always the same and takes the same time. A link is sent only when exactly one active account clearly matches. A user name counts before an email address. When several accounts match, nobody gets an email. |
| Anyone entering wrong passwords | After 5 wrong passwords for one name, that name must wait 15 seconds, then 30, then at most 60. Attempts during a pause are not counted and never make it longer. Known and unknown names behave the same. A browser that has signed in with the name before (or used its reset link) has its own counter, so someone else's wrong guesses do not stop it. |
| Organization administrators reading the audit log | Password hashes, reset-token hashes, LINE tokens and push-subscription keys are no longer stored in new rows, and are hidden when old rows are read, searched or exported. Old rows are not deleted or changed. |
| Operators assigning a plan in the old console | **Assign Plan** no longer activates a suspended or inactive organization. Activate it first; that is its own entry in the audit log. Each assignment is recorded as `AssignTenantPlan`. |
| Staff recording a payment by hand, cancelling a document, or matching a bank line | These now wait for an online payment of the same document that is in progress, and decide again afterwards. A cancellation that meets a payment answers 409 and asks the user to open the document again. One bank line pays one document. |
| An organization with no plan (enforcement off) | The plan page shows "No plan set" and no limits, which is what Billing has always enforced for it. Before, the page showed an invented plan name and invented limits. |

`GET /api/auth/config` now also returns `signupEnabled` and, when sign-up is closed and a page is
configured, `signupUrl`.

### B. While enforcement is on

| Who | What they see |
| --- | --- |
| Users of an organization that may not work (suspended, cancelled, expired, past its last moment, or without an entitlement) | Requests are refused with 403 and the code `subscription_inactive`, on the first request after the change. The web application shows one page that says why, keeps the user signed in, offers **Check again**, and shows the manage link when one is configured. Live connections close within a few seconds. When the platform resumes the organization, the same session works again. |
| The same users | They can still see who they are, the plan page data, announcements and the result of a plan payment that was already in progress. Everything else is refused, including every endpoint added later, unless it is public. |
| Customers of that organization | Public document and payment pages keep working under their own rules. They are not user sessions. |
| Support sessions ("sign in as") | They can view a blocked organization but not change it (403, code `support_read_only`). Every support session lasts at most `PlatformIntegration:ImpersonationMinutes` (default 60), also one started from the old console. |
| Users opening the plan page | It shows the entitlement: plan name, real status, end of the period, the last moment the organization can work, and usage. No limit is shown as "Unlimited". The old price list and the buy buttons are gone. |
| Anyone starting a plan checkout | Refused with 403 and the code `tenant_managed_by_platform`, before any charge, customer or row is created. This covers free and paid plans and every payment method. |
| Customers who had started a plan payment before enforcement was switched on | The payment is not lost. If it is paid, it appears under **Payments to review** in the admin console with the reason `managed_by_platform`. It changes neither the old plan fields nor the entitlement. Finance records it on the platform or refunds it. |
| Visitors | Sign-up on the login page is closed, whatever `Auth:SelfSignupEnabled` says. The page links to `Auth:SelfSignupUrl` when it is set, and otherwise says that sign-up is closed. |
| Operators in the old console | Creating an organization, assigning a plan, suspending, activating and confirming a plan bill are refused with 409 and the code `tenant_managed_by_platform`. The pages show what the platform allows each organization, and are view-only. Monthly income is not shown there. |
| The platform | Creating organizations through the integration API works as before. An organization it creates gets no old plan (section 5). |
| The platform-owner organization | It keeps using its own fields, as before. Its administrators are never blocked by this check. |

## 2. Settings

All optional. See `stack.env.example` for the variables that `docker-compose.yml` passes on.

| Setting | Variable in the stack | Default | Meaning |
| --- | --- | --- | --- |
| `Auth:SelfSignupEnabled` | `AUTH_SELF_SIGNUP_ENABLED` | `true` | `false` closes sign-up on the login page. A value that is neither `true` nor `false` also closes it, and the log says so. Enforcement always closes it. |
| `Auth:SelfSignupUrl` | `AUTH_SELF_SIGNUP_URL` | empty | An https page that the login page links to while sign-up here is closed. Any other kind of address is ignored, and the log says so. |
| `Auth:SelfSignupPlanId` | `AUTH_SELF_SIGNUP_PLAN_ID` | empty | The plan for a new organization. It must be active and cost nothing, monthly and yearly. Empty means the free plan that allows the least. |
| `PlatformIntegration:ManageUrl` | `PLATFORM_MANAGE_URL` | empty | An https page where customers manage their plan or get help. Shown only while enforcement is on. Without it, the pages ask the customer to contact the provider. |
| `PlatformIntegration:ImpersonationMinutes` | (not passed on) | `60` | With enforcement on, the longest any support session lasts. |
| `Auth:Throttling:*` | (not passed on) | see below | Limits for sign-in, reset emails and sign-up. |

The limits (`Auth:Throttling`): `FailuresBeforePause` 5, `KnownBrowserFailuresBeforePause` 10,
`FirstPauseSeconds` 15, `MaxPauseSeconds` 60, `ForgetAfterMinutes` 15, `ResetEmailsPerHour` 5 for
one account with `ResetEmailWaitSeconds` 60 between two, `ResetEmailsPerHourInTotal` 300, and
`SignupsPerHour` 60 for everyone together.

These limits do not use network addresses, because behind the proxies every visitor has the same
one. They are kept in memory: a restart clears them, and with more than one backend each counts for
itself. Limits for each address belong at the TLS proxy, where the visitor's address is known.

## 3. Before and after you deploy

1. Follow sections 2 and 3 of the security release notes (backup, image digests, quiet time).
2. Run the query in section 4 and keep the result.
3. Deploy. The migration runs at start.
4. Check `GET /api/auth/config` on the public address: `signupEnabled` is what you expect.
5. Sign in as an ordinary user and as an operator. Both must work without a password change.
6. Open the admin console's organization list. A box above the list shows user names that more
   than one account has, if there are any.

Nothing else is needed while enforcement is off.

### Switching enforcement on

Do this in a maintenance window, after the steps in the platform's go-live guide.

1. Decide where new customers sign up. Set `AUTH_SELF_SIGNUP_URL` to that page only when it is live
   and tested. If sign-up must close before the last import, set `AUTH_SELF_SIGNUP_ENABLED=false`
   first and let requests that are running finish.
2. Optionally set `PLATFORM_MANAGE_URL`.
3. Run the platform's last import. Its "needs attention" list must be empty.
4. Set `PLATFORM_ENFORCE_ENTITLEMENTS=true` and restart every Billing backend.
5. At once, compare the organizations in Billing with the platform again. An organization created
   between steps 3 and 4 has no entitlement and cannot work until it is imported.
6. Check **Payments to review** in the admin console on the following days. A plan payment that a
   customer had started before step 4 appears there with the reason `managed_by_platform` when it
   is paid. Record it on the platform or refund it. It cannot be confirmed in Billing.

### Switching enforcement off again

Billing goes back to its own fields at the next restart.

- Sign-up on the login page opens again only if `AUTH_SELF_SIGNUP_ENABLED` is not `false`.
- Organizations that the platform created have no old plan and no end date. They work without
  plan limits, and a suspension made on the platform does not apply to them. Plan for this before
  you switch enforcement off.
- A payment that was kept for review during enforcement stays in review. It never confirms its
  bill by itself afterwards.
- The session rules of part A stay in force.

## 4. User names that more than one account has

Before this release two organizations could use the same user name. Such accounts keep their
names. Nothing renames them, and nothing stops the backend from starting because of them.

Find them with this read-only query, or in the admin console's organization list (the console shows
at most 500 accounts):

```sql
SELECT lower(btrim(u."Username")) AS name, u."Id", u."TenantId", t."CompanyName",
       u."Username", u."IsActive", u."LastLoginAt"
FROM "AppUsers" u
JOIN "Tenants" t ON t."Id" = u."TenantId"
WHERE lower(btrim(u."Username")) IN (
    SELECT lower(btrim("Username")) FROM "AppUsers" GROUP BY 1 HAVING count(*) > 1)
ORDER BY 1, u."CreatedAt", u."Id";
```

For each name, agree with the organizations which account gets a new name, change it on the user
management page, and tell the user. Never rename an account without the organization's agreement.
Until then:

- Each account signs in with its own password, as long as the passwords differ.
- A password reset by that user name sends nothing. The user can ask by an email address that only
  that account has, or an administrator of the organization sets a new password.
- The sign-in counter for a shared name is not cleared by a successful sign-in.

A later release will add a unique index. It will be a maintenance step of its own, done only after
this query returns no rows on a copy of production and again just before the step. Until that index
exists, only the application prevents new duplicates: a row inserted directly with SQL is not
checked.

## 5. Organizations that the platform creates

`PUT /internal/platform/v1/tenants/{tenantId}` no longer gives a new organization Billing's cheapest
plan and 30 days. The organization gets no old plan, no end date and the status `Active`. Its
`legacy` block is the `no-plan` plan, which is always in `GET /legacy/plans`. The `legacy` block
describes Billing's own fields; it is not proof that the organization existed before the platform.

Sign-up on the login page and the old console create organizations exactly as before.

Before the platform creates its first Billing organization, check for earlier ones:

```sql
SELECT "EntityId", "Timestamp" FROM "AuditLogs" WHERE "Action" = 'PlatformCreateTenant' ORDER BY "Timestamp";
```

Rows from before this release got the cheapest plan. Compare them with the platform's records. Do
not change stored plans automatically.

The capabilities answer now also says `supportsOwnerRecovery: false`. An owner who forgot the
password uses the reset link by email, like every user.

## 6. Decisions built into this release

These follow the recommended options. Each can be changed later.

| Question | What the release does |
| --- | --- |
| May support change a blocked organization? | No. Support sessions are view-only there. |
| What may users of a blocked organization open? | Their own account, the plan page data, announcements and the status of a plan payment in progress. |
| Do public invoice pages and customer payments keep working for a blocked organization? | Yes. They are not user sessions and follow their own rules. |
| How fast must a suspension take effect? | At the next request. Live connections close within about 5 seconds. Nothing is cached. |
| Do deactivation, role and password changes end sessions at once? | Yes, with enforcement on and off. |
| How are user names compared? | Trimmed and lower-cased. The spelling that was typed is stored. |
| What are the sign-in limits? | See section 2. A pause is at most 60 seconds. |
| What is the password rule? | 6 to 200 characters for a new or changed password. Existing passwords are not checked against it. |
| Which plan does a new sign-up get? | The configured free plan, or the free plan that allows the least. Never a paid plan. |
| Do organizations created by the platform keep working if enforcement is switched off? | Yes, without plan limits. |

## 7. Still open

- The unique index on user names (section 4).
- Limits for each network address, the trusted-proxy settings and binding the backend port to the
  host only. These need the network to be checked first (see the audit, security item 10).
- The sign-in limits are in memory. Several backends need shared storage for them.
- Billing does not link to a platform page for one specific organization or bill: `ManageUrl` is one
  address for everyone.

## 8. Development

The PostgreSQL tests start `postgres:16-alpine` with Testcontainers, so they need Docker. They cover
the races, the locks and the migration, and they run the first query in section 4.
