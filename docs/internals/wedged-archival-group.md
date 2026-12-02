# Runbook: an Archival Group wedged by a half-written version

If Fedora dies, or an upload to S3 fails, while it is committing an import, the Archival Group can be
left in one of three states. Two of them make every later import of that group fail **with the same
error**, and they need **opposite repairs**: in one you remove an orphaned version directory, in the
other you must never remove anything. This page is how to tell them apart and repair each (#447, RFC
010 T9).

Everything below was rehearsed on 25 November 2026 against the image we deploy
(`fcrepo/fcrepo:6.5.1-tomcat9`, ocfl-java 2.2.1), with PostgreSQL 14 and a local S3 (LocalStack).
On 1 December 2026, state 1 (made with a hard kill, diagnosed, shown failing with 409, repaired and
retried) and `fcr:reindex` were tested again on dev. The results are recorded on #447.

## Before you touch anything

- **Make sure nothing is writing to the group.** No active import job for it (`select id, archival_group,
  last_heartbeat from import_jobs where active and archival_group like '%<path>%'` on the Storage API
  database), and no Fedora commit running. A commit in progress looks exactly like states 1 and 2
  while it uploads.
- **Never delete a version directory that the root inventory lists.** That is a preserved version.
- **Move, don't delete.** Use `aws s3 mv --recursive` to a prefix outside the OCFL root, such as
  `quarantine/`, so a mistake can be undone. Nothing reads `quarantine/`. Once the retried import has
  committed and the three checks below agree on the new version, the quarantined folder is no longer
  needed and can be deleted. Note the deletion on the incident.

## Where to look

You compare three things for the group. `<env>` is `dev`, `test` or `prod`; `<path>` is the Archival
Group's path under Fedora's root, as in the Storage API's `/repository/<path>`.

Write `<path>` **exactly as it appears in the Fedora URI**: no leading or trailing slash, same case,
and percent-encoded wherever Fedora encodes it (a space is `%20`, for example). Copy it from the
group's Fedora URI rather than typing it from its display name. The OCFL object id hashed below is
`info:fedora/` followed by that same string, so a path written any other way gives a different hash and
points at an object that doesn't exist.

**On Windows, in Git Bash,** run `export MSYS_NO_PATHCONV=1` first. Otherwise Git Bash rewrites
arguments that start with `/` into Windows paths, and `aws secretsmanager get-secret-value --secret-id
/preservation/...` fails with "Invalid name". The commands below use `jq`. If it isn't installed,
`python -c "import json,sys; ..."` does the same job.

**1. The OCFL object in S3.** The bucket is `dlip-pres-<env>-fedora`, and Fedora's OCFL root is under
the prefix `initial/`. Each Archival Group is one OCFL object, at a path made from the SHA-256 of its
Fedora id:

```bash
P='<path>'
H=$(printf 'info:fedora/%s' "$P" | sha256sum | cut -c1-64)
ROOT="s3://dlip-pres-<env>-fedora/initial/${H:0:3}/${H:3:3}/${H:6:3}/$H"

aws s3 ls "$ROOT/"                                    # version directories: PRE v1/, v2/ ...
aws s3 cp "$ROOT/inventory.json" - | jq '{head, versions: (.versions | keys)}'
aws s3 cp "$ROOT/inventory.json.sha256" -             # the root inventory's digest
```

**2. ocfl-java's row in Fedora's database** (`/preservation/<env>/fedora_db` in Secrets Manager).
ocfl-java caches each object's inventory here and reads it from here, not from S3:

```sql
select version_id, inventory_digest, object_root_path, update_timestamp
from ocfl_object_details where object_id = 'info:fedora/<path>';
```

`object_root_path` is the same path as `$ROOT` above, without the bucket and `initial/`.

The database is only reachable through the environment's bastion. The bastion has no `psql`, so use an
SSH tunnel through it: a database client such as DataGrip with an SSH tunnel to the bastion works.
Fedora's database is `fedora`. The Storage API's (for `import_jobs`) is a different database.

