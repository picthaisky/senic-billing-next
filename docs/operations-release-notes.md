# Operations release: operator guide (moved)

The operator guide is now **`deploy/README.md`** (Thai). It covers creating the Portainer stack,
the variables, the GitHub settings, the automatic deploy, backups, restore, rollback and the
rules for migrations.

If the Portainer stack still uses `docker-compose.yml` at the root of the repository, follow the
section **"ย้ายจากรูปแบบเดิม (ทำครั้งเดียว)"** of `deploy/README.md` before the next merge to `main`.
Until then the deploy job refuses to redeploy the stack, and nothing is changed.

Where things went:

| Before | Now |
| --- | --- |
| `docker-compose.yml`, `docker-compose.admin.yml`, `stack.env.example` | `deploy/` (same names) |
| `ops/deploy.mjs` | `deploy/portainer.mjs` (`create`, `preflight`, `deploy`, `wait-healthy`) |
| `ops/*.test.mjs`, `ops/contract-check.*`, `ops/check-tracked-files.mjs` | `deploy/` (same names, except `deploy.test.mjs` is now `portainer.test.mjs`) |
| `.github/workflows/ci-cd.yml` | `.github/workflows/ci.yml`, `deploy.yml`, `portainer-stack.yml` |
| This guide | `deploy/README.md` |

The previous text of this guide is kept in history:

```bash
git show cd9688d:docs/operations-release-notes.md
```
