# One image for every simulated fleet machine (agents and the client): the .NET 10 SDK, git, util-linux
# (setsid/flock), procps, iproute2 and the Docker CLI. The Docker daemon is the host's (socket mounted), so
# Testcontainers and the warm Aspire environment start their containers next to the agents, not inside them.
FROM docker:cli AS docker-cli

FROM mcr.microsoft.com/dotnet/sdk:10.0
COPY --from=docker-cli /usr/local/bin/docker /usr/local/bin/docker
RUN apt-get update \
 && apt-get install -y --no-install-recommends procps psmisc iproute2 git ca-certificates \
 && rm -rf /var/lib/apt/lists/* \
 && git config --system --add safe.directory '*'
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
