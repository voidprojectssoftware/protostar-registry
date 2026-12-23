---
sidebar_position: 2
title: How sign-in works, and why
---

# How sign-in works, and why

A registry holds what people typed to their agents, so who can get in matters more than for most small services. It is also run by
people with very different surroundings: a machine under a desk with an IP address, or a public host name. No one way to sign in suits
all of them, so there are three.

## Three ways in

**A passkey** is the best of them where it is possible. Nothing secret is stored on the registry, and nothing can be typed into a false page. But
browsers allow passkeys only on an `https` address with a host name. That rules out `https://192.168.1.50`.

A passkey also belongs to the host name it was made for, for good. If the registry's name changes, every passkey on it stops working. This is why the
name comes from a setting and never from a request, and why it is worth choosing the name before the first person joins.

**A password the registry makes** is for the address without a name. Nobody chooses it: it is 128 random bits, shown once and
kept by a password manager. That one choice removes most of what makes passwords bad. It cannot be guessed, so there is no lockout and
no count of failures to get wrong. It is not used anywhere else. It is stored as a plain SHA-256, which would be reckless for a chosen password and
is enough for a random one. There is no user name on the form, so a stranger cannot find out who has an account.

**GitHub** came first. It suits a team whose people all have GitHub accounts, and it needs an OAuth app made for each registry. The registry then relies
on GitHub to say who somebody is, and on GitHub's own recovery.

When nothing is configured, the registry chooses by its address: a passkey where browsers allow one, a password where they do not.
Joining by either needs an invite. The registry never offers something its settings do not say. A name it does not know
stops it at startup, because a registry that guessed could be open to more people than its owner meant.

## Why people need an invite

On a registry that anyone may join, a stranger can store sessions on your disk. They cannot read yours. An invite stops that, and works the same for
all three ways in. Someone who signs in with GitHub and has no invite is told so, and nothing about them is stored.

The invite is a link with its code after a `#`. A browser does not send that part, so the code is not in a proxy's log. A chat program that opens
the link for a preview does not use it up. Only a hash of it is stored.

Registries that offered only GitHub before invites existed stay open to every GitHub account until somebody changes `GitHub__Registration`. Changing it for them
would have locked people out of a running registry.

An administrator invites people and chooses the other administrators, on the page of invites or from the CLI. An administrator cannot read other
people's data, but can make a recovery link into somebody's account from the CLI, as the operator can on the server, so choose administrators
as carefully as whoever runs the server ([ADR 0021](../architecture/decisions/0021-administering-the-registry-needs-its-own-scope.md)).
Whoever runs the server is a different matter: [What is stored, and who can read it](./what-is-stored.md).

## Getting back in without email

The registry sends no mail, so it cannot mail a reset link. A person has their other passkeys, and eight codes they were given when they joined. Past that, the
operator makes a link on the server. The operator could change the database anyway, so this gives them no power they did not have.

A recovery code does not remove the old passkeys. Most people who use one have forgotten a device, not lost it. For a stolen device there is a separate, harsher
option that ends every sign-in the account has. On a registry with passkeys or passwords, each API request made with a CLI's sign-in therefore costs one lookup, so that an ended sign-in is refused at once.

## When somebody leaves

An administrator closes their account. Ending its sign-ins is not enough on its own: a passkey or a GitHub account would sign in again a moment
later. So a closed account refuses every way in, and the registry looks the account up on each request made with any of its credentials, so an
access token that has not run out stops at once too. The lookup costs one query on a registry that looked up nothing for a CLI's sign-in before.

Closing is not a delete. Everything the account holds stays, and so do its ways in, because the person may come back, or the account may have been
closed by mistake. Opening it again lets those ways in back, but not the sign-ins and tokens it had: closing ended them, so nothing a former
colleague kept on a laptop wakes up again. A registry always keeps one open administrator
([ADR 0022](../architecture/decisions/0022-a-closed-account-keeps-its-data-and-nothing-signs-in-to-it.md)).

## The key that lets the database sleep

A registry normally looks up everything it is given. A stranger who sends a made-up cookie or token makes it open a database connection. That is no
trouble for a database that is always on. It matters for one that is paused while nobody uses it, such as Aurora Serverless,
because any stranger can then keep it awake, and you pay for it.

`SignIn__Key` answers that. Everything the registry hands out then carries proof that the registry made it: a seal on a browser's cookie, a
tag at the end of a token, invite or recovery code. A request opens a database connection only when something in it proves itself. The check stands where connections are
opened and not in a list of routes, so a new route cannot forget it.

What it costs is why it is off by default:

- An access token made before the key has no tag. The registry cannot tell it from a made-up one without the lookup that the key exists to avoid, so it refuses it. Every such token has to be made again. The key is therefore best set before the first account.
- The key becomes something to guard. Whoever has it can make a browser sign-in for anybody.
- `/health` opens a connection, so it needs a token.
- A client with a wrong redirect address hears about it after the person has signed in, not before.

The tag is only a filter. A tagged token is still looked up. So whoever steals the key cannot make an access token that works, and replacing a key can
leave tokens in place while the browser sign-ins end.

## Why the address is a setting

The registry names itself in many places: the issuer in every token, the address GitHub sends people back to, what MCP clients are told to sign in to.
Behind a proxy it learns that address from headers the proxy adds. If anybody else could send those headers, they could make the registry name
an address of theirs. So it believes only proxies you list, and itself.

Believing loopback is safe while only a proxy that writes the headers itself can connect from there. It is not safe behind something that passes on what
the client sent, as the AWS Lambda Web Adapter does. `PublicOrigin` settles it: the address is what the setting says, whatever a request
claims. It is worth setting wherever the address is known.

The [settings](../reference/settings.md#sign-in) and the [numbers](../reference/accounts.md) are in the reference. The full record of the
choices is [ADR 0017](../architecture/decisions/0017-sign-in-providers-are-configurable.md).
