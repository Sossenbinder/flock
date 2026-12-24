# A machine as an owner has it: Ubuntu Server with systemd (and user managers), sshd, Docker and ufw. No .NET, no ICU, no fleet.
FROM ubuntu:24.04
RUN apt-get update -qq && DEBIAN_FRONTEND=noninteractive apt-get install -y -qq --no-install-recommends \
      systemd systemd-sysv dbus dbus-user-session libpam-systemd openssh-server sudo git curl ca-certificates \
      docker.io docker-buildx ufw iptables iproute2 iputils-ping procps python3 >/dev/null \
 && rm -rf /var/lib/apt/lists/*
# Units that would reach past the container: kernel settings, modules, devices, consoles.
RUN systemctl mask systemd-sysctl systemd-modules-load systemd-binfmt systemd-udevd systemd-udevd-kernel.socket \
      systemd-udevd-control.socket systemd-udev-trigger systemd-oomd systemd-timesyncd systemd-resolved getty.target console-getty getty@tty1 \
      systemd-remount-fs dev-hugepages.mount dev-mqueue.mount sys-fs-fuse-connections.mount sys-kernel-debug.mount sys-kernel-config.mount \
      sys-kernel-tracing.mount apt-daily.timer apt-daily-upgrade.timer >/dev/null 2>&1; \
    systemctl enable ssh docker >/dev/null 2>&1; \
    userdel -r ubuntu 2>/dev/null; useradd -m -u 1000 -s /bin/bash dev && echo 'dev ALL=(ALL) NOPASSWD: ALL' > /etc/sudoers.d/dev \
 && mkdir -p /home/dev/.ssh && chmod 700 /home/dev/.ssh && chown dev:dev /home/dev/.ssh
# ufw's "limit" chain wants a kernel module (ipt_REJECT) the host may not be able to load; nothing here uses that chain.
RUN sed -i 's/user-limit -j REJECT/user-limit -j DROP/' /usr/lib/python3/dist-packages/ufw/backend_iptables.py /etc/ufw/user.rules /etc/ufw/user6.rules /usr/share/ufw/iptables/user*.rules
STOPSIGNAL SIGRTMIN+3
# Docker mounts the cgroup tree read-only for a container that is not privileged; systemd needs its own part of it.
ENTRYPOINT ["/bin/bash", "-c", "mount -o remount,rw /sys/fs/cgroup && exec /sbin/init"]
