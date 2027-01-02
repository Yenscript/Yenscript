# Diagnostics and error dependency trees

Compiler APIs continue to return the stable `Diagnostic` record list. The
dependency tree is an additional layer over that list:

```fsharp
let tree = DiagnosticTree.build source diagnostics
```

Every diagnostic receives a unique `DiagnosticId` and one dependency kind:

- `RootCause` — the first primary error;
- `RootCause2` — another unrelated primary error that also has dependents;
- `Cascading of DiagnosticId` — an error caused by a poisoned symbol, type,
  declaration or downstream expression (including `|>`);
- `Independent` — a standalone error in an unrelated location.

`DiagnosticTree.Node` contains `Id`, the original `Diagnostic`, `Dependency`,
and child nodes. The current implementation poisons declared symbols/types and
statement expressions from a root diagnostic, then attaches later diagnostics
that mention the poisoned symbol or occur in a statement using it.

The CLI renders roots at the top level and cascading children with a two-space
indent per tree level. `--hide-cascades` (also available on `check`) shows only
root and independent diagnostics. Existing `Diagnostic` fields, codes,
messages, positions and the single-diagnostic `DiagnosticRenderer.Render` API
are unchanged.

Missing delimiter diagnostics (`;`, `)`, `]`, `}`, `:`, `,` and `=`) point to
the end of the previous consumed token rather than the start of the next
statement. This keeps a missing semicolon on the line where it is missing even
when a comment or whitespace follows.

Diagnostics produced while parsing or lowering package/module code retain their
original line and column and carry the package reference in `Diagnostic.File`.
The CLI maps known package/module references to their resolved paths, groups
diagnostics by source file, and renders each group against that file's text.
Module-owned diagnostics are labelled `Module ...` instead of `Package ...`.
