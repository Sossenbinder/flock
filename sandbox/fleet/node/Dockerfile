# One image for every simulated fleet machine (agents and the client): the .NET 10 SDK, git, util-linux
# (setsid/flock), procps, iproute2 and the Docker CLI, plus ffmpeg and headless Chromium's libraries for repositories
# whose tests render video (NEXT). The Docker daemon is the host's (socket mounted), so
# Testcontainers and the warm Aspire environment start their containers next to the agents, not inside them.
FROM docker:cli AS docker-cli

FROM mcr.microsoft.com/dotnet/sdk:10.0
COPY --from=docker-cli /usr/local/bin/docker /usr/local/bin/docker
RUN apt-get update \
 && apt-get install -y --no-install-recommends procps psmisc iproute2 git ca-certificates openssh-client \
    ffmpeg fonts-liberation libnss3 libnspr4 libatk1.0-0t64 libatk-bridge2.0-0t64 libcups2t64 libdrm2 libxkbcommon0 \
    libxcomposite1 libxdamage1 libxfixes3 libxrandr2 libgbm1 libasound2t64 libpango-1.0-0 libcairo2 \
 && rm -rf /var/lib/apt/lists/* \
 && git config --system --add safe.directory '*' \
 && chmod 666 /etc/passwd
COPY fleet-entry.sh /usr/local/bin/fleet-entry
RUN chmod +x /usr/local/bin/fleet-entry
ENTRYPOINT ["/usr/local/bin/fleet-entry"]
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
