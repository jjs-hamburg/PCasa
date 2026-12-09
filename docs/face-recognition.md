# Face recognition foundation

Face recognition is opt-in, off for every folder on installation and upgrade.
The nearest explicit folder rule wins; explicit child exceptions remain intact.
Face policy and the analysis receipts live in SQLite, not in scheduler jobs.
A successful analysis receipt may have zero observations. Observations use
normalized upright-image coordinates; model-key and pixel fingerprint identify
the analysis. Unknown people have stable numeric identities, registered people
have a normal tag and an invariant comparison key. No face metadata is written
to originals or sidecars.

The first implementation adds the portable schema and policy repository,
transactional cleanup when a policy changes, cascades for deleted images,
and preservation of known people and their external links. It is not yet an
inference implementation or a user-visible feature.

Before exposing the feature, integrate:
- source/policy revision fencing at publication (including exclusion, rename,
  relocation, re-enable and stale results); purge data moved to disabled folders;
  reconcile rule ownership on catalog root changes and backup path remapping.
- shared decoder handoff at import; durable central scheduler recipe for
  backfill, manual P0 and background idle processing, cancel/restart safety.
- model/runtime distribution and license inventory, pixel identity independent
  of metadata-only edits, preservation of manual corrections on reanalysis.
- bounded vector search and face crops in the existing thumbnail infrastructure,
  with removal and cache reclamation on deactivation.
- person tag controls, gallery filter and corrections, then optional read-only
  CardDAV/GEDCOM links. No new UI copy is introduced by the foundation.

Second foundation step: bounded keyset pending pages, admission tickets and
atomic insert-only completion (including zero-face receipts). The ticket
checks policy revision and current catalog source identity. Source reads
must still hold the existing source lock/snapshot during inference.
File relocation into a disabled folder removes its analysis; folder rename
rebases rules and purges disabled data; backup remapping includes the rules.
Reanalysis with reconciliation, import and scheduler wiring, and complete
root ownership transition handling remain separate tasks.

Third foundation step: the portable FaceAnalysisScheduler registers a durable
recipe in the existing PCasaScheduler. It admits explicit P0 and idle P4
requests; folder-scoped keyset pages and atomic analysis receipts avoid
per-image jobs and skip completed work on replay. Source locks are synchronous.
Old policy revisions retire pending recipes at execution; active deletion
and idle admission must be wired into the host when the real model adapter
is available. A manual request can overtake an idle request in the same
scope. Tests run against the production scheduler with a fake model adapter.
The desktop composition deliberately does not register or admit face jobs
until real inference is available. Import handoff, model files, UI and
reanalysis are not implemented by this step.

Fourth foundation step: the three OMZ FP32 original artifacts are pinned to
upstream storage URLs, sizes and SHA-384 checksums in assets/face-models.
The explicit developer download script verifies integrity; nothing downloads
at application startup. The managed RGB24 pipeline performs detection,
landmark alignment, normalized 256-float embeddings and SHA-256 pixel
identity. OpenVinoFaceTensors binds directly to the 2025.4 C API on CPU.
The core test verifies preprocessing with deterministic tensors; the optional
native test is enabled by PCASA_FACE_MODEL_TEST_DIR with the runtime supplied
on the loader path. Native execution, runtime redistribution audit, runtime
packaging, source decoding handoff and host composition are not yet verified.
The baseline detector scales the entire image to 300x300; small-face tiling
and threshold calibration on real photo collections remain necessary.

Native verification: a dedicated required-to-execute CI test now acquires
the exact OpenVINO 2025.4.0 wheel on Windows and Linux and verifies all six
original FP32 files before running the three C ABI sessions. The wheel is
a CI acquisition mechanism only; it is not part of the PCasa installer.
The test fails on missing libraries, models, wrong tensor shape/type or
non-finite model outputs. This does not yet certify recognition accuracy
or production redistribution. macOS native verification, final runtime
packaging, and decoded-pixel handoff are still separate tasks.

Shared import pixels: an optional scanner pipeline uses one bounded upright
RGB decode (1600px maximum) for new JPEG/PNG imports and the ordinary 512px
thumbnail. The existing local NAS JPEG snapshot is reused. The ordinary
import commits first, face results publish under the same source lease and
policy revision, and inference failure does not invalidate a valid photo.
Existing imports and disabled folders retain the unchanged fast path.
Native libvips integration tests exercise JPEG/PNG, zero-face receipts,
original preservation and unchanged reimports. RAW/PSD, additional large
thumbnail tiers, general backfill decoding, small-face tiling and pixel
reconciliation need further work. No desktop feature admission yet.

