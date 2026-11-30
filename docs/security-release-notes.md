# Security release: operator guide

This release makes sign-in, administrator roles and online payments stricter. Follow the steps in
order. Do not put passwords, keys or customer data in tickets, chats or websites.

> **Finish section 2 before anyone pushes the release branch, opens a pull request or merges.**
>
> - Pushing the branch or opening a pull request makes the change public. First run the build and
>   the tests on a developer's computer or in a private environment, and give the operator a
>   private copy of this guide.
> - **A merge to `main` can update production without another approval.** CI publishes the three
>   images as `:latest` and then calls the Portainer webhook. If that call does nothing, Git polling
>   or the next re-pull in Portainer can still start the new images.
> - Publish and deploy on the same day, at a quiet time, with the operator ready.

**What the release needs.** There is no new required variable. Two things must be in place: the
Docker network `senic-internal` (step 2.2), and this release's `docker-compose.yml` on the live
stack. With an older saved compose file, `BOOTSTRAP_ADMIN_PASSWORD` has no effect.

**What changes in the database.** The migrations only add things, and they run when the backend
starts:

- `20261130053617_AddGatewayChargeRecords` adds the `GatewayChargeRecords` table, its indexes and
  the empty column `TenantSubscriptions.ChargedAmountSatang`. It changes no existing row.
- A database from version `3ea5789` also gets `20261129012851_AddTenantEntitlement` and
  `20261129120511_AddPlatformAnnouncementSourceAndAudience`.

Run the SQL below in a read-only session unless a step says otherwise.

**The release after this one** is described in `docs/access-release-notes.md`. It closes items
that this guide left open: sessions end when a user's password, role or active flag changes;
**Assign Plan** in the admin console no longer lifts a suspension and is recorded in the audit log;
the audit log stores no password hashes or other secrets; and recording a payment by hand,
cancelling a document and bank reconciliation take the same document lock as an online payment. It
also adds one migration (`20261130071533_AddUserSecurityStamp`, one empty column). Everything in
this guide still applies.

## 1. What changes for users

| Who | What they see |
| --- | --- |
| Everyone | If `JWT_SECRET` is missing, too short or publicly known, everyone is signed out at **every** restart until step 4.2 is done. |
| Platform administrators | Platform access needs an administrator role (`Admin`, `SystemAdmin` or `SuperAdmin`) **and** an account in the platform-owner organization. `SystemAdmin` and `SuperAdmin` give no rights in any other organization, not even in that organization. |
| Platform administrators | They cannot open the platform-owner organization with "sign in as". The attempt is refused and recorded as `ImpersonateRefused`. |
| Seeded `admin` account | Its initial password no longer works. The message is the same as for any wrong password. |
| Customers choosing a plan | Card payment is not offered, and the API refuses it before any charge. Free plans, PromptPay and bank transfer still work. |
| Suspended or inactive organizations | They cannot choose any plan, not even a free one. A payment never lifts the suspension. |
| Staff sending documents | The "Create Payment Link" button is gone. Reminder emails now link to the document page, where the customer can pay with PromptPay. This needs a public address (step 2.10). Without one, reminders are sent without a link and ask the customer to contact the seller. |
| Customers whose payment must be checked | They see "payment received, being checked" and are asked not to pay again. This appears at plan checkout, on the document page, in the PromptPay window and on the payment result page. The document page has no payment button until Finance has decided. |
| Staff of an organization whose document payment is being checked | They cannot start a new PromptPay payment or send a payment reminder for that document. Automatic email and LINE reminders also stop. The document can still become overdue. |
| Finance and operators | **Invoices** in the admin console lists payments that were received but not applied. Each one shows its exact bill or document, and Finance can record a decision. See "Payments to review" in section 4. |
| Finance and operators | **Confirm Payment** appears only for `Pending` bills. It works once, and not for a suspended or inactive organization: activate the organization first. |
| Finance and operators | **Confirming a bill now adds one period after any time the organization still has.** This includes bank transfers and time left from a free plan, as online payments already did. Check the end date shown before you confirm. |

A QR code that was opened before a payment went to review can still be paid. Billing checks that
payment in the usual way and never discards it.

**Old payment links:** a link created before this release can still take money in Omise. As before,
that payment does not change the document. It also does not appear in the list in the admin
console. See step 2.8.

