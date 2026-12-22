# 0017. Sign-in providers are configurable, with a built-in sign-in by default

- **Status:** Proposed
- **Date:** 2026-12-21
- **Issue:** registry#92. Extends ADR 0015 (the hosted registry); touches ADR 0006 (access tokens) and ADR 0007 (MCP sign-in).

## Context

A registry outside Development offers GitHub and nothing else, so nobody can self-host without making a GitHub OAuth app.
Anyone with a GitHub account who reaches a registry gets an account on it.

Decided by the owner, not reopened here: which providers a registry offers is configurable. There is a built-in sign-in by
default, so a self-hosted registry needs no GitHub app. The hosted registry (`registry.voidprojects.ai`, ADR 0015) is
invite-only, passkeys first and GitHub second, and starts empty. One registry serves several users.

### What we measured

On 2026-12-21, with .NET 10.0.16 and Chrome 152, using throwaway code that is not in the repo.

**Where a passkey works.** The home server guide has people use `https://192.168.1.50:7443` with a certificate they made.
No passkey can ever work there:

| Address | Chrome's answer to creating a passkey |
|---|---|
| `http://192.168.0.60` | The API is missing: not a secure context |
| `http://127.0.0.1`, `https://127.0.0.1` | `SecurityError: This is an invalid domain.` An IP address cannot own a passkey |
| `https://reg.test`, certificate not trusted, warning clicked through | `NotAllowedError: WebAuthn is not supported on sites with TLS certificate errors.` |
| `http://localhost`, or an `https` name with an accepted certificate | Works |

Plain HTTP to another machine is not a case to solve: a production registry refuses it, and so does the CLI.

**What an anonymous visitor makes the database do.** The API ran as on Lambda (`Production`, `PublicOrigin`,
`Pooling=false`, `Database:Migrate=validate`) against Postgres 18.6, counting connections. Any connection, even a refused
one, resumes a paused Aurora, which then stays awake for at least five minutes.

| Anonymous request | Connections |
|---|---|
| The first request to a new instance, whatever it asks for | 6 (startup checks, Data Protection keys, client seeding) |
| `/connect/authorize` for the CLI's client | 1 |
| Any page with a made-up sign-in cookie | 1 (the unknown key id reloads the key ring) |
| `/connect/token` with a made-up refresh token | 2 |
| Any API call with a made-up `protostar_pat_` token | 1 |
| `/health` | 1 |
| `/login`, `/v1/meta`, discovery, `/mcp` without a token, a junk bearer token | 0 |

So the registry can be kept awake today, before any new sign-in exists. One request every five minutes is enough. It costs
between about $44 a month (0.5 ACU) and $175 (the 2 ACU ceiling) at ADR 0015's prices.

## Decision

### 1. Three providers, one ordered setting

`SignIn__Providers` lists what the registry offers, in the order the page shows it: `passkey`, `password`, `github`.

| `SignIn__Providers` | `GitHub__ClientId` | What the registry offers |
|---|---|---|
| unset | set | **GitHub only, exactly as today** |
| unset | unset | The built-in sign-in: `passkey` where the address allows it, otherwise `password` |
| set | | What it lists |

- **`passkey` needs a fixed address:** `PublicOrigin` or `OpenIddict__Issuer` set to `https` with a host name, not an IP
  address. That host is the passkeys' domain (RP ID). Listing `passkey` without it, or `github` without its client id and
  secret, stops startup with a message naming the setting.
- **Changing the host name later disables every passkey.** People then get in with a recovery code. The docs say so where the
  name is chosen.
- `GitHub__Registration` is `open` (any GitHub account may join) or `invite`. Unset, it is `open` when `SignIn__Providers`
  is unset too, which is today's behaviour, and `invite` otherwise. Built-in accounts always need an invite.
- One log line at startup names the providers and who may join.
- Development keeps its `dev` provider on top of these.

The hosted registry sets `SignIn__Providers=passkey,github` and `GitHub__Registration=invite`.

### 2. Without passkeys: a password the registry makes

Where a passkey cannot work, a person signs in with a password that the registry generates (128 random bits, shown once,
meant for a password manager). Nobody chooses one.

- **Nothing can be guessed, so nothing needs limiting.** No lockout, no failure counter, no slow hash. The registry stores
  a SHA-256 and looks the password up by it, as it does for access tokens (ADR 0006).