Backfill now uses VipsFaceInference, retaining the existing per-file read
lease until atomic publication. Ordinary still images use the existing
short-lived snapshot mechanism for a single original transfer, including
hash verification; RAW/PSD use their established resolver rather than create
duplicate preview caches. Confirmed metadata-only writes use the current
file stamp instead of a potentially historical full-file hash. Import and
backfill share VipsFacePixels, and the native imaging regression compares
the exact pixel fingerprints and checks JPEG, PNG, PSD, stale-source
rejection and original preservation. The existing scheduler can execute
backfill with this adapter; desktop admission and production runtime
packaging remain disabled. Error isolation and continuous idle admission
need further work; no claim of small-face accuracy or reanalysis yet.

Grouping foundation: new valid 256-dimensional observations acquire an
unknown identity or a conservative existing match in the same transaction.
The persistent SQLite locality-sensitive index uses 12 deterministic bands
of 10 bits, exact/one-bit-neighbor probes and a bounded 256-reference
candidate result. Exact cosine similarity and a margin decide a match;
ambiguous or truncated searches create an unknown group. Model versions
never mix. Unknown groups use a stable oldest representative, named
groups use manually confirmed/corrected references, and same-image
duplicate assignments are forbidden. No automatic merges of existing
identities. Foreign-key cascades erase the vector index on deletion.
The thresholds are provisional, and approximate candidate retrieval,
large-library timings, recall, manual correction operations and rebuilding
previous unassigned observations need testing/work before exposure.

Manual person operations: stable named/unknown IDs, explicit naming and
case-insensitive tag identity, structured name parts, paged recognition
projections, confirmation, rejection into separate unknown groups, ignore,
reassignment and explicit unknown-group merge. Batch changes validate the
selected face identity and state, then commit or roll back together.
Normal image tags remain independent; naming alone does not certify all
automatic observations. A registered source cannot be merged by the
unknown-group operation (distinct tags/external links must not be lost).
Manual assignments may deliberately override the automatic same-image guard.
Rejected identities are recorded while they exist, and automatic grouping
never rewrites existing observations. Reanalysis reconciliation must consume
these decisions; this step does not implement reanalysis or UI controls.

Reanalysis: content ingestion changes mark an existing receipt dirty without
deleting its face decisions. Direct metadata-only writes do not change the
content columns. Dirty observations are withheld from filter/reference
queries; pending tickets carry a persistent revision. Same-model identical
pixel fingerprints preserve all face IDs, assignments and rejections. For
changed pixels, mutually unique cosine matches within the same photo retain
the old face IDs and update boxes/embeddings. Ambiguous or removed faces
are not assigned an old manual decision; model changes do not compare
incompatible vectors. Cleanup and publication are atomic. This is a
conservative baseline, not a guarantee across heavy edits or model upgrades.
Rotation-specific coordinate transforms, full metadata-only external
rewrite detection and manual review of unmatched old decisions remain open.

Runtime deployment preparation: LazyFaceTensors initializes the native
runtime only on first inference, verifies the six original model files
against compiled-in sizes and SHA-384 hashes and reuses one runtime.
The native CI run now records the exact selected 2025.4.0 wheel hash,
complete per-file SHA-256 inventory and upstream notice files; no wheel
binaries are uploaded as evidence. This is an audit input, not approval
for redistribution. The Windows release installer and desktop feature
admission remain unchanged until the exact native component licenses,
runtime dependency subset and loader layout have been reviewed.

Windows runtime evidence reviewed: see docs/openvino-runtime-candidate.md.
CI now exercises a hash-locked CPU/IR-only candidate from the exact
Windows wheel without installing the full package. This is intentionally
not yet a released installer payload.

Scheduler admission: idle recipes now process at most 64 candidate images,
never enqueue an empty automatic job, and admit only one automatic recipe
while any face recipe is outstanding. Manual recipes cover the requested
scope. Source I/O and decoder errors are isolated per catalog version in
face_source_failures, not mistaken for zero-face results; automatic retries
are released by a changed catalog version or confirmed root reconnect,
and manual requests may retry immediately. The failure records are purged
on disabling a directory, moving an image out of scope, or deletion.
Model/runtime faults propagate to the existing scheduler. The existing
scheduler reports attempted-image progress. The host still needs to wire
availability/reconnect, fair idle admission, recipe presentation and
runtime lifecycle; no production enablement yet.

