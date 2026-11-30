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
| A user whose password is changed or reset, whose role or user name is changed, or who is deactivated | Every session of that account ends at its next request, and its live connection closes within a few seconds. It makes no difference who made the change or on which screen. The browser in which a user changes their own password stays signed in. |
| Everyone else | Nothing. A token from before this release keeps working until it expires, or until something about its user changes. Nobody is signed out by the deployment itself. |
| Visitors who sign up | The plan is chosen by Billing, never by the request: the configured plan, or else the free plan that allows the least. If there is no free plan, sign-up is refused. A plan id in the request is ignored. |
| Anyone adding a user or an organization | A user name can be used once in the whole product, whatever its letter case and the spaces around it, also when an inactive account has it. The message does not say who has the name. User names are at most 100 characters, and new passwords have 6 to 200 characters. |
| Accounts that already share a user name | They keep working, with limits. Sign-in still needs the name spelled as it was created. It checks the password against every active account with that spelling and continues only when exactly one matches. If the passwords are the same, neither can sign in until one is changed. When more than five active accounts have exactly the same spelling, none of them can sign in: resolve those names before you deploy (sections 3 and 4). |
| Organization administrators | They can change a user's name on the user management page. The new name must be one that nobody has. The renamed user is signed out everywhere and signs in with the new name. |
| Anyone asking for a password reset | The answer is always the same and takes the same time. A link goes to the one active account that has the user name, and to the one active account that has the email address. Each link goes to the address stored for its own account. When several accounts have the name, or several have the address, those accounts get no email. |
| Anyone entering wrong passwords | After 5 wrong passwords for one name, that name must wait 15 seconds, then 30, then at most 60. Attempts during a pause are not counted and never make it longer. Known and unknown names behave the same. A browser that has signed in with the name before (or used its reset link) has its own counter, so someone else's wrong guesses do not stop it. It stays known until the account's password, role, user name or active flag changes; the browser in which users change their own password stays known. |
| A user on a new browser while wrong passwords keep arriving for their name | The browser is not known yet, so it gets "too many attempts" during each pause, also with the right password. On the day of the deployment no browser is known. The way in is **Forgot password**: the reset link makes the browser known. The message says so. Support should point users to it. A name that several accounts share has no known browsers and no reset by name (section 4). |
| Support sessions ("sign in as") | They cannot add a user, or change a user's name, password, role, active flag or email address, or the organization's email address (403, code `support_cannot_change_access`). Everything else works as before in an organization that may work. The audit log names the operator for what a support session changes, as `operator (as user)`. |
| Organization administrators reading the audit log | Password hashes, reset-token hashes, LINE tokens and push-subscription keys are no longer stored in new rows, and are hidden when old rows are read, searched or exported. Old rows are not deleted or changed. |
| Operators assigning a plan in the old console | **Assign Plan** no longer activates a suspended or inactive organization. Activate it first; that is its own entry in the audit log. Each assignment is recorded as `AssignTenantPlan`. |
| Operators creating an organization in the old console | The plan must exist and be active, and every field must fit its column. Before, an inactive plan was accepted and an unknown one was replaced by the cheapest. To give an inactive plan, create the organization with an active one and then use **Assign Plan**. The form lists active plans only. |
| Staff recording a payment by hand, cancelling a document, or matching a bank line | These now wait for an online payment of the same document that is in progress, and decide again afterwards. A cancellation that meets a payment answers 409 and asks the user to open the document again. One bank line pays one document. |
| An organization with no plan (enforcement off) | The plan page shows "No plan set" and no limits, which is what Billing has always enforced for it. Before, the page showed an invented plan name and invented limits. |

`GET /api/auth/config` now also returns `signupEnabled` and, when sign-up is closed and a page is
configured, `signupUrl`. `signupEnabled` is `false` as well while there is no plan for new
organizations, so the login page never offers a form that would be refused. The log says so at start.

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

The limits (`Auth:Throttling`): `FailuresBeforePause` 5, `KnownBrowserFailuresBeforePause` 10 for
one known browser and `KnownBrowserFailuresInTotal` 30 for all known browsers of one name together,
`FirstPauseSeconds` 15, `MaxPauseSeconds` 60, `ForgetAfterMinutes` 15, `ResetEmailsPerHour` 5 for
one account with `ResetEmailWaitSeconds` 60 between two, `ResetEmailsPerHourInTotal` 300, and
`SignupsPerHour` 60 for everyone together. Only a sign-up that creates an organization counts.

