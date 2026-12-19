# One image for every sandbox machine. FLOCK_SANDBOX_ROLE picks the part it plays:
#   host   - an SSH machine flock runs shards on (sshd, git, .NET SDK, util-linux flock/setsid)
#   client - the machine you type on: runs flock from /opt/flock against the sample repo
FROM docker:cli AS docker-cli

FROM mcr.microsoft.com/dotnet/sdk:10.0
# The Docker CLI, for the fleet sandbox's SSH target (flock fleet init --store-ssh runs Redis through it).
COPY --from=docker-cli /usr/local/bin/docker /usr/local/bin/docker

RUN apt-get update \
 && apt-get install -y --no-install-recommends openssh-server openssh-client procps psmisc \
 && rm -rf /var/lib/apt/lists/* \
 && mkdir -p /run/sshd \
 && useradd --create-home --shell /bin/bash dev \
 && printf 'DOTNET_CLI_TELEMETRY_OPTOUT=1\nDOTNET_NOLOGO=1\nDOTNET_SKIP_FIRST_TIME_EXPERIENCE=1\n' >> /etc/environment \
 && printf 'PasswordAuthentication no\nKbdInteractiveAuthentication no\nPermitRootLogin no\nMaxStartups 64:30:128\n' > /etc/ssh/sshd_config.d/sandbox.conf

COPY entrypoint.sh /usr/local/bin/sandbox-entrypoint
RUN chmod +x /usr/local/bin/sandbox-entrypoint
ENTRYPOINT ["/usr/local/bin/sandbox-entrypoint"]
