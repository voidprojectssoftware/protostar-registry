---
sidebar_position: 7
title: How to refuse requests that go around the proxy
sidebar_label: Refuse requests that skip the proxy
---

# How to refuse requests that go around the proxy

When the registry's own address can be reached from outside, whoever learns it can skip your proxy. Where the network cannot prevent that, give the proxy and the
registry a shared secret.

## Turn it on

1. Make a value:
   ```bash
   openssl rand -hex 32
   ```
2. Have the proxy add the header `Protostar-Origin-Secret` with that value to every request, replacing one the client sent.
3. Give the registry the same value and restart it:
   ```
   OriginSecret__Current=<the value>
   ```
4. Check both ways. Through the proxy, `/v1/meta` answers as before. At the registry's own address it answers `403` with nothing else.

**If Docker runs the image,** override its health check to ask `/alive`. The built-in one asks `/health` without the header and would be refused.

**If a readiness check does not pass the proxy,** point it at exactly `/alive`. That is the one address that needs no header. `/alive/` and `/ALIVE` are refused.

## Change the secret without refusing anybody

1. Set `OriginSecret__Previous` to the old value and `OriginSecret__Current` to a new one. Restart every instance.
2. Change the value at the proxy, and wait until all of the proxy has it.
3. Remove `OriginSecret__Previous` and restart again. Remove the line: an empty value stops the registry.

## If requests are refused that should not be

A refused request has `protostar.refusal=origin-secret` on its trace. The header is missing, wrong, or sent more than once. The value itself is never logged.
