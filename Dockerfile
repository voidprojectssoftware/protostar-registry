# The registry API image. Built by .github/workflows/edge.yml and release-please.yml; see
# docs/deploy/production.md for how to run it.
#
#   docker build --build-arg VERSION=0.2.0 -t protostar-registry .
#
# VERSION stamps the assembly (and so /v1/meta). The build context has no git history for MinVer to read,
# so the workflows compute the version and pass it in; without it MinVer finds no history and
# falls back to 0.1.0-alpha.0.
#
# The workflows publish linux/amd64 and linux/arm64 from one buildx build:
#
#   docker buildx build --platform linux/amd64,linux/arm64 --build-arg VERSION=0.2.0 .
#
# The app is managed code only and `dotnet publish` names no runtime identifier, so its output runs on either
# architecture. The SDK stage therefore runs once, on the builder's own platform (no emulated compile), and
# each target platform's runtime stage copies the same output; the VERSION stamp is the same in both.

FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG VERSION=
WORKDIR /src

# Restore on its own layer so a source-only change reuses the package cache.
COPY Directory.Build.props ./
COPY src/Protostar.Registry.Api/Protostar.Registry.Api.csproj src/Protostar.Registry.Api/
COPY src/Protostar.Registry.ServiceDefaults/Protostar.Registry.ServiceDefaults.csproj src/Protostar.Registry.ServiceDefaults/
RUN dotnet restore src/Protostar.Registry.Api/Protostar.Registry.Api.csproj

COPY src/Protostar.Registry.Api/ src/Protostar.Registry.Api/
COPY src/Protostar.Registry.ServiceDefaults/ src/Protostar.Registry.ServiceDefaults/
RUN dotnet publish src/Protostar.Registry.Api/Protostar.Registry.Api.csproj \
      -c Release --no-restore -o /app \
      -p:MinVerVersionOverride="${VERSION}"

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

# Data Protection keys (the sign-in cookie and the GitHub sign-in's state) live in the database since registry#248,
# so no volume is needed for them. The directory under the user's home is still made, owned by the app user, only so
# a volume that older instructions mount there keeps working; nothing writes to it. The blob folder is made owned by
# the app user too, for the filesystem object store (ObjectStore__Provider=filesystem, ADR 0013), so a volume mounted
# there is writable. It is the only RUN in a target platform's stage, so it is the one step a cross-platform build runs under QEMU.
RUN mkdir -p /home/app/.aspnet/DataProtection-Keys /var/lib/protostar-registry/blobs \
 && chown -R app:app /home/app/.aspnet /var/lib/protostar-registry

COPY --from=build /app ./

# The authorities behind Amazon RDS certificates, which no public trust store has. A database on RDS is then verified with
# "SSL Mode=VerifyFull;Root Certificate=/etc/ssl/rds/global-bundle.pem" (deploy/aws). It is Amazon's global-bundle.pem kept
# in the repository, not downloaded here: Amazon changes the file in place, so a pinned download would one day fail every build.
COPY deploy/aws/rds-global-bundle.pem /etc/ssl/rds/global-bundle.pem

# Plain HTTP on 8080 inside the container; TLS terminates at the reverse proxy in front of it.
ENV ASPNETCORE_HTTP_PORTS=8080 \
    ASPNETCORE_ENVIRONMENT=Production
EXPOSE 8080

# The base image's non-root user (UID 1654).
USER $APP_UID

# The runtime image has no curl or wget; bash's /dev/tcp is enough to ask /health for its status line.
HEALTHCHECK --interval=30s --timeout=5s --start-period=30s --retries=3 \
  CMD ["bash", "-c", "exec 3<>/dev/tcp/127.0.0.1/8080 && printf 'GET /health HTTP/1.1\\r\\nHost: localhost\\r\\nConnection: close\\r\\n\\r\\n' >&3 && head -n 1 <&3 | grep -q ' 200 '"]

ENTRYPOINT ["dotnet", "Protostar.Registry.Api.dll"]
