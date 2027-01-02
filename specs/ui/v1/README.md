# Portable UI file inventory

This is the file inventory for `sunder.ui.v1`. The .NET format library and
Node package tool use the [same test inputs](conformance/inputs.json) and
[canonical output](conformance/objects.json). The inventory is independent
of Worker language, runtime identifier and UI framework. The [portable
package inspector](portable-package.md) binds the inventory to a manifest
and content index. [Build a portable package](authoring.md) with
`Sunder.Package.Build` 1.7.0, the [Node package tool](../../../docs/package-development/NODE-TOOL-REFERENCE.md#portable-ui)
1.6.0 or [sunder-native](../../../docs/native-packages.md). A Host with manifest V3 support can [install a complete local
archive](portable-package.md#local-installation-and-development), run a
verified development copy or [acquire a release from a compatible
Registry](portable-package.md#registry-distribution). Published Host 1.5.2
predates this format.

## Encoding and verification

1. Use UTF-8 without a BOM. Emit compact JSON followed by exactly one LF.
   The root members are `schemaVersion`, `protocol`, `entry`, `files` in
   that order. Each file has `path`, `size`, `sha256`, `mediaType`, `source`
   in that order. Use plain ASCII strings without escapes and unsigned
   decimal integers without leading zeroes. Sort files by ordinal path.
   The complete document is bounded to 256 KiB. See the [schema](inventory.schema.json)
   for structural checks. Validate the canonical bytes and content separately.
2. Names are relative to the UI root. Apply portable archive path rules,
   with at most 200 characters and 24 segments. Allow only ASCII letters,
   digits, `.`, `_`, `-`, `~` and `/` separators. Reject duplicate paths,
   file/directory conflicts and changes of case in any shared path segment.
   These names are lookup keys. Never resolve them against a network origin.
3. Count every logical file toward the 512 file and 64 MiB total limits,
   including aliases of identical content. Each file is at most 32 MiB.
   `size` and lowercase SHA-256 describe the decoded bytes. The only source
   in this version is `package`: supply exactly one object per distinct
   digest, with complete offline membership. A receiver can reuse a verified
   object by digest. It must still check size, media type and membership for
   each use. Reject missing, duplicate and unlisted objects.
   The layer contains `ui/objects.json` (this inventory) and
   `ui/objects/<sha256>` (the object bytes). Use identical names, sizes and
   hashes in the package and UI projection indexes. Check the inventory
   digest and exact index membership before reading the first object.
4. `entry` names a nonempty `.js` or `.mjs` module, using exact case.
   Derive the media type from the final case-sensitive extension:

   | Extension | Media type |
   | --- | --- |
   | `.js`, `.mjs` | `text/javascript` |
   | `.wasm` | `application/wasm` |
   | `.css` | `text/css` |
   | `.json` | `application/json` |
   | `.png`, `.webp` | `image/png`, `image/webp` respectively |
   | `.jpg`, `.jpeg` | `image/jpeg` |
   | `.woff`, `.woff2` | `font/woff`, `font/woff2` respectively |
   | Other | `application/octet-stream` |

   JavaScript, CSS and JSON must be strict UTF-8. WebAssembly files must
   start with the version 1 module header. The browser remains responsible
   for syntax, compilation and execution in the isolated view.
5. Hash the entire canonical document, including the LF. A release must bind
   that digest together with its manifest, declared views, service grants
   and dependency identities. Possession of an object or inventory conveys
   no authority to open a view or invoke a service.
