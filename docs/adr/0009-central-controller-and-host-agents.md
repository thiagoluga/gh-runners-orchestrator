# 0009. Run a central coordinator with a web interface, and an agent on each runner host

- Status: Accepted (revised 2026-11-29; first proposed 2026-11-15). Supersedes
  [0013](0013-peer-orchestrators-on-several-hosts.md) once the coordinator serves the pool;
  until then 0013 stays in force.
- Date: 2026-11-29
- Deciders: Thiago Lugarini

## Context

Two runner hosts serve one pool label as peer orchestrators
([0013](0013-peer-orchestrators-on-several-hosts.md)). The maintainer wants one central
service that coordinates every runner host and has a web interface. It runs first on the
production VPS (Dokploy, which also runs the maintainer's other products) and may move later
to a Linux machine at home that stays on around the clock.

Facts:

- Planning, capacity, lifecycle and the repository guard are pure logic over GitHub's API
  and a list of containers; the orchestrator uses 39 MiB of memory and about 0% CPU
  ([proof of concept](../proof-of-concept.md)).
- The runner hosts are on a home network with no public address. The VPS has one, behind
  Traefik and Cloudflare, and runs other important projects: whatever this service adds to
  the VPS must not widen what the VPS exposes, nor reach those projects.
- Every runner host exposes its Docker socket to every job, so it is root-equivalent to any
  job ([0006](0006-security-model.md)).
- GARM and RunnerRunner use the same split of a controller and host agents. They were not
  adopted: GARM's Docker provider does not apply `cpuset`, `nofile` or host networking and
  needs scale sets or webhooks; RunnerRunner needs webhooks for on-demand runners, applies
  no CPU or memory limits and has no license.

## Decision

1. **Coordinator**, one process, one container:
   - holds the GitHub App keys ([0002](0002-github-app-credential.md),
     [0012](0012-multiple-github-apps.md)), polls GitHub, runs the repository guard, the
     capacity planner and the lifecycle sweep across the slots of every host, and asks
     GitHub for each JIT configuration;
   - serves the web interface: read-only first (hosts, slots, runners, queue, failures,
     API budget), actions such as draining a host later;
   - runs non-root, read-only root file system, memory and CPU limits, **no Docker socket**,
     no published port, on a Docker network of its own that no other project joins. It
     never starts a container where it runs. Keys are file secrets, mode `0400`, mounted
     read-only.
2. **Nothing listens on the VPS's public address for it.** A `cloudflared` container in the
   same project opens an outbound Cloudflare Tunnel to the coordinator; there is no Traefik
   route and no open port. Cloudflare Access sits in front of the tunnel's host name:
   - the web interface requires the maintainer's login (Access policy on one e-mail);
   - the agent API requires an Access service token, so a request without it never reaches
     the coordinator; behind Access each agent also sends a bearer token of its own, valid
     only for that host.
3. **Agent** on each runner host (container, or systemd service later, same binary):
   - holds no App key and no installation token; it has its host's Docker socket, its slot
     definitions and the pinned runner image, all in its local configuration;
   - polls the coordinator over HTTPS every ~2 s: each request reports its slots and its
     managed containers, and the response carries the commands for that host. Reconnection
     is the next request; the coordinator keeps no connection;
   - executes only two commands: **start a runner** in one of its own free slots, with the
     name and JIT configuration given, using its local image and slot limits; and
     **remove** one of its own managed containers. It refuses anything else: another image,
     mounts, environment, privileges or a slot it does not have. A compromised coordinator
     therefore cannot start an arbitrary container through the agent.
4. A JIT configuration travels from the coordinator to one agent only for the runner that
   agent is about to start. It is single-use, never logged on either side, and dropped by
   the agent once the container exists.
5. The Docker labels on each host stay the source of truth for that host's runners. After a
   coordinator restart the pool is rebuilt from the agents' reports; after an agent restart
   from its labels. Agent reports are untrusted input: an agent can only act on, and
   report about, its own slots.
6. `IContainerRuntime` is the boundary: the coordinator plans against one implementation per
   connected agent, the agent implements it on Docker. Another host backend (a VM per job)
   is another implementation.
7. **Portable by construction.** The coordinator is the image plus a compose file with the
   `cloudflared` service; nothing depends on Dokploy, Traefik or the VPS. Moving it to the
   home Linux machine is: stop it on the VPS, start the same compose there with the same
   tunnel token and keys, and delete the keys from the VPS. The agents keep the same URL and
   do not change.
8. Fallback: until the coordinator has served the pool for a week, the hosts keep their peer
   configuration ([0013](0013-peer-orchestrators-on-several-hosts.md)) ready to start again;
   the agent and the peer orchestrator never run on the same host at once.
9. The `workflow_job` webhook ([#20](https://github.com/thiagoluga/gh-runners-orchestrator/issues/20))
   may come later on one path of the tunnel that bypasses Access and accepts only requests
   with a valid HMAC signature; polling stays as the safety net
   ([0001](0001-detect-queued-jobs-by-polling.md)).

## Alternatives considered

- **Traefik route on the VPS** (the way the other projects are published). Simpler to set
  up, but the coordinator becomes reachable on the VPS's address and shares the reverse
  proxy with the other projects; restricting it to Cloudflare's addresses is extra rules to
  keep right. Rejected in favor of the tunnel, which also moves home unchanged.
- **WebSocket between agent and coordinator.** Commands arrive at once, but it needs
  reconnection handling and Cloudflare and proxy timeouts. A 2 s poll costs at most 2 s per
  runner start, small next to GitHub's own polling. Rejected.
- **Coordinator on one of the runner hosts.** The host every job can take over through the
  Docker socket would hold the keys and command every other host. Rejected.
- **Keys stay on the hosts and the VPS only shows status.** Keeps the keys at home, but
  coordination stays peer to peer ([0013](0013-peer-orchestrators-on-several-hosts.md)) and
  the interface could never act. Rejected by the maintainer, who accepts the keys on the VPS.
- **Adopt GARM or RunnerRunner.** See Context. Revisit if maintaining this becomes more
  expensive than adapting one of them.

## Consequences

- **The App keys move to the VPS.** Whoever takes over the VPS gets repository
  administration on every repository the Apps are installed on, and through a workflow on
  one of them, a job on a runner host, which is root on that host. The agent's command
  limits do not change that path; they only stop the coordinator itself from being a direct
  way in. Accepted by the maintainer because the VPS already holds credentials of the same
  weight; written down so the trade-off is explicit.
- **The coordinator's tunnel host name, Access service token and agent tokens are high
  value.** They live as file secrets like the keys; an agent token is revoked by removing
  it from the coordinator's configuration.
- **Availability:** if the coordinator is down, no new runner starts on any host; jobs
  already running finish, and agents keep their containers. The operations guide says how
  to fall back to peers (point 8).
- The VPS's other projects see nothing new: no route, no port, no shared network, no socket.
  Its outbound traffic grows by the GitHub API polling and the tunnel.
- The planner, lifecycle and guard code move unchanged. New code: the agent API and its
  authentication, the agent's command checks, the per-host runtime on the coordinator, the
  web interface, and the deployment. Each needs tests and a verification like phase 3's,
  including an agent losing its network, the coordinator restarting while runners run, and
  the latency from home to the VPS.
- Not decided yet: the web interface's stack (served by the coordinator itself is the
  starting point), and the exact host name.
