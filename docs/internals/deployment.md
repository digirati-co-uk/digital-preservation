# Deployment


How the platform is built, what gets deployed, how it is configured, and how to run it on your own machine.

## What gets deployed

Each .NET service has a Dockerfile at the root of the repository and an image in ECR.

> **Where the infrastructure is defined**
>
> Clusters, load balancers, hostnames, buckets and the environments themselves are Terraform, in
> [uol-dlip/preservation-ops](https://github.com/uol-dlip/preservation-ops). That is the authority
> for anything infrastructural; the names below are here only to explain which build output goes
> where. If the two disagree, preservation-ops is right and this page is stale.

| Service | Dockerfile | Image | Runs on |
|---|---|---|---|
| Storage API | `Dockerfile.StorageApi` | `dlip-pres-storage-api` | Fargate |
| Storage API Importer | `Dockerfile.StorageApiImporter` | `dlip-pres-storage-api-importer` | Fargate |
| Preservation API | `Dockerfile.PreservationApi` | `dlip-pres-preservation-api` | Fargate |
| Preservation UI | `Dockerfile.UI` | `dlip-pres-preservation-ui` | Fargate |
| Pipeline API | `Dockerfile.PipelineApi` | `dlip-pres-pipeline-api` | **EC2** |
| Deposit archiver | `Dockerfile.DepositArchiver` | `dlip-pres-deposit-archiver` | AWS Lambda |
| iiif-builder | `src/iiif-builder/Dockerfile` | `dlip-pres-iiif-builder` | Fargate |

The Pipeline API is the odd one out: it spawns external processes (Python, ClamAV, Siegfried) and needs a file system mount of the deposit bucket, so it runs on an EC2-backed ECS cluster rather than Fargate. Everything else runs on the Fargate cluster.

## The build

`.github/workflows/build.yml` runs on every push to `main`, every tag, and every pull request. A first job, `changes`, checks whether the pull request touches `src/DigitalPreservation/`, `.github/` or a `Dockerfile.*`; on a pull request that touches none of them, the jobs below report **Skipped** rather than not running at all - a required status check stays Pending forever for a workflow that was never triggered, but a job skipped by an `if:` satisfies it. Pushes to `main`, tags and manual runs always run everything, regardless of what changed.

1. **SonarCloud analysis** and **build and test** run in parallel, not in sequence - only image publishing waits on the test job:
   - SonarCloud analysis builds the solution (deliberately Debug, for accurate line-coverage attribution) and collects coverage, running the same `--filter 'Category!=Manual'` test set as the build-and-test job below.
   - Build and test: `dotnet build` then `dotnet test` with `--filter 'Category!=Manual'`, so tests that must not run unattended - ones needing a local corpus, a stopwatch, or that are really a fixture generator rather than a test - are excluded from CI. This job, `test-dotnet`, is the required status check on `main`.

2. **Build and push images**, one matrix job per Dockerfile, tagged with the commit SHA, once `test-dotnet` has passed.


`.github/workflows/build_iiifbuilder.yml` does the same for the Python service, on changes under `src/iiif-builder/`. It is separate because the iiif-builder has no part in the .NET solution and changes on its own rhythm.

## The deployment

`.github/workflows/deploy.yml` is called by both build workflows. For each service it re-tags the image that was just pushed with the name of the target environment, then runs `aws ecs update-service --force-new-deployment` against that service so the tasks pick it up. There is no separate artefact: the environment tag *is* the deployment.

A push to `main` deploys to `development` automatically. A pull request deploys only if it carries the `deploy` label. Other environments are reached with a manual `workflow_dispatch`.

Cluster and service names come from GitHub environment variables, so the same workflow deploys every environment. The Pipeline API job uses the EC2 cluster variable; every other job uses the Fargate one.

> **Caution**
>
> The deposit archiver's job re-tags its image but has no step to restart anything, unlike every other
> service. The archiver is a Lambda rather than an ECS service, and re-tagging an image does not update
> a Lambda's code, so do not assume a merge has deployed it.


## Configuration

.NET services are configured the usual ASP.NET Core way: `appsettings.json`, overridden by `appsettings.{Environment}.json`, overridden by environment variables (with `:` written as `__`). In AWS, secrets and environment-specific values arrive as task definition environment variables.

Each service ships an `appsettings.Example.json` showing every section it expects. **Start from that file**, replacing the placeholder values - but read the caution about `DisableAuth` below before you do.

The sections, and what each is for:

### Storage API

| Section | What it configures |
|---|---|
| `ConnectionStrings` | Its own PostgreSQL database, and a read-only connection to Fedora's own database, which the API uses to populate large Containers quickly and to run [search](https://digirati-co-uk.github.io/digital-preservation-docs/storage-api/activity-and-content#fedora-search). |
| `RunMigrations` | Whether to apply EF Core migrations at startup. |
| `Fedora` | Fedora's root URI, admin credentials, request timeout, the OCFL bucket and key prefix, and whether a digest is required on every incoming Binary. |
| `Storage-AWS` | The AWS credential profile and region used for S3. |
| `AwsStorage` | The default deposit working bucket, and the key used for the S3 health check. |
| `Converter` | The public root URI the API mints its own resource URIs against. Get this wrong and every `id`, `content` and activity URI it emits points somewhere useless. |
| `AzureAd` | Identity provider instance, tenant, client id and the audiences accepted on incoming tokens. |
| `KnownClients` | The allow-list of machine callers keyed by the signed `azp`/`appid` claim, each with a friendly name and optionally its own deposit bucket. See [Authentication](https://digirati-co-uk.github.io/digital-preservation-docs/preservation-api/authentication#being-a-known-client). |
| `FeatureFlags` | See below. |
| `ImportExport` | The SNS topic ARNs the API publishes import and export requests to. |

### Storage API Importer

The same sections as the Storage API, minus everything to do with serving HTTP: no `AzureAd`, no `KnownClients`, no `FeatureFlags`. Its `ImportExport` section carries the SQS **queue names** it consumes from, where the Storage API's carries the **topic ARNs** it publishes to. `RunMigrations` is off - the Storage API owns the schema.

### Preservation API

| Section | What it configures |
|---|---|
| `ConnectionStrings` | Its own PostgreSQL database. |
| `RunMigrations` | Whether to apply EF Core migrations at startup. |
| `Storage` | The root URI of the Storage API it calls. |
| `ResourceMutator` | The Storage API and Preservation API roots, used to rewrite URIs in both directions as resources pass through. |
| `Storage-AWS`, `AwsStorage` | AWS profile and region; the default deposit working bucket and health check key. |
| `AzureAd`, `KnownClients` | As for the Storage API. A `KnownClients` entry here can also carry `AllowPipeline` (#410) and `AllowInfectedFiles` (#551). **`AllowInfectedFiles` is off unless set:** that caller can't acknowledge an infected file (`POST /deposits/{id}/infectedfiles/acknowledgements` answers `403`), so an import job of its own that would add or patch a file with a virus is refused with `422`. Set it only for a caller that has a reason to keep infected files; it still has to acknowledge each file by name. A person may always acknowledge. |
| `TokenProvider` | The registration the API uses to obtain its *own* token when calling the Storage API. |
| `PipelineOptions` | The SNS topic ARN pipeline run requests are published to. |
| `AccessConditions` | The standard form: a plain list of the access-restriction values a person can choose, served at `/access-conditions`; `appsettings.Example.json` shows it. `AllowMultipleAccessConditions` beside it allows several per node. |
| `AccessConditionProfileFile` | Replaces `AccessConditions` when set: the path, relative to the content root, of a profile document - restriction vocabulary, the statements chosen instead of a rights statement, their IIIF text, and the matrix that derives a value from them - the Leeds Access Tier (issue #433). **Validated at startup**: a bad profile stops the service with the reasons in the log. The UI has no copy of its own; it fetches the API's and caches it for five minutes. Leeds' `appsettings.DEV.json`, `appsettings.TEST.json` and `appsettings.PROD.json` set it; an empty value in an environment variable holds that environment on the standard list. See [access-condition-profile.md](./access-condition-profile.md) for both forms, holding an environment back, and the Leeds worked example. |
| `RangeTypes` | The logical-range type vocabulary served at `/range-types`. |
| `FeatureFlags` | See below. |

### Pipeline API

| Section | What it configures |
|---|---|
| `Serilog` | Logging. |
| `Storage-AWS`, `AWS` | AWS profile and region. |
| `ApiKeyOptions` | The API key and header name this service authenticates its callers with. It does not use Entra ID. |
| `StorageOptions` | The file system mount path at which the deposit bucket appears. |
| `PipelineToolOptions` | Paths to Python and Brunnhilde, the platform's directory separator, and the name of the folder within a deposit that tools are run over. |
| `PipelineOptions` | The SNS topic ARN and SQS queue name for pipeline jobs. |
| `Preservation`, `ConnectionStrings:PreservationApiBaseUrl` | Where to call the Preservation API back when a run finishes. |
| `AzureAd`, `TokenProvider` | The registration used for those callbacks. |
| `FeatureFlags` | See below. |

### Preservation UI

| Section | What it configures |
|---|---|
| `Preservation` | The root URI of the Preservation API. |
| `Storage-AWS`, `AwsStorage` | AWS profile and region, and the deposit bucket the UI uploads into directly. |
| `AzureAd` | The interactive sign-in registration: tenant, client id and secret, the OIDC callback path, and the scope requested when calling the Preservation API on a user's behalf. |
| `IdentityService` | The Leeds Identity Service root, timeout and API key. |
| `MvpCatalogueApi` | The catalogue API root, query template, timeout and API key. |
| `FeatureFlags` | See below. |

## Feature flags

| Flag | Services | Effect |
|---|---|---|
| `DisableAuth` | Preservation API, Storage API, Importer | Removes authentication entirely. Local development only. |
| `UseLocalHostedServiceForImport` | Storage API | `true` runs imports in the Storage API process; `false` publishes them to SNS for the Importer. |
| `UseLocalHostedServiceForExport` | Storage API | Must be `true`. See [Import processing](#import-processing). |
| `EnableIiifMediaEndpoints` | Preservation API | Enables the anonymous, tokenised IIIF Manifest of a Deposit. The name is historical: the media routes it once also enabled were removed (#261). The placeholder images the manifest paints are always on. |
| `EnableMetsIdNormalisation` | Preservation API | Enables the METS identifier normalisation endpoint and the activity-suppression it needs. |
| `NormaliseMetsIdsOnWrite` | Anything that writes METS | Normalises identifiers every time a METS file is written, rather than only on request. |
| `ShowPipeline`, `ShowNormaliseMetsIds` | Preservation UI | Show or hide those actions in the interface. |

> **DisableAuth in the Storage API example**
>
> `Storage.API/appsettings.Example.json` ships `FeatureFlags:DisableAuth` as `"true"`. Anyone following
> the "start from the example file" advice above gets a Storage API with authentication switched off -
> the flag skips the whole filter stack and the authentication middleware with it. Since the Storage
> API is the only thing that can write to Fedora, this is the worst place in the platform for that to
> be the default. The Preservation API's example correctly ships `"false"`. **Set it explicitly for
> every non-local deployment.**


> **Note**
>
> The Pipeline API's settings files carry `DisableAuth`, but no code in that service reads it - it
> authenticates with `X-API-KEY` unconditionally, so changing `DisableAuth` has no effect.
> `UseLocalHostedServiceForPipeline` is different (issue #352): it now gates the internal
> `POST /pipeline/jobs` endpoint that lets Preservation API deliver pipeline jobs over plain HTTP in
> local development instead of SNS - every deployed environment leaves it unset (false), so that
> endpoint 404s there, but it is read.


## Databases and migrations

Three PostgreSQL databases, owned separately and never shared:

| Database | Owner | Holds |
|---|---|---|
| Preservation | Preservation API | Deposits, import jobs, pipeline jobs, activity, history. |
| Storage | Storage API (and the Importer, read/write) | Import jobs and their results, exports. |
| iiif-builder | iiif-builder | One row per activity stream event it has read. |

The two .NET databases use EF Core migrations, applied at startup when `RunMigrations` is `true`. The iiif-builder's table is created by hand.

Fedora has a database of its own, which the Storage API reads directly - never writes - for search and for some storage-map work.

> **Tip**
>
> Everything in all of these is working state and history. The preserved content is the OCFL in S3, and
> nothing in any database is needed to recover it.


## Import processing

Import is the one part of the system that can be scaled independently, because it is the one part that can run for hours.

* With `FeatureFlags:UseLocalHostedServiceForImport` set to `true`, the Storage API queues jobs on an in-memory channel and a hosted service inside the same process runs them. Simple, and what a developer runs locally.
* With it `false`, the Storage API publishes the job identifier to an SNS topic, which fans out to an SQS queue. The **Storage API Importer** - a separate ECS service built from the same code - long-polls that queue and runs the jobs. The Storage API itself then does no import work at all, and can be scaled for request handling while the importer is scaled for throughput.

Either way the caller sees exactly the same thing: `201 Created` and an Import Job Result to poll.

### Heartbeat and reaping

Whichever mode runs a job, `ImportJobRunner` writes a `last_heartbeat` timestamp (the database's own clock) roughly every `ImportJobs:HeartbeatIntervalSeconds` (default 60) for as long as the job is actually executing. A job whose heartbeat has gone stale for longer than `ImportJobs:HeartbeatWindowMinutes` (default 10) - its processor crashed, or an ECS task was replaced mid-run - is **reaped**: a conditional `UPDATE` marks it inactive and records a `completedWithErrors` Import Job Result with a reason, so the Preservation API learns the job finished and the Archival Group stops being blocked. A job that has never sent a heartbeat (still queued) is never reaped by age - SQS retains a message for up to 14 days, so it may genuinely not have been picked up yet.

Two things trigger a reap: queuing a new job for the same Archival Group (`GetActiveJobsForArchivalGroup`), and `ImportJobReapService`, a periodic sweep in the Storage API (`ImportJobs:ReapSweepIntervalMinutes`, default 5) that checks every Archival Group, not just one a caller happens to be touching right now - without it, a group whose only job was abandoned would stay blocked until a human intervened. The sweep's reap is idempotent, so it is safe to run on more than one Storage API instance at once.

**A job that dies during its commit is reconciled, not reaped** (#444). Fedora finishes a commit even when the importer that sent it has gone, so failing such a job would put the deposit into Error while the Archival Group has a new version. Immediately before the commit `PUT`, `ExecuteImportJobHandler` records `commit_started` and `commit_transaction` on the job, and saves its result with the source version and the lists of what was added, patched, renamed and deleted. Neither reap path fails a stale job with that record:
- the inline reap in `GetActiveJobsForArchivalGroup` runs inside an HTTP request and can't wait for a commit, so it leaves the job Active, still blocking the group. That can last until the reconciler gives up, up to `ImportJobs:CommitReconcileGiveUpMinutes` (12 hours by default), and every request to queue an import for the group meanwhile gets `409 Conflict`. That is intended: a commit Fedora may still be finishing mustn't have another import started on top of it. If a group is refused for longer than you expect, look for its job with `select id, commit_started, commit_transaction, last_heartbeat from import_jobs where active and archival_group like '%<path>%'`, and see the [wedged Archival Group runbook](./wedged-archival-group.md) before changing anything;
- the sweep hands it to `ImportJobCommitReconciler`. That asks Fedora about the transaction each sweep until it answers 404 or 410 (each GET has its own timeout, `ImportJobs:CommitReconcileTransactionCheckSeconds`, default 60, so a long commit can't hold up the sweep; not answering in time counts as still committing), then decides the outcome from S3 and Fedora together (`CommitOutcomeVerifier`, #459): S3's head version must have moved, Fedora must list the same number of versions, and one resource the job changed must show it: one it added must be there, or one it deleted gone, or one it renamed must have its new name, or one it replaced must have its new digest. A Fedora read that fails counts as a disagreement, never as "the commit didn't happen". It records Completed with the new version, or `completedWithErrors` saying what happened. If S3 has the version and Fedora doesn't, the message points at the [wedged Archival Group runbook](./wedged-archival-group.md), state 3. A transaction still unfinished after `ImportJobs:CommitReconcileGiveUpMinutes` (default 720) is recorded as unconfirmed.

Nothing reconciles at importer start-up: a new importer starts while the old one may still be committing. The reconciler assumes there is **one Fedora** (preservation-ops #441): only the Fedora that issued a transaction knows it, so with two behind the load balancer a GET could reach the other, answer 404, and be taken to mean the commit had finished. The same S3-then-Fedora check runs when the importer survives but can't trust the commit's own response (#383).

An Archival Group has at most one active import job. Queuing refuses a second with `409 Conflict`, and a partial unique index on `import_jobs(archival_group) WHERE active` (`ix_import_jobs_archival_group_one_active`) enforces it, so two requests that arrive together can't both get past the check (#460). The migration that adds the index first ends any duplicates already there: in each group it keeps the job most likely to be real (one whose commit has started, then the latest heartbeat, then the newest), and records a `completedWithErrors` result on the others, citing #460.

Startup fails fast if `HeartbeatIntervalSeconds` is configured at or above `HeartbeatWindowMinutes × 60`, since that would let a live job's own gaps between heartbeats be mistaken for abandonment.

### Concurrent jobs, and Fedora's staging disk (#446, #461)

An importer runs up to `ImportJobs:MaxConcurrentJobs` jobs at once (default **1**, the behaviour before #446), one per worker loop. They are always for different Archival Groups, because a group has at most one active job (#460, above). Above 1, startup requires `ImportJobs:StagingBudgetBytes`: concurrent jobs are what can fill Fedora's staging disk.

**Only set `MaxConcurrentJobs` above 1 in an environment that runs Fedora 7.1.0.**
- **Why:** fcrepo#2383, only in `fcrepo-7.1.0`, sorts the `containment` rows a commit updates (one per parent that gained or lost a child), and fixes Fedora's retry when a lock fails.
  - **Our imports can't produce that deadlock**, on any version. A deadlock needs two commits that share at least two parent rows, taken in opposite orders. `FedoraClient.ContainerCanBeCreatedAtPath` refuses to create an Archival Group unless every ancestor already exists as a Container, so a group's containment parent is always its URI parent. Everything else a job adds is inside its own group, and only one job runs per group. So two jobs share at most one parent row: the container the group sits in.
  - **The rule stays anyway.** It costs nothing, every environment is moving to 7.1.0, and #2383's retry fix covers any lock failure, not just this deadlock.
  - **What #446's check C showed** (two new groups under one parent, three times): two commits adding a child to the same parent don't block or fail each other.
- **After a rollback to 6.5.1,** set the importer back to one job before it starts (section F, step 9).

**Admission.** Before a job opens its Fedora transaction, `ImportJobRunner` asks `ImportJobResultStore.TryAdmit` for room. Fedora holds every byte of an import on its own disk until the commit: measured on dev, the content's size plus about 0.1%, freed partway through the commit, once the content is in S3.
- **The estimate** is the sum of the sizes of the binaries the job adds or replaces, plus `ImportJobs:StagingAllowancePerResourceBytes` (default 64 KiB) for each resource it touches.
- **The budget** is `ImportJobs:StagingBudgetBytes`: a configured number, not a reading of free space, so that several importers deciding at once agree. Set it from the size of Fedora's staging volume, below the staging-disk alarm: 75% of the filesystem is suggested (about 790 GB on a 1,000 GiB volume). Unset (the default), every job is admitted without counting.
- **Admission runs under a Postgres advisory lock,** so admissions take turns across every importer. It admits the job only if its estimate fits beside the reservations of the jobs already active, and no older job is waiting for room (first come, first served, so a stream of small jobs can't hold up a large one).
- **Admitting writes the reservation (`staging_reserved_bytes`) and the job's first heartbeat in one statement.** That also claims the job: a second delivery of its message, which SQS allows, finds it already started and is ignored. This holds whether or not a budget is set.

**When it doesn't fit:**
- **A job whose estimate is bigger than the whole budget** is failed at once, before anything reaches Fedora, saying so.
- **Any other job waits:**
  - `staging_waiting_since` is stamped on its row.
  - The importer sends it back to its own SQS queue with a delay of `ImportJobs:StagingWaitDelaySeconds` (default 300; at most 900, SQS's limit). The importer's role needs `sqs:SendMessage` on its queue for this.
  - It has no heartbeat, so it isn't reaped.
  - Each refusal re-stamps `staging_waiting_since`. If the importer died before re-sending it, nothing tries the job again, so `ImportJobReapService` queues it again once it hasn't been tried for twice the delay.
  - **One gap is left:** if `TryAdmit` fails on a database error and the re-send then fails too, the row has no `staging_waiting_since`, so the sweep can't find it. It stays active with no heartbeat, like any lost message (below). Cancel it with `POST /import/{jobId}/cancel`.

**Release.** A reservation counts only while its job is active, so every way a job ends releases it, with no separate step: completion or failure, a reap, a commit reconciled or a job cancelled. The reap is safe because its 10-minute window is longer than Fedora's own cleanup of an abandoned transaction's staging (twice `fcrepo.session.timeout`, 6 minutes by default). **Don't run imports while Fedora's session timeout is raised** for a rollback reindex (#452).

**The other two limits of #446,** which aren't enforced in code:
- **Fedora's database pool** (HikariCP, 10 connections by default): a commit holds 2 for its whole length, and each binary `PUT` holds 1. Two concurrent jobs use at most 6. Dev's Fedora metrics (`DLIP/Fedora`, `hikaricp_connections_active` and `_pending`) show the real figure. Raise `fcrepo.db.max.pool.size` before going much past 3.
- **The importer's memory:** jobs stream their content, and one 38.7 GB import peaked at 111 MB of the importer's 4 GB on dev.

A row that is already stuck with **no** heartbeat at all - the dead-lettered SQS messages from #245, or any job that was mid-run on the old (pre-heartbeat) importer when this deployed - is never reaped by this mechanism, by design: nothing here can tell "genuinely still queued" apart from "will never run again" for a job that never started. For those, an operator calls `POST /import/{jobId}/cancel` on the Storage API with a JSON body `{"reason": "..."}` (#366) - machine-auth only, like every other route on `ImportController`. It refuses a job that has a heartbeat (that one belongs to the automatic reap above) or is already inactive, and records a `completedWithErrors` result with the given reason, same as an automatic reap - including for a row old enough to predate the "waiting" result Preservation API now writes at queue time, where it synthesises a minimal one from the originally submitted job instead. This replaces the raw `update import_jobs set active = false where id = …` SQL that was previously the only remedy.

Export has the same shape of switch but only one working setting: `UseLocalHostedServiceForExport` must be `true`, because the separate export service has not been written and the Storage API throws on startup otherwise. Exports are queued on an in-memory channel bounded at ten, so a restart loses anything still waiting.

### Reaching Fedora: the route, two network timeouts, and what guards each

**The Storage API and the importer reach Fedora through an internal load balancer** (`mx-internal`, #440, RFC 010 T1): **on dev since 8 December 2026; test and production still use the `mx-private` route below until section E is applied there.** They reach it as `http://fedora-<env>.internal.dlip.digirati.io/fcrepo/rest/` - their `Fedora__Root`. The name is in a private Route 53 zone, `internal.dlip.digirati.io`, that only the environment's own VPC can see, so that traffic never leaves the VPC. It is plain HTTP, as in DLCS: the hop from any load balancer to Fedora was already HTTP. Security groups let only the Storage API and the importer reach `mx-internal`. (Its own egress is open, as the module sets it; it forwards only to Fedora's target group.) Fedora builds the URLs in its responses from the host and scheme it is called with, and the Storage API strips `Fedora__Root` from them, so the two must match exactly. One stored value holds a Fedora URL: `import_jobs.commit_transaction`, the transaction a commit started in. The reconciler rebuilds it on the current `Fedora__Root` before using it (#540), so a job interrupted across the switch still finds its transaction. #440 has the scan that found it.

Fedora is also still on the internet-facing `mx-private` ALB, as `https://fedora-<env>.dlip.digirati.io`, behind its IP allow-list. That is the route for local development and anyone calling Fedora directly, such as the runbook in `wedged-archival-group.md`. The UI and the importer still reach the Storage API and Preservation API that way too, through the NAT gateway. Fedora itself never calls back into either API.

Two limits matter for anything long-running, and they are easy to mistake for one another, or for Fedora itself being slow (issue #350 traces a real 2025 incident where they were):

- **The NAT gateway's fixed 350s idle timeout,** on the routes that still cross it - before #440, every request to Fedora did. A connection silent for longer than that loses its NAT mapping, and the next packet on it fails - a broken pipe on a slow GET, or what looks like a hung PUT, even though Fedora already wrote the response: the ALB just can't deliver it back through the expired mapping. **TCP keepalive** (`DigitalPreservation.Core/Web/HttpClientBuilderX.cs`, `ConfigureTcpKeepAlive`) guards this - a probe sent every `keepAliveInterval` once a connection has been idle for `keepAliveTime` keeps the NAT mapping alive for as long as the connection is genuinely still in use. Configured on every client that talks to Fedora, Storage API or Preservation API; currently 120s idle / 30s interval / 5 retries - a dead connection is noticed in about 270s, comfortably under the 350s NAT limit and far faster than a naive 120s/60s/60 would manage (issue #383 review point 7). On the internal path it stays, as dead-peer detection: without it, a connection to a Fedora task that has gone would hang until the client's one-day timeout.
- **The ALB's own idle-timeout ceiling** (around 4,000s). Nothing resets this one, and nothing normally needs to - but a single commit PUT on a very large import, over about 66 minutes, can run past it. The ALB then answers the PUT with a 504, and the handler treats that as an unknown outcome (see "A returned commit" below), not a failure.

**Fedora's own transaction expiry** is a third, unrelated timer: an atomic transaction (`fcr:tx`) expires after 3 minutes of *Fedora-side* inactivity (its default `fcrepo.session.timeout`, not overridden here) - nothing to do with the network. `ExecuteImportJobHandler` keeps a transaction alive with a periodic `POST` to it (`FedoraTransactionMonitor`) for as long as the import loop is still adding, patching or deleting resources, and checks the result of each keep-alive: if Fedora no longer recognises the transaction - it expired during a stall long enough to pass that 3 minutes - the loop fails the job early rather than writing further into a transaction that is already gone, or reaching a commit whose outcome would then be undefined.

**A returned commit still isn't automatically trustworthy.** `FedoraClient.CommitTransaction` records the commit PUT's HTTP status but does not throw for a non-2xx one, so the handler checks it explicitly: only a 2xx is a plain success. A 502, 503 or 504 from the ALB, or a connection error (TCP keepalive finding a dead connection, or the Fedora client's own one-day timeout), says nothing about whether Fedora committed. For those the handler waits for the transaction to finish - a `GET` on it answers 404 or 410 only once the commit is over - and then checks the Archival Group's version in S3 and in Fedora (`CommitOutcomeVerifier`, #383 and #459), rather than assuming either outcome, and rather than a full read of the group - which, for a wide one, can itself take 10-30 minutes (#244).

Nothing watches the commit while it runs (#451, RFC 010 T13). `FedoraTransactionMonitor` used to poll the transaction every 30 minutes during the commit and cancel the PUT if Fedora said it was gone. It was removed because Fedora only says that once the commit has finished, when the PUT has its own answer; and past the transaction's 3-minute expiry the poll's `GET` blocked until the commit ended, so it was a second long request on the same path rather than a quick check. The keep-alive before the commit stays: Fedora needs it.

### Fedora and importer task retirements

AWS retires Fargate tasks for patching about once a week, at a time it chooses. Fedora's service stops the old task before starting the new one (#441), so for Fedora a retirement is an outage of a few minutes that fails any import in flight. For the importer, a running import is killed, and the heartbeat reap above eventually fails it. Before #441, ECS started the replacement first: production ran two Fedoras on one OCFL store on 9, 17 and 29 October 2026, and the production importer was replaced on 10 November 2026, with no deploy (#464).

preservation-ops (#464) sends these to the ops Slack channel. **The first, the retirement alert, isn't applied yet** (row A of the status table below); the four Fedora alarms are on dev only.

| Alert | Means |
|---|---|
| **ECS task retirement scheduled** | AWS has scheduled tasks for retirement. The message gives the start of the window and the affected tasks, for every environment. AWS gives 14 days' notice. |
| `{env}-fedora-more-than-one-healthy` | Two Fedora tasks are healthy at once. Since #441 this shouldn't happen, even during a deploy: an old task hasn't stopped, or the service has lost its deployment settings. Stop the older task. |
| `{env}-fedora-unhealthy` | A Fedora task has failed its health check for 3 minutes. |
| `{env}-fedora-not-running` | No Fedora task has run for 3 minutes. |
| `{env}-fedora-staging-disk-filling` | Fedora's EBS volume, where it stages transactions before committing them to S3, is over 80% full. |

**When a retirement notice names Fedora or the importer,** restart that service yourself before the window opens, so AWS has nothing left to retire:

1. Pick a quiet time, before the window's start, when nobody is depositing.
2. Check no import is running. On the Storage API database, `select id, archival_group from import_jobs where active and last_heartbeat > now() - interval '2 minutes'` should return nothing; wait for any job it returns to finish. An active job with no recent heartbeat is still queued, and survives a restart in SQS.
3. Restart the service: `aws ecs update-service --cluster <cluster> --service <service> --force-new-deployment`. The new task runs on patched infrastructure, so AWS won't retire it.
4. For Fedora, expect it to be unavailable while the old task stops and the new one starts on a new EBS volume. If that takes more than 3 minutes, the not-running alarm fires, and recovers once the new task is running. The more-than-one-healthy alarm should stay OK; if it fires, stop the older task by hand.

A notice for any other service needs no action beyond a restart at a convenient time: the APIs and the UI hold no long-running work.

## Rolling out the RFC 010 changes to test and production (#465)

This is the plan for taking steps 1 to 3 of #439 from dev to test and production, and for undoing each change. It must be agreed before any of them reaches test or production. Section E covers #440. Section F covers #452, the Fedora 7.1.0 upgrade, rehearsed on dev. #443 needs no section: its setting stays off (decision D2).

### What changes, and where it is now

Status as of 21 December 2026:

| Change | What it does | Restarts | Dev | Test | Production |
|---|---|---|---|---|---|
| **A.** preservation-ops #85, `support` | Task-retirement alert to Slack, and a 14-day retirement notice (account-wide) | Nothing | Not applied (one stack for the whole account) | | |
| **B.** preservation-ops #85, per environment | The four `{env}-fedora-*` alarms | Nothing | ✅ applied | – | – |
| **C.** preservation-ops #89 + #92 + #102 | Fedora: one task at a time (#441), the S3 timeout (#442), INFO logging (#448), a bootstrap that logs property names (#102 gives test and production that bootstrap image) | **Fedora** | ✅ applied and tested (#92 merged 2 Dec; #102, test and production only, merged 17 Dec) | – (task definition `dlip-pres-test-fedora:5`, the old bootstrap image) | – (`dlip-pres-prod-fedora:6`, the old bootstrap image) |
| **D.** A release from `main` that includes #505 | **Not just #505:** every service `deploy.yml` deploys, carrying everything merged since each environment's current version. #505 adds the commit record and reconciler (#444), the outcome check (#459) and one active job per group (#460) | **All seven services** (see D) | ✅ `main` deployed and tested (30 Nov) | – runs `v1.4.0` (since 26 Nov): the release brings 189 commits from 54 pull requests (21 Dec), and **5 migrations** | – runs `v1.4.0` (since 7 Dec), the same as test, so the release brings the same |
| **E.** preservation-ops #94 | The Storage API and importer reach Fedora through an internal load balancer, over HTTP (#440, decision D3) | **Fedora, the Storage API and the importer** | ✅ applied and tested, 8 Dec (results on #440). Confirmed again on 21 Dec by a 38.7 GB import: no Fedora requests on `mx-private`, and 0.045 GB through NAT (40.41 GB before #440) | – | – |
| **F.** Fedora 7.1.0 (#452, decision D5). Dev: uol-dlip/preservation-ops#96, then #97 | Fedora's image moves to `7.1.0-tomcat10`, with the S3 acquisition timeout. Its database is migrated, and can't go back without the copy | **Fedora** | ✅ **On 7.1.0 since 10 Dec, 16:14 UTC** (preservation-ops#97; 7.0.0 from 13:46 that day). Every gate passes, and the whole rollback rehearsal passed again from 7.1.0 on 14 Dec (R8). Metrics through preservation-ops#99. Results on #452 | – (6.5.1) | – (6.5.1) |
| preservation-ops #98 | A switch for Fedora's session timeout, raised for reindexing after a rollback (F) | **Fedora**, when switched | ✅ applied (dev only) | – (needed before F) | – (needed before F) |
| preservation-ops #100 | Two concurrent import jobs, each admitted against a Fedora staging budget (#446, #461). The code is in D; this turns it on | **The importer** | ✅ applied, tested 16 Dec (#446, #461) | – (only after F, on 7.1.0) | – (only after F, on 7.1.0) |
| digital-preservation #516 | Runbook corrections | Nothing | Documentation (merged 2 Dec) | | |

### Before any window

- **Apply from `main`, never from a branch.** preservation-ops #92 merged on 2 December, so `main` matches what dev runs.
- **Make the importer idle by scaling it to zero for the window.** Checking for no active jobs isn't enough on its own: a job queued during the window would start in the middle of a restart.
  1. Check nothing is running. On that environment's Storage API database:
     ```sql
     select id, archival_group, last_heartbeat, commit_started from import_jobs where active;
     ```
     Expect no rows. An active job with a heartbeat **in the last 10 minutes** is running (10 minutes is the heartbeat window), so wait for it to finish.
  2. Scale the importer down: `aws ecs update-service --cluster dlip-pres-<env> --service dlip-pres-<env>-storage-api-importer --desired-count 0`. Wait until its running count is 0.
  3. Jobs queued during the window wait in SQS.
  4. At the end of the window, scale it back up (`--desired-count 1`). The queued jobs then run.
- **For D, also make the pipeline idle.** D restarts the Pipeline API, which kills any run in progress. On the Preservation API database, `select id, deposit, status from pipeline_run_jobs where status in ('waiting','processing','metadataCreated')` should return no rows.
- **Tell anyone depositing in that environment.**
- **Run Terraform from a checkout with LF line endings, or always use `-target`.** From a Windows checkout, an untargeted plan in `infrastructure/<env>/services` also wants to replace the EC2 capacity provider's launch template: CRLF in `user_data`. That change isn't real, so don't apply it.

### The order

**Within an environment:** B, then C, then D. B and C can share a window. D can be a different day.
- B first, so its alarms watch C's Fedora restart.
- C and D are independent: D's code works against the old and the new Fedora settings.

**E needs C's window.** On ops `main`, `module.fedora` includes #94's second load balancer, so C's `-target=module.fedora` plan can't run until E's base step is applied, and it then makes E's Fedora change too. Do them together: apply E's base before the window, then apply C and E's services in one window, with one Fedora restart. #440 asks for this ("ideally in the same window as #441"). **Gate:** D3, decided on 8 December 2026 (#440, recorded in ADR 001 by digital-preservation-docs#101), **and Frank's explicit agreement recorded on #440** before test, as Tom's review there asks: D3 changes the network path and the security posture. Still open after E, and not gates for it: #543 (a commit longer than the 4,000 s idle cap), #544 (HTTPS on the internal path) and #440's step 7 (taking Fedora off `mx-private`).

**F comes last, and alone.** It needs the code that reads both Fedora versions (digital-preservation#545) to have been released to the environment first, on 6.5.1, and it gets its own window with no release going out. Section F has its own gates.

**Across environments:** dev (done), then test, then production. Move on only when:

| Before | What must be true |
|---|---|
| **Test** | Dev testing is recorded on #441, #442, #444, #447, #448, #459 and #460 (done 1 to 2 Dec). #92 is merged (done 2 Dec). #516 is merged (done 2 Dec). This plan is agreed |
| **Production** | On test: C's required forced restart (C, step 6) showed one Fedora at a time, the bootstrap logs the S3 timeout, Fedora logs at INFO, a small and a large import complete, and test has run for **a week** with no alarms besides the expected ones. A week probably includes one real AWS task retirement, the event this work is for. **For D, also:** #491 (the release gate for #434's access conditions) is cleared, and D's pre-checks have been run on **production's** databases. **Check #491:** production has run `v1.4.0`, which includes #434, since 7 December |

### A. The retirement alert (once, account-wide)

From `infrastructure/support`:
```bash
terraform plan -target=aws_ecs_account_setting_default.fargate_task_retirement_wait_period \
  -target=aws_sns_topic.ecs_task_retirement -target=aws_sns_topic_policy.ecs_task_retirement \
  -target=aws_sns_topic_subscription.ecs_task_retirement_to_slack -target=aws_lambda_permission.ecs_task_retirement_to_slack \
  -target=aws_cloudwatch_event_rule.ecs_task_retirement -target=aws_cloudwatch_event_target.ecs_task_retirement -out=retirement.tfplan
terraform apply retirement.tfplan
```
- **Expect:** 7 to add, nothing else.
- **Check:** `aws ecs list-account-settings --effective-settings --name fargateTaskRetirementWaitPeriod` shows `14`.
- **Rollback:** `terraform destroy` with the same targets. Nothing restarts.

### B. The Fedora alarms (per environment)

From `infrastructure/<env>/services`: `terraform plan -target=module.fedora_alarms`, then `apply`.
- **Expect:** four alarms, or three if Fedora has no EBS volume, all `OK` and pointing at the Slack topic.
- **Rollback:** `terraform destroy -target=module.fedora_alarms`. Nothing restarts.

### C. Fedora: #89, #92 and #102 together (per environment, one restart)

**Before the first window, once: merge preservation-ops #102.**
- **What it does:** moves test's and production's `bootstrapper_image` to `…:b693bce…`, the bootstrap that logs property names (#442). #92 moved only dev's.
- **Why first:** this section plans from `main`. Without #102 merged, step 2's plan shows no bootstrap image change, and step 5's bootstrap log check fails.
- **Merging applies nothing.** Step 4's apply does, in this same restart, so there's no extra restart.

1. **Scale the importer to zero,** after checking nothing is running (see Before any window). Scale it back up after step 6.
2. From a `main` checkout, in `infrastructure/<env>/services`: `terraform plan -target=module.fedora -out=fedora.tfplan`.
   - **Expect:** the task definition is replaced, and the service updated in place.
   - **The only real differences:** `deployment_minimum_healthy_percent` 100 → 0, `deployment_maximum_percent` 200 → 100, `FC_fcrepo_ocfl_s3_timeout_connection_seconds = 300`, `CATALINA_OPTS` with `-Dfcrepo.log=INFO -Dfcrepo.log.kernel=DEBUG`, and the bootstrap image `…:b693bce…`.
   - **Stop if Fedora's own image changes.** It must stay `6.5.1-tomcat9@sha256:7f82…`.
3. **Note the current task definition revision for rollback:** test `dlip-pres-test-fedora:5`, production `dlip-pres-prod-fedora:6`.
4. `terraform apply fedora.tfplan`. **Fedora restarts.** On dev it was down for about 3 minutes while a new EBS volume attached. This first deployment may still use the old settings and overlap two tasks, so watch `{env}-fedora-more-than-one-healthy`.
5. **Check:**
   - `aws ecs describe-services … --query "services[0].deploymentConfiguration"` shows `0` and `100`;
   - the bootstrap log has `wrote property "fcrepo.ocfl.s3.timeout.connection.seconds"`. This is #102's image at work, and it completes #442's "done when" for this environment;
   - Fedora's startup log has `Command line argument: -Dfcrepo.log=INFO` and `-Dfcrepo.log.kernel=DEBUG`;
   - Fedora is healthy behind the load balancer;
   - a small import completes, and Fedora's log shows its `Committing transaction` and `Committed transaction` lines.
6. **Required on test** (the gate for production depends on it): with the importer still scaled to zero, force one more restart (`aws ecs update-service --force-new-deployment`). Watch the target health every few seconds, and confirm there's never more than one healthy Fedora (#441). Step 4's own deployment can't show this, because it may still run under the old settings. On production, this step is optional.

**Rollback** (restarts Fedora again, so do it with the importer scaled to zero):
- **Quickest:**
  ```bash
  aws ecs update-service --cluster <cluster> --service <env-fedora> --task-definition <previous revision> \
    --deployment-configuration "maximumPercent=200,minimumHealthyPercent=100"
  ```
  This restores 100/200 in the same call, so **this rollback deployment itself can briefly run two Fedoras**. That's harmless with the importer idle, but expect the `more-than-one-healthy` alarm. Then revert the change in preservation-ops, and plan, so Terraform matches again.
- **Or:** revert in preservation-ops first, then plan and apply `-target=module.fedora`.
- **Partial rollback is possible.** Restoring one of the three settings alone (for example only the log level) means a new commit to the module, then this same procedure.

### D. A release that includes #505 (per environment)

**D is a full release, not a two-service change.** `deploy.yml` deploys **seven** services: the Storage API, the importer, the Preservation API, the Preservation UI, the IIIF builder, the Pipeline API and the deposit archiver. A release from `main` carries everything merged since each environment's version, not only #505. Since `v1.4.0`, that's 189 commits from 54 pull requests (as of 21 December), including:
- #505 itself;
- infected files refused at import and acknowledged on the deposit (#551, #555);
- concurrent imports within a staging budget (#446, #461, #569). **Off by default:** `MaxConcurrentJobs` stays 1 until preservation-ops #100's equivalent is applied, after F;
- clearer import failures (#578), folder listings and search that skip deleted items (#575), and folder deletes without purge reported correctly (#581);
- the IIIF projection (#499, #503);
- entered extents (#510);
- the virus check change (#509), which can end a pipeline run `completedWithErrors`.

**Test and production now start from the same place:** both have run `v1.4.0` since production was deployed on 7 December.

| | Runs now | The release brings | Migrations it runs | Gate |
|---|---|---|---|---|
| **Test** | `v1.4.0`, since 26 November | 189 commits, including #505 | **5** (3 Storage API, 2 Preservation API) | This plan agreed |
| **Production** | `v1.4.0`, since 7 December (deployed from the `v1.4.0` tag) | The same as test | The same **5** | The week on test, and #491 (#434's release gate). **Check #491:** production already runs `v1.4.0`, which includes #434 |

**Can the old code run against each migration's schema?** This decides whether a rollback can leave a migration in place.

| API | Migration | First in | What it does | Old code against it |
|---|---|---|---|---|
| Storage | `Add LastHeartbeat to ImportJob` | `v1.4.0` | Nullable column `import_jobs.last_heartbeat` | ✅ ignores it |
| Storage | `Add CommitStarted to ImportJob` | #505 | Nullable columns `commit_started`, `commit_transaction` | ✅ ignores them |
| Storage | `Add one active import job per Archival Group index` | #505 | Unique partial index on active `import_jobs`. **Ends existing duplicate active jobs first** | ✅ its own check still answers 409. Only a true race gets a 500 instead, which is no worse than before |
| Preservation | `SuppressSeedArchivalGroupEvent` | `v1.4.0` | Data only: sets `suppressed = true` on the seed event row (`id = -1`) | ✅ no schema change |
| Preservation | `PipelineRunJobsOneActivePerDeposit` | `v1.4.0` | Unique partial index: one active pipeline run per deposit. **No clean-up step: if production already has duplicates, the migration fails and the Preservation API won't start** | ✅ once it's in place: a second active run for a deposit is refused (a 500 for the old code). **Run the pre-check below first** |
| Preservation | `AddDownloadRequests` | `v1.4.0` | New table `download_requests` | ✅ ignores it |
| Preservation | `AddInfectedToPipelineRunJobs` | #555 (merged) | Nullable column `pipeline_run_jobs.infected` (#551) | ✅ ignores it |
| Preservation | `AddInfectedFileAcknowledgements` | #555 (merged) | New table `infected_file_acknowledgements` (#551) | ✅ ignores it. **But old code doesn't refuse infected files at all,** so a rollback takes the check away |
| Storage | `Add staging reservation to ImportJob` | #569 | Nullable columns `staging_reserved_at`, `staging_reserved_bytes`, `staging_waiting_since` (#461) | ✅ ignores them |

**#555 and #569 are merged,** so the release runs all five migrations not marked `v1.4.0`. The `v1.4.0` rows have already run on test and production.

So **rolling back leaves all of these migrations in place.** Don't run any `Down` migration without a specific reason.

**Steps:**
1. **Make the release:** tag `main` (for example `v1.5.0`). The build pushes every service's image, tagged with the commit SHA and the version.
2. **Pre-check on that environment's Storage API database. Expect no rows:**
   ```sql
   -- Duplicates that #505's migration will end as completedWithErrors. Look at each one first.
   select archival_group, count(*), array_agg(id order by received) as job_ids
   from import_jobs where active group by archival_group having count(*) > 1;
   ```
   (The Preservation API's one-active-pipeline-run index came with `v1.4.0`, so it is already in place on both environments.)
3. **Know the rollback images: `1.4.0`, on both environments.**
   - The images tagged `1.4.0` were built from the `v1.4.0` tag on 7 December, and are what production runs. They keep that tag when the release takes `production`, so the 30-day expiry of untagged images doesn't touch them.
   - Test's running images were built from the same tag on 26 November, but carry only the `test` tag, so they become untagged and expire once the release takes it. That's fine: roll test back to `1.4.0` as well, the same code.
4. **Make the importer and the pipeline idle** (see Before any window). This deployment restarts them **with the old code still running the import**, and the old code can't reconcile an import it kills.
5. **Deploy** the release to the environment with `deploy.yml` (manual `workflow_dispatch`). The two APIs run their migrations at startup.
   - **The deposit archiver is a Lambda.** Re-tagging its image doesn't update it (see the caution in The deployment). Check whether the release changes it. If it does, update the Lambda's image as a separate step.
6. **Check:**
   - each API's log has `Running migrations: …` listing the expected migrations;
   - the Storage API logs `Starting ImportJobReapService`;
   - `select indexdef from pg_indexes where indexname = 'ix_import_jobs_archival_group_one_active'` shows `CREATE UNIQUE INDEX … (archival_group) WHERE active`;
   - all seven services are running their new images;
   - the UI loads;
   - a small import and a small pipeline run complete;
   - during the import's commit, `import_jobs.commit_started` and `commit_transaction` are set;
   - `import_jobs` has the `staging_reserved_at`, `staging_reserved_bytes` and `staging_waiting_since` columns, and jobs still run one at a time (`MaxConcurrentJobs` unset).

**Rollback:** redeploy the previous images, all seven together:
- **test and production:** `1.4.0` (step 3).

Use `deploy.yml`, or re-tag each image with the environment's name and force a new deployment of each service. Leave the migrations in place, as above.

### E. Fedora on a private path: #94 (per environment, in C's window)

What it adds, per environment:
- a private Route 53 zone, `internal.dlip.digirati.io`, visible only inside that VPC;
- an internal load balancer, `mx-internal`, with access logs under `mx-internal/`;
- Fedora registered on it, as well as on `mx-private`;
- two security groups: only the Storage API and the importer can reach it;
- `Fedora__Root` for those two services becomes `http://fedora-<env>.internal.dlip.digirati.io/fcrepo/rest/`.

Nothing else changes for anyone else: Fedora stays on `mx-private` until #440's step 7.

1. **Base, any time before the window (restarts nothing).** From `infrastructure/<env>/base`, apply the logging bucket's policy **on its own first**, so it has taken effect before the load balancer turns on access logging. Then apply the rest:
   ```bash
   terraform plan -target=aws_s3_bucket_policy.allow_lb_logging -out=policy.tfplan
   terraform apply policy.tfplan
   terraform plan -target=aws_route53_zone.internal -target=module.multiplexor_internal \
     -target=aws_s3_bucket_policy.allow_lb_logging -target=aws_s3_bucket_lifecycle_configuration.logging -out=base.tfplan
   terraform apply base.tfplan
   ```
   - **Expect:** first 1 to change (the policy), then 5 to add and 1 to change (the lifecycle), nothing destroyed.
   - **Why the policy goes first:** on dev, applied together, the load balancer turned on access logging before the new bucket policy had taken effect and failed with `InvalidConfigurationRequest: Access Denied for bucket: dlip-pres-logging`. A second plan and apply recovered, replacing the still-unused load balancer. **If it happens anyway,** plan and apply again.
   - **Check:** `aws elbv2 describe-load-balancers --names <name>` (`test-mx-internal` or `prod-mx-internal`; dev's is `dlip-pres-mx-internal`) shows `internal` and `active`. The load balancer's attributes show `access_logs.s3.prefix = mx-internal` and an idle timeout of 4000.
2. **The database scan, before the window.** Run the scan from #440 on that environment's Storage API and Preservation API databases.
   - **Expect:** no Fedora host or `fcrepo` path, except in `import_jobs.commit_transaction`.
   - Other hits on dev were all false positives: paths like `kickoff/fedora-camp/…` and file names like `Fedora-Usage-Principles.docx`.
3. **At the start of the window,** as well as scaling the importer to zero (Before any window), check that no job is mid-commit. On the Storage API database:
   ```sql
   select id from import_jobs where active and commit_transaction is not null;
   ```
   **Expect no rows.** Before digital-preservation#540, the commit reconciler asks about a stored transaction on the host it was recorded with, so a job saved mid-commit would keep the old Fedora host.
   - #540 is merged (8 December 2026), so **any release from `main` after that carries it, including release D.**
   - **If D has reached this environment before E,** the reconciler uses the current Fedora root, and this check is a precaution.
   - **If not,** which is the order above (C, with E, before D), **the check is essential.**
   - Run it either way.
4. **Services, with C.** From `infrastructure/<env>/services`, plan C and E together, with `-target`:
   ```bash
   terraform plan -out=services.tfplan \
     -target=module.fedora -target=module.storage_api -target=module.storage_api_task \
     -target=module.storage_api_importer_task -target=aws_ecs_service.storage_api_importer \
     -target=aws_security_group.fedora_from_internal_lb -target=aws_security_group.fedora_internal_client \
     -target=aws_vpc_security_group_egress_rule.fedora_internal_client_to_lb \
     -target=aws_vpc_security_group_ingress_rule.fedora_from_internal_lb \
     -target=aws_vpc_security_group_ingress_rule.internal_lb_from_fedora_client
   ```
   - **Expect:**
     - C's Fedora changes (see C, step 2);
     - Fedora's service gets a second `load_balancer` block. Its existing `mx-private` target group stays, though the plan shows it as removed and added again;
     - Fedora's internal target group, listener rule, Route 53 record, and an unused `-web` security group that the module always creates;
     - the two security groups and three rules;
     - the Storage API and importer task definitions replaced, with **only `Fedora__Root`** changed;
     - their services updated with the new task definition and security group.
   - **Also run an untargeted `terraform plan`** (without `-out`, and not applied), to see what else ops `main` would bring. Anything in it beyond the targets above is something this environment hasn't had yet. Add its target only if you know what it is. On dev, that was #512's `storage_api_abort_multipart` policy. Ignore the launch template change (see Before any window).
   - **Note for rollback:** the Storage API's and importer's current task definition revisions.
5. `terraform apply services.tfplan`. **Fedora, the Storage API and the importer restart.** On dev, Fedora was down for about 2 minutes.
6. **Check:**
   - **Both of Fedora's target groups are healthy:**
     ```bash
     for tg in dlip-pres-<env>-fedora dlip-pres-<env>-fedora-internal; do
       arn=$(aws elbv2 describe-target-groups --names $tg --query "TargetGroups[0].TargetGroupArn" --output text)
       aws elbv2 describe-target-health --target-group-arn $arn --query "TargetHealthDescriptions[].TargetHealth.State"
     done
     ```
   - **The running Storage API and importer tasks** have the new `Fedora__Root`.
   - **A small import completes** (C, step 5 covers this too).
   - **Within 10 minutes, the access logs show the traffic on the new path:** `mx-internal` has Fedora requests from 10.x or 172.x addresses only, and `mx-private` has **none from the NAT gateway's address**. #440 has the commands.
   - **`https://fedora-<env>.dlip.digirati.io/fcrepo/rest/` still answers 401** without credentials. The runbook uses it.
7. **On test, C's step 6** (the forced restart) also checks E: after it, the new task is healthy in **both** target groups. Dev showed this on 8 Dec (#440, step 5).

**Rollback:**
- **Quickest, with no Fedora restart:** redeploy the Storage API and the importer on their previous task definitions:
  ```bash
  aws ecs update-service --cluster dlip-pres-<env> --service dlip-pres-<env>-storage-api --task-definition <previous revision>
  aws ecs update-service --cluster dlip-pres-<env> --service dlip-pres-<env>-storage-api-importer --task-definition <previous revision>
  ```
  - They then reach Fedora through `mx-private` again, which still has it.
  - Leave the internal load balancer, the zone and Fedora's second target group in place: they're harmless unused.
  - Do this with the importer idle, then revert `Fedora__Root` in preservation-ops, so the next plan doesn't undo it.
- **Full rollback:** revert #94 in preservation-ops, then plan and apply services (**restarts Fedora**), then base.
  - Base only after services: the services stack reads the internal load balancer's and the zone's outputs from base.
  - A job saved mid-commit during the switch keeps the internal URL. Without #540 (see step 3), the reconciler would use it as stored, so check `select id from import_jobs where active and commit_transaction is not null` first, as in step 3.

### F. Fedora 7.1.0: #452 (per environment, its own window)

**The target is Fedora 7.1.0** (decision D5, 10 December 2026). 7.0.0, the original proposal, **can't commit a file of 8 MiB or more**: its release ships mismatched AWS SDK and CRT jars (fcrepo#2359), so every such commit fails with `409`. G4 found it on dev, after G3, G5 and G8 had passed on 7.0.0, so the e2e suite commits no file that size. 7.1.0 (released 26 November) fixes it, and also releases fcrepo#2327 (the S3 acquisition timeout), #2331 (needed by #450) and #2357 (a containment index on PostgreSQL 16).

**The dev rehearsal is complete.** Parts 1 and 2 ran on 7.0.0 (9 and 10 December), and the whole rehearsal ran again from 7.1.0 on 14 December, with a 2,797-file group (R8). Dev is on 7.1.0, and every gate passes. Results below that were found on 7.0.0 say so; 7.1.0 repeated each of them. **What's left before test:** agreement on the three decisions marked *(proposed)*, and ops#98's session-timeout variable for test. The tombstone check is done (R9, 16 December).

What changes, per environment:
- **Fedora's image:** `6.5.1-tomcat9@sha256:7f82…` becomes `fcrepo/fcrepo:7.1.0-tomcat10@sha256:fcf0ed1380b9f45975c15faea6cd405871ebe6501366db6b87032f4d2ebdbadd` (ops PRs, one per environment: dev is uol-dlip/preservation-ops#96 then #97, merged 10 Dec; test and production *(to come)*).
- **One property is added:** `FC_fcrepo_ocfl_s3_timeout_acquisition_seconds = 300`. From 7.1.0 (fcrepo#2314 and #2327), #442's wait for one of Fedora's S3 connections is the acquisition property, and the connection property is only the TCP connect timeout. Dev keeps both at 300. **Leave the connection property at 300 while a rollback is possible:** 6.5.1 takes its wait for an S3 connection from that property, so lowering it to the default (60) would bring #442's failure back with a rollback. A 5-minute connect timeout does no harm on 7.1.0. It goes with the rest of the rollback provision (below). **Otherwise nothing in the task definition changes:**
  - both images start the same way (`catalina.sh run`, no entrypoint, the same environment variable names), on JDK 21 and Tomcat 10 in place of JDK 11 and Tomcat 9;
  - our `CATALINA_OPTS` sets only `fcrepo.home`, `fcrepo.log` and `fcrepo.log.kernel`, which 7.1.0 has;
  - all 15 `fcrepo.*` properties that ops sets through `FC_*` exist in 7.1.0, including #442's S3 timeout.
- **Fedora's database is migrated on first start, and can't be used by 6.5.1 afterwards.** Flyway goes from 9.22.3 to 13.13.0, and the checksums of `R__Create_containment.sql` (fcrepo#2357's index) and `R__Create_search.sql` change. On dev, going straight from 6.5.1 to 7.1.0, the migration reran those two scripts: it added indexes and two rows in `flyway_schema_history` (6 and 7), and changed no table, column or data. This is the one step in the RFC 010 plan that isn't undone by applying the old image again.
- **The Storage API reads Fedora's database directly** (`FedoraDB`: the `containment`, `simple_search` and `search_rdf_type` tables), besides Fedora's HTTP responses. Those tables are the same in both versions. A column change there would break the Storage API with no JSON-LD involved, so check this again for any later Fedora version.
- `fcrepo.metrics.enabled`, as a **separate** change (uol-dlip/preservation-ops#99: a collector sidecar sends them to CloudWatch; on dev since 14 Dec): don't turn it on in the same window as the upgrade.

**The OCFL storage layout doesn't change.** 6.5.1 uses ocfl-java 2.2.1 and 7.1.0 uses 2.2.3, with Fedora's own storage layer over it changing version too (`fcrepo-storage-ocfl` 6.4.0, then 7.1.0); the code that writes OCFL is unchanged (RFC 010 section 2, rechecked on #452). The rehearsals showed it: 6.5.1 read, and added versions to, objects 7.0.0 and 7.1.0 wrote, and every version verified byte for byte (R4, question 3, and R8).

#### The rule: the code first, then Fedora, never both

1. **The code that reads both versions** (digital-preservation#545 and #553) is released to the environment **while it still runs 6.5.1**, as part of an ordinary release (see D), and runs there for at least a week.
2. **Then Fedora changes,** as an ops-only change, in a window where no release is going out.

So each step can be undone on its own: a bad release is rolled back without touching Fedora, and Fedora is rolled back without a release.

**While any environment runs 6.5.1, or might be rolled back to it:**
- `FedoraClient` reads both versions' responses, and nothing that removes 6.5.1 support is merged;
- CI runs both contract suites, `*651Tests` and the 7.x suite (#566 moves it to 7.1.0). Don't remove the 6.5.1 ones now that dev is on 7.1.0.

#### Gates on dev, before test

Each one is recorded on #452, with the e2e run linked.

**G1 and G2 are run with both #545 and #553 deployed.** A run with #545 alone doesn't count for #553: #553 makes every read fail on a response it doesn't recognise (a node with no `@id` or no `@type`, among others), and that applies to 6.5.1's responses as well as 7.0.0's. So run them again once #553 is on dev, on 6.5.1, before release D is cut.

| | Gate | Result |
|---|---|---|
| G1 | Full e2e green on **6.5.1** with #545 **and #553** deployed | ✅ 72 of 72 with #545 (9 Dec); 71 of 72 with #553 (10 Dec), the one failure `iiifBuilderE2E`, the external builder, failing the same way on `main` before this |
| G2 | Reading the wide Archival Group (2,796 files in one folder) through the Storage API on 6.5.1 with #545 **and #553**: same result, and no slower | ✅ 9 Dec (#545) and 10 Dec (#553). All 2,796 children read. The browse took 779 s and 755 s, nearly all of it Fedora's own `GET …/objects` (#244's known problem); the Storage API's own work was about 0.5 s. No `FedoraJsonLdShapeException` in any log |
| G3 | Full e2e green on **7.1.0** | ✅ 10 Dec: 71 of 72 ([run 48609067314](https://github.com/digirati-co-uk/digital-preservation-e2e-tests/actions/runs/48609067314)), the one failure the external IIIF builder; then 72 of 72 twice on 14 Dec. (On 7.0.0, 72 of 72 too, though 7.0.0 couldn't commit large files: the suite has none) |
| G4 | The large import (2,796 files, 38.7 GB) and a file over 5 GB complete on 7.1.0. Timings recorded beside #443's runs | ✅ 10 Dec. The 10 GiB file: commit 48.7 s, SHA-256 read back and matched. The 38.7 GB import: commit 1,546 s (6.5.1: 1,557 s), every stored SHA-256 matching the METS. **On 7.0.0 the 10 GiB commit failed (`409`, fcrepo#2359)** |
| G5 | The manual smoke test below passes on 7.1.0 | ✅ 14 Dec (and on 7.0.0, 10 Dec), **except a rename**: the UI's deposit page offers none. The wide group browsed in 713.2 s (7.0.0: 702.5 s; 6.5.1: 755 s; #244). Tombstones were tested on empty containers, because the platform can't delete an Archival Group: without purge, re-creating is a `409` (Tombstone); with purge it succeeds. The runbook's `curl` commands are unchanged |
| G6 | The RDF extra-triples check (#452, "Do"): a container that other resources refer to lists only its own children | ✅ 8 Dec, on the two pinned images locally, not on dev. Containment is identical with references from inside and outside an Archival Group, no inbound references appear, and 7.0.0 adds only `fedora:hasParent` and `premis3:size` |
| G7 | **The rollback rehearsal** (below), ending with full e2e green on 6.5.1 again | ✅ Part 1, 9 Dec, and part 2, 10 Dec, on 7.0.0. ✅ **R8, from 7.1.0 with a large group, 14 Dec:** e2e 72 of 72 on 6.5.1, then on 7.1.0 again. R6 skipped (below) |
| G8 | The health check still answers `401`, and the four Fedora alarms are `OK` on 7.1.0 | ✅ 10 and 14 Dec: `401` on both target groups, all four alarms `OK` |

**The manual smoke test,** in the UI unless it says otherwise:
- browse the wide Archival Group, and one nested several folders deep;
- view an Archival Group's versions, and open an earlier version;
- import a new version that adds, changes, renames and deletes files and a folder;
- delete an Archival Group, then create one at the same path (tombstones);
- export an Archival Group to a new deposit;
- run the `curl` commands in [the wedged Archival Group runbook](./wedged-archival-group.md) against 7.x. They read Fedora's JSON directly, and 7.x's is shaped differently (#545). Correct the runbook if they need changing.

#### The rollback rehearsal, on dev

It answers three questions. Until it has, there is no rollback. **R1 to R7 ran on 7.0.0; R8 repeated the whole rehearsal from 7.1.0.** R1 to R7 ran in two parts: **part 1** is R1, R2 and R4's first question, with nothing imported on 7.0.0; **part 2** is the whole of it, once #545 and #553 are on dev.

**Fedora's database is saved as a copy inside the RDS instance, not as an RDS snapshot.** Fedora's database is one of three on the shared instance `dlip-pres-<env>`, with the Storage API's and the Preservation API's. Restoring an RDS snapshot makes a new instance with all three as they were, so it would also wind back import jobs, deposits and pipeline runs, and every service would have to be pointed at the new instance. An RDS snapshot is still taken, as a safety net only.

1. **R1. Copy Fedora's database** before the upgrade (upgrade steps 2 to 4). Note the time, and each Archival Group's version at that time for the ones used below.
2. **R2. Upgrade to 7.0.0** (the procedure below).
3. **R3. Import on 7.0.0:** one new Archival Group, and one new version of an Archival Group that existed before the copy.
4. **R4. Roll back** (the procedure below).
   - **Question 1: does 6.5.1 start on the saved database, and how long does it take?** ✅ **Yes** (part 1, 9 Dec). 6.5.1 started in 11.3 s with no migration and no errors. `flyway_schema_history` was back to its 5 rows, and the `containment` and `simple_search` counts were unchanged throughout. The copy of a 506 MB database took a few seconds, and the RDS snapshot of 20 GB took 3 minutes. Full e2e afterwards: every test passed in one of two attempts, and nothing that uses Fedora failed in either.
   - **Question 2: what does 6.5.1 know about R3's imports?** ✅ **Nothing until they are reindexed, and it doesn't pretend otherwise** (part 2, 10 Dec).
     - The group created on 7.0.0 is a `404`.
     - The group that gained a version on 7.0.0 is **refused**: the Storage API answers `500`, "Fedora reports a different number of versions from OCFL". Its check of Fedora's versions against the OCFL inventory catches the difference, so nothing serves an out-of-date version. (The UI shows that `500` as "404 Not Found", which is misleading during a rollback, until #561 merges.)
     - **`POST <resource>/fcr:reindex`, as the Fedora admin, on each affected group fixes it,** with `204` in 5.8 s and 7.0 s, including the group 6.5.1 had never seen. So a rollback after imports needs only the affected groups reindexed, not a full rebuild.
     - **But only small groups reindex on 6.5.1's default settings** (Brian, #452, 10 Dec). 6.5.1 runs `fcr:reindex` in one session that nothing refreshes, and the session expires after 3 minutes (`fcrepo.session.timeout`). On dev a 13-binary group took 6 s, and a 2,797-binary group failed after 5 m 45 s with `400 … cannot be committed because it is in state ROLLING…`: harmless, but not reindexed. The wedged-group runbook (state 3) already says so. A large group needs 6.5.1 started with the timeout raised: R8 did that.
   - **Question 3: can 6.5.1 read, and add a version to, an object that 7.0.0 wrote?** ✅ **Yes** (part 2). After the reindex both groups read, earlier versions included; a further version of each was imported on 6.5.1; and `verify_ocfl_object.py --versions all` found every version of both intact (153 and 111 files, no mismatches, nothing missing, no orphans), including a file patched on 7.0.0.
5. **R5. Full e2e on 6.5.1.** ✅ 72 of 72 (part 2).
6. **R6. Rolling back without the copy** (an empty Fedora database, rebuilt from OCFL with `fcrepo.rebuild.on.start`): **skipped,** decided by Brian on 10 Dec and confirmed by Tom on #452 the same day. Reindexing only the affected groups covers the case R6 was for, as long as the copy is kept, and a full rebuild needs an ops change first (`fcrepo.rebuild.on.start` isn't wired through terraform) and a long outage. **So a full rebuild from OCFL remains the last resort if the copy is lost, and is untested on our data.**
7. **R7. Upgrade to 7.0.0 again,** and leave dev there. ✅ **10 Dec,** 13:35 to 13:46 UTC: from ops `main` with `-target=module.fedora` and no `-var`; the plan changed only the image (task definition 32). `fedora_pre7` was copied again first (497 MB). Then G3, G5 and G8 passed; G4 is to do.
8. **R8. The whole rehearsal again, from 7.1.0, with a large group.** ✅ **14 Dec** (#452). Dev ran 7.1.0 from 10 Dec, with G4's 2,797-file group written on it, then:
   - rolled back to `fedora_pre7` (the 6.5.1 copy from 10 Dec, 13:35), with 6.5.1 started with the session timeout at 1 hour (`-var fedora_session_timeout_ms=3600000`, uol-dlip/preservation-ops#98). It started in 8.3 s with no migrations. Before reindexing, a group created on 7.x was `404`, and one that gained a version on 7.x was refused, as in part 2;
   - found 45 resources to reindex: 44 Archival Groups from `import_jobs`, and 1 top-level folder created outside an import, from the `containment` table **of the renamed 7.1.0 database** (after the rename, `fedora` is the 6.5.1 copy, which doesn't know it);
   - reindexed all 45. **Time depends on versions as well as files:** small groups took 0.4 to 12.8 s; a group of 6 files with 703 versions took 340 s; the 2,797-file group took about 18 to 30 minutes, and succeeded only because of the raised timeout. File size doesn't matter (the 10 GiB group: 1.6 s);
   - **the client's connection dropped after 27 minutes** of silence on the long reindex (curl gave up after 1,645 s), but Fedora finished: the transaction answered `410` ("already been committed") and the group read;
   - on 6.5.1: everything read at the right version; a new version written on top of 7.1.0's checked clean in OCFL; e2e 72 of 72;
   - then straight back up to 7.1.0, with a new copy (`fedora_pre71`) first: Flyway kept rows 1 to 5 and added 6 and 7, so 6.5.1 → 7.1.0 needs no stop at 7.0.0. e2e 72 of 72.

   Whether ocfl-java's cached inventory (`ocfl_object_details`) needs clearing after a reindex, as the runbook's state 3 does: nothing on dev needed it.

9. **R9. Deletes and purges, then roll back.** ✅ **16 Dec** (#452). On 7.1.0: an empty folder from before the copy was deleted without purge, another was deleted and purged, and an import made v7 of `rb-existing-1012`, deleting a file present since v1. Then a rollback to a copy of `fedora_pre71`:
   - **Deleted without purge:** after `fcr:reindex`, 6.5.1 answers `410` and refuses to re-create the path ("Tombstone"), as 7.x does.
   - **The file deleted by the import:** after the group's reindex, it's in v1 to v6 and gone in v7.
   - **Purged:** it can't be reindexed (`400`). Its `containment` row stays live, so Fedora still lists it.
   - **The UI:** both folders stay listed, because the Storage API's folder listing reads the search index (`simple_search`), which the restored copy still has and a reindex doesn't clear.
   - **Fixed by rollback step 7a:** 6 stale search-index rows and 1 live containment row became 0 and 0.
   - **Not recorded:** what the purged path answered after 7a. See rollback step 7a's check (Brian, 21 Dec).

**From the answers:**
- **The rollback procedure** is written in below (Rollback).
- **Imports aren't frozen after an upgrade** *(proposed)*. Each one is listed in the Storage API's `import_jobs`, which a rollback doesn't touch, and its group is recovered by a reindex, with the session timeout raised: seconds for a small group, minutes for one with hundreds of versions, and 20 to 30 minutes for one of 2,800 files (R8).
- **Deletes aren't frozen after an upgrade** *(proposed)*. A rollback recovers them with rollback steps 6, 7 and 7a (R9).
  - **Deleted:** from the 7.x database's `containment`.
  - **Purged:** from Fedora's log, which is kept 14 days. If the rollback window is longer, export the purge list before then.
  - **Nor is creating a container outside an import job:** rollback step 6 finds those in the 7.x database's `containment`, as it did in R8.
- **The point of no return is dropping `fedora_pre7`** *(proposed)*. Until then the rollback below is available, at a cost that grows with each group written since the upgrade. After it, a problem is fixed forward, or the repository is rebuilt from OCFL (untested). `fedora_pre7` is dropped under #547, after production has run 7.1.0 for four weeks.

#### The upgrade (per environment)

1. **Before the window:** the gates for this environment are met (see below), #545 has run here on 6.5.1 for a week, and no release is in progress.
2. **Check no job is mid-commit,** after checking nothing is running (see Before any window):
   ```sql
   select id from import_jobs where active and commit_transaction is not null;
   ```
   Expect no rows. Then **scale the importer, the Storage API and Fedora to zero.** The Storage API has to stop too: it holds connections to Fedora's database, and the copy needs there to be none. The Preservation API and the UI stay up, and fail anything that needs storage until step 8.
3. **Save Fedora's database.** As the master user (`postgres`; its password is in the RDS-managed secret `rds!db-…`), connected to the `postgres` database:
   - take an RDS snapshot of the instance, `dlip-pres-<env>-pre-fedora7`, and wait until it is `available` (3 minutes for dev's 20 GB). It is the safety net, not the rollback;
   - check the names, which are dev's below and **haven't been checked on test or production:**
     ```sql
     select datname, pg_get_userbyid(datdba), datacl from pg_database where datname <> 'rdsadmin';
     ```
     On dev the database is `fedora`, owned by `postgres`, and Fedora connects as `fedora_user`;
   - check nothing is connected. **Expect no rows:**
     ```sql
     select datname, pid, application_name from pg_stat_activity where datname in ('fedora','fedora_pre7');
     ```
     A database tool counts. On dev, DataGrip's background sessions blocked a rename until it was connected to the `postgres` database only, with no databases selected for introspection, and the leftover sessions were closed with `pg_terminate_backend`;
   - copy it (a few seconds for dev's 506 MB):
     ```sql
     CREATE DATABASE fedora_pre7 TEMPLATE fedora OWNER postgres;
     GRANT CREATE, CONNECT, TEMPORARY ON DATABASE fedora_pre7 TO fedora_user;  -- database-level grants aren't copied
     ```
   - record, from both databases, the rows of `flyway_schema_history` (5 on dev) and the counts of `containment` and `simple_search`. They should match.
4. **Note for the record:** Fedora's current task definition revision, the copy's name and the snapshot's identifier. The revision can't be reused (see Rollback).
5. **Merge this environment's ops pin PR** (dev's were preservation-ops#96, then #97: the `fedora_image` default and the acquisition property in `infrastructure/<env>/services/variables.tf`), then from a `main` checkout, in `infrastructure/<env>/services`: `terraform plan -target=module.fedora -out=fedora7.tfplan`, with **no** `-var fedora_image`. *(The rehearsals passed the image with `-var fedora_image=…` instead, before the pin was merged.)* Don't merge the pin PR long before the window: until the upgrade, any plan from `main` would move Fedora.
   - **Expect:** the task definition replaced ("1 to add, 1 to destroy"), with **only Fedora's image and the acquisition property** changed.
   - **Stop if** the bootstrap image, `CATALINA_OPTS` or any other `FC_*` property changes.
6. `terraform apply fedora7.tfplan`, and scale Fedora up. **Fedora starts, and migrates its database.** On dev 7.1.0 started in 7.4 to 7.9 s (7.0.0: 7.5 s), and was healthy in both target groups about 2½ minutes after the service started.
7. **Check, before starting anything else:**
   - Fedora's log shows Flyway rerunning `R__Create_containment.sql` and `R__Create_search.sql`, with `DefaultSqlScriptExecutor` warnings that say `relation "…" already exists, skipping`, then `Server startup in [~7500] milliseconds`, and no errors;
   - `flyway_schema_history` has **two more rows** than in step 3 ("Create containment" and "Create search", with new checksums), and the `containment` and `simple_search` counts are unchanged;
   - the health check answers `401`, and Fedora is healthy in **both** target groups (E);
   - the bootstrap log still has `wrote property "fcrepo.ocfl.s3.timeout.connection.seconds"`, and now `wrote property "fcrepo.ocfl.s3.timeout.acquisition.seconds"`.
8. **Scale the Storage API up,** and check it can browse an existing Archival Group and show its versions. **Then scale the importer up,** and run a small import. Then, on test, the full e2e suite and the manual smoke test. On production, the smoke test's read-only steps and one real import, watched.
9. **Decide to stay,** or roll back, by the point of no return.

**On dev, part 1 took 79 minutes from stopping the services to having them back,** nearly all of it waiting on the manual database steps. The machine time was about 15 minutes. **Part 2, practised, took 12 minutes to the upgrade** (10:23 to 10:35, the RDS snapshot included) and 9 to roll back (10:53 to 11:02). So the window is as long as the person at the keyboard is practised, which is a reason to script step 3.

#### Rollback

**Proved on dev three times** (9 and 10 Dec from 7.0.0, and 14 Dec from 7.1.0 with a 2,797-file group). It needs `fedora_pre7`: what was written on 7.x is recoverable until that is dropped. **Test and production need ops#98's `fedora_session_timeout_ms` variable before their upgrade:** without it, no large group can be reindexed.

1. **Check no job is mid-commit** (the query in upgrade step 2), then **scale the importer, the Storage API and Fedora to zero.**
2. As the master user, connected to the `postgres` database: check nothing is connected (the query in step 3 above), then swap the names:
   ```sql
   ALTER DATABASE fedora RENAME TO fedora_7x;  -- dev used fedora_71; step 6 reads it
   ALTER DATABASE fedora_pre7 RENAME TO fedora;
   ```
3. **Apply 6.5.1 again, with the session timeout raised:** `terraform plan -target=module.fedora -out=fedora651.tfplan -var fedora_image=<the 6.5.1 pin, from the comment beside the default> -var fedora_session_timeout_ms=3600000`, then `terraform apply fedora651.tfplan`. Then revert the environment's pin PR, so a later plan from `main` doesn't move it back to 7.1.0. **Fedora's previous task definition can't be put back:** the 7.0.0 apply deregistered it, and ECS won't start tasks from a deregistered revision. This registers a new revision (on dev: 27 was 6.5.1, 28 was 7.0.0, and 29 is 6.5.1 again).
4. **Check:** 6.5.1 starts with no Flyway migration and no errors (11.3 s on dev); `flyway_schema_history` and the two counts are as recorded before the upgrade; the health check answers `401` in both target groups; the bootstrap log has the S3 timeout line.
5. **Scale the Storage API up. Keep the importer at zero.**
6. **List what was written on 7.x,** in three lists:
   - every Archival Group with an import job since the copy, from the Storage API's database (which the rollback didn't touch):
     ```sql
     select distinct archival_group from import_jobs where received >= '<the copy's time, UTC>';
     ```
   - resources created outside an import job since the copy (folders made through the API or the UI), from the `containment` table of **the renamed 7.x database** (`fedora_7x`), not `fedora`: after the rename, `fedora` is the 6.5.1 copy and doesn't know them. On dev on 14 Dec this found 44 groups and 1 folder.
     ```sql
     select c.fedora_id from containment c
     where c.start_time >= '<the copy's time, UTC>' and c.end_time is null
     order by c.fedora_id;
     ```
     (Not yet run: `start_time` is fcrepo's column for when a containment began.) This also lists everything the import jobs wrote: drop the rows at or under a group on the first list. What's left is the containers made outside an import, **at any depth**, not only at the top: a folder made inside an existing folder (`bm-574/k01`) is listed as well as one made at the root (`bm-574`). Each container outside an Archival Group is its own OCFL object, so each needs its own reindex. (Dev's rehearsals only had a top-level one.)
   - **What was deleted or purged on 7.x since the copy:**
     - **deleted:** from the renamed 7.x database:
       ```sql
       select c.fedora_id from containment c
       where c.end_time >= '<the copy's time, UTC>'
         and not exists (select 1 from containment l where l.fedora_id = c.fedora_id and l.end_time is null);
       ```
     - **purged:** from Fedora's log group `<env>-fedora`, the `(FedoraTombstones) Delete tombstone: info:fedora/…` lines since the copy. A purge leaves no row in the 7.x database.

   **Plan the time from the list:** note the widest groups and the ones with the most versions, which are the slow ones (R8).
7. **Reindex each,** as the Fedora admin: `POST <Fedora base>/<path>/fcr:reindex`, expecting `204`. On dev: under 13 s for small groups, 340 s for one with 703 versions, 18 to 30 minutes for 2,797 files. Without step 3's raised timeout, anything over 3 minutes fails with `400 … in state ROLLING…`. **Keep long calls' connections alive** (`curl --keepalive-time 60`, or run them from inside AWS): on dev a connection dropped after 27 minutes. If one drops, don't trust the HTTP status: check the transaction (`GET …/fcr:tx/<id>` answers `410` once committed) and `HEAD` the group. From Git Bash on Windows, set `MSYS_NO_PATHCONV=1` so the secret's name isn't turned into a Windows path. Then **read each through the Storage API:** a `404`, or a `500` saying Fedora reports a different number of versions from OCFL, means one was missed.

   **Reindex the deleted items too** (not the purged ones, which answer `400`): after it, 6.5.1 answers `410` for them and keeps the tombstone. Groups with deleted files are already on the import-job list.

   **7a. Clean the restored database's search index** (as the master user, connected to **`fedora`**, the restored copy). Put both of step 6's deleted and purged lists in a temporary table, `deleted_on_7x (fedora_id, purged)`, then, in one transaction:
   ```sql
   -- purged on 7.x: nothing to reindex, so end their containment rows here
   update containment c set end_time = now()
   from deleted_on_7x d where d.purged and c.fedora_id = d.fedora_id and c.end_time is null;
   -- deleted or purged on 7.x: out of the search index the Storage API lists from
   delete from search_resource_rdf_type r using simple_search s, deleted_on_7x d
   where r.resource_id = s.id and s.fedora_id = d.fedora_id;
   delete from simple_search s using deleted_on_7x d where s.fedora_id = d.fedora_id;
   ```
   **Check before committing:** no row of the list is left in `simple_search`, and none has a live `containment` row. On dev: 6 and 1 became 0 and 0. (#575, merged on 17 December and in the next release, hides deleted but unpurged items from Browse and search. 7a is still needed for purged ones, and to keep the search index clean.)

   **Then `HEAD` each purged path, through Fedora.** On 7.x the purge freed the path (`404`). Ending its `containment` row probably leaves 6.5.1 answering `410` instead, with the path still reserved: R9 didn't record what it answered. If it's `410`, purge it again on 6.5.1 (`DELETE <path>/fcr:tombstone`, expecting `204`) and check it now answers `404`. **To check at the next rehearsal:** whether 6.5.1 answers `410`, and whether that purge works when the OCFL object is already gone. If it fails, record what Fedora says: that's to settle before production.
8. **Put the session timeout back,** if staying on 6.5.1: apply again without `-var fedora_session_timeout_ms` (still with the 6.5.1 image). This restarts Fedora, so the importer stays at zero.
9. **Scale the importer up, running one job at a time.** If the environment runs concurrent imports (`ImportJobs__MaxConcurrentJobs` above 1, #446), set it back to 1 first: the fix for deadlocks between concurrent commits under the same parent container (fcrepo#2383) is in 7.1.0, not 6.5.1. Then run the full e2e suite.

**Kept afterwards, until #547:** the database as 7.x left it (`fedora_7x`, or whatever it is named in that environment) for as long as it's useful for diagnosis, and the RDS snapshot.

#### Gates, across environments

| Before | What must be true |
|---|---|
| **Dev moves to 7.x** | ✅ Met 10 Dec: #545 and #553 are merged, and G1 and G2 are recorded with both deployed. Both parts of the rehearsal are done. Dev moved to 7.0.0 at 13:46, and to 7.1.0 at 16:14 |
| **Test** | ✅ G3, G4, G5 and G8 on 7.1.0, and R8, are recorded on #452. The *(proposed)* decisions are agreed by Brian, Frank and Tom. Test has ops#98's session-timeout variable and the acquisition property. Test runs a release that includes #545 and #553, on 6.5.1, and has for a week |
| **Production** | ✅ The tombstone check is done (R9, 16 Dec). Test has run 7.1.0 for **two weeks**, including at least one AWS task retirement or forced restart, with e2e green and no alarms besides the expected ones. Production runs a release that includes #545 and #553, on 6.5.1, and has for a week, and has ops#98's variable. Concurrent imports (#446) are turned on only after the upgrade, never on 6.5.1. The window, and who decides to stay or roll back, are agreed with Leeds |

#### When 7.1.0 is established

Everything in F that exists only so we can go back to 6.5.1 is removed afterwards, and not before. That work is digital-preservation#547. It starts when all of these are recorded on #452:

- production has run 7.1.0 for **four weeks**, with e2e green on test and no rollback under discussion (dropping `fedora_pre7` is the point of no return, above);
- Brian, Frank and Tom agree 6.5.1 is finished with.

Then, and only then:
- **code:** the 6.5.1 contract suites and their container fixture go. **`JsonLdX.ParseFedoraJsonLd` stays,** with its 6.5.1-shaped unit tests: the same RDF can be compacted differently by any later Fedora release, so the client keeps reading every shape it has seen;
- **ops:** the pre-upgrade database copies (`fedora_pre7`, `fedora_pre71`, and any `fedora_7x` or `fedora_71`) and RDS snapshots are deleted, in every environment;
- **ops:** `FC_fcrepo_ocfl_s3_timeout_connection_seconds` is removed, so the TCP connect timeout goes back to Fedora's default; `FC_fcrepo_ocfl_s3_timeout_acquisition_seconds` stays;
- **docs:** this rollout plan is replaced by a short record of what was done, and ADR 001 records D5 as carried out.

Turning on `fcrepo.metrics.enabled` (uol-dlip/preservation-ops#99 on dev) is separate from all of this: any time after the upgrade has settled, as its own change.

### Restarts and running imports

- **Fedora** (C, any retirement, a rollback of C): any import in flight fails. Since #444, if the importer survives, the outcome check (#383, #459) records the truth. If Fedora dies mid-upload, it can leave an orphaned version: state 1 in [the wedged Archival Group runbook](./wedged-archival-group.md).
- **The importer** (D, any retirement):
  - **before D** reaches an environment, a killed import fails, and the reaper marks it abandoned;
  - **after D**, a commit that had started is reconciled from S3 and Fedora within about 15 minutes (tested on dev, #444), and an import killed before its commit is reaped as before.
- **ECS takes about 95 seconds to stop a Fedora task:** removal from the load balancer (30 s), then SIGTERM, then SIGKILL 30 s later. The importer has no load balancer, so it gets SIGTERM straight away.

### Who does each step

| Step | Who |
|---|---|
| Agree this plan | Brian, Frank and Tom |
| Agree each production window (A to D) with Leeds | *(to agree: who at Leeds signs off the window)* |
| Merge preservation-ops #92 | *(reviewer to fill in)* |
| A and B | *(to agree)* |
| C on test, then production | *(to agree)*, with the second person watching the alarms |
| D: release and deploy to test, then production | *(to agree)* |
| Record each environment's result on #441, #442, #448, #444, #459 and #460 | Whoever applied it |
| E's base step and the database scan, per environment | *(to agree)* |
| Record each environment's result on #440 | Whoever applied it |
| F: the gates and the rollback rehearsal on dev, and filling in section F | *(to agree)* |
| F: decide to stay on 7.1.0 or roll back, in each window | *(to agree, with Leeds for production)* |
| Record each gate and each environment's result on #452 | Whoever ran it |
| Record that 7.1.0 is established, then the tidy-up | Brian, Frank and Tom agree; *(to agree who does it)* |

## Running locally

The supported local setup runs the databases and the Python service in Docker and the .NET services from your IDE or `dotnet run`.


1. **Start the dependencies.**

   ```bash
   docker compose -f docker-compose.local.yml up -d db-preservation db-storage
   ```

   That brings up the Preservation database on 5433 and the Storage database on 5434. The same file also defines `db-iiifbuilder` (5437), the `iiifbuilder` service itself, and a local ClamAV daemon on 3310 for testing the Pipeline API - start those only if you need them.

2. **Run the services** from `src/DigitalPreservation/`: Storage API on `https://localhost:7000` and Preservation API on `https://localhost:7228`. Their Development settings point at a shared development Fedora and deposit bucket with authentication disabled, so a valid AWS profile is needed.

3. **Build and test** the solution:

   ```bash
   dotnet build DigitalPreservation.sln
   dotnet test DigitalPreservation.sln --filter 'Category!=Manual'
   ```


> **Caution**
>
> There is also a `docker-compose.yml` at the repository root that appears to run the whole stack. It
> does not: it defines only the Storage API, Preservation API, UI and a single database, the Storage
> API has no environment file, and there is no Pipeline API or importer. Use
> `docker-compose.local.yml` and run the .NET services yourself.

