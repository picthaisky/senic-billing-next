# Operations release: operator guide

This release changes how Billing is deployed and operated, not what users see. It follows the
security release (`docs/security-release-notes.md`) and the access release
(`docs/access-release-notes.md`). It is a release of its own because **you must set and check
things on the server before it is deployed**. Deployed without that preparation, the stack either
refuses to deploy or stops the backend (section 6 says exactly when).

Do not put passwords, keys or customer data in tickets, chats or websites. Every command below is
written so that it prints no secret.

**What the release needs.** Four variables of the stack must have a value: `DB_PASSWORD`,
`MINIO_ROOT_USER`, `MINIO_ROOT_PASSWORD` and `JWT_SECRET` (and `GITHUB_REPOSITORY`, which the stack
has always needed). Until now the stack file had built-in defaults for the first three. Those
defaults were public, and they are gone.

**What changes in the database.** Nothing. This release has no migration.

**Do the sections in this order:** 2 (back up and record), 3 (check what uses the ports),
4 (set and change the variables, on the version that is running now), 5 (CI settings),
6 (deploy), 7 (verify from outside). Sections 8 to 12 are for later: backups and restore,
administration, rollback, the repository, and what is still open.

## 1. What changes

| Area | Before | With this release |
| --- | --- | --- |
| PostgreSQL port | Published on every interface of the server (`DB_PORT`, 5432). | Not published. `docker-compose.admin.yml` adds a loopback-only port when you need one (section 9). |
| MinIO ports | 9080 (files) and 9081 (console) published on every interface. | Not published. The same optional file adds loopback-only ports. |
| Backend port | Published on every interface (`BACKEND_PORT`, 8080). | Published on `127.0.0.1` only. `BACKEND_BIND` changes that (section 3). |
| Web applications | 8810 and 8811 on every interface. | The same. `FRONTEND_BIND` and `ADMIN_FRONTEND_BIND` exist if you want to narrow them. |
| Stored files | Every deployment set the attachments bucket to public read. | Every deployment makes **every** bucket private, removes public rules saved earlier, and checks the result. If that fails, the deployment fails. The application never needed public access: it reads and writes files with its own credentials. |
| Required variables | Missing passwords fell back to public defaults; a missing `JWT_SECRET` started a backend that used a new random key at every start. | The stack refuses to deploy until `DB_PASSWORD`, `MINIO_ROOT_USER`, `MINIO_ROOT_PASSWORD` and `JWT_SECRET` are set and not empty. |
| Database connection | One text built in the stack file; some characters in the password broke it. `DB_PORT` was also used inside Docker, so changing it broke the backend. | The backend builds the connection from separate parts, so any character is safe. Inside Docker the port is always 5432. `DB_PORT` is only the optional host port. |
| Backups | None in the stack. | A database dump every day and before every deployment, kept on the server, with an optional copy of dumps, App_Data and all stored objects to storage elsewhere (section 8). |
| Releases | Three images tagged `latest` only. | Each commit's three images also get one tag, `sha-<12 characters of the commit>`. `IMAGE_TAG` selects the release to run. |
| Version | Not visible. | `/health` and `/api/health` return the running build in the `X-App-Version` response header. Status codes and the body are unchanged. |
| CI deploy step | Passed whatever Portainer answered. | Fails on any error answer. With `HEALTH_URL` set it also waits until that address reports the new build (section 5). |
| Container logs | No size limit. | 5 files of 10 MB per container by default (`LOG_DRIVER`, `LOG_MAX_SIZE`, `LOG_MAX_FILE`). |
| Web proxies | Each web container looked up the backend's address once, at start. A backend that came back on another address answered 502 until the web containers were restarted. | The address is looked up again every few seconds. The `/internal` block matches any letter case. |
| Storage credentials in the application | A built-in pair was used when none was set. | No built-in pair. Without both values the backend starts, logs a warning, and file storage does not work until they are set. The stack file always sets them. |

With `PlatformIntegration:EnforceEntitlements=false` nothing else changes.

## 2. Back up and record the current state

Do this first, on the server, while the current version is running. You need these notes for the
rollback in section 10.

1. **Which stack is live, and how does it get its stack file?** In Portainer, write down the stack
   name and whether it is built from this Git repository (and from which branch and file, and
   whether automatic updates or polling are on) or was pasted into the web editor. This decides
   when the new stack file takes effect (section 6).
2. **Volumes.** A stack recreated under another name uses other volume names, and so an empty
   database. Write down the names in use:

   ```sh
   docker inspect senic-db --format '{{range .Mounts}}{{.Name}} -> {{.Destination}}{{"\n"}}{{end}}'
   docker inspect senic-minio --format '{{range .Mounts}}{{.Name}} -> {{.Destination}}{{"\n"}}{{end}}'
   docker inspect senic-backend --format '{{range .Mounts}}{{.Name}} -> {{.Destination}}{{"\n"}}{{end}}'
   ```