`POST /api/auth/register` was removed. Neither web application used it. Add users on the user
management page.

## 2. Before you publish or deploy

1. **Find out what is running, and write it down:**
   - the Portainer stack name, and whether it uses Git or a compose file saved in Portainer. Save a
     copy of the compose file it uses now;
   - whether the redeploy webhook still works for this stack, and whether Git polling is on;
   - the names of the database and file volumes;
   - the migrations in the database:

     ```sql
     SELECT "MigrationId" FROM "__EFMigrationsHistory" ORDER BY "MigrationId";
     ```

   - the exact image of each of `senic-backend`, `senic-frontend` and `senic-admin-frontend`. The
     tag is always `latest`, so it does not identify a version:

     ```bash
     docker inspect --format '{{.Image}}' senic-backend              # the image id
     docker image inspect --format '{{json .RepoDigests}}' <image-id>  # its registry digest
     ```

   From the Docker host, signed in to the registry, check that each digest can still be pulled. If
   one cannot, save that image with `docker save` to private storage. Do not prune old images or
   clean up packages until you no longer need to roll back. Do not recreate the stack with another
   name or with new volumes.

2. **Check the Docker network** on the Docker host:

   ```bash
   docker network inspect senic-internal
   ```

   - If it exists, do not recreate or change it.
   - If it is missing, check that `172.30.0.0/24` is free, then run
     `docker network create --subnet 172.30.0.0/24 senic-internal`. If that range is in use, choose
     a free one. Use the same range for `PLATFORM_ALLOWED_NETWORK` when the integration with
     senic-tenants-platform is set up.

   Without this network the redeploy fails and the **old containers keep running**.

3. **Make a backup** of the database and check that you can restore it. Store a copy of the current
   Portainer settings securely.

4. **Check every privileged account, and its email address.** List all users of the platform-owner
   organization, and every user with a platform role in any organization:

   ```sql
   SELECT u."Id", u."TenantId", t."CompanyName", u."Username", u."Role", u."IsActive",
          u."Email", t."Email" AS "TenantEmail", u."CreatedAt", u."LastLoginAt"
   FROM "AppUsers" u
   JOIN "Tenants" t ON t."Id" = u."TenantId"
   WHERE u."TenantId" = '00000000-0000-0000-0000-000000000001'
      OR lower(trim(u."Role")) IN ('superadmin', 'systemadmin')
   ORDER BY u."TenantId", u."CreatedAt";
   ```

   Password-reset links go to the user's address. If the user's address is `NULL`, they go to the
   organization's address (`TenantEmail`). Ask the owner to confirm **both the person and the
   address** for every row, including the seeded account, and the platform-owner organization's
   own address. Use a trusted channel, such as a call to a known number, and never an email to the
   listed address. If an address is wrong, correct it as in step 4.1.

   An unknown account or address is a reason to investigate, not proof of misuse. Save the evidence
   before you change anything. Save the approved list securely: it contains personal data, so do
   not put it in a ticket or chat.

5. **Make sure no real operator is locked out.** Give every real operator a working account in the
   platform-owner organization, and have them sign in with it. A real operator whose only account
   is in another organization loses platform access after the update. Add these accounts to the
   approved list.

6. **Change the password of the seeded `admin` account**
   (id `00000000-0000-0000-0000-000000000002`), even if you think it was changed before. Use a new
   password of at least 12 characters. Also check that a second, trusted administrator of the
   platform-owner organization can sign in. Use another trusted platform administrator, not email,
   to recover the seeded account. If you cannot change the password now, see section 5.