Desktop composition shares one lazy verified model runtime between
the scanner and durable face recipes, registers recovery even if the
runtime is absent, and disposes native sessions only after workers
have drained. The existing background monitor admits bounded face work
on reachable, fully imported roots in round-robin order, alternating
eligible inventory reviews and face slices. No additional timer or
analysis executor. Reconnect clears source-version failure records.
The task manager displays the existing recipe and its progress. A
disabled ancestor with explicit enabled descendants can be selected
for recursive automatic admission. The current installer still does
not include OpenVINO; no feature enablement without a staged runtime.
The folder context UI, person filters and registry remain to be wired.
Large-library runtime/scan fairness measurements remain outstanding.

Gallery folder context menu uses the effective inherited face policy.
The checkbox and manual recursive analysis action are shown only for
included catalog folders with a staged native runtime. Policy queries
run off Dispatcher and actions retain the selected path identity.
Policy writes are P0 scheduler work and retain child exceptions;
manual analysis uses the existing durable recipe, not a second job.
The folder manager's staged OK/Cancel configuration is not yet extended
with face policy changes. Production installer enablement remains gated.

Folder manager: the selected included folder has the same face-policy checkbox as the gallery context menu. The dialog projects staged rules without accessing SQLite or modifying face data. OK applies the final rules inside the existing folder-manager catalog transaction, resolving new monitored root IDs and ignoring changes for folders removed from the final selection. The complete rule set is applied before purging disabled results; Cancel discards the staged changes. Root removals fence old tickets and purge rehomed images' face results if their enabling rules disappeared. Explicit face rules belonging to a removed monitored root are not transferred automatically to newly selected roots. The manager checkbox is hidden without the staged face runtime.

Person tags: a registered face identity is independent from its ordinary
keyword classification. Unmarking a named tag keeps the recognition
identity, observations and links; re-marking uses the same ID. The
sidebar reads the classification with its existing foreground tag
projection; the same-size tag/head glyph is a global toggle, not a file
operation. The Person checkbox stages new keyword classification in
the existing tag draft, including multi-image edits; OK applies the
classification in the same SQLite transaction as the normal tag intent.
Cancel leaves it unchanged. An already present keyword creates no
duplicate metadata write. Existing named tags auto-check in the input.
The opt-out state is intended for the later person-register projection;
recognition filtering remains independent of ordinary keyword marks.

Gallery person filter: the existing attribute-filter dropdown opens a
fixed A–Z / ? index (an additional # bucket is shown only for names
outside the Latin alphabet). Given/family-name ordering is persisted;
selection is by stable person ID and survives letters and pages. Only
recognized, non-ignored, non-dirty observations enter the filter, not
keyword classifications. Multi-selection uses a union of image IDs,
with duplicate images eliminated. One bounded page of 48 people uses
the existing packed thumbnail cache for representative face crops,
never original-image or NAS access. Missing cached previews use the
person glyph; no separate crop store. OK applies the one existing
gallery filter, Cancel preserves the previous selection. Corrections
and group naming UI, live refresh after background-only face changes,
and production runtime distribution remain open.

Face corrections: in a non-inverted people filter, the gallery image
context action opens a bounded page of the faces belonging to the
captured selected photos AND selected people. No face is selected by
default. Select individual visible crops across pages; confirm,
reject, reassign or ignore only the selected face IDs. Reassignment
uses the same alphabetical picker in single-selection mode, including
registered people without observations. Missing cached previews
disable the corresponding correction tile rather than permitting a
blind assignment. The existing P0 scheduler commits each batch
atomically, checks the expected group and assignment state, and
refreshes the one gallery projection after completion. No original
image or ordinary tag is changed. Naming/merging groups and
reinstating ignored faces through UI remain separate work.

Unknown group naming and explicit merging are now available on the
unknown face tile in the alphabetical filter picker. Naming uses a
tag plus optional structured names, retains the stable group identity
and never implicitly merges a duplicate name. Merge uses the same
single-target alphabetical picker (known or unknown, including
registered people without observations). It preserves confirmed
assignments and rejection records except contradictions with the
explicit new assignment; external links follow the surviving group.
Both actions are explicit scheduler-owned commits; Cancel in the
outer picker discards only the filter draft, not completed group
actions. Existing filter selections follow merged group IDs. The
ordinary gallery image context offers ignored-face recovery when
ignored observations exist in the selected photos. A restored face
becomes a new unknown group or is explicitly assigned to a chosen
person; no image files or tags are written. Missing preview tiles
remain protected from blind correction.