3. **Running images**, as digests. `latest` moves; a digest does not.

   ```sh
   for c in senic-backend senic-frontend senic-admin-frontend; do
     docker inspect "$c" --format '{{.Name}} {{.Image}}'
     docker image inspect "$(docker inspect "$c" --format '{{.Image}}')" --format '  {{index .RepoDigests 0}}'
   done
   ```

4. **Variables.** Save the stack's environment variables from Portainer in the place where your
   organization keeps secrets. Then write down only the **names** that are set. Check in particular
   whether `DB_PASSWORD`, `MINIO_ROOT_USER`, `MINIO_ROOT_PASSWORD` and `JWT_SECRET` are set at all:
   a name that is missing means the server is running on a public default.
5. **Database dump**, checked, then copied off the server:

   ```sh
   docker exec senic-db sh -c 'pg_dump -U "$POSTGRES_USER" -d "$POSTGRES_DB" -Fc -f /tmp/before-operations.dump \
     && pg_restore --list /tmp/before-operations.dump > /dev/null && echo "dump is readable"'
   docker cp senic-db:/tmp/before-operations.dump ./before-operations.dump
   ```

6. **Files.** Uploaded files are not in the database dump. Copy both file volumes, using the names
   from step 2, and move the archives off the server:

   ```sh
   docker run --rm -v <minio volume>:/data:ro -v "$PWD":/out postgres:16-alpine tar -C /data -czf /out/minio-data.tgz .
   docker run --rm -v <app-data volume>:/data:ro -v "$PWD":/out postgres:16-alpine tar -C /data -czf /out/app-data.tgz .
   ```

   A copy of MinIO's folder taken while MinIO runs is a best-effort copy. For an exact one, stop
   `senic-minio` for the minute the first command takes, then start it again. After this release,
   the off-site copy reads MinIO through its API instead (section 8).
7. Check that the shared network exists: `docker network inspect senic-internal --format '{{.Name}}'`.
   If it does not, create it once: `docker network create --subnet 172.30.0.0/24 senic-internal`.

## 3. Check what connects to the published ports

This release stops publishing three ports and narrows a fourth. **Find out what uses them before
you deploy**, or a working connection stops.

**The backend port (8080).** The two web applications reach the backend inside Docker and do not
use this port. What may use it is your HTTPS reverse proxy. Look at its configuration and find the
addresses it forwards to:

- It forwards only to the web ports (8810, 8811), or to `127.0.0.1:8080` / `localhost:8080` on the
  same server, running directly on the host: nothing to do. The default (`BACKEND_BIND=127.0.0.1`)
  keeps it working.
- It forwards to port 8080 **from another machine**, or it runs **in a container** and reaches the
  server by an address other than `127.0.0.1`: set `BACKEND_BIND` in the stack **before** you
  deploy. Use the one address of the server that the proxy connects to, or `0.0.0.0` to keep
  today's behaviour, and then close the port to everyone else with the firewall. Better: point the
  proxy at the web ports, whose own proxies already forward `/api/` and `/hubs/`, and leave
  `BACKEND_BIND` alone.
- If you are not sure, set `BACKEND_BIND=0.0.0.0` for this deployment. That keeps today's
  behaviour. Narrow it after you have checked.

Also check that nothing else (a monitoring check, a script, another product) calls the server on
port 8080 from outside.

If another Senic stack on this server already publishes host port 8080, set `BACKEND_PORT` to a
free port. Two stacks cannot publish the same host port, whatever address each binds.

