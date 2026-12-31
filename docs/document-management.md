# Document management

The `rh_document` and `gh_document` tools support native document inventory, settings inspection, directory browsing, new/open/activate/save/saveAs/close. Each tool performs one lifecycle action. Rhino script calls can bind execution to a specific document and settings revision through `expectedDocument`.

The implementation compiles against RhinoCommon and Grasshopper `8.0.23304.9001` for `net8.0` and `net8.0-windows`. The platform branches use the pinned APIs below. Runtime verification on each platform remains separate from compilation.

| Operation | Rhino | Grasshopper |
| --- | --- | --- |
| New | macOS AppKit document controller; Windows `RhinoDoc.Create`; explicit activation | New `GH_Document`, register with document server, activate canvas |
| Open | macOS AppKit document controller; Windows `RhinoDoc.Open`; exact canonical path reuse | `GH_DocumentIO.Open`, register once, activate canvas |
| Save and SaveAs | `RhinoDoc.WriteFile` with path updates, user data, suppressed dialogs/input | `GH_DocumentIO.SaveQuiet`, update live path and modified flag only after success |
| Close | macOS exact AppKit `NSDocument.Close`; Windows blank-document replacement | Select remaining canvas, `RemoveDocument`, dispose removed definition |
| Settings | Model/page units, custom scale, tolerances and precision from target RhinoDoc | Associated Rhino identity and active Rhino source, with source snapshot and mismatch reporting |

Rhino's pinned `Open` API replaces the active model on Windows and opens another model window on macOS. Windows replacement requires an explicit policy and state token for the affected model. Validated discard suppresses the old modified flag only for the replacement call and restores it if replacement fails. Windows close retains the application by creating a blank replacement. This Windows behavior requires native Windows validation before release.

Document ownership is scoped to a Rhino process and host lifecycle, not an execution thread. Separate Rhino processes have separate host identities. On Mac, several model windows share one process, so handles include the exact document's runtime serial number and window operations resolve that document's NSDocument. The two platforms share request policy and result shapes, while their native lifecycle implementations remain separate.

On macOS, the bridge uses the public AppKit document controller for visible new/open and the exact native `NSDocument.Close` for named and unnamed documents. It resolves existing model windows through `RhinoEtoApp.MainWindowForDocument`. AppKit access uses reflection against the macOS host's loaded platform assembly; Core and Windows have no AppKit dependency. Native test cleanup uses the same bridge and preserves the original failure if cleanup fails.

A missing parent directory is created only with `createDirectories: true`, after document and overwrite policy checks. `templatePath` creates an unnamed document. The agent must use `saveAs` for unnamed documents.

AppKit can return before the opened Rhino model is registered. The bridge waits for the exact native window to map to its model, with a bounded wait and an explicit pending outcome. A pending open blocks dependent Rhino and Grasshopper edits. Template loading uses Rhino's batch template reader after activating the new window, including when the template is already open. Closing a named or unnamed Mac document targets its native document directly without activating it first.