- There is no user name to try, so no way to find out who has an account, and nobody to lock out.
- **Cost:** it cannot be memorised, and it is tedious to type on a phone. People sign in once per machine, so this is rare.
- It is a plain form and works without JavaScript.

**As built (registry#298).** What this section left open was decided as follows.

- **The default by address.** With `SignIn__Providers` and `GitHub__ClientId` both unset, the registry offers `passkey` when
  `PublicOrigin` (else `OpenIddict__Issuer`) is https with a host name, or is `localhost`, and `password` otherwise: no address, an IP
  address, or plain http. (Since [ADR 0019](./0019-a-registry-on-your-own-server-is-a-compose-file.md), an https name that only a private network
  knows, such as `registry.lan`, offers both.) It never offers the other one by default, and answers the other one's addresses with 404. Listing both
  (`passkey,password`) is allowed, for a registry that wants a password beside passkeys; listing `password` needs no address at all. A production registry still refuses OAuth requests over plain http, so in practice the password is
  for a registry at an https IP address.
  A Development registry with neither setting stays as before (GitHub, open, beside the dev sign-in), so a local run and
  the upgrade test sign in as `dev` without an invite; it offers a password when `SignIn__Providers` lists one.
- **The format.** 16 random bytes in Crockford base32 (26 characters), shown in groups of four. With `SignIn__Key` a tag of 5 bytes
  (`ProofKind.Password`, 8 characters) follows, so a made-up password is refused by `ProofTags.Proves` before any connection opens
  (section 8). The tag is checked in constant time, both keys are tried, and a password made before a key was set still works after it
  is removed (the length says whether one is there). Case, spaces and dashes do not matter.
- **No salt.** A salt stops a table of hashes made in advance from matching many accounts' chosen passwords at once. Nobody can
  make such a table for 2^128 random values, so a per-user salt adds nothing, and without one the password is found by its hash in one
  indexed query, as access tokens are (ADR 0006). The hash is plain SHA-256 of the password in capitals without dashes, its tag included. The
  lookup is an equality match on a unique index; a second comparison of the hash in code was not added, because what an attacker
  times is a B-tree search over values they cannot choose.
- **One per account.** `Passwords` has a unique `UserId`. Making a new one replaces the hash in place through `AccountWaysIn`, which
  bumps `WaysInVersion`, so the old password stops working with the same save and two browsers cannot both replace it. A password
  counts as a way in: the last passkey of an account with a password can be removed.
- **Joining.** `/join` offers "a password", then the same name page as a passkey, then `AccountService.JoinWithPasswordAsync`, which
  shares one save with the passkey join (account, way in, eight recovery codes, the invite used). The browser is not signed in yet:
  the page that shows the password once (with the recovery codes) is itself a sign-in form, filled in with the new password. Pressing
  its button signs in through `/login/password`, which is what makes a password manager offer to save it.
- **Password managers.** The sign-in form has one field, `type="password"`, `autocomplete="current-password"`, and no user name.
  The page that shows a new password also carries a hidden `autocomplete="username"` field with the account's name and the password
  in an `autocomplete="new-password"` field, because Chrome and Safari save a credential from a form only when they can pair it with a
  user name. The name in that hidden field is never read by the registry.
- **Recovery.** A recovery code or link signs in to `/account`, which on a password registry says to make a new password there. It
  needs a sign-in less than ten minutes old, as every change on that page does. Administrators still cannot reset another person;
  `create-recovery-link` is the operator's.
- **Not in any record.** The form field and the value object are the only places the password is held. `GeneratedPassword.ToString()`
  does not return it, the logs name the account id and the refusal, and the spans carry `protostar.resource.kind=password`. The
  acceptance test `Passwords.feature` reads every log record, console line, exported span and request address for it.

### 3. Accounts are made with an invite, and the first account is an invite too

An invite is a random code (128 bits). It works once, can be revoked until it is used, and is stored as a hash. It
may be for an administrator, who can invite others.

- **Delivery:** a link the inviter sends however they like: `https://<registry>/join#<code>`. A browser does not send the part after `#`,
  so the code stays out of access logs, and a chat app that previews the link uses nothing up. Without
  JavaScript the person pastes the code into the page.
- **Expiry:** 7 days when made on the page, 24 hours when made by an operator command.
- **Use:** the account and the used mark are saved in one transaction, so two people cannot use one invite.
- **A GitHub sign-in without an invite is refused** when registration is `invite`. The page names the GitHub account, says
  no account was made, and stores nothing. With an invite, the code travels in the GitHub sign-in's sealed state. Someone
  who already has an account never needs one.

**The first account** is an administrator's invite, obtained in one of two ways:

- **Self-hosted:** when a registry with a built-in provider starts with no accounts, it prints a setup link to the
  container's log. Each start replaces it. It goes to the console only, never through the logger, so it is not exported
  with telemetry. `SignIn__SetupLinkInLog=false` turns it off.
- **Lambda:** `scripts/run-job.sh <tag> create-invite --admin`, with `SignIn__SetupLinkInLog=false` on the function. The link
  is printed in the task's log, which CloudWatch keeps for 30 days. The code is dead once used, or after 24 hours. Run it
  from an operator's terminal, not from a CI workflow, whose log more people can read.

Whoever reaches a new registry first sees the ordinary sign-in page and can do nothing with it.

**Until there is a built-in provider** (registry#282), a registry with `GitHub__Registration=invite` prints no setup link. Its log
names `create-invite --admin` at every start instead. Somebody chose that setting, so they have a shell and a GitHub app, and printing a
link would write an invite to the database at each start and leave it in the container's log unasked. It would also need a look at the
accounts, and `Startup__Checks=first-use` promises a start without a database connection, so the line is there whether or not
accounts exist. The link in the log comes with the built-in sign-in, whose owner may have chosen nothing.

Decided while building it (registry#282):

- **The code** is 130 random bits in Crockford's base32, and with `SignIn__Key` an 80-bit tag. The page also takes the whole link.
- **An invite is checked twice:** when it is given, so that a dead one is refused before GitHub, and in the save that makes the account. Its used
  and revoked marks are concurrency tokens there, so the invite and the account need no lock.
- **An invite that does not work makes no account,** also on a registry with open registration. Whoever brought it expected what it gives, which may be an
  administrator's account.
- **Someone who has an account and brings an invite** is signed in and does not use it up, nor become an administrator by it.
- **"Try again" after a failed GitHub sign-in** keeps the invite, in a form. Not when the callback's address is opened by
  another browser, or a second time: that address is in access logs, and its sealed state would otherwise be the invite for whoever reads them. The
  page then asks for the invite again.
- **Every administrator sees and can revoke every invite,** with who made it and who joined with it, for 30 days after it was made.
- **`create-invite` without a configured address** (`--url`, `PublicOrigin` or `OpenIddict__Issuer`) prints the code alone.
- **`make-admin` takes a name or an id,** and refuses a name two accounts have. There is no command to take it back yet.

Only administrators invite. Accounts from before the upgrade are not administrators; `make-admin <account>` changes that.
An administrator cannot read other people's data and cannot reset their sign-in.

### 4. Getting back in, without email

| Situation | Way back |
|---|---|
| Lost one of several passkeys | Use another. An account can have up to 20, each with a name and last use |
| Lost all of them, or the password | A recovery code. Eight are shown when the account is made; each works once, and signs in to a page that asks for a new passkey or password |
| Lost the codes too | The operator runs `create-recovery-link <account>`: one use, 24 hours |
| GitHub-only account | GitHub's own recovery, or the operator |

- Signing in with a recovery code or link does not remove the old passkeys, because the person may only have forgotten a
  device. The page shows them, with a button that removes them.
- `--sign-out-everywhere` on the command also ends every browser session, client sign-in and access token of the account.
  It is for a stolen device.
- To make ending browser sessions possible, an account records the time before which its sign-in cookies no longer count.
- **Cost:** whoever runs the server can get into any account. They already hold the database, so this adds nothing.

**As built (registry#285).** What this section left open was decided as follows.

- **A code** is 100 random bits in Crockford's base32, shown in groups of four, and read with or without the dashes, in any case, or as a
  whole link. With `SignIn__Key` it ends in a 40-bit tag (`ProofKind.Recovery`), so a made-up code is refused without a query. Only its
  SHA-256 hash is stored, in `RecoveryCodes`, which holds an operator's links too (`Kind = Link`, with an expiry).
- **Once means once.** Using a code sets its `UsedAt`, a concurrency token, so of several requests with one code exactly one signs in and
  the others are told it was used. A new set deletes the old one, and a new link the older link, in the save that stores them.
- **Codes are not a way in** for the rule that the last way in stays: the ways in are the passkeys and GitHub. Every change to them saves
  a new `User.WaysInVersion`, a concurrency token, so two tabs that each remove one of the last two passkeys cannot both succeed.
- **The ten minutes** count from a claim the cookie gets when the browser signs in, not from the cookie's issue time, which sliding renewal
  moves. A cookie without it, such as one from registry#284, is never recent: it shows the page and changes nothing.
- **Remove every other passkey** keeps the one the browser signed in with and any made since that sign-in, so after a recovery code it
  leaves only the new passkey.
- **The recovery form is tied to its browser** with a random value in a `__Host-`, `SameSite=Strict` cookie and in the form, so another
  site cannot sign a visitor in to an account of its choosing. Antiforgery tokens need a sign-in, which this form is for.
- **Ending browser sessions:** `User.SessionsEndedAt` is checked in the queries that already read the account a cookie names, so it
  costs no query, and a request without a cookie opens no connection.
- **Ending client sign-ins:** the account's OpenIddict authorizations and tokens are revoked, and its access tokens. A JWT access token
  is valid until it expires unless something is looked up, so on a registry that offers recovery the HTTP API looks up the token's
  authorization on every request, as `/mcp` already did. **Cost:** one query per API request with a client's token on such a registry.
- **During a deploy,** an instance of the release before does not check either, so the docs say to run the command once the deploy
  has finished.
- **GitHub-only accounts** see on `/account` that recovery is GitHub's or the operator's. Adding a passkey there is allowed, after a
  recent sign-in; the account then has two ways in. Linking GitHub to a passkey account is left to a later story.
- **The seam for a password** (section 2) is `AuthProviders.OffersRecovery`, true when passkeys or a password are offered
  (registry#298).

### 5. One account, several ways in

- **The account is `User`, and its id never changes.** `GitHubId` becomes optional and a `GitHubLogin` column is added.
  Passkeys, one-time codes and passwords get their own tables. A table of external identities is left until there is a second external
  provider.
- **The sign-in cookie carries the registry's own user id.** A cookie from before the upgrade, which carries the GitHub id,
  keeps working. A GitHub sign-in's cookie keeps the GitHub id where it was and gets the registry's id beside it: the release
  before reads that place as a GitHub id, so during a deploy it would make a second account from anything else put there.
- **Linking happens only while signed in,** on `/account`, after signing in again if the last sign-in is over ten minutes
  old. The registry never links by matching a name or an email.
- A GitHub account that already belongs to another registry account is refused. Accounts are never merged. The last way in
  cannot be removed.
- **Existing registries need no step.** With their settings unchanged they behave as today: same ids, same data, same direct
  redirect to GitHub, same open registration. To add passkeys they set `SignIn__Providers=passkey,github`. That also makes
  new GitHub accounts need an invite, unless they set `GitHub__Registration=open`.
- GitHub keeps refreshing the name of an account it made. It does not rename an account whose owner chose a name.
- A passkey account has no GitHub id. Its cookie never carries the account id where the release before reads a GitHub id (registry#284).

### 6. The CLI and claude.ai need no change

Both open `/connect/authorize` in a browser and wait for a redirect. All of this happens on the registry's pages in
between.

- **GitHub only:** straight to GitHub, as today, with no page.
- **Passkey only:** a page with one button, because browsers want a click before a passkey prompt. Under it, links for a
  recovery code and an invite.
- **Password only:** the form itself.
- **Several:** one button for each, in the configured order. The page stays `/login`.
- `--provider github` goes straight to GitHub. A provider the registry does not offer shows the page, as today.
- **The page never appears twice in one sign-in.** `protostar auth login` and `setup` make a second authorize request for `/mcp` and wait only
  30 seconds for it, so a browser that is signed in must pass straight through.
- `preferred_username` is always sent. `github_login` is sent only for accounts with GitHub; the CLI reads
  `preferred_username` first.
- claude.ai's connector gets the same pages, then the consent page as now.

### 7. The passkey code is ASP.NET Core Identity's, without the rest of Identity

We use `IPasskeyHandler<TUser>`, new in .NET 10 and in the shared framework, so there is no new package. We do not use
`SignInManager`, Identity's cookies or its tables.

It makes the options and verifies the results. It needs a `UserManager` over a store that implements
`IUserPasskeyStore<User>`, which we write against our own tables. It returns its state as a string and leaves keeping it
to the caller. It does **not** protect that string: Microsoft's documentation warns that whoever alters it can attach their
passkey to another account.

We seal the state with Data Protection into a cookie that lasts five minutes (`HttpOnly`, `Secure`, `SameSite=Strict`)
and clear it when the answer arrives. No state is kept on the server, so any instance can finish what another began. The
experiment began a sign-in on one instance and finished it on the other. **Cost:** someone who could copy both the cookie and the signed answer
could replay them for up to five minutes. Identity's own cookie has the same limit.

Passkeys are discoverable (`residentKey: required`) and need user verification. Attestation is not checked: any
authenticator is accepted.

**As built (registry#284).** What this section left open was decided as follows.

- **A ceremony is single use, not only short.** The cost above is closed: a passkey keeps the time the last ceremony that used it
  began, and a ceremony that began at or before that time is refused, in the same save (a concurrency token), so a copied cookie and
  answer sign nobody in a second time. A join's state, sent again, meets its used invite or its known credential id.
- **The state is bound to its purpose.** The join and the sign-in each have their own cookie (`__Host-` prefixed) and their own Data
  Protection purpose, so one never opens as the other. The time it began is sealed in it and checked on the server, not only by the
  cookie's age; the browser's prompt gives up after 4 minutes, before the state does.
- **The origin is checked exactly:** the client data must name `PublicOrigin`'s origin, say it was not in another site's frame,
  and have no top origin. The RP ID is set (`ServerDomain`), never taken from the request.
- **Joining is three pages:** the invite (the join page, as for GitHub), then a name, then one button that makes the passkey. The
  account's id is chosen when the passkey's options are made and sealed into the state as its user handle: 16 bytes of the id, and with
  `SignIn__Key` a 16-byte tag (`ProofKind.PasskeyHandle`). The account, its passkey and the invite's used mark are one save.
- **A name** is 1 to 39 letters A to Z and digits, with a single `-`, `.` or `_` between them, and is not a Guid. ASCII only, so no
  letter from another script can look like someone else's name. It keeps its case for showing and is unique without it: a unique
  column for chosen names, and a check against the GitHub names the registry has seen. A GitHub account that joins later with the same
  name is not refused (GitHub owns those names); `make-admin` then lists both and takes an id.
- **What is stored:** the credential id (unique), the public key, the counter, the transports, whether it may be and is backed up,
  when it was made and last used. Not the attestation object or the client data.
- **The counter:** the handler refuses an answer whose counter did not go up when either count is not zero, which can mean a
  copied authenticator. A synced passkey that always answers 0 is accepted.
- **The handler swallows exceptions** and reports them as a failed verification, so the store it reads is filled before it runs,
  from the one query the registry makes. A database fault is then a fault, not a passkey that "did not verify".
- **The cookie of a passkey sign-in** names the account and has no GitHub id where the release before looks for one, so an instance of
  that release answers such a browser with an error and makes no account from it.
- **A registry that does not offer passkeys** answers each passkey address `404`.

### 8. On the hosted registry, no proof means no database

A rate limit cannot solve this: a limit low enough to let the database sleep would refuse real people. Instead, the
hosted registry touches the database only for a request that carries something the registry made.

**`SignIn__Key`** (32 random bytes, from Secrets Manager) turns this on:

- It replaces the Data Protection keys in Postgres, so cookies, GitHub state and passkey state open without a query. The
  experiment proved a fixed key ring from configuration works with the standard API.
- Codes, invites, access tokens and each passkey's user handle get a short tag made with it. A browser returns the user handle with
  every passkey sign-in, so a forged one is refused first. In the experiment a forged handle caused no read and a real one
  worked.
- One guard refuses to open a database connection for a request without proof: a sealed cookie or state, a tagged code
  or handle, a valid signed token, or a code or refresh token that decrypts (a code turned out to need a tag; see as built). A route
  somebody forgets fails closed.
- A signed-out browser at `/connect/authorize` goes to the sign-in page before the client is looked up. **Cost:** a
  misconfigured client is told so after sign-in, not before.
- `/health` is refused; `/alive` stays.
- Startup work that needs the database waits for the first request that does.

**The key must exist before the first account.** A passkey's handle cannot be changed later. Replacing the key therefore
disables every passkey, code and access token, so it is kept like the token certificates. It protects cookies too, so a leaked key
does have to be replaced.

**`SignIn__PreviousKey`** makes that possible without disabling them (registry#283). Tags made with it are still accepted; nothing sealed
with it is. Whoever has a leaked key can make a cookie for any user, but with a tag can only cause a lookup, because the value behind
it is random and still looked up. So browsers sign in again, and passkeys, codes and access tokens go on working. **Cost:** until it is
removed, whoever has the old key can wake the database, and passkeys made with it need it for as long as they are used.

**Turning the key on refuses access tokens made before it** (registry#283). They have no tag, and accepting them would mean looking up whatever
anyone sends. A setting to accept them for a while was considered and left out: it would undo the key while it was on, for registries that
the docs tell to leave the key unset. The registry warns at startup, the refusal says to make a new token, and removing the key
brings the old ones back.

Self-hosters leave it unset. Their keys stay in Postgres, nothing is tagged, and a database that never sleeps loses nothing.

**As built (registry#286).** What this section left open was decided as follows.

- **The guard is an EF Core connection interceptor** (`ProofGuardInterceptor`), asked before `StartupGate`'s, so a request without proof does
  not start the startup checks either. It refuses when the current request carries no proof; code outside a request (background work,
  operator commands) has none and is not asked. A refusal is answered `401` with the problem `proof-required`, and logged as a warning
  naming the route pattern, because it means a route queries before checking anything.
- **Proof is set where it is checked**, never by a route: the sign-in cookie's `OnValidatePrincipal`; GitHub's `OnCreatingTicket`, after
  its code was exchanged for the state the registry sealed; `ProofTags.Proves`, the one place every tag is checked; and OpenIddict's token
  validation, right after a signature validates, in the server and in validation. A sealed passkey state or form cookie is not proof on
  its own, because anyone can get one by asking: what follows it is the tag on the handle, the invite or the code.
- **Codes are tags, not decryption.** OpenIddict 7 makes every authorization code a reference to a row, which it would look up whatever it
  was sent, and `/connect/token` looks up the client before it reads the code. So with the key every code ends in a 16-byte tag
  (`ProofKind.AuthorizationCode`), checked first at `/connect/token` and taken off before OpenIddict's lookup. A refresh token is a JWT the
  registry signed and encrypted, and is checked by decrypting it first. Either one that does not prove is `invalid_grant`, without a lookup.
  Any other token that is not a JWT is refused before OpenIddict would look it up as a reference (`/connect/userinfo`). **Cost:** a code
  made by one release and exchanged on the other, during the deploy that adds this, is refused, and that sign-in starts again.
- **`/health` needs a token** (read-only will do) rather than answering without the database. Answering without it would say "healthy"
  of a registry whose schema or bucket the checks refuse, and the deploy's smoke test exists to notice exactly that. With a token, the checks
  run and a refusal is answered as everywhere else. `/alive` stays open.
- **The cookie is read before OpenIddict.** OpenIddict handles `/connect/authorize` and `/connect/logout` as authentication starts, before
  the default scheme reads the cookie, and looks up the client first. So the cookie is read before; without that, the guard refuses even a
  signed-in browser there. The signed-out redirect is the same one the endpoint makes, the only provider or the sign-in page, so a
  GitHub-only registry still goes straight to GitHub. A signed-out browser at `/connect/logout` that names a client's address is refused
  (`proof-required`): nothing is signed in, and the address cannot be checked. The CLI never calls it. `prompt=none` from a signed-out browser is sent to sign in too, since the registry cannot
  check the redirect address it would answer to without the client.
- **Checked by enumeration.** A scenario asks every endpoint the registry maps, with nothing, made-up cookies and made-up tokens, and
  fails on a connection, a `5xx` or a `proof-required`; another adds a route that forgets and sees it refused. Without the key nothing changes,
  and the table of what each request opens without the key is the same as before.

**What remains:** someone with a real GitHub account can wake the database by completing a GitHub sign-in, because the
registry must look them up. They are identified by then. Flooding the function itself is a matter for the front door (a
rate rule in AWS WAF), not for the registry.

### 9. The pages

- **Without JavaScript:** GitHub, password, recovery code and joining with either GitHub or a password all work. Passkeys
  cannot, and a `<noscript>` says so and points to the others.
- **Policy:** `/login` sends no Content-Security-Policy today; only the consent pages do. All sign-in pages get
  `default-src 'none'; script-src 'self'; connect-src 'self'; style-src 'self'; base-uri 'none'; frame-ancestors 'none'`,
  with one script file and one style file, nothing inline, and `no-store`. A passkey was made and used under this policy, ending in a form post
  that redirects to the CLI's loopback address. There is no `form-action`, for the reason the consent page gives: browsers may
  apply it to that redirect.
- **Accessibility:** WCAG 2.2 AA. Real buttons and labels, visible focus, errors tied to their field and announced, no time
  limit that loses what was typed. Codes can be pasted, with or without dashes. A cancelled passkey prompt says what to do
  next.
- A failed GitHub sign-in gets a page. Today a bad callback to `/signin-github` answers `500`.

## Consequences

- Self-hosting no longer needs a GitHub app, and the home server guide loses its longest step.
- Two built-in methods instead of one, because the most common self-hosted address cannot use passkeys.
- We own the user store, the join flow and the recovery flow. Identity would not have given us invites or recovery without
  email.
- The database holds public keys and hashes only. A leaked backup does not let anyone sign in.
- The hosted host name is now hard to change.
- Codes, links and passwords are secrets: never logged, traced or put in a query string (ADR 0011).
- ADR 0015 kept Data Protection keys in Postgres and expected brute-force counters there. On the hosted registry the first
  moves to `SignIn__Key`; the second is not needed.

## Options considered

**When passkeys cannot work**

- *A password the person chooses.* Familiar, but brings lockouts (which let a stranger lock you out), counters in the
  database, slow hashing on Lambda and weak passwords. Rejected.
- *A one-time code in the log at every sign-in.* Only someone with shell access could ever sign in. Rejected, except for
  the first account.
- *Require a host name and a trusted certificate.* The cleanest, but it puts DNS and certificates before the first
  sign-in, in place of the GitHub app we are removing. Rejected as a requirement; the docs recommend it.

**The first account**

- *The first person to sign in becomes the administrator.* Whoever finds the address first owns it. Rejected.
- *A code in an environment variable.* It stays in the configuration for good. Rejected.

**Passkey implementation**

- *Identity in full* (`AddIdentity`, its tables and `SignInManager`). A second user table beside ours, and a second set of
  cookies. Rejected.
- *Fido2NetLib* (`Fido2` 4.x). Complete, and independent of Identity's types, but a dependency for attestation features we do not
  use. The fallback if Identity's handler falls short.
- *Our own code.* Rejected: security code with nothing to gain.

**Challenge state**

- *In memory.* Breaks with several instances. Rejected.
- *A row in Postgres.* Truly single use, but every anonymous visit to the page would write to the database. Rejected.

**Keeping the database asleep**

- *Rate limits by address.* One request in five minutes is under any limit. Per-instance counts mean little on Lambda.
  Rejected for this purpose.
- *Accept the cost.* Bounded at about $175 a month by the 2 ACU ceiling. It is the fallback if the guard is late, with an
  alarm on the database's hours. The key itself cannot be late.
- *A database that is always on* (about $14 a month, ADR 0015). It removes this problem and the 15 second wait. It was
  weighed there and is not reopened here.

**Invites**

- *Any member can invite.* Growth without anyone deciding. Rejected as the default.
- *The code in the query string.* It would be in every access log on the way. Rejected.

## Not verified

- Passkeys in Safari and Firefox, on real devices, and in the browser claude.ai opens on a phone. Some in-app browsers do
  not support them; a recovery code or GitHub is the way in there.
- The whole path through CloudFront and Lambda.
- What capacity Aurora actually uses while something keeps it awake. The dollar figures are list prices times hours.

## Sources

- [ASP.NET Core passkeys](https://learn.microsoft.com/en-us/aspnet/core/security/authentication/passkeys/?view=aspnetcore-10.0),
  including its limits and the warning about unprotected state (read 2026-12-21), and the .NET 10.0.16 reference assemblies.
- [Aurora auto-pause](https://docs.aws.amazon.com/AmazonRDS/latest/AuroraUserGuide/aurora-serverless-v2-auto-pause.html):
  a connection without valid credentials resumes the database; the shortest idle time is 300 seconds (read 2026-12-21).
- [WebAuthn Level 3](https://www.w3.org/TR/webauthn-3/): a discoverable credential always holds its user handle.