**PostgreSQL (5432) and MinIO (9080, 9081).** Nothing in the product uses these from outside the
stack. Ask whether a person or a tool does (a database client, a reporting tool, a backup script,
a developer's machine). Each of them needs another way in after this release: section 9.

**Now, without waiting for the release**, if these ports can be reached from outside the server:
close them at the firewall of the hosting provider (Docker's published ports can pass a host
firewall such as ufw), and confirm from another machine that they are closed. If the storage port
was reachable, treat the attachments as possibly read by others and follow your organization's
process for that. This release makes the buckets private at the next deployment; the firewall
change does not need to wait for it.

## 4. Set and change the variables

Do this **on the version that is running now**, before the new stack file is used. Choose a quiet
time: step 3 signs everyone out, and each redeploy restarts the backend.

Treat as known to others, and change, every value that was ever in this repository's files or
history, or that you cannot tell apart from one. Changing the values is what protects the
installation. Removing files from the repository does not.

Use long random values of letters and digits (for example `openssl rand -hex 32`). The application
accepts any character, but a variable field or file may treat quotes, `#`, `$` and spaces in its
own way.

1. **Database password. The order matters.** PostgreSQL reads `DB_PASSWORD` only when it creates
   an empty data volume. Changing the variable alone does **not** change the password of the
   existing database: the backend then cannot connect, and Billing is down.

   1. Change the password inside the running database. `\password` asks for it twice and does not
      show or log it:

      ```sh
      docker exec -it senic-db sh -c 'psql -U "$POSTGRES_USER" -d "$POSTGRES_DB"'
      ```

      then, at the `=#` prompt, `\password` and `\q`.
   2. **Straight away** set `DB_PASSWORD` in the stack to the same value and redeploy the current
      version. Between the two steps the running backend keeps its open connections, but new ones
      fail.
   3. Check `/api/health`. If the backend cannot connect, the two values differ: repeat step 1 with
      the value that is in the stack. Do not delete the data volume, and do not go back to the old
      password.

   If the stack never had `DB_PASSWORD`, the database has the public default password: do the
   same three steps.
2. **Storage credentials.** MinIO reads `MINIO_ROOT_USER` and `MINIO_ROOT_PASSWORD` at every
   start, and the setup job, the backend and the off-site copy read the same two variables. Set
   both (user: at least 3 characters; password: at least 8) and redeploy: they change everywhere
   together. The stored files stay. Afterwards upload and download one attachment in Billing.
3. **Signing key.** Set `JWT_SECRET` to a new random value of at least 32 characters and redeploy.
   **Everyone is signed out** and signs in again. After the start, the backend log must not contain
   `JwtSettings:SecretKey (JWT_SECRET) is not usable`.
4. **Other secrets** that were in the repository (`VAPID_*`, `OMISE_*`, `GEMINI_API_KEY`,
   `SMTP_PASSWORD`, `ETAX_CERT_PASSWORD`): check each with its provider and replace what was real.
   **The notification key pair (`VAPID_PUBLIC_KEY`, `VAPID_PRIVATE_KEY`) needs a decision of its
   own.** Until this release, two such pairs were also written in the backend's settings files
   (`appsettings*.json`), and those files are part of every backend image published so far. The
   files now hold no pair, but the earlier commits and images still do (section 11). Treat every
   pair you have used as public: generate a new pair, set both variables, and redeploy. Every
   browser must then subscribe to notifications again, so choose the time. With the two variables
   empty, the application runs and only notifications to browsers are off.
5. Steps 1 to 3 can share one redeploy: change the password in the database, then set all the
   variables, then redeploy once.
6. **Before section 6**, read the list of variable names in Portainer once more. `DB_PASSWORD`,
   `MINIO_ROOT_USER`, `MINIO_ROOT_PASSWORD`, `JWT_SECRET` and `GITHUB_REPOSITORY` must all be there
   with a value, and the application must be healthy with them.

The live values are the stack's environment variables in Portainer. `stack.env.example` in the
repository is only the list of names; nothing reads a `stack.env` file at deploy time, and editing
one changes nothing on the server.

## 5. CI settings (optional, recommended)

In the GitHub repository:

| Setting | Kind | Effect |
| --- | --- | --- |
| `PORTAINER_WEBHOOK_URL` | secret (exists today) | The stack's webhook. Not set: the deploy step says that nothing was deployed, and does not fail. The step never prints this address. |
| `HEALTH_URL` | variable | The public health address, for example `https://<your domain>/api/health`. Set: after Portainer accepts the request, the step waits up to 10 minutes for that address to answer 200 with this build in `X-App-Version`, and fails otherwise. Not set: the step says that the running version was **not confirmed**. |

What the step reports:

| What happened | Result of the step |
| --- | --- |
| No webhook is set. | Passes; says that nothing was deployed. |
| Portainer cannot be connected to, or answers with an error. | Fails; nothing was deployed. Portainer's answer is shown. |
| The request was sent, but no answer came within 15 minutes, the connection closed, or a gateway in front of Portainer answered 502 or 504. | **The outcome is unknown**: the deployment may be running or complete. With `HEALTH_URL` set, the step goes on to the health check, and that decides. Without it the step fails and says to look at the stack. It does not say that nothing was deployed. |
| Portainer accepted the request, `HEALTH_URL` is not set. | Passes with a warning: the running version was not confirmed. |
| Portainer accepted the request, `HEALTH_URL` is set. | Passes only when that address reports this build. |

**When the step fails with "the outcome is unknown", look at the stack in Portainer before you
deploy again or roll back**: a deployment may be in progress. Portainer may answer only when the
redeploy has finished, and a redeploy now includes pulling images, a database dump and the storage
setup, so the step waits up to 15 minutes for the answer. Two optional repository variables change
the waiting times, in seconds: `DEPLOY_REQUEST_TIMEOUT_SECONDS` (the answer from Portainer,
default 900) and `DEPLOY_WAIT_SECONDS` (the health check, default 600).

A missing setting never fails the run. An error answer from Portainer always does: until now such
a run was green. If the last deploy job in the Actions history shows an error body from Portainer
in its log, the webhook no longer matches a stack: create a new webhook for the live stack, with
image re-pull switched on, and update the secret.

The webhook redeploys the tag the stack is set to. While `IMAGE_TAG` is `latest` (or not set), that
is the newest build, and the check passes. While `IMAGE_TAG` pins another release, the check
fails, as it should: the new build is not what is running.

Runs on `main` now queue instead of overlapping, so two merges close together cannot mix the
images of two commits.

## 6. Deploy

1. Check sections 2 to 4 once more: backup off the server, digests and variable names written
   down, the port check done, the four variables set and working on the current version.
2. Make the new stack file take effect.
   - **Stack built from this repository:** the stack file changes as soon as the stack is
     redeployed from the branch it follows. Merge only after section 4 is finished.
   - **Stack pasted into Portainer's web editor:** merging changes only the images. Replace the
     text in the editor with this release's `docker-compose.yml` and deploy. Until you do, the old
     file stays in use, with its published ports and its public-bucket command, and none of the
     changes in section 1 apply except the version header.
3. What happens during the deployment, in this order:
   1. Compose checks the required variables. One missing or empty: the deployment is refused with
      a message that names it, and nothing is changed.
   2. The database dump before deployment runs (`senic-backup-before-deploy`).
   3. The storage setup runs (`senic-minio-setup`) and makes every bucket private.
   4. Only when both ended without error does the new backend start; then the two web
      applications.
4. **If step 2 or 3 fails, the backend is left stopped.** Compose has already removed the old
   backend container at that point, so Billing is down until the cause is fixed and the stack is
   deployed again. Nothing has been migrated or changed in the database. Read the reason:

   ```sh
   docker logs senic-backup-before-deploy
   docker logs senic-minio-setup
   ```

   | The log says | Cause | What to do |
   | --- | --- | --- |
   | `password authentication failed` | `DB_PASSWORD` is not the password the database has. | Section 4, step 1. Then redeploy. |
   | `storage setup FAILED: MinIO did not accept the credentials` | MinIO is not up, or the two storage variables are not what MinIO started with. | Check `docker logs senic-minio`, then redeploy the whole stack. |
   | `storage setup FAILED: bucket ... still has a public rule` or `can still be listed` | A rule could not be removed. | Do not start the backend by hand. Use section 9 to look at the bucket, remove the rule, and redeploy. |

5. A one-off container that fails may not turn the deployment red in Portainer. Always check:

   ```sh
   docker ps -a --filter name=senic- --format 'table {{.Names}}\t{{.Status}}'
   ```

   `senic-backup-before-deploy` and `senic-minio-setup` must show `Exited (0)`. Everything else
   must be `Up`, and `(healthy)` where a health check exists.
6. Run **one** backend container. The first `docker logs senic-backup-offsite` line says that the
   off-site copy is off: that is expected until section 8 is done.

## 7. Verify from outside

From a machine that is **not** the server and not on its private network:

1. The two web addresses open, and you can sign in. Upload an attachment to a test document and
   download it again. Open a document's PDF (it uses the company logo from storage).
2. The health address answers 200 and names the build:

   ```sh
   curl -s -o /dev/null -D - https://<your domain>/api/health | grep -i -E '^HTTP|x-app-version'
   ```

   The value is the `sha-...` tag shown in the summary of the CI run.
3. These must **not** connect on the server's public address: the database port, both storage
   ports, the backend port (unless you set `BACKEND_BIND` on purpose), and 8081.

   ```sh
   for p in 5432 9080 9081 8080 8081; do nc -z -w 3 <server address> $p && echo "$p OPEN" || echo "$p closed"; done
   ```

   Use the host ports your installation really had, if they differ from these defaults.

On the server:

4. Storage refuses a request without credentials (403 for both):

   ```sh
   docker exec senic-minio sh -c 'for b in senic-billing senic-billing-logos; do curl -s -o /dev/null -w "$b %{http_code}\n" http://localhost:9000/$b/; done'
   ```

5. A dump from before the deployment and a scheduled one exist: `docker exec senic-backup ls -l /backups`.
6. The log limit is applied: `docker inspect senic-backend --format '{{.HostConfig.LogConfig}}'`.
   If the server sends its logs elsewhere with another driver, set `LOG_DRIVER` to suit it, or the
   options will not fit. Limits apply to containers created after the change.
7. Search the backend log for `crit:` and `fail:` lines, as in the security guide, section 3.
   A new one: `Minio:AccessKey and Minio:SecretKey ... are not both set` means file storage does not
   work. It cannot appear when the stack file sets the two storage variables.

## 8. Backups and restore

### What is backed up

| What | Where it lives | Local copy | Off-site copy |
| --- | --- | --- | --- |
| Database | volume `senic-pgdata` | Dumps in the volume `senic-db-backups`: one every `BACKUP_INTERVAL_HOURS` (24), kept `BACKUP_KEEP_DAYS` (14) days; one before every deployment, the newest `BACKUP_KEEP_PREDEPLOY` (5) kept. | Every finished dump, under `database/`. Kept `BACKUP_OFFSITE_KEEP_DAYS` (90) days; 0 keeps them for ever. |
| Stored objects (attachments, logos) | MinIO, volume `senic-minio-data` | **None.** | Every bucket, read through MinIO's API, under `objects/<bucket>/`. Never deleted there. |
| App_Data (logos on disk) | volume `senic-app-data` | **None.** | Under `app-data/`. Never deleted there. |

A dump is written under a temporary name, read back, and only then renamed, so a file ending in
`.dump` is complete. The local dumps are on the same disk as the database: they protect against a
bad deployment or a mistake, **not** against losing the server. Until the off-site copy is on,
uploaded files have no backup at all. Switch it on.

The dumps contain all customer data. Whoever can read the backup volume or the off-site bucket can
read it: restrict both.

### Switch the off-site copy on

Create a bucket at a storage provider (any S3-compatible storage; not on this server), and an
access key that may read, write and delete in that bucket only. Then set in the stack and redeploy:

| Variable | Value |
| --- | --- |
| `BACKUP_S3_BUCKET` | the bucket name; empty = off |
| `BACKUP_S3_PREFIX` | folder inside the bucket (default `senic-billing`); give every installation its own |
| `BACKUP_S3_PROVIDER` | rclone's name for the provider: `AWS`, `Cloudflare`, `Wasabi`, `Minio`, `Other`, ... |
| `BACKUP_S3_ENDPOINT`, `BACKUP_S3_REGION` | as the provider says |
| `BACKUP_S3_ACCESS_KEY_ID`, `BACKUP_S3_SECRET_ACCESS_KEY` | the access key |

`docker logs senic-backup-offsite` then lists what was copied. A copy that fails is tried again
five minutes later.

### Watch them

- `senic-backup` becomes `unhealthy` when the newest scheduled dump is more than two hours late.
- `senic-backup-offsite` becomes `unhealthy` when no complete copy succeeded in the last 30 minutes
  (it is `healthy` while the copy is off, so also read its first log line).
- Nothing sends an alert by itself. Add both containers' health, and free disk space, to whatever
  watches the server.

### A dump on demand

```sh
docker exec senic-backup sh -c 'f=/backups/manual-$(date -u +%Y%m%dT%H%M%SZ); pg_dump -Fc -f "$f.partial" \
  && pg_restore --list "$f.partial" > /dev/null && mv "$f.partial" "$f.dump" && echo "written: $f.dump"'
```

Dumps named `manual-...` are never deleted locally by the stack. Remove them yourself.

### Restore

A restore replaces newer data with older data. It needs the owner's approval, and a note of what
is lost: everything entered after the dump was taken.

The steps are the same on the old server and on a new one. On a new server, first deploy the stack
with the same variables (it starts with an empty database), then continue here.

Run steps 2 and 3 in the same terminal: step 3 uses the `FILE` that step 2 sets.

1. Stop the backend, so that nothing writes: `docker stop senic-backend`. **Leave it stopped until
   step 3 has printed `database restored`.** Started earlier, it could fill an empty database.
2. Choose the dump and put its name in `FILE`, in both cases.

   A dump that is on the server (the usual case):

   ```sh
   docker exec senic-backup ls -l /backups
   FILE=<name of the dump, for example scheduled-20260101T000000Z.dump>
   ```

   If the server was lost, list the off-site ones and bring one back instead:

   ```sh
   docker exec senic-backup-offsite sh -c 'rclone lsf "offsite:$BACKUP_S3_BUCKET/$BACKUP_S3_PREFIX/database"'
   FILE=<name of the dump>
   docker exec -e FILE="$FILE" senic-backup-offsite sh -c 'rclone copy "offsite:$BACKUP_S3_BUCKET/$BACKUP_S3_PREFIX/database" /tmp/restore-db --include "$FILE"'
   docker exec -e FILE="$FILE" senic-backup-offsite sh -c 'cat "/tmp/restore-db/$FILE"' \
     | docker exec -i -e FILE="$FILE" senic-backup sh -c 'cat > "/backups/$FILE" && pg_restore --list "/backups/$FILE" > /dev/null && echo "dump is readable"'
   ```

3. Restore the database. The command first checks that `FILE` names a readable dump, and changes
   nothing when it does not. Then the current database is kept under another name
   (`<name>_before_restore`), so the step can be undone:

   ```sh
   docker exec -e FILE="$FILE" senic-backup sh -c '
     if [ -z "$FILE" ] || [ ! -f "/backups/$FILE" ] || ! pg_restore --list "/backups/$FILE" > /dev/null; then
       echo "NOT restored, nothing was changed: FILE is not set, or is not a readable dump in /backups"; exit 1
     fi
     psql -d postgres -q -v ON_ERROR_STOP=1 \
         -c "ALTER DATABASE \"$PGDATABASE\" RENAME TO \"${PGDATABASE}_before_restore\"" \
       || { echo "NOT restored, nothing was changed: the database could not be renamed"; exit 1; }
     createdb "$PGDATABASE" \
       && pg_restore --no-owner --exit-on-error -d "$PGDATABASE" "/backups/$FILE" \
       && echo "database restored" \
       || { echo "NOT restored. The data is safe in ${PGDATABASE}_before_restore. Run the undo command before anything else."; exit 1; }'
   ```

   Read the last line it prints:

   - `database restored`: go on to step 4.
   - `NOT restored, nothing was changed`: correct the cause and run the command again. If the
     rename says the database is being used, something is still connected: check that the backend
     is stopped. If it says that `..._before_restore` already exists, an earlier attempt was left
     half-way: run the undo command below first.
   - `NOT restored. The data is safe in ...`: the database that carries the live name is now empty
     or incomplete. **Do not start the backend.** Run the undo command, then choose another dump
     or find the cause, and run the step again.

   **Undo.** This puts the database back exactly as it was before step 3. It removes the new,
   restored (or half-restored) database, so use it only when you want the earlier data back. It
   does nothing unless the kept copy exists:

   ```sh
   docker exec senic-backup sh -c '
     if ! psql -d postgres -Atq -c "SELECT datname FROM pg_database" | grep -qx "${PGDATABASE}_before_restore"; then
       echo "nothing to undo: there is no ${PGDATABASE}_before_restore"; exit 1
     fi
     dropdb --if-exists "$PGDATABASE" \
       && psql -d postgres -q -v ON_ERROR_STOP=1 \
            -c "ALTER DATABASE \"${PGDATABASE}_before_restore\" RENAME TO \"$PGDATABASE\"" \
       && echo "undone: the database is as it was before the restore"'
   ```

   After `undone`, either run step 3 again with another dump, or start the backend again
   (`docker start senic-backend`) to return to service with the data from before.
4. Restore the stored objects, through MinIO's API (only if they were lost):

   ```sh
   docker exec senic-backup-offsite sh -c 'rclone copy "offsite:$BACKUP_S3_BUCKET/$BACKUP_S3_PREFIX/objects" storage: -v'
   ```

5. Restore App_Data (only if it was lost):

   ```sh
   docker exec senic-backup-offsite sh -c 'rclone copy "offsite:$BACKUP_S3_BUCKET/$BACKUP_S3_PREFIX/app-data" /tmp/restore-app-data \
     && tar -C /tmp/restore-app-data -cf - .' | docker cp - senic-backend:/app/App_Data
   ```

6. Only after step 3 printed `database restored`: make sure storage is private, then start the
   backend:

   ```sh
   docker start -a senic-minio-setup
   docker start senic-backend
   ```

7. Check `/api/health`, sign in, open a document with an attachment and a PDF with a logo.
8. The database is as old as the dump, but the off-site files may be newer: a file uploaded after
   the dump has no document that points to it. That is harmless. A document in the dump always
   finds its file, because copied files are never deleted off-site.
9. When you are sure, remove the kept copy:
   `docker exec senic-backup sh -c 'dropdb "${PGDATABASE}_before_restore"'`. Until then the undo
   command of step 3 still works, and a second restore is refused (the kept name is taken).

An older backend cannot run on a newer database if a migration removed something it needs. Restore
a dump together with the release that wrote it (`predeploy-...-<tag>.dump` names the release that
was about to be replaced), then move forward again.

**Rehearse this** on a test server with your own off-site storage before you need it. What was
rehearsed for this release, and what was not, is in section 13.

## 9. Administration access

Without any published port:

```sh
docker exec -it senic-db sh -c 'psql -U "$POSTGRES_USER" -d "$POSTGRES_DB"'
```

When a tool needs a port, add `docker-compose.admin.yml` to the stack (Portainer: an additional
compose path; command line: `-f docker-compose.yml -f docker-compose.admin.yml`). It publishes
PostgreSQL (`DB_PORT`, 5432), the MinIO API (`MINIO_API_PORT`, 9080) and the MinIO console
(`MINIO_CONSOLE_PORT`, 9081) on `127.0.0.1` of the server only. From another machine use an SSH
tunnel, for example `ssh -L 5432:127.0.0.1:5432 <user>@<server>`. Remove the file from the stack
when the work is done.

To inspect or change bucket rules by hand, use the MinIO console through such a tunnel, signed in
with the storage credentials.

Blocks you add to the web proxies later (for example to close a part of `/api/`) must be written
case-insensitive, `location ~* ^/api/<name>(/|$) { return 404; }`: the backend matches paths
without regard to letter case, so a block for one spelling does not cover the others. Keep such a
block narrow, so that it does not close payment callbacks.

## 10. Rolling back

These are three different actions. Decide which one you need.

1. **Switching enforcement off** (`PLATFORM_ENFORCE_ENTITLEMENTS=false`) changes who decides the
   plans. It does not undo a release.
2. **Going back to earlier images.** Set `IMAGE_TAG` to the `sha-...` tag of the release you want
   and redeploy: all three images change together, and a dump is taken first. This works for
   releases built from this one on. Images from before it have no such tag: use the digests from
   section 2, as the security guide describes (its section 6). This release's stack file still
   passes the old connection setting, so an earlier backend image can start with it, provided the
   database password contains no `;`. This release has no migration, so the release before it runs
   on the same database. For any other pair of releases, check the migrations between them first.
   Never roll back by redeploying `latest`: that starts the newest images again.
3. **Restoring the database** (section 8) loses the data entered since the dump. Owner's approval.

**Do not go back to the previous stack file.** It publishes the database and storage ports on
every interface again, and its setup job sets the attachments bucket to public read at every
deployment. If you must, close the ports at the firewall first, and deploy this release's file
again as soon as you can: its setup job makes the buckets private again.

If the proxy stopped reaching the backend after the deployment, that is the `BACKEND_BIND` case of
section 3: set the variable and redeploy. No rollback is needed.

Never use `docker compose down -v`: it deletes the data volumes and the backup volume.

## 11. The repository

- `stack.env`, the editor history folder (`.history/`) and the build output (`bin/`, `obj/`) are
  no longer tracked. `.gitignore` covers them and copies of an environment file under another
  name (`stack.env.local`, `prod.env`, ...), the images are built without them
  (`backend/.dockerignore` and the two frontends' `.dockerignore`), and CI fails if such a file is
  tracked again (`node ops/check-tracked-files.mjs`). That check runs after a push. In a public
  repository a pushed file is already published, so it is a second line: do not keep a filled-in
  environment file inside the repository folder at all.
- The backend's settings files (`appsettings*.json`) no longer hold a notification key pair
  (section 4, step 4). The same check fails when one of them holds a value for a key, secret or
  password; it prints the file and the key's name, never the value.
- **Before anyone pulls this change**, in every existing clone (also a clone on a server):
  1. Copy a local `stack.env` to a place **outside the repository folder**. Git removes an
     unchanged tracked file from the working folder when the commit that untracks it is pulled.
  2. If the backend was ever built in that clone, the build has changed tracked `bin/` and `obj/`
     files, and Git then stops the pull with "Your local changes to the following files would be
     overwritten by merge". The same happens when the local `stack.env` was edited. Nothing is
     deleted in that case; the pull simply does not happen. Discard the build output changes
     only, and the edited `stack.env` (after step 1):

     ```sh
     git restore -- 'backend/src/*/bin/*' 'backend/src/*/obj/*' stack.env
     ```

     (`git status --short` shows what else is changed. With an older Git, use `git checkout --`
     and the same paths.) **Do not use `git reset --hard` or `git checkout .` to get past the
     message**: they also discard every other change that is not committed.
  3. Pull, then build again. The build output comes back as untracked, ignored files.
  4. Keep the saved `stack.env` outside the repository. Nothing reads it from the repository
     folder (section 4); pass it to a local Compose run with `--env-file <path>`.
- **History was not rewritten.** Every value those files ever held is still in the repository's
  history, in clones and forks, and in the layers of images published earlier. Section 4 is what
  makes them useless. Rewriting history and deleting old packages are separate decisions for the
  owner (section 12), to be taken only after the values are changed, this release is running, and
  the rollback images to keep have been chosen.
- Four files in `docs/Example document/` may be real customer documents. They were not opened,
  moved or changed. Someone allowed to handle customer data should review them:
  - `docs/Example document/CAH-ซ่อมคอม All-in-one-03-06-2026.pdf`
  - `docs/Example document/CAH-ซ่อมคอม All-in-one-03-06-2026.xls`
  - `docs/Example document/ใบเสนอราคาแก้ไขคอมพิวเตอร์-30-05-2026.pdf`
  - `docs/Example document/ใบเสนอราคาแก้ไขคอมพิวเตอร์-30-05-2026.xlsx`

## 12. Still open

Decisions for the owner:

- Which stack and data volumes are live, how the stack gets its file, and whether the last CI
  deployments reached it (section 2, step 1; section 5).
- Whether the database, storage or backend ports were reachable from outside, and what follows if
  the storage port was.
- The off-site storage, how long copies are kept, how much data loss is acceptable, and how fast a
  restore must be. Until an off-site destination is set, uploaded files have no backup.
- Whether to pin `IMAGE_TAG` to an exact release and deploy through Portainer's API. The webhook
  cannot choose a tag: it redeploys what the stack is set to.
- Review of the four documents in section 11, and what to do with them.
- Rewriting the repository's history and deleting old published images. Both cannot be undone.

Not changed by this release:

- An unusable `JWT_SECRET` (shorter than 32 bytes, or a known value) still starts the backend with
  a random key and a `crit:` log line, as the security release made it. The stack file now refuses
  only a missing or empty value.
- The notification key pairs that were in `appsettings*.json` are gone from the files, but
  remain in the repository's history and in the backend images published before this release.
  They stay usable by others until the pair is replaced (section 4, step 4).
- `appsettings.Development.json` and `appsettings.Production.json` still hold a database
  connection text with a default password, and the Development file names a host on a private
  network. The stack file overrides both. Do not run the backend in Development against a
  database you do not own.
- The backend's own address inside Docker still changes when its container is recreated. The web
  proxies now follow it. No fixed addresses or subnets were introduced, so no existing network
  has to be recreated.
- The default host port of the backend is still 8080, the same as another Senic product's web
  port. On one server, give one of them another port (section 3).
- The server's own Docker log settings were not looked at (section 7, step 6).
- No alerting is included (section 8).

## 13. What was rehearsed

On a development machine (Docker Desktop), with images built from an export of the repository that
contains only what Git would commit, a private project name, non-default ports, and throwaway
random values. Everything was removed afterwards.

Rehearsed, with the result seen:

- The three images build without any untracked or ignored file.
- The whole stack starts and is healthy with a database password that contains `;`, `=`, quotes,
  spaces, `#`, `%` and braces. `/health` and `/api/health` return the build in `X-App-Version`.
- From the host: the two web ports answer on every address; the backend port answers on
  `127.0.0.1` and is refused on the machine's network address; the database, storage and
  integration ports are refused on both. With the administration file, its three ports answer on
  `127.0.0.1` and are refused on the network address.
- Storage: both application buckets and others are private after the setup job. Rules set earlier
  as "download" on a bucket, on a folder, as "public", and as a hand-written rule for one file are
  all removed; requests without credentials get 403. The first version of the job did not remove
  the folder rule, failed with an error and stopped the deployment, as designed; it was corrected.
- Both web proxies return 502 while the backend is stopped, and 200 again within about four
  seconds after it comes back on another address, without being restarted. `/internal`,
  `/Internal/...` and `/INTERNAL` return 404 on both.
- A deployment with a `DB_PASSWORD` that the database does not have: the dump fails, the
  deployment fails, the backend is left stopped (section 6, step 4), and deploying again with the
  right value brings it back.
- Changing the database password in the database first and the variable second: healthy
  afterwards; the old password is refused over the network. (Done with `ALTER ROLE`; the
  interactive `\password` of section 4 was not typed.)
- Changing both storage variables and `JWT_SECRET` in one redeploy: healthy; the old storage
  credentials are refused; the stored file is still there.
- Dumps: before every deployment, named with the tag; only the newest five kept; a scheduled dump
  older than 14 days deleted after the next successful one; no second dump within the interval;
  the on-demand command.
- Off-site copy to a second, separate MinIO: dumps, App_Data and both buckets arrive.
- Loss of every volume, a new empty stack, then the restore of section 8 from the off-site copy:
  database (with the last change before the loss), stored objects and App_Data all back; healthy;
  storage private.
- The restore and undo commands of section 8, run as printed, against a throwaway database:
  with `FILE` not set, empty, naming a missing file, or naming a file that is not a dump, and
  with a session still connected, the command refuses and the database is untouched; a dump
  that is cut short fails half-way, the message names the kept copy, a second attempt is refused,
  and the undo command brings every row back; a good dump restores, the undo of a finished
  restore brings the newer data back, and the undo command refuses when there is nothing to undo.
- The pull steps of section 11 in a throwaway repository: with changed build output and an
  edited `stack.env` the pull stops and deletes nothing; after the `git restore` command the pull
  succeeds, and other uncommitted work is kept.
- The deploy step of CI against a local stand-in: an answer that comes late is waited for; no
  answer in time, a closed connection, and a 502 or 504 are reported as an unknown outcome, and
  the health address then decides.
- The local setup of `README.md` (a PostgreSQL and a MinIO started with `docker run`, the backend
  started with the environment variables): healthy, no storage warning; without the two storage
  values it starts with one warning, and `/health` still answers 200.
- The manual dump and volume copy of section 2, and restoring that dump into an empty database.
- A redeploy with another `IMAGE_TAG` recreates all three applications and takes a dump first.

Not rehearsed:

- Anything on the live server, in Portainer, or through a real reverse proxy. Which case of
  section 3 applies there is not known.
- Port checks from a second machine (only from the host itself, on two of its addresses).
- An earlier backend image with this release's stack file (section 10, point 2). The tests check
  that the setting it needs is present, and the stack was started once more with that setting
  in the file, but not with an old image.
- The CI workflow itself. Its deploy step was tested against a local stand-in for Portainer and
  for the health address; the image build and push steps were not run. How long Portainer takes
  to answer its webhook, and whether a redeploy continues when the connection closes first, are
  not known.
- A real S3 provider, and deleting old off-site dumps after `BACKUP_OFFSITE_KEEP_DAYS`.
- A server reboot, and a restart of the Docker service.
- Large databases and buckets: timings are unknown.

## 14. Development

`docker-compose.yml` is the production stack: it has no build steps and needs the shared network.
For a local run of the backend, start a PostgreSQL and a MinIO of your own and set
`ConnectionStrings__DefaultConnection` (or the `Database__*` parts), `Minio__AccessKey` and
`Minio__SecretKey` as environment variables: `README.md`, "Local Development", has the commands.
The project does not use .NET user secrets. With no connection setting at all the backend tries
`localhost` without a password; without the two storage values it starts, logs one warning, and
file storage does not work.

Checks added by this release, all without contacting anything outside the machine:

```sh
node ops/check-tracked-files.mjs     # no local-only file is tracked; no settings file holds a key or password
node --test "ops/*.test.mjs"         # the stack file as Compose reads it (needs the docker CLI), the deploy step, this guide's pointers
```
