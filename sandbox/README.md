# flock sandbox

Two SSH machines (`host-a` with 2 slots, `host-b` with 1) and a client, as containers on one private network,
started by an Aspire AppHost. flock's whole SSH path runs for real: probe, `git push` over SSH, worktree locks,
remote jobs under `setsid`, `scp` of TRX files, kill on cancel. Nothing touches your own `~/.ssh` or real hosts:
the client makes its own key pair in a Docker volume and the hosts trust only that key.

The sample repository (`sample/`) has six test classes that only wait, split into six shards (`sample/plan.json`).
`PaymentsTests.Planted_failure_passes_on_retry` fails on its first attempt and passes on the next, so every run
shows a retry moving to the other host.

```sh
dotnet publish src/Flock -c Release -o sandbox/.out/flock   # the flock build the client runs
aspire run --project sandbox/AppHost                         # or: dotnet run --project sandbox/AppHost
sandbox/fl doctor                                            # flock inside the client container
sandbox/fl test --plan plan.json                             # live view: http://localhost:5190
```

`sandbox/fl` runs `flock` as the `dev` user in `/work/sample` inside the client container and resets the planted
failure first. The hosts have no Docker, so `flock doctor` reports DOCKER as failed; the sample tests don't need it.
