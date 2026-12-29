# Deploying Feature Flow

Three ways to run the engine, from one developer's machine to a team's cloud cluster. The code is the same in each;
only configuration differs (`docs/07` section 6, the profiles). The engine's parts are in `docs/02` section 1: the API,
the orchestration worker and the agent worker, with Temporal, a record store and an artifact store beside them.

| Folder | What it holds |
|---|---|
| `images/` | `host.Dockerfile`, the image of each of the three hosts |
| `kubernetes/` | The engine on any Kubernetes cluster: the hosts, their account, network policies |
| `k3d/` | A local cluster with Temporal, Postgres and MinIO in it: `up.sh`, `down.sh`, `git.yaml` (a trial Git server), and `smoke/`, a trial configuration |
| `local/` | A solo developer's example configuration and `ff.sh` / `ff.ps1`, the scripts that run it (`docs/getting-started.md`) |
| `distribution-template/` | What a team copies to run Feature Flow: its configuration, deployment values and a README |

## Images

```sh
docker build -f deploy/images/host.Dockerfile --build-arg HOST=Api -t feature-flow-api .
docker build -f deploy/images/host.Dockerfile --build-arg HOST=OrchestrationWorker -t feature-flow-orchestration-worker .
docker build -f deploy/images/host.Dockerfile --build-arg HOST=AgentWorker -t feature-flow-agent-worker .
docker build -f src/Providers/FeatureFlow.Providers.Docker/sandbox.Dockerfile -t feature-flow-sandbox src/Providers/FeatureFlow.Providers.Docker
```

Each host image is the ASP.NET runtime with git (about 530 MB; the agent worker's is about 650 MB, with the sandbox
client it copies into each sandbox). It runs as an unprivileged user, holds no configuration or secret, and reads its
installation and organisation files from `/etc/feature-flow` (`FF_INSTALLATION`, `FF_ORGANISATION`). The API listens on
8480 (`FF_API_LISTEN`). On SIGTERM a host stops its workers and endpoints and exits 0, so Kubernetes can replace a pod
without waiting out its grace period. If its Temporal worker fails, a host writes the reason to standard error and
exits 1, so Kubernetes restarts it. The standard library is in `/opt/feature-flow/library/std`.

These images do not contain the test doubles (`docs/06` section 3). `--build-arg TEST_DOUBLES=true` makes a development
image that does, for an installation that sets `development: true` and names one.

## Solo developer

No cluster and no images: the three hosts run as local processes beside Temporal's dev server, with SQLite, the
filesystem store, the Docker sandbox and no sign-in on the loopback address. `docs/getting-started.md` takes you from a
fresh clone to a first run, on macOS and Windows. `deploy/local/` holds what it uses: example installation files for
Claude Code and for Copilot CLI, an organisation file, `secrets.example.json`, and `ff.sh` and `ff.ps1`, which build,
start, stop and update the four processes.

To run the processes by hand:

```sh
temporal server start-dev --headless
dotnet run --project hosts/FeatureFlow.Host.OrchestrationWorker -- --installation installation.yaml --organisation organisation.yaml
# and the same for FeatureFlow.Host.AgentWorker and FeatureFlow.Host.Api
```

The installation names `sqlite`, `filesystem`, `file` secrets (with `from_environment` for a subscription token), the
`docker` sandbox with the sandbox image, and `api.auth.mode: none` (or `local_token`). Stop a host with Ctrl+C or
SIGTERM. For an installation that names a test double, build the hosts with `TestDoubles=true` in the environment
(MSBuild reads it as the property), whether by hand or with `ff.sh build`.

## k3d: a team's cluster on one machine

`deploy/k3d/up.sh <config folder>` creates a k3d cluster (default name `feature-flow`), builds and imports the images,
and deploys Temporal's dev server, Postgres and MinIO, each on its own volume, with the three hosts. Its kubeconfig goes
to its own file (`~/.config/feature-flow/<cluster>.kubeconfig`); your default context is not changed. Run it again to
apply changed configuration; `deploy/k3d/down.sh` deletes the cluster and its data. Run one `up.sh` per Docker daemon
at a time: images are tagged `feature-flow-*:dev` in the daemon, so two runs from different checkouts would overwrite
each other's images. They are development images, with the test doubles in them: do not deploy them elsewhere.

| Config folder | Runs |
|---|---|
| `deploy/k3d/smoke` | The trial Git server in place of GitHub, the Kubernetes sandbox and the scripted agent: a run of `smoke:templates/change` on `trial/app` (one agent step in a sandbox pod, its change committed and pushed) completes with no credentials. It has no code host, CI or tracker, so std's templates do not run on it. The `Cluster` tests use it |
| A copy of `distribution-template/config` | The small-company profile: Jira, GitHub, GitHub Actions, the Kubernetes sandbox, a real agent |

The folder's files become the ConfigMap `feature-flow-config`; its `secrets.json`, with the generated database and
MinIO passwords, API token, step-token key and payload key (`temporal.payload_codec`, which encrypts what Temporal
stores) added, becomes the Secret `feature-flow-secrets`, which the installation's
`file` secrets provider reads. Nothing secret is printed. A `repositories/` folder in it starts the trial Git server
(`git.yaml`): each `repositories/<owner>/<name>` becomes a repository with one commit on `main`, served with no
credential as `git://git.feature-flow.svc/<owner>/<name>.git` to the hosts only, for the `git` VCS provider
(`remote: "git://git.feature-flow.svc/{repo}.git"`) and `git` library sources. The repositories are made afresh each
time `up.sh` runs or the pod restarts, so nothing pushed to them is kept. To use the API:

