#!/bin/sh
# Containers run as the invoking user's uid. OpenSSH needs a passwd entry for it and reads ~/.ssh from that entry's
# home, not from $HOME; the image's own entry for the uid (Ubuntu's "ubuntu" is 1000) points elsewhere. So replace
# whatever entry the uid has with one whose home is $HOME (the image makes /etc/passwd writable for this).
uid="$(id -u)"
grep -v "^[^:]*:[^:]*:$uid:" /etc/passwd > /tmp/passwd.flock
echo "flock:x:$uid:$(id -g):flock:${HOME:-/tmp}:/bin/bash" >> /tmp/passwd.flock
cat /tmp/passwd.flock > /etc/passwd && rm -f /tmp/passwd.flock
exec "$@"
