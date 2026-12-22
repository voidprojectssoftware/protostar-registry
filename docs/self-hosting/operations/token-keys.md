---
sidebar_position: 3
title: How to make and replace the token keys
sidebar_label: Make and replace the token keys
---

# How to make and replace the token keys

The registry signs its tokens with one certificate and encrypts others with a second. Outside `Development` it does not start without both.

## Make them

```bash
sudo scripts/generate-token-certificates.sh --owner 1654 ./token-certs
```

The script is in [the repository](https://github.com/voidprojectssoftware/protostar-registry/blob/main/scripts/generate-token-certificates.sh). It writes `signing.pfx`, `encryption.pfx` and `passwords.env`, and does not overwrite files that exist.

`--owner 1654` gives the two certificates to the registry's user and leaves `passwords.env` yours. **If you cannot use `sudo`,** `--mode 644` makes them readable by every user of the
machine instead. They are encrypted with the passwords, which stay readable by you alone.

**Back up the folder.** If either certificate is lost, everybody has to sign in again.

## Give them to the registry

Mount the folder read-only, and pass the passwords from their file:

```bash
docker run ... \
  --env-file token-certs/passwords.env \
  -e OpenIddict__SigningCertificate__Path=/token-certs/signing.pfx \
  -e OpenIddict__EncryptionCertificate__Path=/token-certs/encryption.pfx \
  -v "$PWD/token-certs:/token-certs:ro" \
  ...
```

Docker secrets, or anything that writes files, works the same way.

**If the host has no disk,** give each file in base64 instead of its path. Keep the values in a secret store:

```bash
base64 -w0 token-certs/signing.pfx       # OpenIddict__SigningCertificate__Base64
base64 -w0 token-certs/encryption.pfx    # OpenIddict__EncryptionCertificate__Base64
```

## Replace them

This signs everybody out. There is no way yet to replace them without that. Access tokens (`protostar_pat_...`) keep working.

1. Move the old folder aside, and make new ones as above.
2. Restart every instance.
3. Tell people to run `protostar auth login` again.

Both are self-signed RSA 3072 certificates, `signing.pfx` for digital signatures and `encryption.pfx` for key encipherment. They last ten years, and the registry does not take one that has run out, so plan to do this once before then.