7. **Look for payments that need attention:**

   ```sql
   -- Online plan payments that have not finished
   SELECT "Id", "TenantId", "PlanId", "BillingCycle", "OmiseChargeId", "CreatedAt"
   FROM "TenantSubscriptions"
   WHERE "Status" = 'Pending' AND "OmiseChargeId" LIKE 'chrg\_%'
   ORDER BY "CreatedAt";

   -- Expected result for the next three queries: no rows
   SELECT "OmiseChargeId", count(*) FROM "TenantSubscriptions"
   WHERE "OmiseChargeId" LIKE 'chrg\_%' GROUP BY 1 HAVING count(*) > 1;

   SELECT "GatewayReference", count(*) FROM "PaymentTransactions"
   WHERE "PaymentMethod" = 'promptpay' GROUP BY 1 HAVING count(*) > 1;

   -- Documents with a successful online payment that are not shown as paid
   SELECT d."Id", d."TenantId", d."DocumentNumber", d."Status", p."GatewayReference", p."PaidAt"
   FROM "DocumentHeaders" d
   JOIN "PaymentTransactions" p ON p."DocumentId" = d."Id" AND p."TenantId" = d."TenantId"
   WHERE p."PaymentMethod" = 'promptpay' AND p."Status" = 'successful'
     AND d."Status" NOT IN ('Paid', 'Cancelled')
   ORDER BY p."PaidAt";
   ```

   Keep the results for step 4.5. They do not stop the update.

   - An open plan payment finishes normally when the audit log shows the exact amount of its
     charge. Otherwise, if it is paid, it goes to the review list.
   - A paid charge that is stored more than once also goes to that list, unless all of its rows are
     already completed.
   - A document from the last query is **not** changed automatically. After the update, its
     customer sees "being checked", cannot pay it online again and gets no reminders. Compare the
     payment with Omise. If the money was received and kept, ask the organization to mark the
     document as paid. If it was refunded, the organization needs a new document for a new payment.

8. **Find payment links that are still open** in the Omise dashboard. Their titles start with
   `Invoice` and the document number. Close them if Omise allows it. If not, Finance must keep
   checking them. For each paid link, compare the amount and the document. Then mark the document
   as paid, or refund the payment.

9. **Write down the webhook addresses** registered in the Omise dashboard, and do not change them
   during the update. Document payments need `/api/payments/webhook`. Plan payments use
   `/api/subscriptions/webhook/omise`, and the open checkout page also checks their status.

10. **Check `APP_FRONTEND_BASE_URL` in Portainer.** It must be the public HTTPS address that
    customers use, not `localhost` or another internal address. From outside your network, open
    `<that address>/print/<document id>` with one of your own test documents. If the setting must
    change, change it before the deployment or as part of it.

11. Choose a quiet time, and tell users that they will be signed out.

## 3. Deploy

1. Merge only now, after section 2 is finished. Deploy the backend, frontend and admin frontend of
   this release together, with this release's compose file. Run **one** backend container, and stop
   the old one before the new one takes traffic. Do not run the old and new backends at the same
   time.
2. **A green deploy job does not prove that anything was deployed.** Read the reply from Portainer
   in its log. If the stack was not updated, redeploy **the same stack** in Portainer with a re-pull
   of the images.
3. Wait until `/health` is healthy. If the backend starts but does not become healthy, also check
   the database and MinIO: `/health` checks both.
4. Search the backend log for `crit:` messages, and for a `fail:` message with
   `APP_FRONTEND_BASE_URL`. They never contain a key, password or setting value.

   | Message contains | What to do |
   | --- | --- |
   | `JwtSettings:SecretKey (JWT_SECRET) is not usable` | Continue. Step 4.2 fixes this. Until then, do not run more than one backend. |
   | `The seeded administrator still has its initial password` | That account cannot sign in. See section 5. |
   | `BOOTSTRAP_ADMIN_PASSWORD was not used` | The value is too short or not allowed. Choose another one and restart. |
   | `APP_FRONTEND_BASE_URL` | Payment reminders have no link. Set the public address (step 2.10) and redeploy. |

5. Check that:
   - an administrator of the platform-owner organization can open the admin console;
   - an ordinary organization administrator can sign in but cannot open the admin console;
   - the seeded account signs in with its new password;
   - plan checkout offers PromptPay and bank transfer, but not card;
   - a payment reminder sent to an internal test address has a link, and the link opens the
     document from outside your network.

## 4. After you deploy

**Stop here until both of these are true.** A green CI job or a healthy `/health` does not prove
either of them. Until both are true, do not replace `JWT_SECRET`.

- All three containers run the new images. Use the commands in step 2.1, and compare the digests
  with those of the images CI has just published.
- The query in step 2.1 now lists `20261130053617_AddGatewayChargeRecords`.

Then do these steps on the same day, in this order. Steps 4.1 to 4.3 belong together, with no break
between them. If you can, let only operators reach the site from the start of 4.1 until 4.3 is
finished.

