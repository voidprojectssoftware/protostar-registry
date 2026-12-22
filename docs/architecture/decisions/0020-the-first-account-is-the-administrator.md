# 0020. The first account on a registry is its administrator

- **Status:** Accepted 2026-12-22
- **Date:** 2026-12-22
- **Issue:** registry#321, part of epic registry#320. Supersedes part of ADR 0017 section 3 and one rejected option of ADR 0017, named below.

## Context

ADR 0017 made a new registry's first administrator through an invite the operator makes on the server (`create-invite --admin`), and
rejected the alternative: "*The first person to sign in becomes the administrator.* Whoever finds the address first owns it." Its section 3
says "Whoever reaches a new registry first sees the ordinary sign-in page and can do nothing with it."

That keeps a registry safe in the minutes after it is deployed, at the cost of a shell on the server before anyone can use it. The owner
wants the protostar CLI to be the front end for the registry, setting up included (epic registry#320). The owner's decision, 2026-12-22,
verbatim:

> "Lets implement the protostar CLI layer and registry change necessary to make it where you can manage the registry from the protostar CLI.
> The CLI is the front end for this tool. When a registry is first setup, we should be able to setup the admin user and such from the CLI.
> Lets make it where by default it accepts whoever is the first to register with protostar. When I connect to the registry for the first
> time, if I am the first user, I become the admin."

## Decision

**While a registry has no account, the first account made is an administrator's, and needs no invite.** Any provider makes it: GitHub,
a passkey or a password. `GitHub__Registration=invite` does not stop it. Every account after the first follows the registration settings as
before. A first account made with an invite is an administrator's too, whatever the invite says.

**On by default.** `SignIn__FirstAccountIsAdministrator=false` turns it off, and the registry then behaves exactly as before: the first
account is an ordinary one, and `create-invite --admin` and `make-admin` make administrators. The hosted registry, and anyone who wants
invite-only from the first minute, sets it.

**One account wins a race.** Every save that makes an account takes one transaction-level advisory lock (`pg_advisory_xact_lock`), asks
whether the registry has an account, and saves, in one transaction. So of two first accounts made at the same moment, on any instances, one
is the administrator. The other is refused, as joining needs an invite now, or joins as an ordinary account where anyone may join. The lock
is taken only while the setting is on. Making an account is rare, so a lock every one of them waits for costs nothing anyone notices.

**Never at startup.** Whether the registry has an account is asked when an account is made, and when the sign-in or join page is shown,
never at start: `Startup__Checks=first-use` promises a start without a database connection. The startup log says, at every start, that the
first account to join becomes the administrator.

**The pages.** While the registry has no account, the sign-in page says so and links to `/join`, whose page makes the first account with
any provider, with no code. A registry with GitHub alone sends the CLI straight to GitHub, and the account is made on the way back.

**With `SignIn__Key`**, a request that carries nothing the registry made looks nothing up (ADR 0017 section 8). A passkey or password join
without an invite would be such a request, so there the pages ask for an invite as before, and only a GitHub sign-in, which GitHub's
answer proves, makes the first account without one. The startup log says so. An operator who wants a passkey registry with a key makes the
first account with `create-invite --admin`.

**The client is told.** `/connect/userinfo` answers `is_administrator`, `true` or `false`, which the CLI's sign-in already reads, so
`protostar auth login` can say "you are the administrator". The capability `userinfo-administrator` names it.

## What this supersedes in ADR 0017

- Section 3, "**The first account** is an administrator's invite, obtained in one of two ways": now only with
  `SignIn__FirstAccountIsAdministrator=false`, or with `SignIn__Key` and no GitHub. By default the first account needs no invite.
- Section 3, "Whoever reaches a new registry first sees the ordinary sign-in page and can do nothing with it": by default, they make the
  first account and are its administrator.
- Options considered, "*The first person to sign in becomes the administrator.* ... Rejected": now chosen, by the owner, as the default.

ADR 0017's setup link in the log (`SignIn__SetupLinkInLog`) was never built; the log names `create-invite --admin` instead, which still works.
Nothing else in ADR 0017 changes. The invite rules, recovery and the sign-in key stand as written there.

## Consequences

- **The accepted risk.** On a registry the internet can reach, whoever signs in first after it is deployed is its administrator. An
  administrator can invite people and nothing else: no access to anyone's data or sign-in. But a stranger who got there first holds the
  registry's invites, and the operator would have to start over (or run `make-admin` and remove the stranger's account by hand). The owner
  saw this and accepted it: the operator connects right after deploying, and the docs say so. `false` closes it.
- An upgraded registry already has accounts, so nothing changes for it: its first account was made long ago, and is not made an
  administrator now.
- Every save that makes an account is a transaction with a lock, where it was a plain save. Account creation is rare.
- The sign-in and join pages ask the database one cheap question (`EXISTS` on `Users`) while the setting is on and the registry has no key.

## Options considered

- *Make the first administrator from the CLI with a setup code the operator copies from the log.* Still needs a shell on the server, which
  is what the owner asked to do without. Rejected.
- *Serializable isolation instead of a lock.* Also correct, but the loser gets a serialization failure and has to retry, and every path that
  makes an account would need the retry. Rejected for a lock the loser simply waits on.
- *Check for accounts at startup and open registration for the first one.* Breaks `Startup__Checks=first-use`, and two instances would each
  decide alone. Rejected.
- *Off by default.* Safer on the internet, but the owner chose the default. Rejected.

## Verified

- `FirstAccount.feature`, on PostgreSQL: the first GitHub, passkey and password accounts from the CLI's sign-in are administrators; 8 people
  signing in at once on two instances, with the `Users` table held until all of them wait to save, make exactly one administrator; with the
  setting off nothing changes and `create-invite --admin` works; with a sign-in key the join page asks for an invite and GitHub makes the
  first account. Every other feature runs with the setting off.
