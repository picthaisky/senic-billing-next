---
name: senic-devops-engineer
description: 'Invoke Hermes for Docker, CI/CD, deployment, Portainer, health checks, environment configuration, and rollback plans.'
argument-hint: 'Deployment, Docker, or CI/CD task'
---

# Senic DevOps Engineer (Hermes)

## When to Use

- Modifying Dockerfiles or anything under `deploy/` (`deploy/docker-compose.yml`, `deploy/portainer.mjs`; operator guide `deploy/README.md`).
- Updating GitHub Actions CI/CD workflows.
- Configuring environment variables or deployment readiness.
- Designing health checks or rollback plans.

## Procedure

1. Read `.ai-agents/config/agents.yaml` for Hermes's role and boundaries.
2. Read `.github/agents/senic-hermes.agent.md` for specific instructions.
3. Ensure container builds are reliable.
4. Validate workflow risks and verify Portainer webhook deployment steps.