The person register reuses the alphabetical picker, but displays only
registered person tags (including those without face observations);
opted-out tags remain recognized identities but are not register entries.
A detail view shows structured names, exact ordinary-tag image count,
recognized and manually confirmed/corrected image counts, and stored
external links. Editing name parts does not rename the image keyword.
The Show images action uses the ordinary gallery tag-search projection
with exact keyword membership, not face matches or token prefixes.
The exact mode ends when the search text changes. Statistics use a
single local tag-index scan only on explicit detail access; no file
access or duplicate gallery. CardDAV/GEDCOM readers and link management
are not yet implemented.


External contact integration update: CardDAV is now intended to be read/write,
GEDCOM remains read-only. The first CardDAV slice is a portable HTTP client
with HTTPS Basic authentication, same-origin-only discovery and redirects,
direct address-book and principal/home discovery, REPORT/GET reads, strong
ETag If-Match updates and If-None-Match creation. No DELETE operation, automatic
write retries or TLS certificate bypass. Responses are size- and time-bounded;
XML external entities are prohibited. The test suite uses a scripted HTTP
handler to verify request semantics and conflicts without external credentials.
Real-server interoperability, vCard field-preserving editing, credential storage,
configuration UI, source links and GEDCOM are separate subsequent slices.

CardDAV configuration is available under Options. URL, username and
password are entered explicitly, connection testing discovers address
books, and one selected address book is stored. Credentials and
configuration are per Windows user in LocalAppData; only the DPAPI
CurrentUser-encrypted password is written. Disabling/removing and
confirming removes the saved configuration, not remote contacts or
catalog links. The stable source key identifies the address book and
account independently of password changes. No network request at
application startup. The WPF smoke suite tests password persistence
and recovery in an isolated temporary directory. Person-register
contact linking and vCard editing are still separate work.

CardDAV person-register integration: explicit contact selection (name search
is only a suggestion), one UID link per account/address book, duplicate
external identity guard, unlink without server deletion, fresh GET before
conditional editing, and explicit contact creation. No contact data copied
to the catalog except the link. vCard 3/4 editor preserves unedited property
lines, folded photos, custom properties, groups and parameters, including
the other structured name components. Editable fields are formatted name,
given/family name, plain email, plain phone and notes; additional email and
phone fields can be added. Address, organization, birthday and unsupported
encoded/URI fields are displayed read-only. Missing/ambiguous UIDs are not
selectable. Contacts are refreshed on demand, not at application startup.
No offline contact cache or server deletion. Real-server test still required.

GEDCOM is optional and strictly read-only. Options stores an absolute file
path in the personal profile. Opening or refreshing the GEDCOM person
view rereads the file (no startup parsing and no separate persistent
genealogy cache). GEDCOM 5.5.1 and 7 UTF-8/ASCII/Unicode with BOM detection
are supported; legacy ANSEL is rejected. Names are ranked by exact match,
all given-name tokens regardless of order, nickname, and alternate NAME
records (including birth names); no auto-link. Date expressions are
preserved, and birth/death and direct family relationships are shown.
UID/_UID takes precedence for persistent identity. If absent, the fallback
hash includes the XREF and name/birth/death evidence: renumbered exports or
changed identity evidence can invalidate the link, requiring explicit
relinking rather than silently matching a different person. The configured
path identifies the source. Ambiguous duplicate UIDs are excluded.
The source file is opened only for reading, never written.


Committed recognition results now notify the shared catalog owner of the
affected person IDs (including previous IDs for reanalysis). Both import
and backlog processing publish through the same repository. The active
gallery person filter receives only intersecting updates, coalesces them
for one second, and reevaluates the existing combined filter off the
dispatcher via the foreground reader. An unchanged projection is not
repainted; a surviving viewport image keeps its anchor. Zero-face imports
do not trigger refresh. Manual corrections continue to refresh explicitly.
No periodic database scan, extra source read, or secondary scheduler.
The open person picker remains a snapshot until its normal page reload.

First practical test release: [Alpha.85 installation and test guide](alpha85-test.md).


## Alpha.144: R7 Combined manual detection

The separate FaceLab R7 ran eight variants on 85 image files (84 distinct),
with 255 matching frozen reference results and 85 installed Alpha.143 controls.
R7 Combined retained 550 candidates versus 755 in Alpha.143; these are
candidate counts, not a fully annotated accuracy or recall measurement.
The two class photos retained 58 and 49 detections. R7 Combined is intentionally
ported to explicit detailed analysis only, with the same model, preprocessing,
candidate order, adaptive fine-tile rule, fragment filter, verification crop,
R4/R7 evidence protection and two final deduplication passes. Verification
regions never count as original-region corroboration. No model-key change,
migration, automatic catalog reanalysis or identity matching change.
The private photo corpus and per-image reference hashes remain outside GitHub.
Native output parity of the production port must be checked on the same local
corpus; synthetic tests alone cannot establish real-photo accuracy.


