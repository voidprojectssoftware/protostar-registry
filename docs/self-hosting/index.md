---
title: Choose how to run it
---

# Choose how to run your own registry

| I want to... | Follow | You need |
|---|---|---|
| Try it on my own computer and throw it away | [Your first registry](../try-it-locally.md) | Docker, ten minutes |
| Keep one on my home network, for me or a few people | [How to run a registry on your home network](./home-server.md) | A Linux machine with Docker that stays on |
| Reach it from anywhere | [How to run a registry on a public address](./public-server.md) | The same, a domain name, and a reverse proxy with a TLS certificate |
| Run one for my company, on AWS | [An architecture for the registry on AWS](./aws-architecture.md) | A team that builds it with its own tools, such as Terraform |
| Run it on AWS Lambda | [How to configure the registry for AWS Lambda](./aws-lambda.md) | The infrastructure around it, which that page does not make |
| Change the registry's code | [Develop on the registry](./develop.md) | The .NET 10 SDK and Docker |

On Kubernetes, or any other platform that runs containers, start from [what the container needs](../reference/container.md).

Three things are worth deciding before you start.

**The address.** People's sign-ins and tokens are tied to it. Choose one that will not change: a name, or an IP address your router always gives the machine.

**How people sign in.** With a password the registry makes, a passkey, or GitHub. The first works at any `https` address, the second needs a host name, and the
third needs a GitHub OAuth app. [How to choose how people sign in](./people/choose-sign-in.md) compares them.

**The release.** Run a numbered release, such as `v0.23.0`, and the
[newest one](https://github.com/voidprojectssoftware/protostar-registry/releases) unless you have a reason not to. `latest` and `edge` move under you.

A registry with a few users needs little: about 200 MB of memory, 1.5 GB of disk for the images, and what your sessions take. It runs on
x86-64 and arm64. [Machines it runs on](../reference/image.md#machines-it-runs-on) says what has been tested.

Before you send it real sessions, read [What is stored, and who can read it](../explanation/what-is-stored.md).
