# Should Fedora fetch file bytes itself? Stage 1: no, the importer isn't the constraint

Issue [#450](https://github.com/digirati-co-uk/digital-preservation/issues/450) ([RFC 010] T12, expanded by
[RFC 010A]) asks whether Fedora should fetch each file's bytes itself (external content, `handling="copy"`,
from a presigned S3 URL), instead of the importer relaying them in the body of a `PUT`
(`FedoraClient.MakeBinaryPut`). It is gated in three stages, and says to stop at the first that says no.

**Stage 1 asks: is the importer the constraint?** It isn't. This page records the measurement and the
decision, so the question isn't reopened without new evidence.

## 1. What was measured

**The import:** `_for_testing/bm-446-large` on dev, 16 December 2026, Fedora 7.1.0, importer with
2 vCPU and 4 GB.
- **The content:** 2,797 files, 38.7 GB, from the deposit bucket.
- **The phases:**
  - **writing**, every file `PUT` into Fedora's transaction: 09:45:41 to 10:01:37 UTC, **957 s**;
  - **the commit:** 1,509 s;
  - **reading the group back** for the job's result: about 10 minutes.
- **What else was running:** a small import ran alongside it (#446), which made no measurable
  difference.

**The sources:**
- **Resources:** Container Insights, one-minute averages and peaks, 09:46 to 10:01.
- **Time per file:** the importer's own `TimingHandler` log, one `Request PUT … completed in N ms` line
  per file. Each file's exact size comes from the source deposit's S3 listing.

### The importer is nearly idle

| 09:46 to 10:01 | Importer (2 vCPU, 4 GB) | Fedora (8 vCPU, 16 GB) |
|---|---|---|
| CPU | **average 14%, peak 21%** (296 and 434 of 2,048 units) | average 4%, peak 5% |
| Memory | **73 to 88 MB** of 4,096 | 1.8 to 1.9 GB of 16 |
| Network | about 41 MB/s in from S3, and 41 MB/s out to Fedora | |

**The importer relays about 41 MB/s, the import's whole rate:** 38.7 GB in 957 s is 40.5 MB/s. Its CPU
and memory are a small fraction of what it has. Nothing queues behind it.

### Where the writing time goes

| Files | Count | Bytes | Time inside each `PUT` | Rate |
|---|---|---|---|---|
| Under 1 MiB | 1,902 | 0.13 GB | 95 s in total, median **47 ms** each | Latency, not bandwidth |
| 1 to 8 MiB | 255 | 0.88 GB | 19 s | about 45 MB/s |
| 8 MiB and over | 546 | 37.72 GB | 576 s | **about 65 MB/s** per `PUT` |
| **Between `PUT`s** | | | **266 s, 28% of the phase** | about 98 ms per file |

- **Large files stream at about 65 MB/s each,** one at a time, while the importer uses a fifth of one CPU.
  **That rate is S3's single-stream read.** Timed separately on 21 December (section 3), S3 alone gives the
  same 62 to 82 MB/s, while Fedora takes the same file at about 550 MB/s. So it isn't the relay, the
  load-balancer hop or Fedora's staging disk.
- **28% of the phase is spent between `PUT`s:** the per-file metadata calls (reading back each binary's
  `fcr:metadata`, and the `PATCH` that names it). That's
  [#445](https://github.com/digirati-co-uk/digital-preservation/issues/445)'s territory, and Fedora
  fetching the bytes wouldn't remove it.
- **Writing is the smaller part of a large import anyway.** Here it took 16 minutes, against 25 for the
  commit and about 10 to read the group back afterwards
  ([#244](https://github.com/digirati-co-uk/digital-preservation/issues/244)).

## 2. The decision: stop at Stage 1

**Fedora fetching the bytes would not make imports faster.** Each file's 65 MB/s is S3's single-stream
read, and Fedora would read one stream per file too. And streaming the large files took only 576 s of a
51-minute import: even instant delivery would save under 10 minutes, against 25 for the commit and about 10
to read the group back.
- **It would still be one S3 stream per file,** read with Java's plain `URL.openStream()`, which has no
  tuning and no timeout.
- **It would only take away the importer's own CPU, memory and network,** which aren't constrained.
- **It would add failure modes,** the ones #450 lists:
  - a fetch that stalls inside Fedora, holding the group's lock, a database connection and staging disk;
  - signed URLs in Fedora's log and errors;
  - an allow-list entry per deposit bucket, read only when Fedora starts.

So, following #450's gate, **Stages 2 and 3 aren't run,** and `MakeBinaryPut` keeps streaming. Its old TODO
now points here.

## 3. What would reopen it

Measure again if any of these changes:
- **The importer's resources start to bind:** sustained CPU over about 70% of its reservation, memory
  growing with file size, or imports queuing behind a busy importer once more jobs run at once (#446).
- **Concurrent imports make the relay's network the limit:** 2 jobs at about 41 MB/s each is still far
  below what a 2 vCPU Fargate task can move, but more jobs, or bigger tasks, could change that.
- **A source that isn't S3,** where the importer's copy costs more than an S3 stream.

**What caps a large file, timed on 21 December** (#450). A one-off task with the importer's subnets,
security groups and task role, on the 16 December import's largest file, `heic1502a.tif` (1.82 GB):

| Leg | Times | Rate |
|---|---|---|
| The importer, 16 December (S3 to Fedora) | 26.9 s | 67.6 MB/s |
| **S3 alone, one stream** (`aws s3api get-object`, as the importer reads) | 29.2, 22.2, 29.2 s | **62 to 82 MB/s** |
| S3, parallel ranged reads (`aws s3 cp`) | 7.3 s | 250 MB/s |
| **Fedora alone:** `PUT` from local disk with the `digest` header, through the internal load balancer, in a transaction (rolled back) | 3.3, 3.1, 3.3 s | **about 550 MB/s** |

The cap is the single S3 stream. Parallel reads from S3 are what would speed large files up (below).
One file was timed, and the single-stream reads varied by about 30%.

fcrepo #2331, which Fedora fetching the bytes needs, shipped in 7.1.0, so it's already on dev. The
deployed allow-list entry still couldn't match, so fetching wouldn't work without ops changes.

**What's more likely to help large imports:**
- **[#445](https://github.com/digirati-co-uk/digital-preservation/issues/445):** fewer requests per binary,
  for the 28% spent between `PUT`s.
- **Parallel reads from S3,** which give about 250 MB/s against one stream's 65: either the importer
  reading each large file in ranges (for example the SDK's multipart download feeding the `PUT`), or
  **several `PUT`s at once within the transaction**, each its own stream. On the 16 December import, the
  large files' 576 s would be about 150 s, saving roughly 7 of the 51 minutes. With #445, this is probably
  the bigger gain for the writing phase.
- **The commit, and reading a wide group back** (#244), which take far longer than writing.

[RFC 010]: https://github.com/digirati-co-uk/digital-preservation-docs/blob/rfc/010-fedora-transaction-improvements/rfcs/010-fedora-transaction-improvements.md
[RFC 010A]: https://github.com/digirati-co-uk/digital-preservation-docs/blob/rfc/010-fedora-transaction-improvements/rfcs/010A-ingress-file-management.md
