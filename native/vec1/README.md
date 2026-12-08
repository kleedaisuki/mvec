# SQLite Vec1

`vec1.c` is based on SQLite upstream source at
[3b657e60](https://github.com/sqlite/sqlite/blob/3b657e60de94d23aa79144c1dfd148ac02865909/ext/vec1/vec1.c).
`sqlite3.h` and `sqlite3ext.h` are the public extension headers from
[SQLite 3.54.1](https://sqlite.org/2026/sqlite-amalgamation-3540100.zip).
These public-domain sources carry their upstream notices. Only the extension
is compiled here; Microsoft.Data.Sqlite supplies the SQLite engine.

## Native development

With CMake 3.20 or newer, Ninja, and a C compiler, run from the repository root:

```sh
cmake --preset dev
cmake --build --preset dev
```

Configure generates `build/dev/compile_commands.json` for clangd, using the
flags from the actual Vec1 targets. In VS Code, open the repository root and
select the `dev` configure preset in CMake Tools. The same preset works from
the command line in other editors. On Windows, use an environment with the C
compiler on `PATH`, such as a Visual Studio Developer Command Prompt for MSVC.

The root CMake project is for native development. `dotnet build` and
`dotnet publish` still configure `native/vec1` directly and stage the same
library beside the application.

The extension also registers the internal eponymous-only table-valued
function `mvec_candidate_pairs(blob)`. It exposes transient HNSW candidates as
`(id INTEGER, distance REAL)` for the ranking projection in SQLite. Its
12-byte records use a signed little-endian 64-bit ID followed by an IEEE 754
little-endian binary32 distance. The cursor owns the input for the scan,
preserves full ID and distance precision, and performs no ranking itself.