1. **Finish the account check.** Create the new key for step 4.2 first, and write down the UTC time
   when you start this step. Run the query in step 2.4 again. Compare every row **and every
   address** with the approved list. Make each correction only with the owner's approval.

   **Disabling an account, changing its role or resetting its password does not end its current
   sessions.** They last until the key is replaced or the token expires (8 hours by default). This
   is why step 4.2 must follow immediately.

   Disable accounts that should not exist. For each remaining affected account, work in this order:

   1. Correct the user's address, and the organization's address if it is wrong. Prefer a confirmed
      address to a blank one. If the user's address is `NULL`, reset links go to the organization's
      address. An empty string stops reset links for that user. In the user-management API, a
      `null` email means "no change".
   2. Cancel reset links that were already sent. A link still works after a password reset, so **do
      this before you reset the password**. Include this user. If the organization's address was
      wrong, also include its users whose address is `NULL`. This step changes data, so it needs a
      backup, the owner's approval and a second person watching:

      ```postgresql
      BEGIN;
      UPDATE "AppUsers"
      SET "PasswordResetTokenHash" = NULL, "PasswordResetTokenExpiresAt" = NULL
      WHERE "Id" IN ('<user id>', '<user id>');
      ```

      Run `COMMIT;` only if the number of changed rows is exactly the number of ids. Otherwise run
      `ROLLBACK;`. Record who made the change and why. If you cannot do this, wait at least 30
      minutes after correcting the address. A new reset link replaces the old one, but do not rely
      on that.
   3. Only then reset the password.

   Review the audit log: `Impersonate`, `ImpersonateRefused`, and changes to users, organizations,
   plans and payments. Include changes to `Email` on both `AppUser` and `Tenant`. The user name in
   an entry does not prove who made the change. A clean log does not replace confirming the current
   addresses. Do not copy or share whole `OldValues` or `NewValues`, because they can contain
   password hashes. Review both the audit log and the proxy logs, because neither one gives a
   complete record on its own.

   Save the final approved list: id, organization, user name, role, active flag, and the user's and
   the organization's email addresses. Also write down every change you made, including password
   resets. Then go straight to step 4.2.

2. **Always replace `JWT_SECRET`**, even if the log has no warning, and only **after** this release
   is running. This ends every existing session. Create the value with
   `openssl rand -base64 48`, save it only in Portainer, and redeploy. Everyone must sign in again.
   Check that the JWT message is gone from the log, and that sign-in, `/health` and live
   notifications work. After another restart, users should stay signed in. Then go straight to
   step 4.3.

3. **Check the accounts again (required).** Do this when the only backend running is the one with
   the new key, and before any payment check.

   1. Run the query in step 2.4 again. Compare every row and address with the list you saved in
      step 4.1, and investigate every difference.
   2. Review all changes to users, passwords, roles, active status, email addresses, role
      permissions and organizations since step 4.1 started. Include those recorded under a trusted
      operator's name. The account list does not show password changes, so compare them with the
      changes you wrote down. This query gives a starting list without showing stored values:

      ```sql
      SELECT "Timestamp", "TenantId", "Username", "Action", "EntityName", "EntityId",
             ("NewValues" LIKE '%"Email"%') AS email_changed,
             ("NewValues" LIKE '%"PasswordHash"%') AS password_changed
      FROM "AuditLogs"
      WHERE "Timestamp" >= '<UTC start of step 4.1, for example 2026-11-30 18:00:00Z>'
        AND "EntityName" IN ('AppUser', 'Tenant', 'RolePermission')
      ORDER BY "Timestamp";
      ```

      For a new row (`Added`), true only means that the field was saved. A sign-in also creates an
      `AppUser` row. The first sign-in with a password stored in the old format also saves it in
      the new format, so that row shows a password change. Check role and active-status changes in
      the individual records. A change made directly in the database is not in this list.
   3. If a change is not approved or cannot be explained, save the evidence. Correct the account,
      the address and the reset links as in step 4.1. Reset **every** affected password, including
      those of trusted users. Then replace `JWT_SECRET` again, and repeat this whole step until the
      list matches and every change is explained.

4. **Check the first payments.** Make one small PromptPay payment for a document and one for a
   plan. Check that each is applied once. Then look at the records:

   ```sql
   SELECT "ChargeId", "Purpose", "TenantId", "AmountSatang" / 100.0 AS amount, "Currency",
          "Outcome", "ReviewReason", "Source", "RecordedAt"
   FROM "GatewayChargeRecords"
   ORDER BY "RecordedAt" DESC
   LIMIT 50;
   ```

   If Omise cannot be reached, or has no final result yet, Billing answers `503` and changes
   nothing. Check in Omise that the event is sent again. Plan checkout also checks again while its
   page is open. If neither happens, compare the payment by hand. A document's PromptPay window
   checks only what Billing has recorded. It does not ask Omise.

   Run the last query in step 2.7 again. Finance checks each document it lists.

