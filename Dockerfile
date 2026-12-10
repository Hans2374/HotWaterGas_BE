# =============================================================================
# HotWaterGas Backend - Production Dockerfile for Render Deployment
# =============================================================================
# Project Analysis:
# - .NET SDK: 8.0
# - ASP.NET Core: 8.0.11
# - Project: HotWaterGas_BE.csproj (Web API)
# - Output DLL: HotWaterGas_BE.dll
# - Dependencies: EF Core 8.0.8, PostgreSQL (Npgsql), JWT, Swagger, PayOS, Cloudinary
# =============================================================================

# ── Stage 1: Build ──────────────────────────────────────────────────────────
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src

# Install dependencies first for better layer caching
COPY ["HotWaterGas_BE/HotWaterGas_BE.csproj", "HotWaterGas_BE/"]
COPY ["Repos/Repos.csproj", "Repos/"]
COPY ["Services/Services.csproj", "Services/"]

# Restore dependencies (cached layer)
RUN dotnet restore "HotWaterGas_BE/HotWaterGas_BE.csproj"

# Copy source code
COPY . .

# Build and publish Release
WORKDIR "/src/HotWaterGas_BE"
RUN dotnet publish -c Release -o /app/publish --no-restore

# ── Stage 2: Runtime ─────────────────────────────────────────────────────────
FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS runtime
WORKDIR /app

# Create non-root user for security
RUN groupadd -r appgroup && useradd -r -g appgroup appuser

# Install curl for health checks (optional)
RUN apt-get update && apt-get install -y --no-install-recommends \
    curl \
    && rm -rf /var/lib/apt/lists/*

# Copy published output
COPY --from=build /app/publish .

# Set ownership
RUN chown -R appuser:appgroup /app

# Switch to non-root user
USER appuser

# ── Expose port (Render uses PORT env var) ───────────────────────────────────
EXPOSE 8080

# ── Health check ──────────────────────────────────────────────────────────────
#
# The check targets the **readiness** endpoint (`GET /health/ready`), not
# the liveness endpoint (`GET /health`).
#
# Why readiness: the purpose of a container health check is to answer
# "should this container receive traffic?", and this application cannot
# serve without its database — every meaningful request path reads or
# writes it. The previous check targeted the liveness endpoint, which
# answers only "is the process able to respond to HTTP?" — a question the
# container runtime already answers, so the check could never detect a
# deployment that was running but unable to do useful work.
#
# It is deliberately NOT the liveness endpoint, because the two have
# different failure semantics:
#
#   * liveness  failing -> restart this container
#   * readiness failing -> take this container out of rotation
#
# Docker's HEALTHCHECK does not itself restart a container (that is the
# restart policy's job, and it acts on process exit, not on health), so
# targeting readiness cannot produce a restart storm when the database is
# down.
#
# The timeout is 15 seconds because the readiness endpoint's own worst
# case is bounded by its configured connectivity timeout, which defaults
# to 5 seconds and is capped at 10 (Health:ReadinessTimeoutSeconds).
# The HEALTHCHECK timeout therefore has to exceed the endpoint's MAXIMUM
# bound, so the endpoint always returns a clean HTTP 503 rather than the
# check being killed mid-flight — whatever the operator configures.
#
# The interval and the retry count give a container roughly two minutes
# to recover from a transient database outage before it is marked
# unhealthy. The start period covers the .NET startup time and the
# startup schema check that S3-1 added, which opens its own database
# connection before the host begins serving.
#
# curl is already installed above, so this adds no dependency.
HEALTHCHECK --interval=30s --timeout=15s --start-period=30s --retries=3 \
    CMD curl --fail --silent --show-error http://localhost:8080/health/ready || exit 1

# ── Environment defaults ───────────────────────────────────────────────────────
ENV ASPNETCORE_ENVIRONMENT=Production \
    ASPNETCORE_URLS=http://+:8080 \
    DOTNET_RUNNING_IN_CONTAINER=true \
    DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=false

# ── Entry point ───────────────────────────────────────────────────────────────
ENTRYPOINT ["dotnet", "HotWaterGas_BE.dll"]
