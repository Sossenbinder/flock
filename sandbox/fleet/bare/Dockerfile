# A bare machine for the from-nothing rehearsal: what a fresh Ubuntu server or desktop has, plus sshd and the Docker
# CLI. No .NET: `flock fleet add-machine` must install what flock needs.
FROM docker:cli AS docker-cli

FROM ubuntu:24.04
COPY --from=docker-cli /usr/local/bin/docker /usr/local/bin/docker
RUN apt-get update \
 && apt-get install -y --no-install-recommends openssh-server git curl ca-certificates \
 && rm -rf /var/lib/apt/lists/* \
 && mkdir -p /run/sshd \
 && useradd --create-home --shell /bin/bash dev \
 && printf 'PasswordAuthentication no\nKbdInteractiveAuthentication no\nPermitRootLogin no\nMaxStartups 64:30:128\n' > /etc/ssh/sshd_config.d/sandbox.conf