**3. What Fedora reports**, with Fedora's admin credentials (`/preservation/<env>/fedora_admin`, fields
`username` and `password`). The Storage API's `Fedora__Root` setting has the URL for each environment.
On dev, the load balancer in front of Fedora (`dlip-pres-mx-private`) is, despite its name,
**internet-facing with an IP allow-list**:
- it answers from the office and Leeds IP ranges on that list, so **run these from an office machine**;
- it does **not** answer from the bastion, which isn't on the list.

Check the same for test and production before you need it. Use `-I` (a `HEAD` request) when checking a
file, or `curl` downloads the whole binary just to report a status code.

```bash
F=https://fedora-<env>.dlip.digirati.io/fcrepo/rest
curl -s -u "$FEDORA_USER:$FEDORA_PASS" -H 'Accept: application/n-triples' "$F/<path>/fcr:versions" | grep -c contains   # versions
curl -s -I -o /dev/null -w '%{http_code}\n' -u "$FEDORA_USER:$FEDORA_PASS" "$F/<path>/<a file from the last import>"
```

## Which state is it?

| | How it arises | Import error | S3 root inventory | `vN+1/` in S3 | `ocfl_object_details` | Fedora |
|---|---|---|---|---|---|---|
| **1. Orphan version** | Fedora killed while uploading an update, or an S3 upload failed during the commit | Commit returns 409 | `head` is vN; vN+1 **not** in `versions` | Partly there | vN | N versions |
| **2. Half-created object** | Fedora killed while uploading a **new** group | Creating the group returns 500 | **No `inventory.json`**: only `0=ocfl_object_1.1` and part of `v1/` | – | No row | 404 for the group |
| **3. OCFL ahead of Fedora** | Fedora died in the last moments of a commit (#459) | Commit returns 409 | `head` is vN+1, **listed** in `versions` | Complete, listed | vN (or no row, or vN+1: see below) | N versions, or N+1 with the last import's files missing |

**The one question that separates 1 from 3:** is the highest version directory in S3 listed in the
root inventory's `versions`? Not listed: it's an orphan (state 1). Listed: it's a real version (state
3), and it must stay.

How each shows up:
- **States 1 and 3:** the job fails with `(TX) Fedora transaction commit returned HTTP status 409
  (Conflict)`. Fedora's log, for both, has
  `ObjectOutOfSyncException: Failed to create a new version of object info:fedora/<path>. Changes are
  out of sync with the current object state.` The message is identical, so never repair from it alone.
  The 409 doesn't come straight away. ocfl-java only finds the existing `vN+1/` when it starts writing
  to S3, after the importer has added every file and Fedora has read the staged files back. On dev, a
  2,796-file import got its 409 17 minutes after it started, and 4 minutes after it requested the
  commit.