Mac dirty-state inspection uses that NSDocument's `IsDocumentEdited`. Detected unsaved changes and template initialization use `UpdateChangeCount(Done)` because [RhinoDoc.Modified's setter has no effect on Mac](https://discourse.mcneel.com/t/still-prompted-to-save-after-doc-modified-flag-set-to-false/179427/4). A normal native write clears the AppKit edited state; a detected callback change marks it unsaved again.

## Identity, files, and state

A document handle contains the host lifecycle identity, owner, and a live native identity. Rhino uses its runtime serial number. Grasshopper uses a service-issued handle per live document instance, so reopening the same serialized GH DocumentID does not revive an old handle. No operation resolves by name.

Canonical paths resolve symlinks in every existing ancestor and use filesystem-observed casing. This preserves distinct files on case-sensitive APFS while recognizing casing aliases on default APFS. SaveAs refuses a destination owned by another live document, even with overwrite enabled. Existing backing files have a SHA-256 baseline; a replaced file with unchanged size and timestamps still conflicts. Native save notifications refresh that baseline.

External-writer exclusion is limited by the filesystem and native writer. Digest checks immediately before writing do not provide atomic compare-and-swap against unrelated writers. Native write failure reports the attempted path and uncertain stage, so callers can inspect the retained operation result instead of replaying the whole action.

Rhino tokens combine live identity, path, dirty state, settings, and observed revisions. Subscriptions cover object add/delete/replace/undelete/attributes, layers, materials, linetypes, dimensions, instance definitions, groups, lights, render content, texture mappings, document properties, and document user strings. Settings revisions are derived from the exact current settings snapshot. Grasshopper tokens fingerprint the full serialized definition, including scripts, wires, persistent data, and component state. Serialization failure rejects inspection/destructive policy with `STATE_VALIDATION_UNAVAILABLE`.

Rhino save comparisons also include persisted notes, model basepoint, earth anchor, render settings, animation, meshing, and annotation/hatch scaling properties. Save-derived path/date metadata is excluded. This lets callbacks changing persisted properties stop a dependent close while preserving the dirty state. Grasshopper save/path/Undo callbacks only affect a transaction bound to their originating definition.

The full Rhino event-coverage matrix, including third-party custom data and all Undo/Redo cases, still needs native coverage tests. The token is an optimistic observation check, not an atomic exclusion of other plugins or user activity during native callbacks.

## Editing segments

Document mutations finish the editing segment in the same ordered backend dispatch as the native lifecycle operation. The shared host activates the task's captured document under a process queue and completes its geometry/canvas transaction after each tool call. The Node runtime serializes mutations for each owner, reconciles `{documentId, segmentId, epoch, state, lifecycleInstanceId}`, and sends the expected segment with later edits. File writes never join the geometry/canvas undo transaction.

Rhino's native save/open/close/activation/Undo/Redo callbacks finish or abandon old grouping. Grasshopper records its last agent snapshot and abandons rollback when native state, active definition, backing path, or external save changes. Commit/cancel callbacks run under a guard so their own native undo events cannot recursively abandon an in-progress completion. Handlers detach on service disposal and document removal.

A lost mutation response blocks dependent edits and cancellation until retained operation lookup returns a terminal result and the native segment query succeeds. A host restart invalidates the old host attachment and execution ownership. There is no exactly-once guarantee across a host crash.

### Modified state and undo

Grasshopper does not set the modified flag when code changes a pivot, so `moveComponent` sets it. It rounds positions down to whole pixels, does nothing if the object is already at the requested or rounded position, and rejects coordinates beyond ±16777216. A transaction records one undo step for all its edits; outside a transaction, `moveComponent` records its own. Component ports and groups are rejected because Grasshopper positions them itself.

### Plugins that edit a definition while it saves

A plugin may edit a definition in response to a save. In HopperWire 0.7.2, Auto mode restyles wires when a save completes. If anything changed, it asks Grasshopper to save the active definition again. That second save runs inside the first one's `ModifiedChanged` event, before Hopper's write returns.

- Hopper accepts the save when the document is clean, still has the same path, and its content matches the file read back from disk. The save effect then carries a message about the extra write. In every other case it reports `DOCUMENT_CHANGED` and leaves the document marked as unsaved. A `.ghx` file can fall into this group because XML may normalize line endings; saving again succeeds once the wires are settled.
- The file is also read back when a callback wrote it again but left the document as it was, so different content on disk cannot pass as saved.
- Grasshopper silently leaves out a component whose serialization throws. Hopper refuses such a save with `STATE_VALIDATION_UNAVAILABLE` before it writes the file. It cannot detect a component that serializes in memory but throws only when Grasshopper writes the file, or one inside a cluster.
- HopperWire cannot save a definition that is not active. Hopper then reports `DOCUMENT_CHANGED` and the wire edits stay unsaved until the next save.
- Hopper reads the modified state from the event, not from the document, because an earlier subscriber may already have changed it. It therefore records each native save that clears the modified flag and ends any transaction bound to that definition. Grasshopper raises no event when an already clean definition is saved again, so Hopper does not see that save.

## Settings interpretation

The native `getSettings` handler reads settings without activating a document, modifying a file, or running a Grasshopper solution. The shared host can activate the task's captured document before dispatching the tool, as it does for other native calls. Model and layout units remain separate. Relative tolerance is the native dimensionless ratio; the Properties UI displays ratio multiplied by 100 as a percentage. Angle tolerance includes explicitly labeled radians and degrees. Display precision does not replace computational tolerance.

Unitless or unavailable conversions return no meters-per-unit conversion. Grasshopper reports unresolved context when no Rhino source exists. Standard helper context is identified as active Rhino; individual components and explicit inputs can use different tolerances.

For a 2-meter request in a millimeter model, geometry receives 2000 model units. Counts and other dimensionless inputs are unchanged. The tools inspect settings; they do not change units or loosen tolerances to make geometry operations succeed.

## Native testing

See [Testing](../TESTING.md) for automated checks and the manual Rhino save/reopen, undo, and rollback checklist. The former native test project and runner have been removed.

Validate Windows close/replacement and close-last behavior, event ordering, custom units and layouts, file locks, missing-component warnings, and concurrent external writers on the target platform. Script checks must also cover host restart, asset creation through native execution, and crash durability. Record results with the build and platform in the PR.
