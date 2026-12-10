# syntax=docker/dockerfile:1.7
# InvoiceOS container images. One build, one image per deployed process (each with its own identity and database role):
#   api, worker, gateway-read, gateway-write, migrator.
# Base images are pinned by digest (verified when pulled on 2026-12-08); update digests deliberately, never float tags in release builds.
# Behind a TLS-inspecting proxy, pass its CA as a BuildKit secret (never baked into a layer) and the proxy as the predefined HTTPS_PROXY arg:
#   docker build --network host --secret id=build_ca,src=/path/ca.crt --build-arg HTTPS_PROXY=... -f deploy/Dockerfile --target api .
ARG NODE_IMAGE=public.ecr.aws/docker/library/node:22-alpine@sha256:4e5e4d771c83a7427bf92fa7706b43a3bb0e0374ff2583319a4af2e46e05e694
ARG SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:10.0@sha256:cf3f65c82e25016f002204a1940137934f5a368b4fa7084b6b744b08a4832eff
ARG RUNTIME_IMAGE=mcr.microsoft.com/dotnet/aspnet:10.0@sha256:e4f02c02f087efd118ac2d279306df7ef2c686945dd9e42e53a5666564830cd7

# ---------- SPA (same-origin, served by the API) ----------
FROM ${NODE_IMAGE} AS web
WORKDIR /src/web
COPY web/package.json web/package-lock.json web/.npmrc ./
RUN --mount=type=secret,id=build_ca,required=false \
    if [ -f /run/secrets/build_ca ]; then export NODE_EXTRA_CA_CERTS=/run/secrets/build_ca; fi; \
    npm ci --ignore-scripts --no-audit
COPY contracts/ /src/contracts/
COPY web/ ./
# Fails the build when the generated API types drift from contracts/openapi.v1.json.
RUN npm run check:api && npm run build

# ---------- .NET ----------
FROM ${SDK_IMAGE} AS build
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 CI=true
WORKDIR /src
COPY global.json Directory.Build.props Directory.Packages.props NuGet.config ./
COPY vendor/ vendor/
COPY src/ src/
# CI=true turns on RestoreLockedMode: the restore must match the committed packages.lock.json files exactly.
RUN --mount=type=secret,id=build_ca,required=false \
    if [ -f /run/secrets/build_ca ]; then export SSL_CERT_FILE=/run/secrets/build_ca; fi; \
    for p in Api Worker KsefReadGateway KsefWriteGateway Migrator; do dotnet restore "src/$p/InvoiceOS.$p.csproj" || exit 1; done
RUN dotnet publish src/Api/InvoiceOS.Api.csproj -c Release --no-restore -o /out/api \
 && dotnet publish src/Worker/InvoiceOS.Worker.csproj -c Release --no-restore -o /out/worker \
 && dotnet publish src/KsefReadGateway/InvoiceOS.KsefReadGateway.csproj -c Release --no-restore -o /out/gateway-read \
 && dotnet publish src/KsefWriteGateway/InvoiceOS.KsefWriteGateway.csproj -c Release --no-restore -o /out/gateway-write \
 && dotnet publish src/Migrator/InvoiceOS.Migrator.csproj -c Release --no-restore -o /out/migrator
# Portable publish ships native assets for every platform (SkiaSharp alone is ~480 MB for Windows/macOS/other Linux).
# Keep only the managed 'unix' assets and the natives for the target architecture of this glibc-based image.
ARG TARGETARCH
RUN case "${TARGETARCH:-amd64}" in arm64) keep=linux-arm64 ;; amd64) keep=linux-x64 ;; *) echo "unsupported arch $TARGETARCH" >&2; exit 1 ;; esac \
 && for d in /out/*/runtimes; do \
      [ -d "$d" ] || continue; \
      find "$d" -mindepth 1 -maxdepth 1 -type d ! -name unix ! -name "$keep" -exec rm -rf {} +; \
    done

FROM ${RUNTIME_IMAGE} AS runtime
ENV ASPNETCORE_HTTP_PORTS=8080 DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_gcServer=0
WORKDIR /app
# Apply Ubuntu security updates published after the base image was built (CI's Trivy gate fails on fixed HIGH/CRITICAL OS
# vulnerabilities, e.g. glibc CVE-2026-136270 fixed in 2.39-0ubuntu8.13 while the upstream image still ships 8.12).
RUN apt-get update && apt-get upgrade -y --no-install-recommends && rm -rf /var/lib/apt/lists/*
# Writable data directory (local encrypted blob volume); everything else stays read-only for the app user.
RUN mkdir -p /data/blobs /data/anchors && chown $APP_UID /data/blobs /data/anchors
# Non-root user shipped with the official .NET images.
USER $APP_UID

FROM runtime AS api
COPY --from=build --chown=root:root /out/api ./
COPY --from=web --chown=root:root /src/web/dist ./wwwroot
EXPOSE 8080
# No curl/wget in the runtime image: orchestrators probe GET /health/live and /health/ready over HTTP.
ENTRYPOINT ["dotnet", "InvoiceOS.Api.dll"]

FROM runtime AS worker
COPY --from=build --chown=root:root /out/worker ./
ENTRYPOINT ["dotnet", "InvoiceOS.Worker.dll"]

FROM runtime AS gateway-read
COPY --from=build --chown=root:root /out/gateway-read ./
EXPOSE 8080
ENTRYPOINT ["dotnet", "InvoiceOS.KsefReadGateway.dll"]

FROM runtime AS gateway-write
COPY --from=build --chown=root:root /out/gateway-write ./
EXPOSE 8080
ENTRYPOINT ["dotnet", "InvoiceOS.KsefWriteGateway.dll"]

FROM runtime AS migrator
COPY --from=build --chown=root:root /out/migrator ./
ENTRYPOINT ["dotnet", "InvoiceOS.Migrator.dll"]
