# Fedora staging capacity: reserving disk before an import writes

Issue [#461](https://github.com/digirati-co-uk/digital-preservation/issues/461), from
[RFC 010A section 6](https://github.com/digirati-co-uk/digital-preservation-docs/blob/rfc/010-fedora-transaction-improvements/rfcs/010A-ingress-file-management.md).
It's needed before concurrent imports ([#446](https://github.com/digirati-co-uk/digital-preservation/issues/446))
and Fedora-side fetching ([#450](https://github.com/digirati-co-uk/digital-preservation/issues/450)).

Until a commit, Fedora holds every byte of an import on its own disk. With one importer running one
job at a time, the most staged at once is the largest deposit. #446 and #450 remove that limit. A
staging disk that fills partway through an import fails that import late, and it can fail every
other open transaction on the same disk.

This page records **what we measured**, then **the admission rule** for #446 and #450 to build on.
The rule is implemented in [#569](https://github.com/digirati-co-uk/digital-preservation/pull/569),
with #446's concurrent imports. That PR is in review; section 4 below says how it implements the rule.

## 1. What we measured (dev, Fedora 6.5.1 to 7.1.0, December 2026)

**The source:** Container Insights' `EBSFilesystemUtilized` and `EBSFilesystemSize` for the
`dlip-pres-dev-fedora` service, at one-minute resolution. These are the same metrics the
staging-disk alarm uses (preservation-ops, `modules/fedora/alarms`, from #464). Dev's Fedora
volume is 1,000 GiB, which shows as 1,055.7 GB of filesystem.

### Staging is the size of the content: no more, and not doubled at commit

| Import | Content | Peak on Fedora's EBS volume |
|---|---|---|
| 38.7 GB, 2,796 files (`bm-440-nat-2` and `bm-452-g4-large`); 7 runs from 1 to 10 Dec, on 6.5.1, 7.0.0 and 7.1.0 | 38.74 GB | **38.09 to 38.78 GB** |
| One 10 GiB file (`bm-452-g4-10gb` and earlier tests); 5 runs | 10.74 GB | 8.21 to 10.74 GB (the lower figures are one-minute samples that missed a short peak) |

- **The overhead is about 0.1%:** 38.78 GB staged for 38.74 GB of content. That's about 14 KB per
  file, for Fedora's header files and the filesystem's block rounding.
- **Nothing extra at commit.** Fedora's OCFL session commits with `OcflOption.MOVE_SOURCE`
  (fcrepo-storage-ocfl 7.1.0, `DefaultOcflObjectSession`), which moves the staged files into
  ocfl-java's work directory. `fcrepo.ocfl.staging` and `fcrepo.ocfl.temp` are on the same EBS
  filesystem, so the move is a rename, not a copy.
- **The task's own disk isn't used.** Fargate's ephemeral storage stayed at 1.16 GB throughout
  (`EphemeralStorageUtilized`). Tomcat's temp directory doesn't buffer request bodies.

### When staging fills, and when it's released

Here's the 38.7 GB import on 10 December (Fedora 7.1.0, job `cpkgx9yjkuj5`), with the importer's
log alongside the disk:

| Time (UTC) | Importer | Fedora's staging |
|---|---|---|
| 16:51:16 to 17:04:21 | Writes the 2,797 binaries into the transaction | Rises from 0 to 38.8 GB, at about 3 GB a minute |
| 17:04:21 | Starts the commit | Stays at 38.8 GB |
| 17:13 to 17:14 | Commit still running | **Drops to 0**: the content is in S3 |
| 17:30:07 | The commit returns, after 1,546 s | 0 |

**Staging is freed partway through the commit,** once the content is uploaded. The rest of the
commit, 16 minutes here, uses no staging disk. A reservation held until the job ends is therefore
cautious, not wrong.

That remaining time isn't database work, as this page first said.
[RFC 012](https://github.com/digirati-co-uk/digital-preservation-docs/blob/rfc/012-fedora-commit-time/rfcs/012-fedora-commit-time.md)
found it is mostly two things, and that both grow with the square of the group's file count:
- **The "final storage steps",** before Fedora's database commits: fcrepo-storage-ocfl's
  `moveStagedHeadersToCache()` asks ocfl-java for the whole object once for each changed resource.
- **Building events** after the database commits: `EventAccumulatorImpl.emitEvents()` loads each
  changed resource, although nothing in our Fedora listens (`fcrepo.jms.enabled=false`).

### Staging is cleaned up however a transaction ends

- **Failed commit:** on 10 December at 15:43, Fedora 7.0.0 rejected a 10 GiB commit (fcrepo#2359).
  Staging went back to 0 within two minutes. The session's `abort()` deletes its staging directory.
- **Abandoned transaction:** if the importer dies, Fedora's transaction expires after
  `fcrepo.session.timeout`, which defaults to 3 minutes. A sweep, run every session timeout,
  rolls it back, and that deletes its staging. So staging is freed **within twice the session
  timeout (6 minutes)** of the importer's last keep-alive, **unless a long commit is running**
  (below).
- **The sweep waits behind a long commit.** Seen on 16 December during #446's tests:
  - **What happened:** a 38.7 GB commit took 25 minutes. Its own transaction counted as expired partway
    through, and the sweep, which runs on one thread, waited for that commit to finish before
    trying to roll it back.
  - **The result:** at 10:26:46 Fedora logged `Failed to rollback expired transaction … already
    committed`, which is harmless (the import was saved at v1). It then rolled back 288 other
    expired transactions, all short reads, at once.
  - **What it means:** while a long commit runs, no abandoned transaction is cleaned up, so an
    abandoned transaction's staging can stay for as long as that commit, not 6 minutes.
- **Fedora restart:** ECS gives each new Fedora task a fresh EBS volume (`configure_at_launch`), so
  nothing staged survives a restart.

No leftover staging was seen after any of the 12 large imports above.

## 2. The admission rule

> Before a job opens its Fedora transaction, it reserves an estimate of what it will stage. The
> reservation must fit inside a configured staging budget, alongside every other active
> reservation. If it doesn't fit, the job waits. If it could never fit, the job fails at once.

### The estimate

```text
estimate = sum of Size over BinariesToAdd and BinariesToPatch
         + 64 KiB × (binaries + containers in the job)
```

- **The job already knows every size.** `Binary.Size` is required on adds and patches, so no
  request to Fedora is needed.
- **64 KiB per resource** is about four times the overhead we measured. Fedora's header files and
  the filesystem's block rounding stay well inside it.
- **What doesn't count:** deletes, renames and container metadata stage nothing worth counting.
  They're covered by the per-resource allowance.
- **#450 (Fedora fetches the content):** Fedora still stages fetched content in the same directory
  (RFC 010A section 6), so the estimate doesn't change. If a source workspace is ever put on
  **Fedora's** volume, its bytes must be added to the reservation too.

### The budget

- **Defined in configuration, not read from the disk.** One setting in `ImportJobOptions` gives the
  staging budget in bytes, set per environment from preservation-ops, the authority for the
  volume's size. RFC 010A rules out "uncoordinated free-space snapshots" as the check:
  `EBSFilesystemUtilized` is a minute behind, and two jobs reading it at once would both see room.
- **Below the alarm.** Set the budget to **75% of the filesystem**, under the staging-disk
  alarm's 80%. The alarm then means "something is staging that we didn't reserve for", such as a
  leak or a manual transaction, and not "the rule is working".

| Environment | Volume | Budget at 75% | Largest deposit so far |
|---|---|---|---|
| dev | 1,000 GiB (1,055.7 GB of filesystem) | about 790 GB | 38.7 GB |
| test | 200 GiB | about 158 GB | |
| prod | 1,000 GiB | about 790 GB | |

### Where the reservation lives

- **On the job's own row in the Storage API's database (`import_jobs`),** in two new columns:
  `staging_reserved_bytes` and `staging_reserved_at`.
- **Active reservations** are the rows where the job is `active` and `staging_reserved_bytes` is
  set.
- **Taking a reservation** is one database transaction, which locks against other importers:

  ```sql
  BEGIN;
  SELECT pg_advisory_xact_lock(461);           -- one admission decision at a time, across all importers
  SELECT coalesce(sum(staging_reserved_bytes), 0)
    FROM import_jobs
   WHERE active AND staging_reserved_bytes IS NOT NULL;
  -- if (that sum + this estimate) <= budget, and no older job is waiting (below):
  UPDATE import_jobs
     SET staging_reserved_bytes = @estimate, staging_reserved_at = now()
   WHERE id = @job AND active;
  COMMIT;
  ```

  The advisory lock is why this works with **more than one importer (#446)**. Each importer, in any
  task, takes the same lock, so two can't both see room for the last space. Without the lock,
  Postgres's default isolation (read committed) would let two concurrent checks both pass.

### When it doesn't fit

- **The job could never fit** (its estimate is bigger than the whole budget): fail it at once with
  a clear message, before anything is written to Fedora.
- **Otherwise, wait.** The importer has already deleted the job's SQS message by this point, so to
  defer, it sends the job id back to the queue with `DelaySeconds` (up to 900; 300 is suggested),
  records `staging_waiting_since` on the row, and takes the next message.
  - The row has no heartbeat yet, so the reaper leaves it alone, as it does with any queued job.
  - The UI keeps showing the job as queued.
  - **One gap to close:** the message is deleted when it's received, so an importer that dies
    between that and re-sending loses the job, and the row would wait for ever. Close it with a
    sweep that re-sends any job whose `staging_waiting_since` is older than twice the delay.
  - **Local, in-process mode** puts the job back on the in-memory channel after the same delay. A
    restart fails jobs still waiting there, through the existing `FailOrphanedWaitingJobs` at
    startup.
- **No overtaking.** A job is admitted only if no *older* job is waiting for staging. Otherwise a
  stream of small deposits could keep a large one waiting for ever. This is first-come
  first-served at the door, which is enough at our volumes.

### How reservations are released

**The reservation is released when the job ends, however it ends.** Every ending already sets the
row's `active` to false, and that alone takes the reservation out of the sum, so there's no
separate release step to forget:

| How the job ends | What sets `active` to false | Fedora's staging by then |
|---|---|---|
| Committed | The importer, when it saves the result | Freed partway through the commit |
| Failed before or during the commit | The importer, when it saves the result | Freed by the session's `abort()` |
| The importer dies or restarts | The reaper: no heartbeat for `HeartbeatWindowMinutes` (10) | Freed within 6 minutes, before the reaper acts |
| The importer dies after the commit started | The commit reconciler, once it settles the outcome | Freed by the commit, or by its rollback |

- **The ordering matters.** Releasing on the reaper is only safe because the reaper's 10 minutes
  is longer than Fedora's 6. Raising `fcrepo.session.timeout`, as the rollback procedure does,
  breaks that ordering, so **no imports run while the timeout is raised**. The rollback procedure
  (section F, [#546](https://github.com/digirati-co-uk/digital-preservation/pull/546)) already
  keeps the importer at 0 then.
- **A long commit breaks it too, more mildly.** Fedora's sweep waits behind any long commit (section 1).
  - **How:** if an importer dies while another job's long commit is running, the reaper releases
    the dead job's reservation after 10 minutes, but its staging stays until that commit ends.
  - **The effect:** for that time, staging can exceed the reservations by up to the dead job's
    size. It needs two things at once: an importer dying, and another job committing for longer
    than about 10 minutes.
  - **Where the limit is:** the headroom, which is the filesystem minus the budget. On dev that's
    1,055.7 GB minus 790 GB, about 265 GB.
    - **Up to the headroom:** one dead job's staging that size fits.
    - **Bigger than the headroom:** it could fill the disk while the long commit runs. A new job
      admitted into the released space can use up to the whole budget alongside it, faster than
      the 80% alarm can help.
  - **Why it's accepted:** it needs three things at once: an importer dying, a large job, and
    another job's commit running for longer than about 10 minutes.
  - **Not done:** making the reaper wait for Fedora's sweep. Nothing in Fedora's API says when
    the sweep last ran, and the case is rare.
- **A reservation that outlives Fedora's staging** (for example a reconciled commit, or a commit's
  last 16 minutes) only makes the rule more cautious, for that one job's duration.

### With one importer, today

With one job at a time the rule rarely bites: one active reservation, at most the largest deposit.
It still gives two things:
- a job too big for the volume is refused before it writes anything;
- if staging is somehow left behind, imports wait rather than fail, and the alarm says why.

## 3. Checks before production

All run on 16 December 2026, on dev (Fedora 7.1.0, #569 with two concurrent jobs). The budget was
temporarily 100 MB (`ImportJobs:StagingBudgetBytes`), applied from an unpushed branch and then put
back to 790 GB, never a real full disk: RFC 010A says disk-exhaustion tests only belong on an
isolated filesystem. Details: [#461](https://github.com/digirati-co-uk/digital-preservation/issues/461).

| Check | Result |
|---|---|
| **A job that can never fit is refused before its transaction opens** | ✅ A 141 MB deposit was refused about a second after arriving: "needs about 134.8MB … more than the whole staging budget of 95.4MB, so it can never run". Fedora saw only existence checks (`HEAD`), with no transaction |
| **A job that doesn't fit yet waits,** then is admitted once the earlier job ends | ✅ The second of two 52.5 MB jobs logged "waits for Fedora staging" and was re-queued for 300 s, then was admitted with 0 B reserved by others after the first had ended |
| **Two importers can't both take the last space** | ✅ #569's Postgres race tests, in CI |
| **Every ending releases the reservation:** a commit | ✅ Each next job was admitted with 0 B reserved by others |
| … a failure | ✅ Fedora refused a file with a wrong declared SHA-256 ("Checksum mismatch"), and the next job saw 0 B reserved |
| … a reaped job, **after an importer restart** | ✅ The importer was stopped while writing. Fedora's staging was back to 0 within a minute (`EBSFilesystemUtilized`), and the reaper marked the job abandoned about 10 minutes after its last heartbeat. The next job saw 0 B reserved |
| … a reconciled commit | ✅ The importer was stopped 8 s into a commit. Fedora finished the commit anyway, and the reconciler found the transaction gone (404) and the group present, so it recorded the job as completed. The next job saw 0 B reserved |

**Three things the checks showed:**
- **Stopping the importer** (an ECS stop, as a deploy or task retirement does) cancels its running
  job, but it exits before saving a result. So the reaper or the reconciler still settles the job.
- **Timing:** the reaper and the reconciler run in the **Storage API**, not the importer. Their log
  lines ("reap sweep reaped …", "Reconciled interrupted commit …") are under
  `dlip-pres-dev-storage-api`. They sweep every `ReapSweepIntervalMinutes` (5) and act on jobs with
  no heartbeat for `HeartbeatWindowMinutes` (10), so they take 10 to 15 minutes after the importer
  stops.
- **A failed create's result** carries a second, misleading error ("reported success, but its new
  version could not be established"): [#571](https://github.com/digirati-co-uk/digital-preservation/issues/571).

## 4. How #569 implements it

| Design | In the code |
|---|---|
| The estimate | `StagingEstimate.Bytes`, with `ImportJobs:StagingAllowancePerResourceBytes` (default 64 KiB) |
| The budget | `ImportJobs:StagingBudgetBytes`. Unset by default, which admits everything. Required when `ImportJobs:MaxConcurrentJobs` is above 1 |
| The reservation, under the lock | `ImportJobResultStore.TryAdmit`, using `pg_advisory_xact_lock`, and the `staging_reserved_bytes` and `staging_reserved_at` columns |
| Waiting, oldest first | `staging_waiting_since`, and a re-send through `IImportJobQueue.RequeueRequest` after `ImportJobs:StagingWaitDelaySeconds` (default 300) |
| A job that can never fit | Failed in `ImportJobRunner` before admission |
| The sweep for lost waits | `ImportJobReapService`, which re-queues jobs waiting longer than twice the delay |
| Release | Nothing extra: a reservation only counts while its job is active |

**One thing beyond the design:**
- **What it does:** admitting a job also writes its first heartbeat, in the same statement, and that
  **claims** the job.
- **Why:** SQS can deliver a message twice. With one worker that was harmless, but with two, both
  could run the same job.
- **Effect:** a second delivery now finds the job already started, and ignores it, whether or not a
  budget is set.

The settings, and #446's other two limits (Fedora's database pool and the importer's memory), are in
[deployment.md](./deployment.md), under "Concurrent jobs, and Fedora's staging disk", once #569 is
merged.