5. **Compare past payments before any import into senic-tenants-platform.** Finance must check:
   - every `Active` or `Paid` plan row against a paid Omise charge (id, amount and currency) or a
     bank record. Free plans need no payment;
   - that each payment added exactly one period and **did not shorten time already paid for**. Look
     at the audit rows `RenewSubscriptionWebhook`, `CheckoutSubscriptionPlan` and
     `MarkSaaSInvoicePaid`, and at the end dates. Before this release, confirming a bill used the
     end date saved at checkout, so some organizations may have less time than they paid for;
   - every plan row with `PaymentMethod = 'card'`. Also search Omise for charges whose
     `ReferenceId` metadata is an organization id, because a card charge may have no row in
     Billing;
   - documents that were paid online against their Omise charges and journal entries. The
     document, amount and currency must match;
   - paid payment links (step 2.8), and the results from step 2.7.

   Record each result. Billing does not correct past dates automatically. The owner approves any
   correction, decides whether extra time is kept, and decides whether any customer must be told.
   Do not import before this is finished.

6. **Remove `BOOTSTRAP_ADMIN_PASSWORD`** from Portainer if you used it, and redeploy. Section 5
   tells you what to check.

### Payments to review

Check **Invoices → Payments Received but Not Applied** in the admin console every day. It lists all
open payments, oldest first, with the total number. Each row shows the exact bill or document that
Billing created the charge for. For a bill it shows:

- the plan, billing cycle, status and id;
- the amount of the original charge, or that it is not known. This is never today's plan price.

The money was received, but no plan or document was changed. These payments are never applied
automatically later. **First open the charge in Omise**, then use this table:

| Reason | What Finance must check |
| --- | --- |
| `tenant_blocked` | Decide whether the organization may work again. If so, activate it, then confirm the bill with this payment. Otherwise refund the payment. |
| `amount_unknown` | Find the original amount and plan. Confirm the bill with this payment only if they match. Otherwise refund the payment. |
| `amount_mismatch` | Find out why the amount or currency differs. Agree on a correction or refund with the customer. |
| `refunded` | Check that the refund is complete and that nothing was given for this payment. |
| `not_pending` | The bill was confirmed in another way, or is no longer open. Check whether the customer paid twice. |
| `charge_id_not_unique` | Find all records with this charge id. Only one of them may use the payment. |
| `document_already_paid` | Check whether the customer paid twice. The document may show another status. |
| `document_cancelled` | The document is cancelled or a draft. Refund the payment, or agree on a new document. |
| `document_changed` | Compare the paid amount with the new total. Agree on the difference or a refund. |
| `document_missing` | Find out what happened to the document, then agree on a correction or refund. |
| `accounting_period_locked` | Ask the accountant which period to use, then record the payment by hand. |

Finish each payment in one of these two ways:

- **Confirm this bill with this payment.** This button appears only for a `Pending` bill with the
  reason `tenant_blocked` or `amount_unknown`. Check the organization, charge, amounts, plan,
  billing cycle and current end date before you confirm. For `amount_unknown`, you must also
  confirm that Finance checked the original amount and plan. Billing confirms that bill, adds one
  period, and resolves **only this payment**.
- **Resolve.** This records Finance's decision, with a short reference. **It does not refund or
  apply money, and it changes no bill or document.** Refund the payment, or record it by hand,
  **before** you resolve it. A decision cannot be changed. Do not enter passwords, keys, card data
  or other private details: administrators of the organization can read the decision and reference
  in their audit log.

Use the ordinary **Confirm Payment** button in the bill list only for money received **outside
Omise**, such as a bank transfer. It leaves the bill's payments under review open, and the console
warns you if there are any. Find an older bill by its status, organization, plan, full bill id,
charge id or bank reference: the search covers all bills. The amount in that list is today's plan
price, not the amount charged.