These limits do not use network addresses, because behind the proxies every visitor has the same
one. They are kept in memory: a restart clears them, and with more than one backend each counts for
itself. Limits for each address belong at the TLS proxy, where the visitor's address is known.

## 3. Before and after you deploy

1. Follow sections 2 and 3 of the security release notes (backup, image digests, quiet time).
2. Run both queries in section 4 and keep the results. The second one must return no rows before
   you deploy: when more than five active accounts have exactly the same spelling of a user name,
   none of them can sign in after this release. Resolve those names first, as section 4 describes,
   starting with any name that a platform administrator uses. Also resolve, before or soon after,
   every shared name that a platform administrator has: a shared name has no known browsers.
3. If sign-up on the login page should stay open, confirm that an active plan with a monthly and a
   yearly price of zero exists, or set `AUTH_SELF_SIGNUP_PLAN_ID` to one. Otherwise set
   `AUTH_SELF_SIGNUP_ENABLED=false`.
4. Deploy. The migration runs at start.
5. Check `GET /api/auth/config` on the public address: `signupEnabled` is what you expect. If it
   is `false` although sign-up should be open, the plan of step 3 is missing; the log says so.
6. Sign in as an ordinary user and as an operator. Both must work without a password change.
7. Open the admin console's organization list. A box above the list shows user names that more
   than one account has, if there are any.
8. Tell support: a user who sees "too many attempts" although the password is right uses
   **Forgot password** (section 1, part A).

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

This second read-only query lists the spellings that stop working with this release. When more than
five active accounts have exactly the same spelling, sign-in checks none of them, and all of them
get the usual "wrong user name or password" answer. It must return no rows before you deploy:

```sql
SELECT "Username", count(*) FROM "AppUsers" WHERE "IsActive" GROUP BY "Username" HAVING count(*) > 5;
```

For each name, agree with the organizations which account gets a new name. An administrator of
that organization then changes it on the user management page (edit the user and type the new
name), and tells the user. The renamed user is signed out and signs in with the new name. A
support session cannot do this, and neither can the admin console. Never rename an account without
the organization's agreement. If an organization has no administrator who can sign in, a rename is
a supervised SQL step: one `UPDATE` of one row by its `Id`, inside a transaction, with the first
query run again before the commit.

Until then:

- Each account signs in with its own password, as long as the passwords differ and no more than
  five active accounts have the spelling.
- A password reset by that user name sends nothing. The user can ask by an email address that only
  that account has, or an administrator of the organization sets a new password. When several
  accounts have the same email address too, only the administrator can.
- No browser becomes known for a shared name (section 1, part A). Every wrong password for the
  name counts for all its accounts together, so while wrong passwords keep arriving, its users get
  in only between two pauses. A right password is not counted, and it does not clear the count.

A later release will add a unique index. It will be a maintenance step of its own, done only after
this query returns no rows on a copy of production and again just before the step. Until that index
exists, only the application prevents new duplicates: a row inserted directly with SQL is not
checked.

## 5. Organizations that the platform creates

`PUT /internal/platform/v1/tenants/{tenantId}` no longer gives a new organization Billing's cheapest
plan and 30 days. The organization gets no old plan, no end date and the status `Active`. Its
`legacy` block is the `no-plan` plan, which is always in `GET /legacy/plans`. The `legacy` block
describes Billing's own fields; it is not proof that the organization existed before the platform.

Sign-up on the login page and the old console still give a new organization a plan, with the
changes in section 1, part A: sign-up uses a free plan only, and the old console needs a plan that
exists and is active.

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
| May support change who can sign in to an organization? | No, in both modes: no new users, and no change of a user's name, password, role, active flag or email address, or of the organization's email address. Otherwise a support session could outlast its time. Display names and everything else can still be changed in an organization that may work. A support session that knows a user's current password can still change it on the profile page, like that user. |
| Who does the audit log name for a support session's changes? | The operator, followed by the user the session acts as. |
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
  host only. These need the network to be checked first (see the audit, security item 10). Until
  then, wrong passwords that keep arriving for a name keep new browsers of that name waiting
  (section 1, part A).
- Renaming a user from the admin console, for an organization that has no administrator.
- Whether more than five accounts with one spelling should be checked at sign-in, and whether a
  shared name should get known browsers for each account.
- Confirming a changed email address before it counts for password resets.
- The sign-in limits are in memory. Several backends need shared storage for them.
- Billing does not link to a platform page for one specific organization or bill: `ManageUrl` is one
  address for everyone.

## 8. Development

The PostgreSQL tests start `postgres:16-alpine` with Testcontainers, so they need Docker. They cover
the races, the locks and the migration, and they run both queries in section 4.
