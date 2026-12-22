# Tamma API Dockerfile
# Multi-stage build for optimized production image
# Build context: apps/tamma-elsa/ (includes src/ and runner/). Story 40-1 AC7:
# Tamma.Api embeds runner/github-actions/ (the canonical agent runner the
# scaffold commits into tenant repos), so the context must reach it; the
# csproj fails the build loudly if it cannot.

# Desktop's shell command reader, pinned in shell-reader.lock (nothing while unpinned).
# The build fails when the asset's or the binary's SHA-256 differs from the lock.
# Production is linux/amd64. A local arm64 build gets no reader unless the lock pins
# linux-arm64: the API then finds none and every shell call goes to a person.
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS shellreader
ARG TARGETARCH
COPY shell-reader.lock scripts/fetch-shell-reader.sh /reader/
RUN case "${TARGETARCH:-amd64}" in \
      amd64) sh /reader/fetch-shell-reader.sh /reader/shell-reader.lock /out linux-x64 ;; \
      arm64) if grep -q '^linux-arm64\.url=' /reader/shell-reader.lock; \
             then sh /reader/fetch-shell-reader.sh /reader/shell-reader.lock /out linux-arm64; \
             else mkdir -p /out && echo "shell-reader: no linux-arm64 reader pinned; shell calls go to a person"; fi ;; \
      *) echo "shell-reader: no asset for ${TARGETARCH}" >&2; exit 1 ;; \
    esac

# Build stage
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src

# Copy project files
COPY ["src/Tamma.Api/Tamma.Api.csproj", "Tamma.Api/"]
COPY ["src/Tamma.Core/Tamma.Core.csproj", "Tamma.Core/"]
COPY ["src/Tamma.Data/Tamma.Data.csproj", "Tamma.Data/"]
COPY ["src/Tamma.Activities/Tamma.Activities.csproj", "Tamma.Activities/"]
COPY ["src/Tamma.FlowStore/Tamma.FlowStore.csproj", "Tamma.FlowStore/"]

# Restore dependencies
RUN dotnet restore "Tamma.Api/Tamma.Api.csproj"

# Copy source code (+ the runner template: /src/Tamma.Api/../../runner = /runner)
COPY src/ .
COPY runner/ /runner/
# Embedded by Tamma.Api (/src/Tamma.Api/../../shell-reader.lock): the API checks the reader's SHA-256 against it.
COPY shell-reader.lock /shell-reader.lock

# Build the project
WORKDIR "/src/Tamma.Api"
RUN dotnet build "Tamma.Api.csproj" -c Release -o /app/build

# Publish stage
FROM build AS publish
RUN dotnet publish "Tamma.Api.csproj" -c Release -o /app/publish /p:UseAppHost=false

# Runtime stage
FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS final
WORKDIR /app

# Install curl for health checks
RUN apt-get update && apt-get install -y curl && rm -rf /var/lib/apt/lists/*

# Create non-root user for security
RUN groupadd -r tamma && useradd -r -g tamma tamma

# Copy published files
COPY --from=publish /app/publish .
COPY --from=shellreader /out/ /opt/tamma/shell-reader/

# Create logs directory
RUN mkdir -p /app/logs && chown -R tamma:tamma /app

# Switch to non-root user
USER tamma

# Expose port
EXPOSE 3100

# Health check
HEALTHCHECK --interval=15s --timeout=5s --start-period=15s --retries=3 \
    CMD curl -f http://localhost:3100/api/health || exit 1

# Set environment variables
ENV ASPNETCORE_URLS=http://+:3100
ENV ASPNETCORE_ENVIRONMENT=Production

# Entry point
ENTRYPOINT ["dotnet", "Tamma.Api.dll"]