## Alpha.145: face recognition work area

The root face-recognition menu is available only while the feature is
enabled. Unassigned, pending, correction and ignored workflows open the
existing review directly; the normal gallery retains the Faces attribute
and its inversion, and the People tag filter. Image context actions remain
photo scoped. Running and completed-but-unreviewed selected requests are
projected from the existing scheduler ledger and their current catalog
receipts; opening or closing a review does not enqueue or cancel work.
Session bookmarks retain selections, group order and viewport positions.
After a restart the original durable request and catalog receipts remain
the recovery authority, not the ephemeral view bookmarks.

The lower list retains its collection and surviving rows across decisions
and new observations. Named groups use identity keys, then unknown
clusters, then singleton unknowns; initial group sizes rank the groups,
with stable positions during review and upper-gallery order inside each
group. Layout caches are invalidated for changed group metadata. Equal
display names belonging to distinct IDs are diagnosed, never silently
merged. Selection uses ordinary, Ctrl and Shift clicks; blank space
clears selection; keyboard navigation uses the actual virtual panel
geometry. A committed removal advances selection and preserves a surviving
viewport anchor. Wheel steps are reduced. A single decoded held-photo
preview is retained per active review and invalidated on source changes
or close.

The manual review acknowledges the local face transaction before its
existing scheduled suggestion follow-up finishes. The follow-up remains
within the original scheduler owner and accepted decisions are never
replayed. No changes to detection, embeddings or matching thresholds.
Windows UI and portable regression tests cover collection identity,
selection advancement and journal/commit semantics; real library and NAS
behavior still needs runtime verification.

## Alpha.146

- One open-requests menu shows total/open photo and face counts. New analysis receipts carry the exact durable request key; the original detection total survives review decisions. Historical requests without provable ownership can be dismissed without deleting ambiguous observations.
- Remaining-work discard preserves accepted assignments; entire-request discard removes only currently owned face data and converts generated tag provenance to ordinary tags. Original photos and written person tags are preserved. The scheduler settles the recognition owner before the local cleanup transaction.
- Selected recognition preflights distinct source roots before admitting a request. Unavailable sources defer an admitted request without replacing existing recognition data or recording a successful empty analysis.
- Manual review decisions acknowledge the committed local catalog transaction without waiting for unrelated file I/O. The same scheduler owns priority and follow-up; a yielded continuation never repeats a committed decision. Backup and maintenance retain exclusive admission.
- Bulk ignore is visible during normal review; gallery bounds remain visible independently of the enlargement checkbox. Enlarged photos use cached previews when possible and report missing originals when no preview is available.
- Ordinary tag icons match the tag toolbar; clicking A/B or A/A comparison images returns to the opening gallery position. GPS clipboard paste uses the existing durable replacement recipe and displays the pending target separately from confirmed original metadata.

## Alpha.147 — catalog migration hotfix

The Alpha.146 ownership tables were declared in the initialization SQL but omitted from the schema-ready gate. Advance the catalog schema generation to v22 and require both new tables and the ownership index before taking the startup shortcut. The regression fixture covers the genuine v21 marker, a falsely current v22 marker with individual missing objects, preserved face identities and durable recipe, and real analysis receipt publication. Existing jobs are not reset or recreated.

## Alpha.148

- The manual review grouping checkbox is a global appearance preference, persisted across requests and application restarts. The default for profiles without this preference remains unchecked.
- The straighten slider maps its signed value to the opposite rotation angle. Live preview, comparison and the committed edit share that angle; quarter-turn buttons, fine/wide ranges and zero remain unchanged.
- The catalog-scoped priority write gate coordinates recognition publication, person mutations, request cleanup, grouping/suggestion batches and scheduler acceptance sequence transactions. The manual waiter registers before SQLite BEGIN; ordinary work cannot start the next batch ahead of that waiter. A full atomic regroup rolls back at a cooperative checkpoint and retries through the same gate if a manual writer is waiting. No gate is held for NAS reads, inference or original file writing. Other catalog writers still use SQLite's normal locking; the gate is not a second scheduler or a database schema change.
- Regression tests cover the actual acceptance transaction under contention, cancellation of a waiting writer, consecutive decisions during source work and suggestion follow-up, grouping preference serialization and signed straighten preview/application.
- No changes to the face detection models, embeddings, score thresholds or matching policy.
