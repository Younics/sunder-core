# Package runtimes in Sunder

**Settings → Package Runtimes** manages the .NET Runtime 11 and Node.js 24 runtimes
used by packages. Downloads come from Host-configured official vendor sources.
These runtimes are separate from Agent Builder's development SDKs and Sunder app updates.
Runtime Registry-source selection and `.sunderruntime` import are not part of this model.

## Upgrading to Sunder 1.3

Before updating Sunder, check that your managed packages have .NET 11 releases.
Sunder 1.3 keeps existing package records and data, but it cannot start .NET 10
Workers. Installing a newer runtime alone cannot upgrade a package.

After updating Sunder, open **Packages**:

- **Following a Registry tag:** Use **Update All** and review the package changes
  and any required runtime download.
- **Pinned versions:** Select **Update** on each package. Update Agent to `2.4.0`
  first, then its extensions. For example, Browser `0.3.0` may only appear after
  Agent updates. Each package stays pinned to the version you select.

If releases arrive separately, you can update Agent and leave the older extensions
installed and inactive until their updates arrive. You can keep your package data.

From the CLI, once the releases are available, preview updates for packages
that follow a tag. If the Host reports a missing .NET 11 runtime, install it in
**Settings → Package Runtimes** and repeat the preview. Review the plan before
applying it:

```sh
sunder package update --all --dry-run
sunder package update --all --yes
```

The CLI resolves all tracked packages together. If an extension has no selectable
version yet, preview just Agent with `sunder package update younics.ai.agent --dry-run`
and replace `--dry-run` with `--yes` to apply it. Retry `--all --dry-run` when
the extensions are available.

Rebuild local C# projects for `net11.0` with the matching SDK and replace their
development outputs. Node.js Workers continue to use Node 24.

## One installation review, ordinary queued jobs

Installing from the Marketplace, a local `.sunderpkg`, or a Stack uses one combined
review of package changes, permissions, and required runtime downloads. Nothing is
queued until that review is approved. Cancelling it creates no jobs.

After approval, the existing SDK background queue runs:

1. **Runtime download/install** first, only when a required runtime is missing.
2. **Package download/install** second, visibly **Queued — waiting for runtime** until
   the first job finishes. A queued package delegate consumes no execution slot.

Healthy runtime reuse queues only the package job, with a fresh Host readiness check
before mutation. No runtime-install job is created for healthy reuse.

When both jobs are needed they use the same `SequentialWithinGroup` installation group.
The complete pair is enrolled before either delegate can run. Runtime failure or cancellation cancels
the installation's remaining queued package work; it does not cancel unrelated operations.
Failures remain failed jobs with their actual error. There is no second routine package
confirmation after the runtime download.

Before mutation, Sunder re-previews the original source and checks fresh runtime readiness.
New preview handles, timestamps and cache/download availability do not ask for approval
again. A changed package version, artifact, runtime identity, source or permission tuple
stops the queued installation and asks the user to review it again.

Batch/Stack package changes remain one atomic Host transaction. Queue metadata identifies
the group and its package members; rows do not cause separate per-package commits. The
Stack wizard awaits completion outside the queue, including with a single execution slot.

## Local package uploads

The reviewed immutable local archive is uploaded and retained before confirmation.
Its typed UploadId/lease/hash/length proof is attached to both preview and final staging.
Retention belongs to the whole installation: preparation, review, queued wait, runtime
download and package completion. Renewal occurs every ten minutes under the Host's
30-minute renewable window and absolute two-hour bound.

Cancellation releases retention even if the package delegate never starts. Successful
consumption is followed by idempotent best-effort release; a lost cleanup acknowledgement
does not undo a committed package. Expired, conflicted or previous-Host proofs cannot be
revived: select the original package again for a new upload and review.

## Runtime management

The page has two stable cards: **.NET** and **Node.js**. Each shows whether the runtime
is installed, needs repair, has an update, or is waiting to apply a downloaded update.
Actions select the latest supported release compatible with package requirements
on the .NET 11 STS or Node 24 LTS line. Each card shows the exact version and
support line.

Cards update in place from Host runtime/session events and background-job progress.
Reconnection refreshes local status, including after a missed event. The page does not
poll every few seconds or disable its controls for a background status read. Vendor
discovery runs when the page opens or **Check for updates** is selected; Host automatic
update checks continue independently. Offline discovery preserves installed status and
shows that the latest release could not be checked, rather than claiming **Up to date**.

Details show source, platform, installed size and installation date, or download size
for an available runtime. Unknown download size is shown as unknown, never as zero.
Install uses an exact Host preview and retains the runtime until removal.
Manual runtime installation uses the existing background queue and continues when
Settings is closed; cancellation is available in Background Processes.

Check, Repair and Remove remain Host-authoritative. Remove is disabled while usage
prevents it and rechecks current impact before applying. Automatic runtime updates
default ON in Host settings; writes use revision CAS and preserve the last known setting
on rejection. They are separate from Sunder self-updates and package/platform security
refresh. Manual updates remain available when automatic updates are OFF.

Prepared/deferred updates do not claim activation. Safe application waits for affected
packages to stop. **Restart & Apply** confirms the fresh full-generation impact and any
App restart requirement. `StoreCommitted`, `RuntimeSessionApplied` and the committed
stamp distinguish saved bindings, pending reconciliation and actual application.

## Integration scope

The shared API is described in [Official runtime downloads](OFFICIAL-RUNTIME-HANDOFF.md).
App queue and confirmation behavior is exercised with typed fixtures, including one-slot
ordering, fast failure, queued cancellation, retained-upload cleanup and atomic batches.
Shared-client HTTP coverage verifies authentication and retained-upload proof. Actual
App queue/client → Host handler cases cover update-one, update-all and adoption with
healthy reuse and missing-runtime acquisition using controlled sources. Real vendor
and Worker checks have osx-arm64 scope. All-source deployed and six-RID native release
acceptance remains separate; these results should not be broadened beyond their fixtures.