When the last payment under review for a document is resolved, its customer no longer sees "being
checked". An unpaid document can then be paid online and reminders continue. So if the customer's
payment is kept, record it and mark the document as paid **before** you resolve the payment. There
is one exception: if an online payment was already applied but the document is not shown as paid,
the document stays closed for online payment. Handle it as described in step 2.7.

Do not edit or delete rows in `GatewayChargeRecords`. They stop a charge from being used again.

## 5. If nobody can sign in as a platform administrator

`BOOTSTRAP_ADMIN_PASSWORD` sets a new password for the seeded account **once**. It works only while
the stored password is still exactly the original seeded value. It never replaces another password.

1. Create a new password with `openssl rand -hex 24`. This gives 48 characters, using only `0`–`9`
   and `a`–`f`. Save it in the approved password manager, never in a file in this repository, a
   ticket or a chat. If you choose your own password, use only letters and digits, and at least 12
   of them. The initial password is refused.

   Some deployment methods change characters such as `$`, or a space followed by `#`, before
   Billing receives the value. Billing would then save a different password from yours. Do not use
   `$`, `#`, quotes, backslashes or spaces, and do not rely on escaping them.
2. Paste the value into `BOOTSTRAP_ADMIN_PASSWORD` in Portainer, without quotes or spaces. Do not
   run `docker compose config` to check it, because that prints the password.
3. Redeploy. If there is a warning about an unknown variable that is not set, stop before the
   backend starts, or stop the backend if it has already started. Do not copy the warning anywhere:
   it may contain part of the password. Create a new value as in step 1 and start again. If the log
   says that the password was already replaced, changing the setting does not help: use the
   recovery options below.
4. The log says either that the password was replaced, or that the setting was not used. If it was
   replaced, check that the seeded account can sign in. Then **remove the variable, redeploy**, and
   check sign-in again.

If the log says that the password was replaced but sign-in fails, remove the variable and do not
try it again: it works only once. Use one of the recovery options below.

If the log says that the seeded administrator "no longer has its initial password hash", the setting
changed nothing. Either the password was already changed, or an earlier sign-in saved the same
password in the newer format. Billing cannot tell which. Use one of the recovery options below.

**Recovery options, for all of these cases:**

- Ask another trusted administrator of the platform-owner organization to set a new password.
- If there is none, the database owner can make a controlled change to this **one** account, after
  a backup and with a second person watching. In one transaction, set `PasswordHash` for id
  `00000000-0000-0000-0000-000000000002` to the `SeedPasswordHash` constant in
  `backend/src/SenicBilling.Infrastructure/Auth/SeededOwnerAdmin.cs`. Check that exactly one row
  changed, then commit. Do this **only while this release or a later one is running**: the initial
  password stays refused. Then do steps 1–4 right away with a new password of only letters and
  digits, and record who did it and why.

## 6. Rolling back

The previous version can run with the new table and column. A rollback removes this release's
access and payment protections, so it needs the owner's approval. Fix the problem in a new version
if you can. If you must go back:

1. Limit access to operators, and stop online payments. Keep them off until this release is running
   again and Finance has compared payments with Omise and bank records.
2. Pause CI redeploys and Git polling.
3. Set all three `image:` lines to the `name@sha256:...` digests you wrote down in step 2.1, as one
   matching set. If you saved an image with `docker save`, load it first and use its image id. For a
   Git-based stack, make the change in the branch or file that the stack deploys from. Do not push
   to `main`. Use a compose file that suits those images, with the same project name, volumes and
   secrets.
4. Check the digests of the three running containers before you reopen access.

Never roll back by redeploying `:latest`: that starts the newest images again. Never use
`docker compose down -v`, because it deletes the data. Do not undo the migration (its `Down` step),
because that would delete the payment records.

When this release is running again, do section 4 again: first the two checks at its start, then
steps 4.1 to 4.5, including the second account check in step 4.3.

## 7. Development

Development needs no JWT key. If it is missing or too short, each start uses a new random key. To
stay signed in between restarts, set your own private key (at least 32 bytes) in the
`JwtSettings__SecretKey` environment variable. To choose the seeded account's password in a new
development database, set the `BOOTSTRAP_ADMIN_PASSWORD` environment variable for one start. Never
use a development key or password in production. In Development only, reminder links may use
`localhost`.

The PostgreSQL tests start `postgres:16-alpine` with Testcontainers, so they need Docker. The
GitHub Actions runner used by CI already has it. They also run every query in this guide.