- **The import that made state 1** says it may have. When an update's commit is confirmed not to
  have happened, the job's error now ends with a pointer here (#518):
  - for an update: `…(commit outcome confirmed not committed). If the Archival Group's next import fails
    with a 409 from the commit, the interrupted commit may have left an orphaned version directory in S3:
    see docs/internals/wedged-archival-group.md, state 1 (#447)`;
  - for a create: the same, but pointing at **state 2**.

  This covers the importer (a connection error, a cancelled commit `PUT`, or a 502, 503 or 504 from the
  load balancer) and the reconciler.
  - It's a warning, not a diagnosis. The pointer appears whether or not files were left behind, so
    check S3 before the next import of the group.
  - A job that ended "could not be confirmed" gets no pointer, but can still have left files. After any
    failed or interrupted commit, look for an unlisted version folder.
  - Jobs from before #518 was deployed say only "confirmed not committed". For example, the dev
    rehearsal's job recorded `(TX) Fedora transaction commit returned HTTP status 502 (BadGateway)
    (commit outcome confirmed not committed)`.
- **State 2:** the job fails creating the Archival Group. Fedora's log has `CorruptObjectException:
  Object info:fedora/<path> is missing its root sidecar file`, from `WildcardExceptionMapper`, and
  Fedora answers the `PUT` with 500. It never reaches a commit.
- **State 3 without an error:** if Fedora died after ocfl-java committed its row but before Fedora's
  own index committed, nothing fails. `ocfl_object_details` and `fcr:versions` show vN+1, but files the
  last import added answer 404, and its deletions are still listed. The next import of the group may
  then fail in confusing ways.

## Repairs

### State 1: move the orphan aside

1. Check again: root `head` is vN, and `vN+1/` is not in its `versions`. If more than one unlisted
   version directory exists, stop and ask: that isn't a state this page covers.
2. Move only the orphan prefix:
   ```bash
   aws s3 mv --recursive "$ROOT/vN+1/" "s3://dlip-pres-<env>-fedora/quarantine/$(date +%F)/${H}/vN+1/"
   ```
   Never anything else: not the root inventory, not a listed version.
3. Run the import again. It commits vN+1 normally.

No reindex and no restart: Fedora's own index and `ocfl_object_details` never moved off vN.
Rehearsed, locally and on dev: the retry committed, and S3, the database and `fcr:versions` all showed
the new version, with the same inventory digest in S3 and the database. On dev, moving a 10,793-object,
6.8 GB orphan took about 3 minutes.

### State 2: move the half-created object aside

1. Check again: no `inventory.json` at `$ROOT`, no `ocfl_object_details` row, and Fedora answers 404
   for the group. Any one of those present means it isn't state 2.
2. Move the whole object root:
   ```bash
   aws s3 mv --recursive "$ROOT/" "s3://dlip-pres-<env>-fedora/quarantine/$(date +%F)/${H}/"
   ```
3. Wait 3 minutes before retrying. The failed attempt's Fedora transaction holds the group's lock
   until it expires, and until then a retry fails with 409 "Cannot update info:fedora/<path> because it
   is being updated by another transaction".
4. Run the import again.

No reindex and no restart: nothing about the group ever reached Fedora's database.

### State 3: bring Fedora up to OCFL, and remove nothing

1. **If `ocfl_object_details` still shows vN**, delete the row. It is only ocfl-java's cache of the
   inventory: on the next read ocfl-java finds no row, loads the inventory from S3 and caches it again.
   ```sql
   delete from ocfl_object_details where object_id = 'info:fedora/<path>';
   ```
   You may find the row already gone or already at vN+1. When an update fails with
   `ObjectOutOfSyncException`, ocfl-java drops the row itself, and the next read re-caches it from S3.
2. **Reindex the group from OCFL:**
   ```bash
   curl -s -o /dev/null -w '%{http_code}\n' -u "$FEDORA_USER:$FEDORA_PASS" -X POST "$F/<path>/fcr:reindex"   # 204
   ```
   **On a large group, this fails.** Fedora 6.5.1 runs the reindex in a transaction that nothing
   refreshes. If the reindex takes longer than the session timeout (3 minutes), Fedora's cleanup rolls
   it back, and the request answers **400** with `cannot be committed because it is in state
   ROLLING…`. On dev, a 2,797-binary group failed after 5m 45s; a 13-binary group took 6 seconds.
   The failed attempt is harmless: it rolls back, releases the group's lock and changes nothing. But
   the group isn't reindexed. For a large group, either:
   - raise `fcrepo.session.timeout` for the repair (`FC_fcrepo_session_timeout` on Fedora's bootstrap,
     in milliseconds, which needs a Fedora restart), reindex, then put it back; or
   - wait for #513, which covers the same timeout cutting short a long commit.
3. **Check:** `fcr:versions` shows N+1, and a file from the last import answers 200.
4. **Sort out the import job that died.** Its version landed, so the job's failure is wrong. Don't run
   a create again: the group exists. Before running an update again, check whether the group already
   matches the deposit, or you'll get a confusing extra version. #444 and #459 make the importer do
   this itself.

No restart needed: rehearsed without one.

## `fcr:reindex`

`POST /{path}/fcr:reindex` rebuilds Fedora's index entries for one Archival Group from its OCFL
inventory. It's needed only for state 3. Tried on a group that was already indexed, locally and on dev
(a 13-binary group at v2):

- it answers 204, the group's version count and files are unchanged, and later imports commit
  normally;
- a second run changes nothing further;
- the first run **adds** a `…/fcr:metadata` row per binary to `containment`, which ordinary commits
  don't write there. On dev the group went from 23 `containment` rows (none for `fcr:metadata`) to 36
  (13). `simple_search` was unchanged: ordinary commits already write one `…/fcr:metadata` row per
  binary there. The Storage API doesn't see the extra rows: its search requires a MIME type, which
  those rows lack, and its wide-container listing looks up children of a container, while these rows'
  parent is a binary.

So it's safe to run on a group you're unsure about, **as long as the group is small enough to reindex
within Fedora's 3-minute session timeout.** A larger one fails with 400, harmlessly, and isn't
reindexed: see state 3, step 2. On dev, a 2,797-binary group failed, and its `containment` and
`simple_search` counts were unchanged afterwards.

## How ocfl-java writes a version, and why these states exist

From ocfl-java 2.2.1, `DefaultOcflStorage.storeNewImmutableVersion`, and confirmed in the rehearsal:

1. For a new object, it writes the `0=ocfl_object_1.1` marker first.
2. It uploads the new version **straight into `vN+1/`**, its own `inventory.json` included. It first
   checks that `vN+1/` doesn't exist, and if it does, fails with the `ObjectOutOfSyncException` above.
3. It replaces the root `inventory.json` and its sidecar, which is the moment the version exists.
4. It commits its `ocfl_object_details` row. Fedora's own database transaction commits after that.

If step 2 fails for an **update**, nothing removes what was uploaded. In the rehearsal, a commit that
failed on an S3 error, with Fedora still running, left an orphaned `v3/` just as a kill does. So state
1 can follow an S3 error during a commit, not only a dead Fedora. For a **new** object, a failure in
step 2 purges the whole object, so state 2 needs a kill. A kill between steps 3 and 4 gives state 3.

## Rehearsing state 1 on dev

A normal stop lets Fedora roll back and remove what it uploaded, so the rehearsal needs a hard kill
during the upload.

**A hard kill comes about 95 seconds after `stop-task`, not 30.** ECS first removes the task from the
load balancer and waits out the target group's `deregistration_delay` (30 s on dev). Only then does it
send SIGTERM. SIGKILL follows after the container's stop timeout (30 s by default). On dev, it was 55 s
from `stop-task` to SIGTERM, and 97 s to the kill (exit code 137). Fedora keeps committing until the
kill.

**So the upload must still be running about 95 seconds after you stop the task.** Use a deposit with
**many files**, not a few large ones:
- 11 TIFFs totalling 10.4 GB uploaded in about 10 seconds. The commit completed cleanly before the
  kill, so there was nothing to rehearse.
- 2,796 files totalling 38.7 GB uploaded for several minutes. The kill left a 10,793-object, 6.8 GB
  `v4/`.

The group must be inside a folder: the UI won't create a deposit for a group at the repository root.

1. Prepare an update deposit for an existing test group, adding a few thousand files.
2. Start its import with nothing else running. The importer adds every file first (about 12 minutes for
   2,796 files). Then Fedora reads the staged files back (a few minutes) before it starts uploading to
   S3.
3. Watch the group's `vN+1/` prefix in S3. **As soon as keys appear there**, while the root
   inventory's `head` is still vN, stop the Fedora task:
   `aws ecs stop-task --cluster dlip-pres-dev --task <task arn> --reason "#447 rehearsal"`. Polling S3
   every few seconds with a small script that then calls `stop-task` is the easiest way to get the
   timing right.
4. Check the task's container exit code: **137** means it was killed; 143 means it stopped cleanly.
5. Once Fedora is back, follow **Which state is it?** and **State 1** above. Expect the import job to
   record "commit outcome confirmed not committed", and the next import of the group to fail with 409
   about 17 minutes into the import. Record the result on #447.