```sh
export KUBECONFIG=~/.config/feature-flow/feature-flow.kubeconfig
kubectl -n feature-flow port-forward svc/api 8480 &
kubectl -n feature-flow get secret feature-flow-infrastructure -o jsonpath='{.data.api-token}' | base64 -d > token
ff run start smoke:templates/change --repo trial/app --param ticket_id=T-1 --api http://localhost:8480 --token-file token
```

After restoring the database from a backup, rebuild the run index from Temporal with the hosts' `reconcile` command
(`docs/02` section 5):

```sh
kubectl -n feature-flow exec deploy/orchestration-worker -- /app/feature-flow-host reconcile
```

Network policies (k3s enforces them): Temporal, Postgres, MinIO and the trial Git server accept only the hosts; the agent worker's endpoint
accepts only sandboxes and hosts; sandboxes, in namespace `feature-flow-sandboxes`, reach only DNS, the agent worker and
what their network access opens (below). The hosts' account may manage pods only in the sandboxes' namespace, where Pod Security's
`baseline` level refuses host networking, privileged containers and host paths.

## What sandboxes reach

The Kubernetes sandbox's `network_access` (`docs/07` section 2) labels each sandbox pod `feature-flow/network-access`, and
network policies act on the label. Policies add up: `feature-flow-sandbox` gives every sandbox DNS and the agent worker,
through which it reaches its model, and a second policy adds the mode's part.

| `network_access` | Second policy |
|---|---|
| `internet` (default) | `feature-flow-sandbox-internet`, in `kubernetes/network-policies.yaml` |
| `allowlist` | `feature-flow-sandbox-allowlist`, which you write; the hosts refuse to start without it |
| `none` | None |

A standard network policy matches addresses, not host names, so an allowlist names address ranges, and you keep them up to
date as a service's addresses change. A service behind a shared CDN, such as a public package registry, cannot be told
apart from the CDN's other sites; an internal registry or mirror with its own address can. A network plugin that matches
names (Cilium's `toFQDNs`, for example) can select the same label in a policy of its own beside this one.

```yaml
apiVersion: networking.k8s.io/v1
kind: NetworkPolicy
metadata: { name: feature-flow-sandbox-allowlist, namespace: feature-flow-sandboxes }
spec:
  podSelector:
    matchLabels: { feature-flow/network-access: allowlist }
  policyTypes: [Egress]
  egress:
    - to: [{ ipBlock: { cidr: 10.20.30.40/32 } }]      # yours: your package mirror
      ports: [{ port: 443, protocol: TCP }]
```

The hosts check that the policies exist, not what they allow.

## Behind a TLS-inspecting proxy

The hosts call GitHub, the tracker and the model API trusting the image's public roots (the platform's trust store,
`docs/10` DR20; in a container the image is the platform). Where the network re-signs TLS with its own root, those
calls fail with `UntrustedRoot`; the agent worker's model proxy then answers every model request 502, naming the cause
in its log and in the step's transcript. Give the hosts a bundle of the public roots and your proxy's root, and point
`SSL_CERT_FILE` at it (LOG 322). Sandboxes need nothing for the model: they reach it through the agent worker. A
Kustomize patch for the three deployments, with the bundle as a ConfigMap `trusted-ca` (`ca-bundle.pem`):

```yaml
- op: add
  path: /spec/template/spec/volumes/-
  value: { name: trusted-ca, configMap: { name: trusted-ca } }
- op: add
  path: /spec/template/spec/containers/0/volumeMounts/-
  value: { name: trusted-ca, mountPath: /etc/ssl/trusted, readOnly: true }
- op: add
  path: /spec/template/spec/containers/0/env/-
  value: { name: SSL_CERT_FILE, value: /etc/ssl/trusted/ca-bundle.pem }
```

## A cloud cluster on AWS

The same manifests (`deploy/kubernetes`) with AWS services in place of the k3d ones. This is configuration only; the
engine needs no change. Start from a copy of `distribution-template`.

| Part | On AWS | In `config/installation.yaml` |
|---|---|---|
| Cluster | EKS, with the VPC CNI's network policy support turned on (policies are ignored otherwise) | |
| Images | ECR | `images:` in `kustomization.yaml`; the sandbox's `image` |
| Temporal | Temporal's Helm chart in the cluster, on RDS | `temporal.address`, for example `temporal-frontend.temporal.svc:7233` |
| Record store | RDS for PostgreSQL | `record_store_connection` in the secrets: `Host=<endpoint>;Database=feature_flow;Username=...;Password=...;SSL Mode=Require` |
| Artifact store | An S3 bucket, versioned (`docs/02` section 5, recovery) | `bucket`, `region`; no `endpoint` and no keys: the hosts' service account takes an IAM role (EKS Pod Identity or IRSA) allowed to read and write the bucket |
| Secrets | AWS Secrets Manager, synced into the Secret `feature-flow-secrets` (for example by the External Secrets Operator) | unchanged: the `file` provider reads the synced `secrets.json` |
| API | A load balancer or ingress in front of `svc/api`, with TLS | `api.auth`: your identity provider's issuer and audience |

Temporal's frontend in the cluster should accept only the hosts (their pods carry `feature-flow/host: "true"`), as
`deploy/k3d/services.yaml` does for its services; RDS's security group should accept only the cluster. Sandboxes reach
neither: their policy excludes every private range. Temporal Cloud is not yet possible: the installation has no keys
for Temporal's TLS and API key (planned, `docs/12` R3).
