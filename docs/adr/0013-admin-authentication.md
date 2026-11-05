# ADR-0013: Admin authentication: local accounts in the existing Postgres, optional SSO

- Status: Proposed
- Date: 2026-11-05

## Context
Admins should be able to sign in with a username and password, with no external identity provider required. Their accounts must be stored safely and kept apart from shopper data. Company single sign-on may be wanted later.

## Decision
- Use **ASP.NET Core Identity** (built into .NET, MIT) for local accounts:
  - passwords hashed with PBKDF2;
  - lockout after repeated failed attempts;
  - optional two-factor sign-in with an authenticator app (TOTP);
  - password policy set by configuration.
- **Storage: the existing Memorith PostgreSQL, not a new database server.**
  - Accounts go in a separate schema, `admin_identity`, with its own EF Core `DbContext` and migrations.
  - That schema has its own DB role. The API and worker roles can't read it.
  - The schema can move to its own database on the same server by changing only the connection string.
- The **first admin** is created with a CLI command (`Memorith.Admin seed-admin`) or an AppHost parameter, never with a hard-coded default password.
- **Roles:** `Viewer` (PII masked), `Editor`, `PrivacyOfficer` (erasure and export), `Admin`.
- **Optional SSO:** OpenID Connect sign-in through an external provider (Entra ID, Keycloak, Okta), switched on by configuration, with roles mapped from claims. Local accounts can stay enabled for break-glass access.
- **Accountability:** every access to a real guest's data is written to `admin_access_log`.

## Consequences
- No extra infrastructure; backups and encryption at rest are shared with the rest of Memorith.
- Password resets need an email sender (an SMTP setting) or an admin-initiated reset. Both will be supported.
- If the organization requires central identity, switching to SSO is a configuration change.
